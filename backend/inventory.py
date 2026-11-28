"""Backend adapters for models that local runtimes confirm are loaded."""

import ctypes as ct
from dataclasses import dataclass
from http.client import HTTPConnection, HTTPException
import json
from pathlib import Path
import socket
import struct

from .service import close, kernel, tcp_table, win, win_function


@dataclass(frozen=True)
class Server:
    pid: int
    parent: int
    port: int
    host: str
    runtime: str


@dataclass(frozen=True)
class LoadedModel:
    key: str
    name: str
    server: Server
    context: int | None
    vram: int | None
    monitored: bool


class ProcessEntry(ct.Structure):
    _fields_ = [('size', win.DWORD), ('usage', win.DWORD), ('pid', win.DWORD),
                ('heap', ct.c_size_t), ('module', win.DWORD), ('threads', win.DWORD),
                ('parent', win.DWORD), ('priority', win.LONG), ('flags', win.DWORD),
                ('name', win.WCHAR * 260)]


snapshot = win_function(kernel, 'CreateToolhelp32Snapshot', win.HANDLE, win.DWORD, win.DWORD)
first = win_function(kernel, 'Process32FirstW', win.BOOL, win.HANDLE, ct.POINTER(ProcessEntry))
next_process = win_function(kernel, 'Process32NextW', win.BOOL, win.HANDLE, ct.POINTER(ProcessEntry))
RUNTIMES = {'ie-serve': 'RDNA4', 'llama-server': 'llama.cpp', 'ollama': 'Ollama',
            'lm studio': 'LM Studio', 'lmstudio': 'LM Studio', 'llmster': 'LM Studio'}
DEFAULT_PORTS = {11434: 'Ollama', 1234: 'LM Studio'}


def processes():
    handle = snapshot(2, 0)
    if handle == ct.c_void_p(-1).value or not handle:
        return {}
    result = {}
    try:
        entry = ProcessEntry(size=ct.sizeof(ProcessEntry))
        found = first(handle, ct.byref(entry))
        while found:
            result[entry.pid] = (Path(entry.name).stem.lower(), entry.parent)
            found = next_process(handle, ct.byref(entry))
    finally:
        close(handle)
    return result


def listeners(family):
    size = win.DWORD()
    tcp_table(None, ct.byref(size), False, family, 3, 0)
    for _ in range(3):
        buffer = ct.create_string_buffer(size.value)
        error = tcp_table(buffer, ct.byref(size), False, family, 3, 0)
        if error == 122:
            continue
        if error != 0 or size.value < 4:
            return
        count, = struct.unpack_from('<I', buffer)
        stride = 24 if family == socket.AF_INET else 56
        for offset in range(4, 4 + min(count, (len(buffer) - 4) // stride) * stride, stride):
            if family == socket.AF_INET:
                _, address, port, _, _, pid = struct.unpack_from('<6I', buffer, offset)
                if address in (0, 0x0100007f):
                    yield pid, socket.ntohs(port & 0xffff), '127.0.0.1'
            else:
                address = buffer[offset:offset + 16]
                if address in (bytes(16), bytes(15) + b'\x01'):
                    port, = struct.unpack_from('<I', buffer, offset + 20)
                    pid, = struct.unpack_from('<I', buffer, offset + 52)
                    yield pid, socket.ntohs(port & 0xffff), '::1'
        return


def servers():
    owners = processes()
    found = {}
    for family in (socket.AF_INET, socket.AF_INET6):
        for pid, port, host in listeners(family):
            name, parent = owners.get(pid, ('', 0))
            runtime = RUNTIMES.get(name) or DEFAULT_PORTS.get(port)
            if runtime:
                found.setdefault((pid, port), Server(pid, parent, port, host, runtime))
    return tuple(found.values())


def rows(value, key):
    values = value.get(key, []) if isinstance(value, dict) else []
    return [row for row in values if isinstance(row, dict)] if isinstance(values, list) else []


def positive(value):
    return value if type(value) is int and value > 0 else None


class RuntimeClient:
    def __init__(self, server):
        self.server = server
        self.connection = HTTPConnection(server.host, server.port, timeout=0.5)
        self.context = None

    def get(self, route):
        try:
            self.connection.request('GET', route)
            response = self.connection.getresponse()
            with response:
                body = response.read(4 * 1024 * 1024 + 1)
                if len(body) > 4 * 1024 * 1024:
                    self.connection.close()
                    return None
                if response.status != 200:
                    return None
                value = json.loads(body)
                return value if isinstance(value, dict) else None
        except (OSError, HTTPException, ValueError):
            self.connection.close()
            return None

    def model(self, identifier, *, name=None, instance=None, context=None, vram=None):
        if not isinstance(identifier, str) or not identifier.strip():
            return None
        server = self.server
        monitored = server.runtime == 'RDNA4' and server.port == 8090 and identifier == 'inkling-2-mini'
        name = name if isinstance(name, str) and name.strip() else identifier
        return LoadedModel(f'{server.pid}:{server.port}:{instance or identifier}',
                           'Inkling 2 Mini' if monitored else name, server, positive(context),
                           vram if type(vram) is int and vram >= 0 else None, monitored)

    def loaded(self):
        runtime = self.server.runtime
        if runtime == 'Ollama':
            return False, [self.model(row.get('name') or row.get('model'), context=row.get('context_length'),
                                      vram=row.get('size_vram')) for row in rows(self.get('/api/ps'), 'models')]
        if runtime == 'LM Studio':
            data = self.get('/api/v1/models')
            if data is None:
                return False, [self.model(row.get('id'), context=row.get('loaded_context_length'))
                               for row in rows(self.get('/api/v0/models'), 'data') if row.get('state') == 'loaded']
            models = []
            for row in rows(data, 'models'):
                for instance in rows(row, 'loaded_instances'):
                    config = instance.get('config')
                    models.append(self.model(row.get('key'), name=row.get('display_name'), instance=instance.get('id'),
                                             context=config.get('context_length') if isinstance(config, dict) else None))
            return False, models
        if runtime == 'llama.cpp':
            listed = rows(self.get('/models'), 'data')
            if any(isinstance(row.get('status'), dict) for row in listed):
                models = []
                for row in listed:
                    status = row.get('status')
                    if not isinstance(status, dict) or status.get('value') != 'loaded':
                        continue
                    memory = row.get('memory')
                    effective = memory.get('effective') if isinstance(memory, dict) else None
                    context = positive(effective.get('n_ctx')) if isinstance(effective, dict) else None
                    models.append(self.model(row.get('id'), context=context))
                return True, models
        ready = self.get('/health')
        if ready is None or ready.get('status') != 'ok':
            return False, []
        if runtime == 'llama.cpp' and self.context is None:
            props = self.get('/props') or {}
            settings = props.get('default_generation_settings')
            if isinstance(settings, dict):
                self.context = positive(settings.get('n_ctx'))
        return False, [self.model(row.get('id'), context=row.get('context_length') or self.context)
                       for row in rows(self.get('/v1/models'), 'data')]


class Inventory:
    def __init__(self):
        self.clients = {}

    def scan(self):
        current = servers()
        for host in self.clients.keys() - set(current):
            self.clients.pop(host).connection.close()
        for host in current:
            if host not in self.clients:
                self.clients[host] = RuntimeClient(host)
        observed = {host: self.clients[host].loaded() for host in current}
        routers = {host.pid for host, (router, _) in observed.items() if router}
        models = {model.key: model for host, (_, loaded) in observed.items()
                  if host.runtime != 'llama.cpp' or host.parent not in routers for model in loaded if model is not None}
        return sorted(models.values(), key=lambda model: (model.name.casefold(), model.server.port, model.key))
