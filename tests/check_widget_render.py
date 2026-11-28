"""Check the native layout across flow states and the details disclosure."""

import argparse
from copy import deepcopy
from datetime import datetime
import json
from pathlib import Path
import subprocess

from PIL import Image

from .check_metric_continuity import MetricContinuity, request


def snapshots(executable, destination):
    probe = MetricContinuity()
    probe.setUp()
    probe.requests = [request(1, phase='done', prompt=40500, output=180, prefill_rate=4112, decode_rate=93.2,
                              input_limit=106496, output_limit=24576),
                      request(2)]
    incoming = probe.dashboard.project()
    outgoing = deepcopy(incoming)
    outgoing.update(activity='Generating', flow='output')
    outgoing['context']['approximate'] = True
    outgoing['rates']['approximate'] = True
    compacting = deepcopy(outgoing)
    compacting.update(activity='Compacting context', compacting=True, input_hint='Compacting context')
    probe.sessions = [
        dict(id='a1b2c3d4', profile='Inkling · 128K', count=125, prompt=40_500,
             updated=datetime(2026, 11, 27, 21, 9).timestamp()),
        dict(id='b2c3d4e5', profile='Inkling · 128K', count=200, prompt=50_300,
             updated=datetime(2026, 11, 27, 20, 39).timestamp()),
    ]
    probe.dashboard.details = True
    details = deepcopy(compacting)
    details['details'] = probe.dashboard.project()['details']
    details['details'].update(pid=24096, vram=14.0)
    images = []
    for name, view in [('input', incoming), ('output', outgoing), ('compaction', compacting), ('details', details)]:
        fixture = destination / (name + '.json')
        fixture.write_text(json.dumps(view), encoding='utf-8')
        render = destination / (name + '.png')
        mode = '--snapshot-details' if name == 'details' else '--snapshot'
        subprocess.run([str(executable), mode, str(render), str(fixture)], check=True, timeout=12,
                       creationflags=subprocess.CREATE_NO_WINDOW)
        with Image.open(render) as image:
            images.append(image.convert('RGB'))
    return images


def check(incoming, outgoing, compacting):
    if not incoming.size == outgoing.size == compacting.size:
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
    compaction_pixels = [index for index, (before, after) in enumerate(zip(pixels(outgoing), pixels(compacting)))
                         if before != after]
    if not compaction_pixels or any(not in_box(((index % width) / scale, (index // width) / scale),
                                              19, 195, 38, 225) for index in compaction_pixels):
        failures.append('Compaction should change only the input indicator.')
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
    last_seen = expanded.crop(tuple(round(coord * scale) for coord in (291, 359, 370, 396)))
    if not any(color == (166, 185, 197) for _, color in last_seen.getcolors(last_seen.width * last_seen.height)):
        raise AssertionError('Details should show the time of the last request.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('executable', type=lambda path: Path(path).resolve())
    parser.add_argument('destination', type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    args.destination.mkdir(parents=True, exist_ok=True)
    incoming, outgoing, compacting, details = snapshots(args.executable, args.destination)
    check(incoming, outgoing, compacting)
    check_disclosure(compacting, details)
    print('Native renders verified fixed digits, flow indicators, and the Details divider.')
