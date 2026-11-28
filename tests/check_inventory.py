"""Prove two local runtime instances travel through the backend view pipe."""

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
CASE = ROOT.parent / 'work' / 'widget-inventory-probe'
LLAMA = Path(r'G:\Programs\llama.cpp-b12676\llama-server.exe')


def free_port():
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]


def start_model(name, file, context):
    port = free_port()
    with (CASE / f'{file}.log').open('wb') as log:
        process = subprocess.Popen([str(LLAMA), '-m', str(CASE / file), '--alias', name,
                                    '--host', '127.0.0.1', '--port', str(port), '--ctx-size', str(context),
                                    '--parallel', '1', '--threads', '2', '--n-gpu-layers', 'all', '--fit', 'off', '--no-warmup'],
                                   cwd=LLAMA.parent, stdout=log, stderr=subprocess.STDOUT,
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


def main():
    check_loaded_adapters()
    children = []
    backend = None
    try:
        for name, file, tokens in [('Prueba Llama', 'tiny-llama.gguf', 256), ('Prueba Qwen', 'tiny-qwen2.gguf', 512)]:
            process, port = start_model(name, file, tokens)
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
        view = expect(views, lambda state: {'Prueba Llama', 'Prueba Qwen'} <=
                      {row['label'] for row in state['models']}, 'both live instances must be visible')
        qwen = next(row for row in view['models'] if row['label'] == 'Prueba Qwen')
        backend.stdin.write(json.dumps({'action': 'select', 'key': qwen['key']}) + '\n')
        backend.stdin.flush()
        chosen = expect(views, lambda state: state['selected'] == qwen['key'], 'selection must come from the backend')
        assert chosen['context']['total'] == 512, chosen['context']
        assert chosen['rates']['input'] is None and chosen['rates']['output'] is None
        print('Dos instancias reales detectadas. El backend proyecta la selección y sus 512 tokens de ventana.', flush=True)
        preview = ROOT / 'docs' / 'widget-preview.png'
        staged = ROOT / 'InklingWidget.next.exe'
        if staged.exists():
            subprocess.run([str(staged), '--snapshot', str(preview)], check=True, timeout=20,
                           creationflags=subprocess.CREATE_NO_WINDOW)
        children[1].terminate()
        children[1].wait(timeout=5)
        view = expect(views, lambda state: 'Prueba Qwen' not in {row['label'] for row in state['models']} and
                      'Prueba Llama' in {row['label'] for row in state['models']}, 'stopped instance must be removed')
        assert view['selected'] != qwen['key']
        assert view['context']['total'] == 256, view['context']
        try:
            views.get(timeout=2.7)
        except Empty:
            pass
        else:
            raise AssertionError('the pipe sent an unchanged view')
        print('Al cerrar una instancia, la otra sigue disponible. La tubería queda en silencio si la vista no cambia.', flush=True)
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
    main()
