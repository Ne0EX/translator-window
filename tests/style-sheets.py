"""Write private T19 source | baseline | candidate PNG sheets and an exact evidence manifest.

Usage: style-sheets.py BASELINE CANDIDATE --labels FILE --out DIR
Every labelled view and target is listed, including missing evidence. Wistoria's Thai
reference is an extra grader anchor only; it is never read by replay or metrics.
"""
import argparse
import importlib.util
import json
import math
from pathlib import Path
import tempfile

from PIL import Image, ImageDraw, ImageFont


spec = importlib.util.spec_from_file_location('style_metrics', Path(__file__).with_name('style-metrics.py'))
metrics = importlib.util.module_from_spec(spec)
spec.loader.exec_module(metrics)


def font():
    path = Path('C:/Windows/Fonts/arial.ttf')
    return ImageFont.truetype(str(path), 20) if path.exists() else ImageFont.load_default()


def sheet(tiles, destination, crop=None, anchor=None):
    width = crop[2] - crop[0] if crop else tiles[0][1].width
    height = crop[3] - crop[1] if crop else tiles[0][1].height
    scale = min(1, 1000 / width, 1500 / height)
    tw, th = max(1, round(width * scale)), max(1, round(height * scale))
    count = len(tiles) + int(anchor is not None)
    canvas = Image.new('RGB', (count * (tw + 12) - 12, th + 60), 'white')
    draw = ImageDraw.Draw(canvas)
    for index, (label, tile) in enumerate(tiles):
        draw.text((index * (tw + 12) + 3, 4), label, fill='black', font=font())
        if tile is None:
            draw.text((index * (tw + 12) + 3, 70), 'MISSING EVIDENCE', fill='red', font=font())
        else:
            canvas.paste((tile.crop(crop) if crop else tile).resize((tw, th), Image.Resampling.LANCZOS), (index * (tw + 12), 60))
    if anchor is not None:
        x = len(tiles) * (tw + 12)
        draw.text((x + 3, 4), 'Official TH anchor (9-10)\nReference, not candidate', fill='black', font=font())
        copy = anchor.copy()
        copy.thumbnail((tw, th), Image.Resampling.LANCZOS)
        canvas.paste(copy, (x + (tw - copy.width) // 2, 60 + (th - copy.height) // 2))
    canvas.save(destination)


def generate(baseline, candidate, labels_path, out, layout_bench=False):
    labels = metrics.load_labels(labels_path)
    runs = [metrics.collect_views(path, labels, layout_bench) for path in (baseline, candidate)]
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    same = Path(baseline).resolve() == Path(candidate).resolve()
    manifest = {'schemaVersion': 1, 'labelsSha256': metrics.sha256(labels_path), 'baselineSelfComparison': same,
                'inventories': [run[1] for run in runs], 'sheets': [],
                'grading': {'dimensions': ['face character', 'colour and effects', 'hierarchy', 'footprint and angle',
                                           'Thai readability', 'cleaning'], 'range': [0, 10],
                            'note': 'Scores require opening every scored image. No automatic grades are assigned.'}}
    for view in labels['views']:
        with Image.open(view['sourcePath']) as image:
            source = image.convert('RGB')
        images = [source]
        paths = []
        for found, _ in runs:
            saved = found.get(view['id'])
            path = Path(saved['path']).with_suffix('.rendered.png') if saved else None
            paths.append(str(path) if path else None)
            if path:
                with Image.open(path) as image:
                    images.append(image.convert('RGB'))
            else:
                images.append(None)
        anchor = None
        if view.get('anchorPath'):
            with Image.open(view['anchorPath']) as image:
                anchor = image.convert('RGB')
        titles = ('Source', 'Baseline', 'Baseline repeated' if same else 'Candidate')
        tiles = list(zip(titles, images))
        view_dir = out / view['id']
        view_dir.mkdir(exist_ok=True)
        entries = [(None, None)]
        for target in view['targets']:
            points = metrics.polygon(target['footprint'])
            padding = max(16, (target.get('letterHeight') or 24) / 2)
            crop = (max(0, math.floor(min(p[0] for p in points) - padding)),
                    max(0, math.floor(min(p[1] for p in points) - padding)),
                    min(source.width, math.ceil(max(p[0] for p in points) + padding)),
                    min(source.height, math.ceil(max(p[1] for p in points) + padding)))
            entries.append((target, crop))
        for index, (target, crop) in enumerate(entries):
            path = view_dir / ('full.png' if target is None else f'target-{index:02}.png')
            sheet(tiles, path, crop, anchor)
            manifest['sheets'].append({'view': view['id'], 'target': target['id'] if target else None,
                                       'sheet': str(path.resolve()), 'crop': crop, 'source': view['sourcePath'],
                                       'baseline': paths[0], 'candidate': paths[1], 'anchor': view.get('anchorPath'),
                                       'anchorSha256': metrics.sha256(view['anchorPath']) if view.get('anchorPath') else None,
                                       'status': 'complete' if all(paths) else 'missing-evidence'})
        for image in images:
            if image is not None:
                image.close()
        if anchor is not None:
            anchor.close()
    (out / 'manifest.json').write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding='utf-8')
    return manifest


def self_check():
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / 'sheet.png'
        image = Image.new('RGB', (40, 60), 'blue')
        sheet([('Source', image), ('Baseline', None), ('Candidate', image)], path, (0, 0, 30, 30), image)
        with Image.open(path) as result:
            assert result.size == (156, 90)
            assert result.getpixel((5, 65)) == (0, 0, 255)
            assert result.getpixel((50, 65)) == (255, 255, 255)
    print('style-sheets self-check passed')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('baseline', nargs='?')
    parser.add_argument('candidate', nargs='?')
    parser.add_argument('--labels')
    parser.add_argument('--out', type=Path)
    parser.add_argument('--layout-bench', action='store_true')
    parser.add_argument('--self-check', action='store_true')
    args = parser.parse_args()
    if args.self_check:
        self_check()
        return
    if not all((args.baseline, args.candidate, args.labels, args.out)):
        parser.error('baseline, candidate, --labels and --out are required')
    manifest = generate(args.baseline, args.candidate, args.labels, args.out, args.layout_bench)
    print(str(len(manifest['sheets'])) + ' sheets: ' + str(args.out / 'manifest.json'))
    if any(row['status'] != 'complete' for row in manifest['sheets']) or not args.layout_bench and any(
            inventory['replay']['status'] != 'pass' for inventory in manifest['inventories']):
        raise SystemExit(1)


if __name__ == '__main__':
    main()
