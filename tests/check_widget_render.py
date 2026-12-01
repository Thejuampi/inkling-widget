"""Check the native layout across flow states and the details disclosure."""

import argparse
from copy import deepcopy
import json
from pathlib import Path
import subprocess

from PIL import Image, ImageChops

def snapshots(executable, destination):
    incoming = {
        'activity': 'Loading context', 'tone': 'ready', 'input_phase': 'prefill', 'output_active': False,
        'input_hint': 'Loading context',
        'power': {'label': 'Stop', 'enabled': True, 'accent': False, 'hint': 'Stop Inkling 2 Mini'},
        'models': [{'key': 'inkling', 'label': 'Inkling 2 Mini', 'source': 'RDNA4'}],
        'selected': 'inkling',
        'kernel': {'label': 'Kernel  r87 ▾', 'hint': 'Kernel for next start: r87. Running: r87'},
        'context': {'heading': 'Last context', 'used': 40_680, 'total': 131_072, 'approximate': False,
                    'input_limit': 106_496, 'output_limit': 24_576, 'bar_used': 40_500 / 131_072,
                    'bar_boundary': 106_496 / 131_072, 'bar_generated': 180 / 131_072, 'bar_alert': False},
        'rates': {'input': 4112, 'output': 93.2, 'approximate': False},
        'details': {'runtime': 'RDNA4', 'pid': 24096, 'vram': 14.0},
    }
    outgoing = deepcopy(incoming)
    outgoing.update(activity='Generating', input_phase=None, input_hint='Input idle', output_active=True)
    outgoing['context']['approximate'] = True
    outgoing['rates']['approximate'] = True
    compacting = deepcopy(outgoing)
    compacting.update(activity='Compacting context', input_phase='compacting', input_hint='Compacting context')
    queued = deepcopy(outgoing)
    queued.update(activity='Input queued', input_phase='queued', input_hint='Input queued')
    loading_early = deepcopy(incoming)
    loading_early['context'].update(heading='Loading context', bar_loading=True, bar_loaded=10_000 / 131_072)
    loading_late = deepcopy(loading_early)
    loading_late['context']['bar_loaded'] = 32_000 / 131_072
    loading_counts = deepcopy(loading_late)
    loading_counts['context']['used'] = 32_000
    loading_counts['rates']['input'] = 2454
    details = deepcopy(compacting)
    details['details'].update(sessions_title='Sessions · 2', sessions=[
        {'label': 'a1b2c3d4 · 128K · 125 requests · 40,500 tokens', 'time': 'Nov 27 21:09'},
        {'label': 'b2c3d4e5 · 128K · 200 requests · 50,300 tokens', 'time': 'Nov 27 20:39'},
    ])
    images = []
    for name, view in [('input', incoming), ('output', outgoing), ('queued', queued),
                       ('compaction', compacting), ('details', details),
                       ('loading-early', loading_early), ('loading-late', loading_late),
                       ('loading-counts', loading_counts)]:
        fixture = destination / (name + '.json')
        fixture.write_text(json.dumps(view), encoding='utf-8')
        render = destination / (name + '.png')
        mode = '--snapshot-details' if name == 'details' else '--snapshot'
        subprocess.run([str(executable), mode, str(render), str(fixture)], check=True, timeout=12,
                       creationflags=subprocess.CREATE_NO_WINDOW)
        with Image.open(render) as image:
            images.append(image.convert('RGB'))
    return images


def check_prefill(early, late, counts):
    bounds = ImageChops.difference(early, late).getbbox()
    if not bounds or bounds[3] - bounds[1] > round(8 * early.width / 390):
        raise AssertionError('Only the context bar should move during prefill.')
    amber = (255, 188, 77)
    def amber_span(image):
        bar = image.crop((0, bounds[1], image.width, bounds[3]))
        return sum(count for count, color in bar.getcolors(bar.width * bar.height) if color == amber)

    if amber_span(late) <= amber_span(early):
        raise AssertionError('The amber fill should grow as the engine reports more loaded context.')

    scale = early.width / 390
    diff = ImageChops.difference(late, counts)
    regions = [(19, 110, 140, 151), (39, 190, 105, 228)]
    for region in regions:
        if diff.crop(tuple(round(value * scale) for value in region)).getbbox() is None:
            raise AssertionError('The loaded token count and input rate should both redraw during prefill.')
    meter = tuple(round(value * scale) for value in (0, bounds[1] / scale, 390, bounds[3] / scale))
    if diff.crop(meter).getbbox():
        raise AssertionError('Updating the numbers should leave the measured meter span fixed.')


def check(incoming, outgoing, queued, compacting):
    if not incoming.size == outgoing.size == queued.size == compacting.size:
        raise AssertionError('The inference phase changed the window size.')
    width = incoming.width
    scale = width / 390
    failures = []
    changed = set()
    light_text_changed = False
    def pixels(image):
        data = iter(image.tobytes())
        return zip(data, data, data)

    for index, (before, after) in enumerate(zip(pixels(incoming), pixels(outgoing))):
        if before == after:
            continue
        x, y = index % width, index // width
        changed.add((x / scale, y / scale))
        if (min(before) > 230) != (min(after) > 230):
            light_text_changed = True
    if light_text_changed:
        failures.append('The digits shifted when the approximation mark appeared.')

    def in_box(point, x0, y0, x1, y1):
        x, y = point
        return x0 <= x < x1 and y0 <= y < y1

    slots = [(19, 114, 36, 148), (19, 195, 38, 225), (201, 195, 238, 225)]
    if any(not any(in_box(point, *slot) for slot in slots) for point in changed):
        failures.append('Pixels changed outside the arrows and approximation marks.')
    if not all(any(in_box(point, *slot) for point in changed) for slot in slots):
        failures.append('The expected flow and approximation indicators did not change.')
    if not any(in_box(point, 222, 195, 238, 225) for point in changed):
        failures.append('The output approximation mark is missing from its reserved position.')
    for label, image in [('Queueing', queued), ('Compaction', compacting)]:
        phase_pixels = [index for index, (before, after) in enumerate(zip(pixels(outgoing), pixels(image)))
                        if before != after]
        if not phase_pixels or any(not in_box(((index % width) / scale, (index // width) / scale),
                                             *slots[1]) for index in phase_pixels):
            failures.append(f'{label} should change only the input indicator.')
    box = tuple(round(coord * scale) for coord in slots[1])
    amber = (255, 188, 77)
    filled = sum(color == amber for color in pixels(incoming.crop(box)))
    outlined = sum(color == amber for color in pixels(queued.crop(box)))
    if filled <= outlined:
        failures.append('Prefill should fill the input indicator while queued input has an outline.')
    for image, color in [(incoming, (255, 188, 77)), (outgoing, (86, 208, 255)),
                         (compacting, (190, 160, 255))]:
        if color not in pixels(image):
            failures.append(f'Active indicator color {color} is missing.')
    if failures:
        raise AssertionError('\n'.join(failures))


def check_disclosure(compact, expanded):
    scale = compact.width / 390
    if expanded.width != compact.width or expanded.height <= compact.height:
        raise AssertionError('Showing Details should expand the widget vertically.')

    def dividers(image):
        return [y for y in range(round(224 * scale), min(image.height - round(8 * scale), round(300 * scale)))
                if all(image.getpixel((round(x * scale), y)) == (51, 63, 73) for x in (80, 140, 200, 260, 320))]

    compact_rules = dividers(compact)
    if len(compact_rules) != 1 or dividers(expanded) != compact_rules:
        raise AssertionError('A single divider should separate the metrics from the Details control and its content.')
    overview = (round(20 * scale), round(95 * scale), round(370 * scale), compact_rules[0])
    if compact.crop(overview).tobytes() != expanded.crop(overview).tobytes():
        raise AssertionError('Showing Details changed the metrics area.')
    selector = tuple(round(n * scale) for n in (195, 239, 368, 264))
    if len(compact.crop(selector).getcolors() or []) != 1 or compact.crop(selector).tobytes() == expanded.crop(selector).tobytes():
        raise AssertionError('The kernel selector must appear only in Details.')
    last_seen = expanded.crop(tuple(round(coord * scale) for coord in (291, 359, 370, 396)))
    if not any(color == (166, 185, 197) for _, color in last_seen.getcolors(last_seen.width * last_seen.height)):
        raise AssertionError('Details should show the time of the last request.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('executable', type=lambda path: Path(path).resolve())
    parser.add_argument('destination', type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    args.destination.mkdir(parents=True, exist_ok=True)
    incoming, outgoing, queued, compacting, details, loading_early, loading_late, loading_counts = snapshots(
        args.executable, args.destination)
    check(incoming, outgoing, queued, compacting)
    check_disclosure(compacting, details)
    check_prefill(loading_early, loading_late, loading_counts)
    print('Native renders verified fixed digits, flow indicators, and the Details divider.')
