"""Prepare and summarize the four private T20 exemplar replays."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import tempfile

from PIL import Image, ImageDraw

IDS = ('cd-v02', 's1', 'wistoria', 'ty-v00')
TARGETS = {'cd-v02': ('logo',), 's1': ('banner-upper', 'banner-lower'),
           'wistoria': ('title',), 'ty-v00': ('title',)}
# The T19 labels omit the small series logo on this captured view.
LOGO = {'x': 1365, 'y': 1725, 'width': 180, 'height': 145, 'angleDeg': 0}


def read(path):
    return json.loads(Path(path).read_text(encoding='utf-8-sig'))


def save(path, data):
    Path(path).write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def labels(path):
    data = read(path)
    views = {view['id']: view for view in data['views'] if view['id'] in IDS}
    if set(views) != set(IDS):
        raise ValueError('Missing exemplar in frozen labels')
    for view in views.values():
        source = Path(view['sourcePath'])
        if hashlib.sha256(source.read_bytes()).hexdigest().lower() != view['sourceSha256'].lower():
            raise ValueError('Source hash differs: ' + view['id'])
    return views


def prepare(label_path, out):
    views = labels(label_path)
    trials = [dict(fixturePath=views[name]['scenePath'], trialClass='warmup' if i == 0 else 'warm-uncached')
              for i, name in enumerate(IDS)]
    save(out / 'sequence.json', dict(schemaVersion=1, trials=trials))


def views_from_run(folder, views):
    report = read(folder / 'report.json')
    if not report.get('succeeded'):
        raise ValueError('Replay report failed: ' + str(report.get('failure')))
    events = [e for e in report.get('events', []) if e.get('stage') == 'trial-end']
    found = {}
    for name, view in views.items():
        matching = [e for e in events if Path(e['trial']['fixturePath']).resolve() == Path(view['scenePath']).resolve()]
        if len(matching) != 1 or not matching[0]['data'].get('succeeded'):
            raise ValueError('Missing, duplicate, or failed trial: ' + name)
        trial = folder / ('trial-%02d' % matching[0]['trial']['order'])
        paths = list(trial.glob('*.captured-view.png'))
        if len(paths) != 1:
            raise ValueError('Missing captured image: ' + name)
        stem = str(paths[0])[:-len('.captured-view.png')]
        diagnostic, rendered = Path(stem + '.json'), Path(stem + '.rendered.png')
        if not diagnostic.exists() or not rendered.exists():
            raise ValueError('Missing diagnostics or render: ' + name)
        with Image.open(paths[0]) as actual, Image.open(view['sourcePath']) as source, Image.open(rendered) as image:
            if actual.convert('RGB').tobytes() != source.convert('RGB').tobytes() or image.size != source.size:
                raise ValueError('Source or render mismatch: ' + name)
        found[name] = (diagnostic, rendered)
    return found


def overlap(a, b):
    x, y, w, h = a
    return max(0, min(x+w, b['x']+b['width'])-max(x, b['x'])) * max(0, min(y+h, b['y']+b['height'])-max(y, b['y'])) > 0


def crop_for(box, size):
    padding = max(20, round(min(box['width'], box['height']) * .4))
    return (max(0, math.floor(box['x']-padding)), max(0, math.floor(box['y']-padding)),
            min(size[0], math.ceil(box['x']+box['width']+padding)), min(size[1], math.ceil(box['y']+box['height']+padding)))


def target_diagnostics(data, box):
    regions = data.get('regions', [])
    captions = data.get('captions', [])
    outcomes = data.get('layoutOutcomes', [])
    result = []
    for i, region in enumerate(regions):
        if not overlap(region['bounds'], box):
            continue
        outcome = outcomes[i] if i < len(outcomes) else {}
        related = [c for c in captions if c.get('regionId') == region.get('id') and c.get('kind') == 'caption']
        measured = outcome.get('measuredStyle') or region.get('measuredStyle') or {}
        result.append(dict(regionId=region.get('id'), bounds=region.get('bounds'),
            maskKind=region.get('ownershipKind') or 'rect',
            cleaningMaskKind=outcome.get('maskKind', region.get('maskKind')),
            ownershipReason=region.get('ownershipReason'),
            measuredWeightClass=measured.get('weightClass'), weightSource=measured.get('weightSource'),
            strokeEm=measured.get('strokeEm'), lineRidgeRatios=measured.get('lineRidgeRatios'),
            face=[c.get('typeface') for c in related] or None,
            colorRuns=outcome.get('colorRuns', region.get('colorRuns')),
            ocrText=region.get('recognizedText'), thai=region.get('translation'),
            titleSubstitution=region.get('titleSubstitution'),
            recognitionScore=region.get('recognitionScore'),
            titleUnreadable=region.get('titleUnreadable'),
            renderedWeight=[c.get('fontWeight') for c in related] or None))
    return result


def render(label_path, previous, current, out):
    views = labels(label_path)
    old, new = views_from_run(previous, views), views_from_run(current, views)
    tiles = []
    diagnostic = {'schemaVersion': 1, 'previous': str(previous), 'current': str(current),
                  'note': 'Null means unavailable; empty regions means no overlapping OCR region.', 'targets': []}
    for name in IDS:
        view = views[name]
        targets = {t['id']: t['footprint'] for t in view['targets']}
        if name == 'cd-v02':
            targets['logo'] = LOGO
        with Image.open(view['sourcePath']) as source, Image.open(old[name][1]) as before, Image.open(new[name][1]) as after:
            data = read(new[name][0])
            for target in TARGETS[name]:
                box = targets[target]
                crop = crop_for(box, source.size)
                images = [image.convert('RGB').crop(crop) for image in (source, before, after)]
                tiles.append((name + ' / ' + target, images))
                diagnostic['targets'].append(dict(view=name, target=target, footprint=box, crop=crop,
                    regions=target_diagnostics(data, box)))
    # Each target is one row; columns keep source, previous and current together.
    cell_width, cell_height, heading = 600, 300, 35
    sheet = Image.new('RGB', (3 * cell_width, len(tiles) * (cell_height + heading) + heading), 'white')
    draw = ImageDraw.Draw(sheet)
    for i, name in enumerate(('Source', 'Previous', 'This pass')):
        draw.text((i * cell_width + 6, 8), name, fill='black')
    for row, (name, images) in enumerate(tiles):
        top = heading + row * (cell_height + heading)
        draw.text((6, top + 5), name, fill='black')
        for i, image in enumerate(images):
            image.thumbnail((cell_width - 12, cell_height), Image.Resampling.LANCZOS)
            sheet.paste(image, (i * cell_width + 6, top + heading))
    sheet.save(out / 'sheet.png')
    save(out / 'diag.json', diagnostic)


def self_check():
    box = {'x': 10, 'y': 10, 'width': 10, 'height': 10}
    assert overlap([19, 19, 2, 2], box) and not overlap([20, 10, 1, 1], box)
    assert crop_for(box, (40, 40)) == (0, 0, 40, 40)
    data = {'regions': [{'id': 'r', 'bounds': [10, 10, 5, 5], 'recognizedText': 'ja', 'translation': 'th'}],
            'captions': [{'regionId': 'r', 'kind': 'caption', 'typeface': 'Test', 'fontWeight': 'Light'}]}
    item = target_diagnostics(data, box)[0]
    assert item['maskKind'] == 'rect' and item['measuredWeightClass'] is None and item['colorRuns'] is None
    data['regions'][0].update(ownershipKind='ink', ownershipReason='ownership:layers;ink:accepted',
                              measuredStyle={'weightClass': 'Thin', 'weightSource': 'ink', 'strokeEm': .04,
                                             'lineRidgeRatios': [.05, None]})
    item = target_diagnostics(data, box)[0]
    assert (item['maskKind'], item['measuredWeightClass'], item['weightSource'], item['strokeEm']) == ('ink', 'Thin', 'ink', .04)
    assert item['lineRidgeRatios'] == [.05, None]
    assert item['ocrText'] == 'ja' and item['thai'] == 'th' and item['face'] == ['Test']
    data['regions'][0].update(titleSubstitution={'from': 'bad', 'to': 'ja'}, recognitionScore=-3.7,
                              titleUnreadable=False)
    item = target_diagnostics(data, box)[0]
    assert item['titleSubstitution']['to'] == 'ja' and item['recognitionScore'] == -3.7 and not item['titleUnreadable']
    assert target_diagnostics(data, {'x': 30, 'y': 30, 'width': 1, 'height': 1}) == []
    print('exemplar-loop self-check passed')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['prepare', 'render', 'self-check'])
    parser.add_argument('--labels', type=Path)
    parser.add_argument('--out', type=Path)
    parser.add_argument('--previous', type=Path)
    parser.add_argument('--current', type=Path)
    args = parser.parse_args()
    if args.action == 'self-check':
        self_check()
    elif args.action == 'prepare':
        prepare(args.labels, args.out)
    else:
        render(args.labels, args.previous, args.current, args.out)


if __name__ == '__main__':
    main()
