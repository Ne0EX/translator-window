"""Compare T19 saved replay views; unavailable evidence never counts as a passing gate.

Usage: style-metrics.py BASELINE CANDIDATE --labels FILE [--out DIR] [--layout-bench]
The layout-bench switch reads model-free replay diagnostics; it does not run the renderer.
Labels and image-bearing output belong in the private QA directory, outside the repository.
"""
import argparse
import hashlib
import json
import math
from pathlib import Path
import re
import statistics
import tempfile

import numpy as np
from PIL import Image, ImageDraw


CLASSES = ('heavy-gothic', 'rounded-pop', 'angular', 'pointed', 'serif', 'brush', 'body', 'unknown')
FAMILIES = dict(zip(('Kanit', 'Mitr', 'Chakra Petch', 'Fahkwang', 'Trirong', 'Sriracha'), CLASSES))
DISPLAY_ROLES = ('Title', 'Banner', 'Heading', 'Credit', 'Display')


def read_json(path):
    return json.loads(Path(path).read_text(encoding='utf-8-sig'))


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest().upper()


def local_path(base, value):
    path = Path(value)
    return path if path.is_absolute() else base / path


def load_labels(path):
    path = Path(path).resolve()
    labels = read_json(path)
    if labels.get('schemaVersion') != 1 or labels.get('dataset') != 'style-eval-v1':
        raise ValueError('Expected style-eval-v1 labels schemaVersion 1')
    ids = set()
    for view in labels['views']:
        if view['id'] in ids or not re.fullmatch(r'[a-zA-Z0-9_-]+', view['id']):
            raise ValueError('Duplicate or invalid view label: ' + view['id'])
        ids.add(view['id'])
        for key in ('sourcePath', 'scenePath', 'anchorPath'):
            if view.get(key):
                view[key] = str(local_path(path.parent, view[key]).resolve())
        if sha256(view['sourcePath']) != view['sourceSha256'].upper():
            raise ValueError('Source hash differs from frozen labels: ' + view['id'])
        target_ids = set()
        with Image.open(view['sourcePath']) as source:
            width, height = source.size
        for target in view['targets']:
            footprint = target['footprint']
            if (target['id'] in target_ids or target['faceClass'] not in CLASSES
                    or target['role'] not in DISPLAY_ROLES + ('Body', 'Aside', 'LatinKeep')
                    or not all(math.isfinite(footprint[k]) for k in ('x', 'y', 'width', 'height', 'angleDeg'))
                    or footprint['width'] <= 0 or footprint['height'] <= 0
                    or not 0 <= footprint['x'] < width or not 0 <= footprint['y'] < height
                    or footprint['x'] + footprint['width'] > width
                    or footprint['y'] + footprint['height'] > height
                    or target.get('letterHeight') is not None and target['letterHeight'] <= 0):
                raise ValueError('Invalid target label: ' + view['id'] + '/' + target['id'])
            target_ids.add(target['id'])
    if not ids:
        raise ValueError('No labelled views')
    return labels


def polygon(box):
    x, y, w, h = (box[k] for k in ('x', 'y', 'width', 'height')) if isinstance(box, dict) else box
    angle = math.radians(box.get('angleDeg', 0)) if isinstance(box, dict) else 0
    c, s = math.cos(angle), math.sin(angle)
    return [(x + w / 2 + dx * c - dy * s, y + h / 2 + dx * s + dy * c)
            for dx, dy in ((-w / 2, -h / 2), (w / 2, -h / 2), (w / 2, h / 2), (-w / 2, h / 2))]


def cross(a, b, p):
    return (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0])


def area(points):
    return abs(sum(a[0] * b[1] - b[0] * a[1] for a, b in zip(points, points[1:] + points[:1]))) / 2


def intersection(a, b):
    output = a
    for first, second in zip(b, b[1:] + b[:1]):
        incoming, output = output, []
        if not incoming:
            break
        previous = incoming[-1]
        old = cross(first, second, previous)
        for point in incoming:
            new = cross(first, second, point)
            if (new >= 0) != (old >= 0):
                t = old / (old - new)
                output.append((previous[0] + t * (point[0] - previous[0]), previous[1] + t * (point[1] - previous[1])))
            if new >= 0:
                output.append(point)
            previous, old = point, new
    return area(output)


def iou(a, b):
    a, b = polygon(a), polygon(b)
    common = intersection(a, b)
    union = area(a) + area(b) - common
    return common / union if union > 0 else 0


def image_equal(a, b):
    with Image.open(a) as first, Image.open(b) as second:
        return first.size == second.size and first.convert('RGB').tobytes() == second.convert('RGB').tobytes()


def collect_views(folder, labels, layout_bench=False):
    folder = Path(folder).resolve()
    report_path = folder / 'report.json'
    report = read_json(report_path) if report_path.exists() else None
    trials = {}
    if report:
        for event in report.get('events', []):
            trial = event.get('trial')
            if trial:
                trials[trial['order']] = trial
    found, missing = {}, []
    all_paths = sorted(path for path in folder.rglob('*.json') if path.with_suffix('.captured-view.png').exists())
    for view in labels['views']:
        candidates = []
        for path in all_paths:
            trial = trials.get(int(path.parent.name[6:])) if path.parent.name.startswith('trial-') else None
            if not layout_bench and not trial:
                continue
            if trial and Path(trial['fixturePath']).resolve() != Path(view['scenePath']).resolve():
                continue
            if not trial and read_json(path).get('id') != read_json(view['scenePath']).get('id'):
                continue
            if image_equal(view['sourcePath'], path.with_suffix('.captured-view.png')):
                candidates.append((path, trial))
        measured = [item for item in candidates if item[1] and item[1]['trialClass'] != 'warmup']
        if measured:
            candidates = measured
        if len(candidates) != 1:
            missing.append({'view': view['id'], 'reason': 'missing' if not candidates else 'ambiguous duplicate diagnostics'})
            continue
        path, trial = candidates[0]
        data = read_json(path)
        if not path.with_suffix('.rendered.png').exists() or data.get('dpi') != view['dpi']:
            missing.append({'view': view['id'], 'reason': 'missing render or DPI mismatch'})
            continue
        with Image.open(path.with_suffix('.rendered.png')) as rendered, Image.open(view['sourcePath']) as source:
            if rendered.size != source.size:
                missing.append({'view': view['id'], 'reason': 'render dimensions differ'})
                continue
        found[view['id']] = {'path': str(path), 'data': data, 'trial': trial}
    declared = None
    if report:
        ends = [e for e in report.get('events', []) if e['stage'] == 'sequence-end']
        if ends:
            declared = ends[-1]['data']['declaredTrials']
    expected = {Path(view['scenePath']).resolve() for view in labels['views']}
    observed = {Path(trial['fixturePath']).resolve() for trial in trials.values()}
    complete_trials = declared is not None and set(trials) == set(range(1, declared + 1)) and observed == expected
    replay = {'succeeded': report.get('succeeded') if report else None,
              'sampleCount': report.get('sampleCount') if report else None, 'declaredTrials': declared,
              'trialFixtureCoverage': complete_trials,
              'status': 'unavailable' if layout_bench else 'pass' if report and report.get('succeeded')
              and complete_trials and report.get('sampleCount') == declared else 'fail'}
    return found, {'path': str(folder), 'expectedViews': len(labels['views']), 'completeViews': len(found),
                   'missing': missing, 'replay': replay, 'identity': report.get('identity') if report else None}


def matched_region(target, data):
    scored = sorted(((iou(target['footprint'], r.get('sourceEvidenceBounds') or r['bounds']), r)
                     for r in data.get('regions', [])), key=lambda pair: pair[0], reverse=True)
    if not scored or scored[0][0] < 0.1:
        return None, 'no region overlap >= 0.1 IoU'
    if len(scored) > 1 and scored[0][0] - scored[1][0] < 0.05:
        return None, 'ambiguous region overlap'
    return scored[0][1], None


def changed_pixels(source, rendered, footprint):
    points = polygon(footprint)
    box = (max(0, math.floor(min(p[0] for p in points))), max(0, math.floor(min(p[1] for p in points))),
           min(source.width, math.ceil(max(p[0] for p in points))), min(source.height, math.ceil(max(p[1] for p in points))))
    mask = Image.new('1', (box[2] - box[0], box[3] - box[1]))
    ImageDraw.Draw(mask).polygon([(x - box[0], y - box[1]) for x, y in points], fill=1)
    selected = np.asarray(mask, dtype=bool)
    changed = np.any(np.asarray(source.crop(box).convert('RGB')) != np.asarray(rendered.crop(box).convert('RGB')), axis=2)
    return int((changed & selected).sum()), int(selected.sum())


def nominal_contrast(first, second):
    def luminance(value):
        if not isinstance(value, str) or len(value) not in (7, 9) or not value.startswith('#'):
            return None
        if len(value) == 9 and value[1:3].upper() != 'FF':
            return None
        rgb = [int(value[-6:][i:i + 2], 16) / 255 for i in (0, 2, 4)]
        return sum(weight * (v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4)
                   for weight, v in zip((0.2126, 0.7152, 0.0722), rgb))
    a, b = luminance(first), luminance(second)
    return (max(a, b) + 0.05) / (min(a, b) + 0.05) if a is not None and b is not None else None


def measure(view, saved):
    data = saved['data']
    targets = []
    with Image.open(view['sourcePath']) as source, Image.open(Path(saved['path']).with_suffix('.rendered.png')) as rendered:
        for target in view['targets']:
            row = {'id': target['id'], 'role': target['role'], 'faceClass': target['faceClass']}
            if target.get('latinKeep') or target['role'] == 'LatinKeep':
                changed, pixels = changed_pixels(source, rendered, target['footprint'])
                overlap = [c for c in data.get('captions', []) if c['kind'] in ('cover', 'caption')
                           and intersection(polygon(target['footprint']), polygon(c['bounds'])) > 0]
                row.update(latinChangedPixels=changed, latinPixels=pixels,
                           latinCovers=sum(c['kind'] == 'cover' for c in overlap),
                           latinCaptions=sum(c['kind'] == 'caption' for c in overlap))
            else:
                region, reason = matched_region(target, data)
                captions = [c for c in data.get('captions', []) if region and c['kind'] == 'caption' and c['regionId'] == region['id']]
                row.update(regionId=region['id'] if region else None, matchReason=reason, captionCount=len(captions))
                if len(captions) == 1:
                    caption = captions[0]
                    face = caption.get('typeface', '').split('#')[-1]
                    face_class = FAMILIES.get(face, 'body' if face == 'Leelawadee UI' else 'unknown')
                    x, y, w, h = caption['bounds']
                    f = target['footprint']
                    row.update(typeface=face, faceClassProxy=face_class, faceClassCorrectProxy=face_class == target['faceClass'],
                               captionBoxIouProxy=iou(f, caption['bounds']),
                               centreErrorPxProxy=math.hypot(x + w / 2 - f['x'] - f['width'] / 2, y + h / 2 - f['y'] - f['height'] / 2),
                               nominalLetterHeightRatioProxy=caption['fontSize'] * view['dpi'] / 96 / target['letterHeight']
                               if target.get('letterHeight') else None,
                               nominalContrastProxy=nominal_contrast(caption.get('foreground'), caption.get('outline')),
                               margin=caption.get('fallbackReason') == 'readable-margin')
            targets.append(row)
    outcomes = data.get('layoutOutcomes', [])
    return {'id': view['id'], 'diagnostics': saved['path'], 'targets': targets, 'control': view.get('control', False),
            'captions': sum(c['kind'] == 'caption' for c in data.get('captions', [])),
            'fallbackSquares': sum(o.get('coverKind') == 'fallback-square' for o in outcomes),
            'controlDisplayPromotions': sum(o.get('captionBranch') == 'auto:display' for o in outcomes)
            if view.get('control') and 'layoutOutcomes' in data and len(outcomes) == len(data.get('regions', [])) else None}


def summarize(views):
    targets = [target for view in views for target in view['targets']]
    display = [target for target in targets if target['role'] in DISPLAY_ROLES]
    def median(key):
        values = [t[key] for t in display if t.get(key) is not None]
        return statistics.median(values) if values else None
    return {'views': len(views), 'captions': sum(v['captions'] for v in views), 'displayTargets': len(display),
            'displayWithCaption': sum(t.get('captionCount', 0) > 0 for t in display),
            'displayUnmatched': sum(t.get('regionId') is None for t in display),
            'faceClassCorrectProxy': sum(t.get('faceClassCorrectProxy', False) for t in display),
            'faceClassComparedProxy': sum('faceClassCorrectProxy' in t for t in display),
            'captionBoxIouMedianProxy': median('captionBoxIouProxy'),
            'centreErrorMedianPxProxy': median('centreErrorPxProxy'),
            'nominalLetterHeightRatioMedianProxy': median('nominalLetterHeightRatioProxy'),
            'displayMargin': sum(t.get('margin', False) for t in display),
            'latinTargets': sum('latinPixels' in t for t in targets),
            'latinChangedPixels': sum(t.get('latinChangedPixels', 0) for t in targets),
            'latinCovers': sum(t.get('latinCovers', 0) for t in targets),
            'latinCaptions': sum(t.get('latinCaptions', 0) for t in targets),
            'fallbackSquares': sum(v['fallbackSquares'] for v in views),
            'controlsMeasured': sum(v['controlDisplayPromotions'] is not None for v in views),
            'controlDisplayPromotions': sum(v['controlDisplayPromotions'] or 0 for v in views)}


def gates(summary, complete, layout_bench):
    unavailable = {
        'faceMatch': 'Matcher decisions, abstentions and source class evidence arrive in unit 6; family class is only a proxy.',
        'measuredColour': 'No labelled layer pixels or measured layered colours in baseline diagnostics (units 4-5).',
        'renderedFootprint': 'Caption boxes and nominal font sizes are not painted glyph footprints or letter heights (units 7-8).',
        'boundaryContrast': 'Declared fill/outline contrast is not a sample of the rendered glyph boundary (unit 7).',
        'cleaning': 'Saved layout has no patches.' if layout_bench else 'No glyph hole, separate patch, layer masks or clean ground truth (units 4 and 9).',
        'syntheticAndRoundTrip': 'Requires the synthetic measurement/render/cleaning harnesses in later units.',
        'grader': 'Requires a specialist to open and score every sheet.',
        'budgets': 'Requires paired layout timings, body render digests and GPU peak evidence.',
    }
    result = {name: {'status': 'unavailable', 'reason': reason} for name, reason in unavailable.items()}
    result['latin'] = {'status': 'unavailable' if not complete or not summary['latinTargets'] else
                      'pass' if not any(summary[k] for k in ('latinChangedPixels', 'latinCovers', 'latinCaptions')) else 'fail'}
    result['controlDisplayPromotion'] = {'status': 'unavailable' if not complete or summary['controlsMeasured'] != 4 else
                                         'pass' if summary['controlDisplayPromotions'] == 0 else 'fail'}
    return result


def compare(baseline, candidate, labels, labels_path, layout_bench=False):
    result = {'schemaVersion': 1, 'dataset': labels['dataset'], 'labelsPath': str(Path(labels_path).resolve()),
              'labelsSha256': sha256(labels_path), 'baselineSelfComparison': Path(baseline).resolve() == Path(candidate).resolve(),
              'measurement': 'saved-layout' if layout_bench else 'GPU replay',
              'matching': 'Exact scene path from replay trial, decoded RGB pixels and DPI; otherwise scene ID plus exact pixels. Region IoU >= 0.1; top-two gap >= 0.05.',
              'limitations': ['Proxy metrics are not T19 acceptance gates.', 'Unavailable evidence never counts as pass.',
                              'Region matching can miss merged/split OCR regions; inspect target sheets.']}
    for name, folder in (('baseline', baseline), ('candidate', candidate)):
        found, inventory = collect_views(folder, labels, layout_bench)
        views = [measure(view, found[view['id']]) for view in labels['views'] if view['id'] in found]
        summary = summarize(views)
        summary['displayTargetsMeasured'] = summary['displayTargets']
        summary['displayTargets'] = sum(target['role'] in DISPLAY_ROLES for view in labels['views'] for target in view['targets'])
        summary['latinTargetsDeclared'] = sum(target.get('latinKeep') or target['role'] == 'LatinKeep'
                                              for view in labels['views'] for target in view['targets'])
        result[name] = {'inventory': inventory, 'summary': summary, 'views': views,
                        'gates': gates(summary, not inventory['missing'], layout_bench)}
    return result


def markdown(result):
    lines = ['# T19 saved-view style metrics', '', 'Baseline self-comparison: ' + str(result['baselineSelfComparison']).lower(),
             '', 'Labels SHA-256: `' + result['labelsSha256'] + '`', '',
             'Proxy rows describe baseline behavior; they do not pass the painted-lettering acceptance gates.', '',
             '| Metric | Baseline | Candidate |', '|---|---:|---:|']
    for name, value in result['baseline']['summary'].items():
        other = result['candidate']['summary'][name]
        def show(v):
            return 'unavailable' if v is None else f'{v:.3f}' if isinstance(v, float) else str(v)
        lines.append(f'| {name} | {show(value)} | {show(other)} |')
    lines += ['', '| Gate | Baseline | Candidate | Reason |', '|---|---|---|---|']
    for name, gate in result['baseline']['gates'].items():
        lines.append(f"| {name} | {gate['status']} | {result['candidate']['gates'][name]['status']} | {gate.get('reason', '')} |")
    for name in ('baseline', 'candidate'):
        inventory = result[name]['inventory']
        lines += ['', f"{name}: {inventory['completeViews']}/{inventory['expectedViews']} views; replay {json.dumps(inventory['replay'])}"]
        lines += [f"- Missing {item['view']}: {item['reason']}" for item in inventory['missing']]
    return '\n'.join(lines) + '\n'


def self_check():
    box = {'x': 1, 'y': 1, 'width': 4, 'height': 4, 'angleDeg': 0}
    assert abs(iou(box, [1, 1, 4, 4]) - 1) < 1e-10
    assert iou(box, [9, 9, 4, 4]) == 0
    assert abs(iou({**box, 'angleDeg': 45}, [1, 1, 4, 4]) - math.sqrt(0.5)) < 1e-10
    assert nominal_contrast('#FF000000', '#FFFFFFFF') == 21
    assert nominal_contrast('#80000000', '#FFFFFFFF') is None
    source = Image.new('RGB', (8, 8), 'white')
    rendered = source.copy()
    rendered.putpixel((2, 2), (0, 0, 0))
    assert changed_pixels(source, rendered, box)[0] == 1
    assert changed_pixels(source, rendered, {**box, 'x': 4})[0] == 0
    target = {'footprint': box}
    assert matched_region(target, {'regions': [{'id': 'a', 'bounds': [1, 1, 4, 4]}]})[0]['id'] == 'a'
    assert matched_region(target, {'regions': [{'id': 'a', 'bounds': [1, 1, 4, 4]}, {'id': 'b', 'bounds': [1, 1, 4, 4]}]})[0] is None
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        source.save(root / 'source.png')
        (root / 'scene.json').write_text('{"id":"view-00"}', encoding='utf-8')
        labels = {'schemaVersion': 1, 'dataset': 'style-eval-v1', 'views': [dict(id='test', scenePath=str(root / 'scene.json'),
                  sourcePath=str(root / 'source.png'), sourceSha256=sha256(root / 'source.png'), dpi=96, control=True,
                  targets=[dict(id='latin', faceClass='body', role='LatinKeep', footprint=box, letterHeight=4, latinKeep=True)])]}
        label_path = root / 'labels.json'
        label_path.write_text(json.dumps(labels), encoding='utf-8')
        assert load_labels(label_path)['views'][0]['id'] == 'test'
        out = root / 'out'
        out.mkdir()
        source.save(out / 'view-00.captured-view.png')
        rendered.save(out / 'view-00.rendered.png')
        (out / 'view-00.json').write_text(json.dumps(dict(id='view-00', dpi=96, regions=[], captions=[], layoutOutcomes=[])), encoding='utf-8')
        result = compare(out, out, labels, label_path, True)
        assert result['baseline']['summary']['latinChangedPixels'] == 1
        assert result['baseline']['gates']['latin']['status'] == 'fail'
        assert result['baseline']['gates']['cleaning']['status'] == 'unavailable'
        data = dict(id='view-00', dpi=96, regions=[{'id': 'a', 'bounds': [1, 1, 4, 4]}], captions=[],
                    layoutOutcomes=[{'style': 'hierarchy:title', 'captionBranch': 'auto:display'}])
        (out / 'view-00.json').write_text(json.dumps(data), encoding='utf-8')
        result = compare(out, out, labels, label_path, True)
        assert result['baseline']['summary']['controlDisplayPromotions'] == 1
        assert compare(out, out, labels, label_path)['baseline']['inventory']['completeViews'] == 0
        trial = out / 'trial-01'
        trial.mkdir()
        for path in list(out.glob('view-00.*')):
            path.rename(trial / path.name)
        report = dict(succeeded=True, sampleCount=1, events=[
            dict(stage='trial-end', trial=dict(order=1, trialClass='warmup', fixturePath=str(root / 'scene.json'))),
            dict(stage='sequence-end', data=dict(declaredTrials=1))])
        (out / 'report.json').write_text(json.dumps(report), encoding='utf-8')
        assert compare(out, out, labels, label_path)['baseline']['inventory']['replay']['status'] == 'pass'
        report['sampleCount'] = 2
        (out / 'report.json').write_text(json.dumps(report), encoding='utf-8')
        assert compare(out, out, labels, label_path)['baseline']['inventory']['replay']['status'] == 'fail'
        report['sampleCount'], report['succeeded'] = 1, False
        (out / 'report.json').write_text(json.dumps(report), encoding='utf-8')
        assert compare(out, out, labels, label_path)['baseline']['inventory']['replay']['status'] == 'fail'
        (trial / 'view-00.rendered.png').unlink()
        result = compare(out, out, labels, label_path, True)
        assert result['baseline']['inventory']['completeViews'] == 0
        assert result['baseline']['gates']['latin']['status'] == 'unavailable'
        assert 'unavailable' in markdown(result)
    print('style-metrics self-check passed')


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
    if not all((args.baseline, args.candidate, args.labels)):
        parser.error('baseline, candidate and --labels are required')
    labels = load_labels(args.labels)
    result = compare(args.baseline, args.candidate, labels, args.labels, args.layout_bench)
    text = markdown(result)
    if args.out:
        args.out.mkdir(parents=True, exist_ok=True)
        (args.out / 'style-metrics.json').write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding='utf-8')
        (args.out / 'style-metrics.md').write_text(text, encoding='utf-8')
    print(text)
    if any(result[name]['inventory']['missing'] or not args.layout_bench and result[name]['inventory']['replay']['status'] != 'pass'
           for name in ('baseline', 'candidate')):
        raise SystemExit(1)


if __name__ == '__main__':
    main()
