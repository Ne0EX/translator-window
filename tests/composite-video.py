"""Composite exported caption layers over screen.mkv, holding the final layer to the end;
progressive logs reconstruct the reveal fade."""
import datetime as dt
import json
import math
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
        capture = record.get('captureBounds', bounds)
        layers.append(dict(path=path, start=shown - start, end=until - start, hold=min(hidden - start, duration),
                           fade=fade, x=bounds[0] - desktop[0], y=bounds[1] - desktop[1],
                           capture_x=capture[0] - desktop[0], capture_y=capture[1] - desktop[1]))
    if layers:
        layers[-1]['end'] = layers[-1]['hold'] = duration
    for layer, after in zip(layers, layers[1:] + [None]):
        layer['until'] = min(layer['hold'], after['start'] + after['fade']) if after else layer['hold']
    return layers, True


def video_filters(layers, progressive, crop, t0=0):
    """t0: chunk start in video seconds; the chunk's screen input is seeked so filter time t is relative to it."""
    chain, last = [], '0:v'
    x, y, w, h = crop
    w, h = w // 2 * 2, h // 2 * 2
    resize = f'crop={w}:{h}:{x}:{y},scale=1080:{output_height(w, h)}'
    if progressive:
        # Composite at capture resolution and scale once, as the app composes rendered.png. Scaling layers first
        # leaked black transparent RGB into box edges (grey halo), truncated fractional overlay offsets (shift) and
        # let source text bleed through cleaning masks finer than an output pixel (ghosts).
        chain.append(f'[0:v]crop={w}:{h}:{x}:{y}[v0]')
        last = 'v0'
    for index, layer in enumerate(layers, 1):
        a, b = layer['start'] - t0, layer['end'] - t0
        if progressive:
            # Only the newest layer is visible, except that the previous one stays under it while it fades in.
            active = f"gte(t,{a:.6f})*lt(t,{layer['until'] - t0:.6f})"
            lx, ly = layer['x'] - x, layer['y'] - y
            cx, cy = max(0, -lx), max(0, -ly)
            # Crop first, then copy to yuva420p so the full-desktop PNG buffer is released.
            prep = f"[{index}:v]crop=w='min(iw,{w - lx})-{cx}':h='min(ih,{h - ly})-{cy}':x={cx}:y={cy},format=yuva420p"
            if layer['fade'] and a >= 0:  # a layer carried into a later chunk has already settled
                # Linear fade (the app eases); the frame is looped so the fade can animate a still layer.
                prep += (f",loop=loop=-1:size=1,setpts=N/30/TB,trim=start={a:.6f}:end={a + layer['fade'] + .1:.6f},"
                         f"fade=t=in:st={a:.6f}:d={layer['fade']:.6f}:alpha=1")
            chain.append(prep + f'[layer{index}]')
            chain.append(f"[{last}][layer{index}]overlay={max(0, lx)}:{max(0, ly)}:enable='{active}'[v{index}]")
        else:
            chain.append(f"[{last}][{index}:v]overlay=0:0:enable='between(t,{a:.3f},{b:.3f})'[v{index}]")
        last = f'v{index}'
    if progressive:
        font = Path(os.environ.get('WINDIR', 'C:/Windows')) / 'Fonts/arial.ttf'
        font_option = "fontfile='" + font.as_posix().replace(':', '\\:') + "':" if font.is_file() else ''
        chain.append(f"[{last}]scale=1080:{output_height(w, h)},drawtext={font_option}text='{REVEAL_LABEL}':fontsize=18:"
                     "fontcolor=white:box=1:boxcolor=black@0.7:x=8:y=8[out]")
    else:
        chain.append(f'[{last}]{resize}[out]')
    return ';'.join(chain)


CHUNK = 16


def output_height(w, h):
    return int(h * 1080 / w / 2 + .5) * 2


# Tolerances for a settled frame against the app's own rendered.png, both reduced to the video grid, inside the
# caption mask (layer alpha > 0 grown by 2 output px): mean |diff| per channel and the share of mask pixels that
# are > 24 levels darker than the app (grey halo, or source text ghosting through cleaning masks). Measured on layer
# 010839357 of live-t20-best-ty1: old compositor 11.6 / 9.0%; scale-then-composite 1.9 / 0.075% (ghosts);
# capture-resolution composite after x264 1.4 / 0.001%.
MATCH_MEAN, MATCH_DARK = 3.0, 0.0002
LABEL_ROWS = 34


def match_rendered(root, video, layers, crop):
    """Compare a settled frame of each layer that has an app rendered.png; returns (name, mean, dark share)."""
    import numpy as np
    from PIL import Image, ImageFilter

    x, y, w, h = crop
    w, h = w // 2 * 2, h // 2 * 2
    size = (1080, output_height(w, h))
    results = []
    for layer in layers:
        rendered = layer['path'].with_name(layer['path'].name.replace('.layer.png', '.rendered.png'))
        at = (layer['start'] + layer['fade'] + layer['end']) / 2
        if not rendered.is_file() or layer['end'] - layer['start'] - layer['fade'] < .5:
            continue

        def on_grid(path, left, top, mode):
            canvas = Image.new(mode, (w, h))
            canvas.paste(Image.open(path).convert(mode), (left - x, top - y))
            return canvas.resize(size, Image.BICUBIC)

        frame = root / 'match-frame.png'
        subprocess.run(['ffmpeg', '-v', 'error', '-y', '-ss', f'{at:.3f}', '-i', video, '-frames:v', '1', frame.name],
                       cwd=root, check=True)
        got = np.asarray(Image.open(frame).convert('RGB'), dtype=float)
        frame.unlink()
        want = np.asarray(on_grid(rendered, layer['capture_x'], layer['capture_y'], 'RGB'), dtype=float)
        alpha = on_grid(layer['path'], layer['x'], layer['y'], 'RGBA').getchannel('A')
        mask = np.asarray(alpha.point(lambda v: 255 if v else 0).filter(ImageFilter.MaxFilter(5))) > 0
        mask[:LABEL_ROWS] = False  # the drawtext reveal label covers the top rows
        if want.shape != got.shape or not mask.any():
            continue
        dark = (got.mean(-1) < want.mean(-1) - 24)[mask].mean()
        results.append((layer['path'].name, float(np.abs(got - want).mean(-1)[mask].mean()), float(dark)))
    return results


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
    output = sys.argv[3] if len(sys.argv) > 3 else 'video.mp4'
    # Full-resolution layers cost ~12 MB each in memory, so progressive runs render in frame-aligned chunks of at most
    # CHUNK layers, one ffmpeg at a time, then join without re-encoding.
    starts = [0] + [math.floor(layers[i]['start'] * 30) / 30 for i in range(CHUNK, len(layers), CHUNK)] if progressive else [0]
    stem = 'composite' if output == 'video.mp4' else Path(output).stem
    parts = []
    for k, t0 in enumerate(starts):
        t1 = starts[k + 1] if k + 1 < len(starts) else None
        chunk = [layer for layer in layers if not progressive or (layer['start'] < (t1 or duration + 1) and layer['until'] > t0)]
        seek = (['-ss', f'{t0:.6f}'] + (['-t', f'{t1 - t0:.6f}'] if t1 else [])) if len(starts) > 1 else []
        inputs = [*seek, '-i', 'screen.mkv']
        for layer in chunk:
            inputs += ['-i', str(layer['path'].relative_to(root))]
        filters = video_filters(chunk, progressive, crop, t0)
        graph_args = ['-filter_complex', filters]
        if progressive:
            # Hundreds of progressive layers exceed Windows' command-line limit if the graph is passed inline.
            graph = root / (f'{stem}.fffilter' if len(starts) == 1 else f'{stem}.{k}.fffilter')
            graph.write_text(filters, encoding='utf-8')
            graph_args = ['-/filter_complex', graph.name]
        target = output if len(starts) == 1 else f'{Path(output).stem}.part{k}.mp4'
        subprocess.run(['ffmpeg', '-y', *inputs, '-filter_complex_threads', '1', *graph_args,
                        '-map', '[out]', '-c:v', 'libx264', '-preset', 'medium', '-crf', '24', '-pix_fmt', 'yuv420p',
                        '-movflags', '+faststart', target], cwd=root, check=True)
        parts.append(target)
    if len(parts) > 1:
        listing = root / f'{Path(output).stem}.parts.txt'
        listing.write_text(''.join(f"file '{part}'\n" for part in parts), encoding='utf-8')
        subprocess.run(['ffmpeg', '-v', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', listing.name, '-c', 'copy',
                        '-movflags', '+faststart', output], cwd=root, check=True)
        for part in parts:
            (root / part).unlink()
        listing.unlink()
    if progressive:
        print(REVEAL_LABEL)
    for layer in layers:
        print(f"{layer['path'].name} shown {layer['start']:7.2f}s to {layer['end']:7.2f}s")
    if progressive:
        results = match_rendered(root, output, layers, crop)
        for name, mean, dark in results:
            print(f'match {name}: mean |diff| {mean:.2f} (<= {MATCH_MEAN}), dark {dark:.3%} (<= {MATCH_DARK:.3%})')
        bad = [name for name, mean, dark in results if mean > MATCH_MEAN or dark > MATCH_DARK]
        assert not bad, f'composited captions differ from the app rendered.png: {bad}'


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
