"""Composite exported caption layers over screen.mkv, holding the final layer to the end;
progressive logs reconstruct the reveal fade."""
import datetime as dt
import json
import os
from pathlib import Path
import re
import subprocess
import sys


REVEAL_LABEL = "reveal timing from app log; fade reconstructed (no stagger or text scale)"


def utc(text):
    return dt.datetime.fromisoformat(text.replace('Z', '+00:00')).timestamp()


def read_layers(run, start, duration, scrolls):
    progress = run / 'progress-layers.jsonl'
    if not progress.exists():
        layers = []
        for path in sorted(run.glob('*.layer.png')):
            shown = dt.datetime.strptime(path.name[:18], '%Y%m%d-%H%M%S%f').replace(tzinfo=dt.timezone.utc).timestamp()
            hidden = next((s for s in scrolls if s > shown), start + duration)
            layers.append(dict(path=path, start=shown - start, end=hidden - start))
        if layers:
            layers[-1]['end'] = duration
        return layers, False

    hides = list(scrolls)
    for path in sorted(run.glob('flicker-trace-*.jsonl')):
        for line in path.read_text(encoding='utf-8-sig').splitlines():
            event = json.loads(line)
            if event.get('reason', '').startswith(('suspend-', 'clear-')):
                hides.append(utc(event['utc']))
    hides.sort()
    records = [json.loads(line) for line in progress.read_text(encoding='utf-8-sig').splitlines() if line.strip()]
    records.sort(key=lambda item: (utc(item['utc']), item['tickMs']))
    layers = []
    for index, record in enumerate(records):
        name = record['id']
        if not isinstance(name, str) or not name or '/' in name or '\\' in name or ':' in name:
            raise ValueError('invalid progressive layer id')
        path = run / f'{name}.layer.png'
        if not path.is_file():
            raise ValueError(f'logged caption layer is missing: {path}')
        shown = utc(record['utc'])
        hidden = next((s for s in hides if s > shown), start + duration)
        next_layer = utc(records[index + 1]['utc']) if index + 1 < len(records) else start + duration
        until = min(hidden, next_layer, start + duration)
        if until <= max(shown, start):
            continue
        bounds = record.get('layerBounds', [0, 0])
        desktop = record.get('virtualScreen', [0, 0])
        fade = max(0, float(record['revealMs'])) / 1000 if record['newCaptions'] and record['phase'] != 'restored' else 0
        layers.append(dict(path=path, start=shown - start, end=until - start, hold=min(hidden - start, duration),
                           fade=fade, x=bounds[0] - desktop[0], y=bounds[1] - desktop[1]))
    if layers:
        layers[-1]['end'] = layers[-1]['hold'] = duration
    return layers, True


def video_filters(layers, progressive, crop):
    chain, last = [], '0:v'
    x, y, w, h = crop
    w, h = w // 2 * 2, h // 2 * 2
    resize = f'crop={w}:{h}:{x}:{y},scale=1080:-2'
    if progressive:
        # Keep hundreds of intermediate composites at output size instead of desktop size.
        chain.append(f"[0:v]{resize},split={len(layers) + 1}[screen]" + ''.join(f'[base{i}]' for i in range(1, len(layers) + 1)))
        last = 'screen'
    for index, layer in enumerate(layers, 1):
        a, b = layer['start'], layer['end']
        if progressive:
            active = f"gte(t,{a:.6f})*lt(t,{layer['hold']:.6f})"
            sx, sy = 1080 / w, round(h * 1080 / w / 2) * 2 / h
            chain.append(f"[{index}:v]scale=iw*{sx:.9f}:ih*{sy:.9f}[layer{index}]")
            chain.append(f"[base{index}][layer{index}]overlay={(layer['x'] - x) * sx:.6f}:{(layer['y'] - y) * sy:.6f}:"
                         f"enable='{active}'[settled{index}]")
            # Blend two flattened composites: stacking transparent layers would darken retained captions.
            amount = f"1-pow(1-clip((T-{a:.6f})/{layer['fade']:.6f},0,1),3)" if layer['fade'] else '1'
            blend = f"if(gte(T,{a + layer['fade']:.6f}),B,A+(B-A)*({amount}))" if layer['fade'] else 'B'
            chain.append(f"[{last}][settled{index}]blend=all_expr='{blend}':enable='{active}'[v{index}]")
        else:
            chain.append(f"[{last}][{index}:v]overlay=0:0:enable='between(t,{a:.3f},{b:.3f})'[v{index}]")
        last = f'v{index}'
    if progressive:
        font = Path(os.environ.get('WINDIR', 'C:/Windows')) / 'Fonts/arial.ttf'
        font_option = "fontfile='" + font.as_posix().replace(':', '\\:') + "':" if font.is_file() else ''
        chain.append(f"[{last}]drawtext={font_option}text='{REVEAL_LABEL}':fontsize=18:fontcolor=white:"
                     "box=1:boxcolor=black@0.7:x=8:y=8[out]")
    else:
        chain.append(f'[{last}]{resize}[out]')
    return ';'.join(chain)


def main():
    root = Path(sys.argv[1]).resolve()
    run = root / 'run'
    log = (root / 'ffmpeg.log').read_text(encoding='utf-8', errors='replace')
    start = float(re.search(r'start: (\d+\.\d+)', log).group(1))  # gdigrab uses wall-clock timestamps.
    scrolls = []
    for line in (run / 'driver.log').read_text(encoding='utf-8-sig').splitlines():
        hit = re.search(r'flow: scroll \d+ utc (\S+)', line)
        if hit:
            scrolls.append(utc(re.sub(r'(\.\d{6})\d+', r'\1', hit.group(1))))
    scrolls.sort()
    duration = float(subprocess.check_output(['ffprobe', '-v', 'error', '-show_entries', 'format=duration', '-of',
                                             'csv=p=0', str(root / 'screen.mkv')]).decode().strip())
    layers, progressive = read_layers(run, start, duration, scrolls)
    assert layers, 'no exported caption layers'
    crop = (0, 0, *map(int, subprocess.check_output(['ffprobe', '-v', 'error', '-select_streams', 'v', '-show_entries',
            'stream=width,height', '-of', 'csv=p=0', str(root / 'screen.mkv')]).decode().strip().split(',')))
    if len(sys.argv) > 2:
        crop = tuple(map(int, sys.argv[2].split(',')))
    inputs = ['-i', 'screen.mkv']
    for layer in layers:
        inputs += ['-i', str(layer['path'].relative_to(root))]
    filters = video_filters(layers, progressive, crop)
    graph_args = ['-filter_complex', filters]
    if progressive:
        # Hundreds of progressive layers exceed Windows' command-line limit if the graph is passed inline.
        graph = root / 'composite.fffilter'
        graph.write_text(filters, encoding='utf-8')
        graph_args = ['-/filter_complex', graph.name]
    subprocess.run(['ffmpeg', '-y', *inputs, '-filter_complex_threads', '1', *graph_args,
                    '-map', '[out]', '-c:v', 'libx264', '-preset', 'medium', '-crf', '24', '-pix_fmt', 'yuv420p',
                    '-movflags', '+faststart', 'video.mp4'], cwd=root, check=True)
    if progressive:
        print(REVEAL_LABEL)
    for layer in layers:
        print(f"{layer['path'].name} shown {layer['start']:7.2f}s to {layer['end']:7.2f}s")


def self_check():
    import tempfile

    with tempfile.TemporaryDirectory() as folder:
        run = Path(folder)
        start = utc('2026-10-27T00:00:00Z')
        rows = [dict(id=name, phase=phase, utc=f'2026-10-27T00:00:{second:06.3f}Z', tickMs=int(second * 1000),
                     generation=1, revealMs=200, staggerMs=50, newCaptions=new,
                     layerBounds=[-100, 50, 80, 80], virtualScreen=[-120, 30, 160, 120])
                for name, phase, second, new in [('a', 'progressive', 1, [{'index': 0, 'bounds': [0, 0, 1, 1]}]),
                                                ('b', 'progressive', 1.1, [{'index': 1, 'bounds': [0, 0, 1, 1]}]),
                                                ('c', 'complete', 2, []), ('d', 'restored', 3, []),
                                                ('e', 'verified-partial', 4.5, [{'index': 2, 'bounds': [0, 0, 1, 1]}])]]
        for row in rows:
            (run / f"{row['id']}.layer.png").touch()
        progress = run / 'progress-layers.jsonl'
        progress.write_text('\n'.join(json.dumps(row) for row in reversed(rows)), encoding='utf-8-sig')
        (run / 'flicker-trace-test.jsonl').write_text('\n'.join(json.dumps(dict(reason=reason, utc=time)) for reason, time in [
            ('clear-result-pixels-mismatch', '2026-10-27T00:00:01.150Z'),
            ('render-progressive', '2026-10-27T00:00:02.100Z'),
            ('suspend-navigation', '2026-10-27T00:00:02.500Z')]), encoding='utf-8')
        layers, progressive = read_layers(run, start, 5, [start + 4, start + 4.75])
        assert progressive and [layer['path'].stem for layer in layers] == ['a.layer', 'b.layer', 'c.layer', 'd.layer', 'e.layer']
        assert [round(layer['end'], 2) for layer in layers] == [1.1, 1.15, 2.5, 4, 5], 'earlier visibility boundaries remain; the final layer reaches video end'
        assert [round(layer['hold'], 2) for layer in layers] == [1.15, 1.15, 2.5, 4, 5], 'previous composites survive fades and the final layer survives the last scroll'
        assert [layer['fade'] for layer in layers] == [.2, .2, 0, 0, .2], 'new captions fade, including verified-partial; settled captions do not'
        assert all((layer['x'], layer['y']) == (20, 20) for layer in layers), 'cropped layers retain virtual-desktop placement'
        (run / 'a.layer.png').unlink()
        try:
            read_layers(run, start, 5, [])
        except ValueError as error:
            assert 'missing' in str(error)
        else:
            raise AssertionError('missing evidence must not silently become a successful video')
        progress.unlink()
        for path in run.glob('*.layer.png'):
            path.unlink()
        for name in ['20261027-000001000', '20261027-000002000']:
            (run / f'{name}.layer.png').touch()
        legacy, progressive = read_layers(run, start, 5, [start + 4])
        assert not progressive and [layer['end'] for layer in legacy] == [4, 5], 'legacy recordings hold the final layer to video end'
    print('PASS progressive video ordering, next-render/clear/suspend/scroll boundaries, crop placement and legacy fallback')


if __name__ == '__main__':
    if sys.argv[1:] == ['--self-check']:
        self_check()
    else:
        main()
