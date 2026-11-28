"""Read Copilot CLI compaction metadata incrementally, without retaining messages."""

from dataclasses import dataclass, field
from datetime import datetime
import json
import os
from pathlib import Path
import re
import time


COPILOT_PROVIDER = 'Local llama.cpp (compact tools)/'
INKLING = re.compile(r'inkling-2-mini(?:-\d+k)?\Z')
RECENT = 3600
TYPES = (b'"session.start"', b'"session.model_change"', b'"session.compaction_start"',
         b'"session.compaction_complete"', b'"session.shutdown"', b'"session.end"')


@dataclass
class Session:
    identity: tuple[int, int]
    offset: int = 0
    local: bool = False
    attempts: dict[str, float] = field(default_factory=dict)
    last: tuple[float, int] | None = None

    def ingest(self, event):
        data = event.get('data')
        if not isinstance(data, dict):
            return
        kind = event.get('type')
        if kind in ('session.start', 'session.model_change'):
            identifier = data.get('newModel') if kind == 'session.model_change' else data.get('selectedModel')
            self.local = (isinstance(identifier, str) and identifier.startswith(COPILOT_PROVIDER)
                          and INKLING.fullmatch(identifier[len(COPILOT_PROVIDER):]) is not None)
            return
        if kind in ('session.shutdown', 'session.end'):
            self.attempts.clear()
            return
        attempt = data.get('compactionAttemptId')
        if not isinstance(attempt, str):
            return
        try:
            stamp = datetime.fromisoformat(event['timestamp']).timestamp()
        except (KeyError, TypeError, ValueError):
            return
        if kind == 'session.compaction_start':
            model = data.get('model')
            if self.local and isinstance(model, str) and INKLING.fullmatch(model.rsplit('/', 1)[-1]):
                self.attempts.setdefault(attempt, stamp)
        elif kind == 'session.compaction_complete':
            start = self.attempts.pop(attempt, None)
            if start is not None and stamp >= start and (self.last is None or stamp > self.last[0]):
                self.last = stamp, round(stamp - start)


class CopilotActivity:
    def __init__(self, directory=None):
        home = Path(os.environ.get('COPILOT_HOME') or Path.home() / '.copilot')
        self.directory = directory if directory is not None else home / 'session-state'
        self.sessions = {}

    def scan(self, now=None):
        now = time.time() if now is None else now
        cutoff = now - RECENT
        recent = {}
        for path in self.directory.glob('*/events.jsonl'):
            try:
                stat = path.stat()
                if stat.st_mtime < cutoff:
                    continue
                identity = stat.st_dev, stat.st_ino
                session = self.sessions.get(path)
                if session is None or session.identity != identity or stat.st_size < session.offset:
                    session = Session(identity)
                recent[path] = session
                if stat.st_size == session.offset:
                    continue
                with path.open('rb') as stream:
                    stream.seek(session.offset)
                    while line := stream.readline():
                        if not line.endswith(b'\n'):
                            break
                        session.offset += len(line)
                        if not any(kind in line for kind in TYPES):
                            continue
                        try:
                            event = json.loads(line)
                        except ValueError:
                            continue
                        if isinstance(event, dict):
                            session.ingest(event)
            except OSError:
                continue
        self.sessions = recent
        active = any(cutoff <= started <= now for state in recent.values() for started in state.attempts.values())
        finished = max((state.last for state in recent.values() if state.last and state.last[0] >= cutoff), default=None)
        return active, finished[1] if finished else None
