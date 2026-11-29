"""Exercise the desktop widget against the local model, using two short streams."""

from concurrent.futures import ThreadPoolExecutor
import ctypes as ct
from ctypes import wintypes as win
from http.client import HTTPConnection
import json
import socket
import subprocess
import sys
import time

from .native_support import APP, COPILOT_CONFIG, ROOT, STATE


def listening(port):
    with socket.socket() as probe:
        probe.settimeout(0.45)
        return probe.connect_ex(('127.0.0.1', port)) == 0


def stop_supervisor():
    kernel = ct.WinDLL('kernel32', use_last_error=True)
    kernel.OpenEventW.argtypes = [win.DWORD, win.BOOL, win.LPCWSTR]
    kernel.OpenEventW.restype = win.HANDLE
    kernel.SetEvent.argtypes = kernel.CloseHandle.argtypes = [win.HANDLE]
    handle = kernel.OpenEventW(2, False, r'Local\InklingWidget.Stop')
    if handle:
        try:
            assert kernel.SetEvent(handle)
        finally:
            kernel.CloseHandle(handle)


def eventually(check, timeout):
    limit = time.monotonic() + timeout
    while time.monotonic() < limit:
        result = check()
        if result:
            return result
        time.sleep(0.15)
    raise TimeoutError(f'condition timed out after {timeout} seconds')


def read(name):
    try:
        return json.loads((STATE / name).read_text(encoding='utf-8'))
    except (OSError, ValueError):
        return {}


def chat(key, payload):
    connection = HTTPConnection('127.0.0.1', 8091, timeout=35)
    try:
        connection.request('POST', '/v1/chat/completions', json.dumps(payload).encode(),
                           {'X-Inkling-Key': key, 'Content-Type': 'application/json'})
        response = connection.getresponse()
        assert response.status == 200, response.status
        usage = None
        while line := response.readline():
            if line.startswith(b'data: {'):
                usage = json.loads(line[6:]).get('usage') or usage
            elif line.rstrip() == b'data: [DONE]':
                assert usage and usage['prompt_tokens'] > 0
                return usage
        raise RuntimeError('incomplete stream')
    finally:
        connection.close()


def sample_running_model():
    groups = json.loads(COPILOT_CONFIG.read_text(encoding='utf-8-sig'))
    key = next(group['apiKey'] for group in groups if group.get('name') == 'Local llama.cpp (compact tools)')
    payload = dict(model='inkling-2-mini-74k', stream=True, stream_options={'include_usage': True},
                   max_completion_tokens=128, temperature=0,
                   messages=[{'role': 'user', 'content': 'Give three short benefits of unit tests.'}])
    return chat(key, payload)


def main():
    assert not listening(8090) and not listening(8091), 'Inkling already active'
    STATE.mkdir(parents=True, exist_ok=True)
    worker = subprocess.Popen([str(APP), '--supervise'], cwd=ROOT)
    try:
        eventually(lambda: listening(8090) or worker.poll() is not None, 105)
        assert worker.poll() is None, read('runtime.json')
        running = eventually(lambda: (state if (state := read('runtime.json')).get('state') == 'running' else None), 5)
        view = json.loads(subprocess.check_output([str(APP), '--backend', '--once'], stdin=subprocess.DEVNULL, encoding='utf-8'))
        assert running['pid'] == view['details']['pid']
        print('Model and relay ready. PID', running['pid'], flush=True)
        groups = json.loads(COPILOT_CONFIG.read_text(encoding='utf-8-sig'))
        key = next(group['apiKey'] for group in groups if group.get('name') == 'Local llama.cpp (compact tools)')
        notes = '\n'.join(f'{line}. Read this synthetic note about testing a local application.' for line in range(700))
        payload = dict(model='inkling-2-mini-74k', stream=True, stream_options={'include_usage': True},
                       max_completion_tokens=256, temperature=0,
                       messages=[{'role': 'user', 'content': notes + '\nWrite a 200-word summary of these notes.'}])
        phases = set()
        prompt_while_active = None
        with ThreadPoolExecutor(max_workers=1) as pool:
            response = pool.submit(chat, key, payload)
            while not response.done():
                for row in read('telemetry.json').get('requests', []):
                    phases.add(row['phase'])
                    if row['phase'] != 'done' and row['prompt']:
                        prompt_while_active = row['prompt']
                time.sleep(0.12)
            usage = response.result()
        assert {'prefill', 'decode'} <= phases, phases
        assert prompt_while_active == usage['prompt_tokens']
        print('Live phases and prompt count:', sorted(phases), prompt_while_active, flush=True)
        other = dict(model='inkling-2-mini-128k', stream=True, stream_options={'include_usage': True},
                     max_completion_tokens=128, temperature=0,
                     messages=[{'role': 'user', 'content': 'Give three short benefits of writing unit tests.'}])
        chat(key, other)
        telemetry = eventually(lambda: (value if len((value := read('telemetry.json')).get('sessions', [])) == 2
                                       and all(row['phase'] == 'done' for row in value['requests']) else None), 5)
        first, second = telemetry['requests']
        assert first['input_limit'] == 49152 and first['output_limit'] == 24576
        assert second['input_limit'] == 106496 and second['output_limit'] == 24576
        assert first['prompt'] == usage['prompt_tokens'] and first['output'] == usage['completion_tokens']
        assert first['prefill_rate'] > 0 and first['decode_rate'] > 0 and first['first_ms'] > 0
        print('Exact usage, profile limits, timing and two distinct sessions verified.', flush=True)
        path = STATE / 'telemetry.json'
        last_change = path.stat().st_mtime_ns
        time.sleep(1.15)
        assert path.stat().st_mtime_ns == last_change, 'unchanged telemetry was rewritten'
        print('The relay did not rewrite unchanged telemetry while idle.', flush=True)
    finally:
        if worker.poll() is None:
            stop_supervisor()
        try:
            worker.wait(timeout=15)
        except subprocess.TimeoutExpired:
            worker.kill()
        eventually(lambda: not listening(8090) and not listening(8091), 10)
        print('Model and relay stopped, both ports released.', flush=True)


if __name__ == '__main__':
    if '--request-only' in sys.argv[1:]:
        print(json.dumps(sample_running_model(), ensure_ascii=True))
    else:
        main()
