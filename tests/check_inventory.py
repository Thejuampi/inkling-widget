"""Prove two local runtime instances travel through the backend view pipe."""

import argparse
import json
from pathlib import Path
from queue import Empty, Queue
import socket
import subprocess
import sys
import threading
import time

from backend import service
from backend.inventory import RuntimeClient, Server


ROOT = service.ROOT


def free_port():
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]


def start_model(llama, model, name, context):
    port = free_port()
    with model.with_suffix('.log').open('wb') as log:
        process = subprocess.Popen([str(llama), '-m', str(model), '--alias', name,
                                    '--host', '127.0.0.1', '--port', str(port), '--ctx-size', str(context),
                                    '--parallel', '1', '--threads', '2', '--n-gpu-layers', 'all', '--fit', 'off', '--no-warmup'],
                                   cwd=llama.parent, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW)
    return process, port


def wait_ready(process, port):
    deadline = time.monotonic() + 35
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f'llama-server exited for port {port}: {process.returncode}')
        if service.ready(port, 'health', 'status', 'ok'):
            return
        time.sleep(0.2)
    raise TimeoutError(f'llama-server did not become ready on {port}')


def expect(queue, predicate, label):
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        try:
            view = queue.get(timeout=0.25)
            if predicate(view):
                return view
        except Empty:
            pass
    raise AssertionError(label)


def check_loaded_adapters():
    clients = {runtime: RuntimeClient(Server(1, 0, 1234, '127.0.0.1', runtime))
               for runtime in ('llama.cpp', 'LM Studio', 'Ollama')}
    llama = clients['llama.cpp']
    llama.get = lambda path: {'data': [{'id': 'resident', 'status': {'value': 'loaded', 'args': ['-c', '4096']},
                                       'memory': {'effective': {'n_ctx': 2048}}},
                                       {'id': 'downloaded', 'status': {'value': 'unloaded'}},
                                       {'id': 'sleeping', 'status': {'value': 'sleeping'}}]}
    router, result = llama.loaded()
    assert router and [(model.name, model.context) for model in result] == [('resident', 2048)]
    lm = clients['LM Studio']
    lm.get = lambda path: {'models': [{'key': 'resident', 'loaded_instances': [{'id': 'a'}, {'id': 'b'}]},
                                     {'key': 'downloaded', 'loaded_instances': []}]}
    assert len({model.key for model in lm.loaded()[1]}) == 2
    ollama = clients['Ollama']
    ollama.get = lambda path: {'models': [{'name': 'resident', 'size_vram': 16384, 'context_length': 2048}]}
    model, = ollama.loaded()[1]
    assert model.vram == 16384 and model.context == 2048


def main(llama, llama_model, qwen_model):
    check_loaded_adapters()
    children = []
    backend = None
    try:
        for name, model, tokens in [('Test Llama', llama_model, 256), ('Test Qwen', qwen_model, 512)]:
            process, port = start_model(llama, model, name, tokens)
            children.append(process)
            wait_ready(process, port)
        backend = subprocess.Popen([sys.executable, '-B', '-u', '-m', 'backend.dashboard_backend'],
                                   cwd=ROOT,
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding='ascii',
                                   creationflags=subprocess.CREATE_NO_WINDOW)
        views = Queue()

        def receive():
            state = {}
            for line in backend.stdout:
                state.update(json.loads(line))
                views.put(dict(state))

        threading.Thread(target=receive, daemon=True).start()
        view = expect(views, lambda state: {'Test Llama', 'Test Qwen'} <=
                      {row['label'] for row in state['models']}, 'both live instances must be visible')
        qwen = next(row for row in view['models'] if row['label'] == 'Test Qwen')
        backend.stdin.write(json.dumps({'action': 'select', 'key': qwen['key']}) + '\n')
        backend.stdin.flush()
        chosen = expect(views, lambda state: state['selected'] == qwen['key'], 'selection must come from the backend')
        assert chosen['context']['total'] == 512, chosen['context']
        assert chosen['rates']['input'] is None and chosen['rates']['output'] is None
        print('Both live instances were detected. The selected instance reports a 512-token context window.', flush=True)
        children[1].terminate()
        children[1].wait(timeout=5)
        view = expect(views, lambda state: 'Test Qwen' not in {row['label'] for row in state['models']} and
                      'Test Llama' in {row['label'] for row in state['models']}, 'stopped instance must be removed')
        assert view['selected'] != qwen['key']
        assert view['context']['total'] == 256, view['context']
        try:
            views.get(timeout=2.7)
        except Empty:
            pass
        else:
            raise AssertionError('the pipe sent an unchanged view')
        print('The other instance stayed available. The pipe sent updates only when the view changed.', flush=True)
    finally:
        if backend is not None:
            backend.stdin.close()
            try:
                backend.wait(timeout=6)
            except subprocess.TimeoutExpired:
                backend.kill()
        for process in children:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=5)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('llama_server', type=Path)
    parser.add_argument('llama_model', type=Path)
    parser.add_argument('qwen_model', type=Path)
    args = parser.parse_args()
    main(args.llama_server.resolve(), args.llama_model.resolve(), args.qwen_model.resolve())
