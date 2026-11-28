"""Control the local Inkling process and observe the existing Copilot relay."""

import ctypes as ct
from ctypes import wintypes as win
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import socket
import struct
import subprocess
import sys
import threading
import time
from collections import deque
from urllib.request import urlopen
from uuid import uuid4


ROOT = Path(__file__).resolve().parents[1]
STATE = Path(os.environ.get('INKLING_WIDGET_STATE') or ROOT / 'state')
INSTALL_VARIABLE = 'INKLING_WIDGET_INKLING_DIR'
ENGINE_VARIABLE = 'INKLING_WIDGET_ENGINE'
CONFIG = Path(os.environ['APPDATA']) / 'Code' / 'User' / 'chatLanguageModels.json'
POWERSHELL = Path(os.environ['SystemRoot']) / 'System32' / 'WindowsPowerShell' / 'v1.0' / 'powershell.exe'
EVENT_NAME = r'Local\InklingWidget.Stop'
ENGINE_LOG = STATE / 'engine.log'
QUEUED = re.compile(rb'(?m)^\[\d+\] queued: (\d+) prompt tokens, max (\d+) output tokens,')
LOOPBACK = 'http://127.0.0.1'


def configured_path(variable):
    value = os.environ.get(variable)
    return Path(value) if value else None


def require_path(variable):
    path = configured_path(variable)
    if path is None or not path.is_absolute():
        raise RuntimeError(f'Set {variable} to an absolute path for your Inkling installation.')
    return path


def publish(name, value):
    path = STATE / name
    temp = path.with_suffix('.tmp')
    try:
        temp.write_text(json.dumps(value, ensure_ascii=False), encoding='utf-8')
        temp.replace(path)
        return True
    except OSError:
        # A transient file lock should never block inference or terminate a server.
        return False


def ready(port, endpoint, key, expected):
    try:
        with urlopen(f'{LOOPBACK}:{port}/{endpoint}', timeout=0.45) as response:
            return json.load(response).get(key) == expected
    except (OSError, ValueError):
        return False


class BasicLimits(ct.Structure):
    _fields_ = [('process_time', ct.c_int64), ('job_time', ct.c_int64), ('flags', win.DWORD),
                ('min_working_set', ct.c_size_t), ('max_working_set', ct.c_size_t),
                ('active_limit', win.DWORD), ('affinity', ct.c_size_t),
                ('priority', win.DWORD), ('scheduling', win.DWORD)]


class JobLimits(ct.Structure):
    _fields_ = [('basic', BasicLimits), ('io_counters', ct.c_uint64 * 6),
                ('process_memory', ct.c_size_t), ('job_memory', ct.c_size_t),
                ('peak_process', ct.c_size_t), ('peak_job', ct.c_size_t)]


def win_function(dll, name, result, *arguments):
    function = getattr(dll, name)
    function.restype = result
    function.argtypes = arguments
    return function


kernel = ct.WinDLL('kernel32', use_last_error=True)
create_event = win_function(kernel, 'CreateEventW', win.HANDLE, ct.c_void_p, win.BOOL, win.BOOL, win.LPCWSTR)
wait = win_function(kernel, 'WaitForSingleObject', win.DWORD, win.HANDLE, win.DWORD)
close = win_function(kernel, 'CloseHandle', win.BOOL, win.HANDLE)
create_job = win_function(kernel, 'CreateJobObjectW', win.HANDLE, ct.c_void_p, win.LPCWSTR)
set_job = win_function(kernel, 'SetInformationJobObject', win.BOOL, win.HANDLE, ct.c_int, ct.c_void_p, win.DWORD)
assign_job = win_function(kernel, 'AssignProcessToJobObject', win.BOOL, win.HANDLE, win.HANDLE)
open_process = win_function(kernel, 'OpenProcess', win.HANDLE, win.DWORD, win.BOOL, win.DWORD)
image_name = win_function(kernel, 'QueryFullProcessImageNameW', win.BOOL, win.HANDLE, win.DWORD, win.LPWSTR, ct.POINTER(win.DWORD))
terminate = win_function(kernel, 'TerminateProcess', win.BOOL, win.HANDLE, win.UINT)
tcp_table = win_function(ct.WinDLL('iphlpapi'), 'GetExtendedTcpTable', win.DWORD,
                         ct.c_void_p, ct.POINTER(win.DWORD), win.BOOL, win.ULONG, ct.c_int, win.ULONG)


def listener_pid(port):
    size = win.DWORD()
    tcp_table(None, ct.byref(size), False, socket.AF_INET, 3, 0)
    for _ in range(3):
        buffer = ct.create_string_buffer(size.value)
        status = tcp_table(buffer, ct.byref(size), False, socket.AF_INET, 3, 0)
        if status == 0:
            count, = struct.unpack_from('<I', buffer)
            for offset in range(4, 4 + 24 * count, 24):
                _, address, local_port, _, _, pid = struct.unpack_from('<6I', buffer, offset)
                if address == 0x0100007f and socket.ntohs(local_port & 0xffff) == port:
                    return pid
            return None
        if status != 122:
            return None
    return None


def stop_external():
    engine = require_path(ENGINE_VARIABLE)
    pid = listener_pid(8090)
    if not pid:
        return
    handle = open_process(0x1001, False, pid)  # Query limited information and terminate.
    if not handle:
        raise ct.WinError(ct.get_last_error())
    try:
        path = ct.create_unicode_buffer(32768)
        length = win.DWORD(len(path))
        if not image_name(handle, 0, path, ct.byref(length)):
            raise ct.WinError(ct.get_last_error())
        if Path(path.value).resolve() != engine.resolve() or listener_pid(8090) != pid:
            raise RuntimeError('Port 8090 belongs to another process.')
        if not terminate(handle, 0):
            raise ct.WinError(ct.get_last_error())
    finally:
        close(handle)


def spawn(job, arguments, output, errors=None):
    with output.open('wb') as stdout:
        if errors:
            with errors.open('wb') as stderr:
                child = subprocess.Popen(arguments, cwd=ROOT, stdout=stdout, stderr=stderr,
                                         creationflags=subprocess.CREATE_NO_WINDOW)
        else:
            child = subprocess.Popen(arguments, cwd=ROOT, stdout=stdout, stderr=subprocess.STDOUT,
                                     creationflags=subprocess.CREATE_NO_WINDOW)
    with_handle = open_process(0x101, False, child.pid)  # SET_QUOTA and TERMINATE are required.
    if not with_handle:
        child.kill()
        raise ct.WinError(ct.get_last_error())
    try:
        if not assign_job(job, with_handle):
            error = ct.get_last_error()
            child.kill()
            raise ct.WinError(error)
    finally:
        close(with_handle)
    return child


def supervise():
    stop_event = create_event(None, True, False, EVENT_NAME)
    if not stop_event:
        raise ct.WinError(ct.get_last_error())
    if ct.get_last_error() == 183:
        close(stop_event)
        return
    job = None
    children = []
    error = None
    started = int(time.time() * 1000)
    try:
        install = require_path(INSTALL_VARIABLE)
        engine = require_path(ENGINE_VARIABLE)
        launcher = install / 'start-inkling-rdna4.ps1'
        if listener_pid(8090) or listener_pid(8091):
            raise RuntimeError('An active process is already using an Inkling port.')
        for path in (launcher, install / 'compact-tool-proxy.py', engine, CONFIG):
            if not path.is_file():
                raise RuntimeError(f'Missing Inkling file at {path}')
        publish('runtime.json', {'state': 'starting', 'started': started})
        publish('telemetry.json', {'requests': [], 'sessions': []})
        ENGINE_LOG.write_bytes(b'')
        job = create_job(None, None)
        if not job:
            raise ct.WinError(ct.get_last_error())
        limits = JobLimits()
        limits.basic.flags = 0x2000  # Windows closes all managed processes when the job closes.
        if not set_job(job, 9, ct.byref(limits), ct.sizeof(limits)):
            raise ct.WinError(ct.get_last_error())
        children.append(spawn(job, [sys.executable, '-B', '-m', 'backend.service', 'observe'], STATE / 'relay.log'))
        deadline = time.monotonic() + 15
        while not ready(8091, 'health', 'service', 'inkling-compact-tools'):
            if wait(stop_event, 250) == 0:
                return
            if children[0].poll() is not None or time.monotonic() > deadline:
                raise RuntimeError('The Copilot relay could not start. Open Logs for details.')
        children.append(spawn(job, [str(POWERSHELL), '-NoProfile', '-NonInteractive', '-ExecutionPolicy',
                                    'Bypass', '-File', str(launcher)], ENGINE_LOG))
        deadline = time.monotonic() + 90
        active_pid = None
        while wait(stop_event, 500) != 0:
            if any(child.poll() is not None for child in children):
                raise RuntimeError('Inkling or the Copilot relay exited. Open Logs for details.')
            if not active_pid and ready(8090, 'health', 'status', 'ok'):
                active_pid = listener_pid(8090)
                publish('runtime.json', {'state': 'running', 'pid': active_pid, 'started': started})
            if not active_pid and time.monotonic() > deadline:
                raise RuntimeError('Inkling took more than 90 seconds to start. Open Logs for details.')
    except (OSError, RuntimeError) as exc:
        error = str(exc)
    finally:
        if job:
            close(job)
        for child in reversed(children):
            try:
                child.wait(timeout=5)
            except subprocess.TimeoutExpired:
                child.kill()
        publish('runtime.json', {'state': 'error' if error else 'off', 'error': error})
        close(stop_event)


class Tap:
    def __init__(self, target, on_read=None, on_write=None):
        self.target, self.on_read, self.on_write = target, on_read, on_write

    def __getattr__(self, key):
        return getattr(self.target, key)

    def read(self, *args):
        data = self.target.read(*args)
        self.on_read(data)
        return data

    def write(self, data):
        written = self.target.write(data)
        self.on_write(data)
        return written


class Metrics:
    def __init__(self, profiles):
        self.profiles = profiles
        self.requests = {}
        self.sessions = {}
        self.lock = threading.Lock()
        self.salt = os.urandom(16)

    def begin(self, body, headers):
        payload = json.loads(body)
        if not isinstance(payload, dict) or payload.get('model') not in self.profiles:
            return None
        identity = headers.get('X-Copilot-Session-Id') or headers.get('X-Session-Id')
        if not identity:
            identity = next((message.get('content') for message in payload.get('messages', [])
                             if isinstance(message, dict) and message.get('role') == 'user'), None)
        session = hashlib.sha256(self.salt + json.dumps(identity).encode()).hexdigest()[:8] if identity else None
        key = uuid4().hex
        now = time.time()
        try:
            offset = ENGINE_LOG.stat().st_size
        except OSError:
            offset = 0
        profile = self.profiles[payload['model']]
        with self.lock:
            self.requests[key] = dict(profile, session=session, phase='prefill', started=now,
                                      emitted=deque(), chunks=0, offset=offset, prompt=None, output=None)
            if session:
                row = self.sessions.setdefault(session, {'id': session, 'count': 0})
                row.update(profile=profile['profile'], count=row['count'] + 1, updated=now)
                if len(self.sessions) > 24:
                    del self.sessions[min(self.sessions, key=lambda item: self.sessions[item]['updated'])]
        return key

    def observe(self, key, wire):
        if wire.startswith(b'data: {'):
            wire = wire[6:]
        elif not wire.startswith(b'{'):
            return
        data = json.loads(wire)
        with self.lock:
            row = self.requests[key]
            now = time.time()
            for choice in data.get('choices', []):
                delta = choice.get('delta') or {}
                if any(delta.get(name) for name in ('reasoning_content', 'content', 'tool_calls')):
                    if 'first_ms' not in row:
                        row['first_ms'] = round((now - row['started']) * 1000)
                    row['phase'] = 'decode'
                    row['emitted'].append(now)
                    row['chunks'] += 1
                if choice.get('finish_reason'):
                    row['finish'] = choice['finish_reason']
            usage = data.get('usage') or {}
            fields = {'prompt': 'prompt_tokens', 'output': 'completion_tokens',
                      'prefill_rate': 'prompt_token/s', 'decode_rate': 'response_token/s'}
            for name, field in fields.items():
                if isinstance(usage.get(field), (int, float)):
                    row[name] = usage[field]
            if isinstance(usage.get('prompt_tokens_details'), dict):
                row['cached'] = usage['prompt_tokens_details'].get('cached_tokens')

    def end(self, key):
        with self.lock:
            row = self.requests[key]
            row['phase'] = 'done'
            row['ended'] = time.time()
            session = self.sessions.get(row['session'])
            if session and row['prompt'] is not None:
                session['prompt'] = row['prompt']
            completed = [item for item, request in self.requests.items() if request['phase'] == 'done']
            for old in completed[:-10]:
                del self.requests[old]

    def collect(self):
        with self.lock:
            active = [row for row in self.requests.values() if row['phase'] != 'done']
            if len(active) == 1 and active[0]['prompt'] is None:
                row = active[0]
                try:
                    with ENGINE_LOG.open('rb') as log:
                        log.seek(row['offset'])
                        queues = QUEUED.findall(log.read(65536))
                    if len(queues) == 1:
                        row['prompt'], row['request_max'] = map(int, queues[0])
                except OSError:
                    pass
            now = time.time()
            result = []
            for row in self.requests.values():
                emitted = row['emitted']
                while emitted and emitted[0] < now - 2:
                    emitted.popleft()
                snapshot = {key: value for key, value in row.items() if key not in ('offset', 'emitted')}
                if row['phase'] == 'decode' and len(emitted) >= 2:
                    snapshot['live_rate'] = round((len(emitted) - 1) / max(0.1, now - emitted[0]), 1)
                result.append(snapshot)
            sessions = [dict(row) for row in sorted(self.sessions.values(), key=lambda row: row['updated'], reverse=True)]
            return {'requests': result, 'sessions': sessions}


def observe():
    relay_file = require_path(INSTALL_VARIABLE) / 'compact-tool-proxy.py'
    spec = importlib.util.spec_from_file_location('inkling_production_relay', relay_file)
    relay = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(relay)
    groups = json.loads(CONFIG.read_text(encoding='utf-8-sig'))
    model_group = next(group for group in groups if group.get('name') == relay.GROUP)
    profiles = {item['id']: {'profile': item['name'], 'input_limit': item['maxInputTokens'],
                             'output_limit': item['maxOutputTokens']} for item in model_group['models']}
    metrics = Metrics(profiles)

    class ObservedHandler(relay.Handler):
        def do_POST(self):
            key = None

            def read(body):
                nonlocal key
                try:
                    key = metrics.begin(body, self.headers)
                except (ValueError, TypeError, AttributeError):
                    pass

            def write(wire):
                if key:
                    try:
                        metrics.observe(key, wire)
                    except (ValueError, TypeError, AttributeError):
                        pass

            reader, writer = self.rfile, self.wfile
            self.rfile = Tap(reader, on_read=read)
            self.wfile = Tap(writer, on_write=write)
            try:
                super().do_POST()
            finally:
                self.rfile, self.wfile = reader, writer
                if key:
                    metrics.end(key)

    def sample():
        previous = None
        while True:
            current = metrics.collect()
            if current != previous and publish('telemetry.json', current):
                previous = current
            time.sleep(0.45)

    relay.Handler = ObservedHandler
    threading.Thread(target=sample, daemon=True).start()
    sys.argv = [__file__, str(CONFIG)]
    relay.main()


if __name__ == '__main__':
    STATE.mkdir(parents=True, exist_ok=True)
    command = sys.argv[1]
    if command == 'run':
        supervise()
    elif command == 'observe':
        observe()
    elif command == 'stop-external':
        stop_external()
