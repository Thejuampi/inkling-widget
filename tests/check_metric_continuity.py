from datetime import datetime
import unittest

from backend.dashboard_backend import Dashboard
from backend.inventory import LoadedModel, Server


def request(started, **fields):
    return dict({'started': started, 'phase': 'prefill', 'input_limit': 2048, 'output_limit': 256,
                 'chunks': 0}, **fields)


class MetricContinuity(unittest.TestCase):
    def setUp(self):
        self.dashboard = Dashboard()
        self.dashboard.control_state = lambda: ('running', 'stop')
        self.dashboard.state.read = lambda name: {'requests': self.requests, 'sessions': self.sessions}
        self.requests = []
        self.sessions = []
        self.model = LoadedModel('inkling', 'Inkling 2 Mini', Server(40, 1, 8090, '127.0.0.1', 'RDNA4'),
                                 262144, None, True)
        self.dashboard.update_inventory([self.model])

    def test_details_include_local_time_of_last_observed_request(self):
        self.dashboard.details = True
        self.sessions = [dict(id='recent', profile='Inkling · 256K', count=125, prompt=192183,
                              updated=datetime(2026, 11, 27, 21, 9, 54).timestamp()),
                         dict(id='older', profile='Inkling · 256K', count=1, prompt=1000)]
        rows = self.dashboard.project()['details']['sessions']
        self.assertEqual(rows[0]['label'], 'recent · 256K · 125 solicitudes · 192.183 tokens')
        self.assertEqual(rows[0]['time'], '27/11 21:09')
        self.assertIn('27/11/2026 21:09:54', rows[0]['hint'])
        self.assertEqual(rows[1]['time'], '—')

    def test_next_turn_holds_values_and_keeps_context_budget_together(self):
        prior = request(1, phase='done', prompt=1024, output=128, prefill_rate=4200, decode_rate=110)
        queued = request(2, input_limit=4096, output_limit=512)
        self.requests = [prior]
        finished = self.dashboard.project()
        self.assertIsNone(finished['flow'])

        self.requests.append(queued)
        waiting = self.dashboard.project()
        self.assertEqual(waiting['activity'], 'Procesando contexto')
        self.assertEqual(waiting['flow'], 'input')
        self.assertEqual(waiting['context'], finished['context'])
        self.assertEqual(waiting['rates'], finished['rates'])

        self.requests[-1] = dict(queued, prompt=2500, phase='decode', chunks=20, live_rate=72)
        live = self.dashboard.project()
        self.assertEqual(live['flow'], 'output')
        self.assertEqual(live['context']['used'], 2520)
        self.assertEqual(live['context']['total'], 4608)
        self.assertEqual(live['rates'], {'input': 4200, 'output': 72, 'approximate': True})

        self.requests[-1] = dict(queued, prompt=2500, phase='decode', chunks=20)
        self.assertEqual(self.dashboard.project()['rates'], live['rates'])
        self.requests[-1] = dict(queued, prompt=2500, phase='done', output=60, prefill_rate=0, decode_rate=83)
        self.assertEqual(self.dashboard.project()['rates'], {'input': 0, 'output': 83, 'approximate': False})

    def test_first_estimate_survives_pause_cancellation_and_pruned_history(self):
        self.requests = [request(1, phase='decode', prompt=1024, chunks=10, live_rate=60)]
        measured = self.dashboard.project()
        self.requests = [request(1, phase='done'), request(2)]
        held = self.dashboard.project()
        self.assertEqual(held['context']['used'], measured['context']['used'])
        self.assertEqual(held['rates'], measured['rates'])
        self.assertEqual(held['context']['heading'], 'Último contexto')

    def test_queued_input_preserves_live_output_and_compaction_has_its_own_signal(self):
        self.requests = [request(1, phase='decode', prompt=1024, chunks=10, live_rate=60), request(2)]
        queued = self.dashboard.project()
        self.assertEqual(queued['flow'], 'both')
        self.assertEqual(queued['input_hint'], 'Entrada pendiente')
        self.assertEqual(queued['rates']['output'], 60)

        self.dashboard.compaction = True, None
        compacting = self.dashboard.project()
        self.assertTrue(compacting['compacting'])
        self.assertEqual(compacting['flow'], 'both')
        self.assertEqual(compacting['input_hint'], 'Compactando contexto')
        self.assertEqual(compacting['rates'], queued['rates'])

        self.requests = []
        self.dashboard.compaction = False, 191
        idle = self.dashboard.project()
        self.assertFalse(idle['compacting'])
        self.assertIsNone(idle['flow'])
        self.assertEqual(idle['input_hint'], 'Última compactación · 3 min 11 s')

    def test_selection_keeps_measurements_with_the_runtime_that_produced_them(self):
        self.requests = [request(1, phase='done', prompt=60, output=30, prefill_rate=4200, decode_rate=110)]
        self.dashboard.project()
        other = LoadedModel('other', 'Qwen', Server(41, 1, 8080, '127.0.0.1', 'llama.cpp'), 4096, None, False)
        self.dashboard.update_inventory([self.model, other])
        self.dashboard.command({'action': 'select', 'key': other.key})
        view = self.dashboard.project()
        self.assertIsNone(view['rates']['input'])
        self.assertIsNone(view['rates']['output'])
        self.assertIsNone(view['context']['used'])
        self.assertEqual(view['context']['total'], 4096)


if __name__ == '__main__':
    unittest.main()
