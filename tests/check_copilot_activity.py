import json
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
import time
import unittest

from backend.copilot_activity import COPILOT_PROVIDER, CopilotActivity


def event(kind, when, **data):
    return json.dumps({'type': 'session.' + kind, 'data': data,
                       'timestamp': datetime.fromtimestamp(when, timezone.utc).isoformat()}) + '\n'


class CopilotCompaction(unittest.TestCase):
    def test_remote_compaction_is_ignored_and_local_completion_is_read_incrementally(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            trace = root / 'session' / 'events.jsonl'
            trace.parent.mkdir()
            now = time.time()
            trace.write_text(event('start', now - 201, selectedModel='Remote/inkling-2-mini') +
                             event('compaction_start', now - 200, compactionAttemptId='remote', model='inkling-2-mini'),
                             encoding='utf-8')
            activity = CopilotActivity(root)
            self.assertEqual(activity.scan(now), (False, None))

            with trace.open('a', encoding='utf-8') as stream:
                stream.write(event('model_change', now - 199, newModel=COPILOT_PROVIDER + 'inkling-2-mini'))
                stream.write(event('compaction_start', now - 198, compactionAttemptId='local', model='inkling-2-mini'))
                stream.write(event('compaction_complete', now - 197, compactionAttemptId='remote', success=True))
                stream.write(event('compaction_complete', now - 7, compactionAttemptId='local', success=True).rstrip('\n'))
            self.assertEqual(activity.scan(now), (True, None))

            with trace.open('a', encoding='utf-8') as stream:
                stream.write('\n')
            self.assertEqual(activity.scan(now), (False, 191))
            self.assertEqual(activity.scan(now), (False, 191))
