"""Check the native layout across flow states and the details disclosure."""

import argparse
from copy import deepcopy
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
    outgoing.update(activity='Generando', flow='output')
    outgoing['context']['approximate'] = True
    outgoing['rates']['approximate'] = True
    compacting = deepcopy(outgoing)
    compacting.update(activity='Compactando contexto', compacting=True, input_hint='Compactando contexto')
    details = deepcopy(compacting)
    details['details'].update(pid=24096, vram=14.0, sessions_title='Sesiones observadas · 2',
                              sessions=[{'label': '923cdf1d · 128K · 125 solicitudes · 40.500 tokens',
                                         'time': '27/11 21:09', 'hint': 'Última solicitud observada'},
                                        {'label': '3ebe987d · 128K · 200 solicitudes · 50.300 tokens',
                                         'time': '27/11 20:39', 'hint': 'Última solicitud observada'}])
    images = []
    for name, view in [('entrada', incoming), ('salida', outgoing), ('compactacion', compacting), ('detalles', details)]:
        fixture = destination / (name + '.json')
        fixture.write_text(json.dumps(view), encoding='utf-8')
        render = destination / (name + '.png')
        mode = '--snapshot-details' if name == 'detalles' else '--snapshot'
        subprocess.run([str(executable), mode, str(render), str(fixture)], check=True, timeout=12,
                       creationflags=subprocess.CREATE_NO_WINDOW)
        with Image.open(render) as image:
            images.append(image.convert('RGB'))
    return images


def check(incoming, outgoing, compacting):
    if not incoming.size == outgoing.size == compacting.size:
        raise AssertionError('La fase cambió el tamaño de la ventana.')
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
        failures.append('Los dígitos claros cambiaron de posición al activar ≈.')

    def in_box(point, x0, y0, x1, y1):
        x, y = point
        return x0 <= x < x1 and y0 <= y < y1

    slots = [(19, 114, 36, 148), (19, 195, 38, 225), (201, 195, 238, 225)]
    if any(not any(in_box(point, *slot) for slot in slots) for point in changed):
        failures.append('Cambió un píxel fuera de las flechas y las marcas de aproximación.')
    if not all(any(in_box(point, *slot) for point in changed) for slot in slots):
        failures.append('La captura no muestra el cambio en los indicadores esperados.')
    if not any(in_box(point, 222, 195, 238, 225) for point in changed):
        failures.append('La aproximación de salida no se ve en su posición fija.')
    compaction_pixels = [index for index, (before, after) in enumerate(zip(pixels(outgoing), pixels(compacting)))
                         if before != after]
    if not compaction_pixels or any(not in_box(((index % width) / scale, (index // width) / scale),
                                              19, 195, 38, 225) for index in compaction_pixels):
        failures.append('La compactación debe cambiar únicamente el indicador de entrada.')
    for image, color in [(incoming, (255, 188, 77)), (outgoing, (86, 208, 255)),
                         (compacting, (190, 160, 255))]:
        if color not in pixels(image):
            failures.append(f'Falta el color activo {color}.')
    if failures:
        raise AssertionError('\n'.join(failures))


def check_disclosure(compact, expanded):
    scale = compact.width / 390
    if expanded.width != compact.width or expanded.height <= compact.height:
        raise AssertionError('Abrir Detalles debe ampliar la vista en vertical.')

    def dividers(image):
        return [y for y in range(round(224 * scale), min(image.height - round(8 * scale), round(300 * scale)))
                if all(image.getpixel((round(x * scale), y)) == (51, 63, 73) for x in (80, 140, 200, 260, 320))]

    compact_rules = dividers(compact)
    if len(compact_rules) != 1 or dividers(expanded) != compact_rules:
        raise AssertionError('El control de Detalles y su contenido deben compartir una única separación con las métricas.')
    overview = (round(20 * scale), round(95 * scale), round(370 * scale), compact_rules[0])
    if compact.crop(overview).tobytes() != expanded.crop(overview).tobytes():
        raise AssertionError('Abrir Detalles modificó la vista de métricas.')
    last_seen = expanded.crop(tuple(round(coord * scale) for coord in (291, 359, 370, 396)))
    if not any(color == (166, 185, 197) for _, color in last_seen.getcolors(last_seen.width * last_seen.height)):
        raise AssertionError('La captura de Detalles debe mostrar la fecha de la última solicitud.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('executable', type=lambda path: Path(path).resolve())
    parser.add_argument('destination', type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    args.destination.mkdir(parents=True, exist_ok=True)
    incoming, outgoing, compacting, details = snapshots(args.executable, args.destination)
    check(incoming, outgoing, compacting)
    check_disclosure(compacting, details)
    print('Las capturas conservan los dígitos y validan el flujo y la separación de Detalles.')
