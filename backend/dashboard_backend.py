"""Own dashboard state and send a presentation snapshot through local pipes."""

from concurrent.futures import ThreadPoolExecutor
import ctypes as ct
from datetime import datetime
from functools import lru_cache
import json
from pathlib import Path
from queue import Empty, Queue
import subprocess
import sys
import threading
import time

from . import service
from .copilot_activity import CopilotActivity
from .inventory import Inventory


open_event = service.win_function(service.kernel, 'OpenEventW', service.win.HANDLE,
                                  service.win.DWORD, service.win.BOOL, service.win.LPCWSTR)
signal_event = service.win_function(service.kernel, 'SetEvent', service.win.BOOL, service.win.HANDLE)
GIB = 1024 ** 3


def controlled_external():
    engine = service.configured_path(service.ENGINE_VARIABLE)
    if engine is None or not engine.is_absolute():
        return False
    pid = service.listener_pid(8090)
    if not pid:
        return False
    handle = service.open_process(0x1000, False, pid)
    if not handle:
        return False
    try:
        name = ct.create_unicode_buffer(32768)
        size = service.win.DWORD(len(name))
        return (bool(service.image_name(handle, 0, name, ct.byref(size))) and
                Path(name.value) == engine)
    finally:
        service.close(handle)


def is_managed():
    event = open_event(0x100000, False, service.EVENT_NAME)
    if event:
        service.close(event)
    return bool(event)


def process_vram(pid):
    script = ("$rows=Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory "
              f"-Filter \"Name LIKE 'pid_{pid}_%'\" -ErrorAction Stop; "
              'if($rows){ ($rows | Measure-Object -Property DedicatedUsage -Sum).Sum }')
    try:
        result = subprocess.run([str(service.POWERSHELL), '-NoProfile', '-NonInteractive', '-Command', script],
                                capture_output=True, text=True, timeout=4, creationflags=subprocess.CREATE_NO_WINDOW)
        return int(result.stdout.strip()) if result.returncode == 0 and result.stdout.strip() else None
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return None


class StateFiles:
    def __init__(self):
        self.latest = {}

    def read(self, name):
        path = service.STATE / name
        try:
            stamp = path.stat().st_mtime_ns
            previous = self.latest.get(name)
            if previous and previous[0] == stamp:
                return previous[1]
            data = json.loads(path.read_text(encoding='utf-8'))
            self.latest[name] = (stamp, data)
            return data
        except (OSError, ValueError):
            return {}


def number(value):
    return value if type(value) in (int, float) else None


def retain(history, metric, requests, measure):
    for row in reversed(requests):
        value = measure(row)
        if value is None:
            continue
        saved = history.get(metric)
        if saved is None or row['started'] >= saved[0]:
            history[metric] = (row['started'], value)
        break
    return history.get(metric, (None, None))[1]


def decode_sample(row):
    exact = number(row.get('decode_rate'))
    if exact is not None:
        return exact, False
    estimate = number(row.get('live_rate'))
    return (estimate, True) if estimate is not None else None


@lru_cache(maxsize=96)
def session_view(session, model_profile, count, context, updated):
    profile = model_profile.rsplit(' · ', 1)[-1]
    unit = 'request' if count == 1 else 'requests'
    prompt = format(context, ',') if context is not None else '—'
    label = f'{session} · {profile} · {count} {unit} · {prompt} tokens'
    if updated is None:
        return {'label': label, 'time': '—', 'hint': 'Last request time unavailable'}
    stamp = datetime.fromtimestamp(updated)
    return {'label': label, 'time': stamp.strftime('%b %d %H:%M'),
            'hint': f'Last observed request · {stamp:%Y-%m-%d %H:%M:%S} (local time)'}


class Dashboard:
    def __init__(self):
        self.inventory = Inventory()
        self.models = {}
        self.selection = None
        self.state = StateFiles()
        self.external = False
        self.transition = None
        self.transition_until = 0
        self.command_error = None
        self.details = False
        self.memory = {}
        self.memory_after = 0
        self.measurements = {}
        self.copilot = CopilotActivity()
        self.compaction = False, None

    def update_inventory(self, loaded):
        self.models = {model.key: model for model in loaded}
        if self.selection not in self.models:
            default = next((model.key for model in loaded if model.monitored), None)
            self.selection = default or next(iter(self.models), None)
        self.memory = {pid: amount for pid, amount in self.memory.items()
                       if any(model.server.pid == pid for model in loaded)}
        self.measurements = {key: history for key, history in self.measurements.items() if key in self.models}

    def control_state(self):
        managed = is_managed()
        persisted = self.state.read('runtime.json').get('state')
        if self.transition == 'starting' and (persisted == 'running' and managed or persisted == 'error' and not managed):
            self.transition = None
        if self.transition == 'stopping' and not (managed or self.external):
            self.transition = None
        if self.transition and time.monotonic() >= self.transition_until:
            self.transition = None
        if self.transition == 'stopping':
            return 'stopping', None
        if managed:
            return ('running' if persisted == 'running' else 'starting'), 'stop'
        if self.external:
            return 'external', 'stop'
        if self.transition == 'starting':
            return 'starting', None
        return ('error' if persisted == 'error' else 'off'), 'start'

    def command(self, command):
        action = command.get('action')
        if action == 'select' and isinstance(command.get('key'), str) and command['key'] in self.models:
            self.selection = command['key']
            self.memory_after = 0
        elif action == 'details' and type(command.get('open')) is bool:
            self.details = command['open']
            self.memory_after = 0
        elif action == 'power':
            self.power()

    def power(self):
        _, intent = self.control_state()
        self.command_error = None
        try:
            if intent == 'start':
                self.transition, self.transition_until = 'starting', time.monotonic() + 8
                with (service.STATE / 'supervisor.log').open('ab') as log:
                    subprocess.Popen([sys.executable, '-B', '-u', '-m', 'backend.service', 'run'],
                                     cwd=service.ROOT, stdin=subprocess.DEVNULL, stdout=log,
                                     stderr=subprocess.STDOUT, creationflags=subprocess.DETACHED_PROCESS)
            elif intent == 'stop':
                self.transition, self.transition_until = 'stopping', time.monotonic() + 12
                event = open_event(2, False, service.EVENT_NAME)
                if event:
                    try:
                        if not signal_event(event):
                            raise ct.WinError(ct.get_last_error())
                    finally:
                        service.close(event)
                else:
                    service.stop_external()
        except (OSError, RuntimeError) as error:
            self.transition = None
            self.command_error = str(error)

    def project(self):
        state, action = self.control_state()
        selected = self.models.get(self.selection)
        observed = selected is not None and selected.monitored and state == 'running'
        telemetry = self.state.read('telemetry.json') if observed else {}
        requests = telemetry.get('requests', [])
        active_requests = [row for row in requests if row.get('phase') != 'done']
        active = active_requests[-1] if active_requests else None
        history = self.measurements.setdefault(selected.key, {}) if observed else {}
        context_row = retain(history, 'context', requests,
                             lambda row: row if number(row.get('prompt')) is not None else None)
        prefill_rate = retain(history, 'input', requests, lambda row: number(row.get('prefill_rate')))
        output_rate, estimated_rate = retain(history, 'output', requests, decode_sample) or (None, False)
        latest = context_row or active or {}
        flow = None
        compacting = False
        input_hint = 'Input idle'
        if self.command_error or state == 'error':
            activity = self.command_error or self.state.read('runtime.json').get('error') or 'Could not start Inkling'
            tone = 'error'
        elif state in ('starting', 'stopping'):
            activity = 'Starting Inkling…' if state == 'starting' else 'Stopping Inkling…'
            tone = 'pending'
        elif observed:
            incoming = any(row.get('phase') != 'decode' for row in active_requests)
            outgoing = any(row.get('phase') == 'decode' for row in active_requests)
            flow = {(True, True): 'both', (True, False): 'input', (False, True): 'output'}.get((incoming, outgoing))
            compacting, duration = self.compaction
            if compacting:
                input_hint = 'Compacting context'
            elif incoming:
                input_hint = 'Input queued' if outgoing else 'Processing context'
            elif duration is not None:
                minutes, seconds = divmod(duration, 60)
                elapsed = f'{minutes} min {seconds:02d} s' if minutes else f'{seconds} s'
                input_hint = f'Last compaction · {elapsed}'
            activity = input_hint if incoming or compacting else 'Generating' if outgoing else 'Idle'
            tone = 'ready'
        else:
            activity = 'No models loaded' if selected is None else 'No Copilot telemetry'
            tone = 'muted'
        action_text = {'start': 'Start', 'stop': 'Stop'}.get(action)
        input_limit, output_limit = number(latest.get('input_limit')), number(latest.get('output_limit'))
        capacity = input_limit + output_limit if input_limit is not None and output_limit is not None else selected.context if selected else None
        prompt, generated = number(latest.get('prompt')), number(latest.get('output'))
        chunks = latest.get('chunks', 0)
        approximate = generated is None and chunks > 0
        if generated is None:
            generated = chunks
        entry = input_limit if input_limit is not None else capacity or 0
        used_input = min(entry, prompt or 0)
        width = capacity or 1
        previous_context = context_row is not None and (active is None or context_row['started'] != active['started'])
        session_rows = telemetry.get('sessions', []) if self.details else []
        pid = selected.server.pid if selected else None
        vram = (selected.vram if selected.vram is not None else self.memory.get(pid)) if selected else None
        rows = [{'key': model.key, 'label': model.name, 'source': model.server.runtime}
                for model in self.models.values()]
        return {'activity': activity, 'tone': tone, 'flow': flow, 'compacting': compacting, 'input_hint': input_hint,
                'power': {'label': action_text or ('Stopping…' if state == 'stopping' else 'Starting…'),
                          'enabled': action is not None, 'accent': action == 'start',
                          'hint': (action_text + ' Inkling 2 Mini') if action_text and tone != 'error' else activity},
                'models': rows, 'selected': self.selection,
                'context': {'heading': 'Last context' if previous_context else 'Context',
                            'used': prompt + generated if prompt is not None else None, 'total': capacity,
                            'approximate': approximate, 'input_limit': input_limit, 'output_limit': output_limit,
                            'bar_used': used_input / width, 'bar_boundary': entry / width,
                            'bar_generated': min(output_limit or 0, generated) / width,
                            'bar_alert': entry > 0 and used_input / entry >= 0.9},
                'rates': {'input': prefill_rate, 'output': output_rate, 'approximate': estimated_rate},
                'details': {'runtime': selected.server.runtime if selected else '—', 'pid': pid,
                            'vram': vram / GIB if vram is not None else None,
                            'sessions_title': f'Copilot sessions · {len(session_rows)}' if session_rows else 'Copilot sessions',
                            'empty': ('No Copilot sessions observed for this model.' if selected and not observed else
                                      'Use the model in Copilot to see sessions here.'),
                            'sessions': [session_view(row['id'], row['profile'], row['count'], row.get('prompt'),
                                                      row.get('updated'))
                                         for row in session_rows[:3]]}}


def receive(queue):
    for line in sys.stdin:
        try:
            command = json.loads(line)
            if isinstance(command, dict):
                queue.put(command)
        except ValueError:
            continue
    queue.put(None)


def discover(inventory):
    return inventory.scan(), controlled_external()


def run(once=False):
    service.STATE.mkdir(parents=True, exist_ok=True)
    dashboard = Dashboard()
    if once:
        models, dashboard.external = discover(dashboard.inventory)
        dashboard.update_inventory(models)
        dashboard.details = True
        if any(model.monitored for model in models):
            dashboard.compaction = dashboard.copilot.scan()
        print(json.dumps(dashboard.project(), ensure_ascii=True), flush=True)
        return
    commands = Queue()
    threading.Thread(target=receive, args=(commands,), daemon=True).start()
    previous, inventory, memory, copilot = None, None, None, None
    inventory_after = copilot_after = 0
    activity_fields = ('activity', 'tone', 'flow', 'compacting', 'input_hint')
    with ThreadPoolExecutor(max_workers=3) as pool:
        while True:
            try:
                command = commands.get(timeout=0.36)
                if command is None:
                    return
                dashboard.command(command)
            except Empty:
                pass
            now = time.monotonic()
            if inventory and inventory.done():
                try:
                    models, dashboard.external = inventory.result()
                    dashboard.update_inventory(models)
                except OSError:
                    pass
                inventory = None
            if inventory is None and now >= inventory_after:
                inventory_after = now + 2
                inventory = pool.submit(discover, dashboard.inventory)
            if memory and memory[1].done():
                pid, finished = memory
                dashboard.memory[pid] = finished.result()
                memory = None
            selected = dashboard.models.get(dashboard.selection)
            if copilot and copilot.done():
                dashboard.compaction = copilot.result()
                copilot = None
            if selected and selected.monitored and copilot is None and now >= copilot_after:
                copilot_after = now + 0.8
                copilot = pool.submit(dashboard.copilot.scan)
            if dashboard.details and selected and selected.vram is None and memory is None and now >= dashboard.memory_after:
                dashboard.memory_after = now + 4
                pid = selected.server.pid
                memory = pid, pool.submit(process_vram, pid)
            view = dashboard.project()
            changes = view if previous is None else {key: value for key, value in view.items() if previous[key] != value}
            if changes:
                if 'models' in changes or 'selected' in changes:
                    changes.update(models=view['models'], selected=view['selected'])
                if any(key in changes for key in activity_fields):
                    changes.update((key, view[key]) for key in activity_fields)
                print(json.dumps(changes, ensure_ascii=True, separators=(',', ':')), flush=True)
            previous = view


if __name__ == '__main__':
    run('--once' in sys.argv[1:])
