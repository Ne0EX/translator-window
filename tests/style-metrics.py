"""Compare T19 saved replay views; unavailable evidence never counts as a passing gate.

Usage: style-metrics.py BASELINE CANDIDATE --labels FILE [--out DIR] [--layout-bench] [--check-fit]
The layout-bench switch reads model-free replay diagnostics; it does not run the renderer.
The check-fit switch requires every candidate footprint/size and Latin gate to pass.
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
FIT_ROLES = ('Title', 'Banner', 'Heading')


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
    def parts(box):
        return ((box['x'], box['y'], box['width'], box['height'], box.get('angleDeg', 0))
                if isinstance(box, dict) else (*box, 0))
    ax, ay, aw, ah, aa = parts(a)
    bx, by, bw, bh, ba = parts(b)
    if min(aw, ah, bw, bh) > 0 and (aa - ba) % 360 == 0:
        dx, dy = bx - ax + (bw - aw) / 2, by - ay + (bh - ah) / 2
        angle = math.radians(aa)
        c, s = math.cos(angle), math.sin(angle)
        return anchored_witness_iou(aw, ah, bw, bh, dx * c + dy * s, -dx * s + dy * c)
    a, b = polygon(a), polygon(b)
    common = intersection(a, b)
    union = area(a) + area(b) - common
    return common / union if union > 0 else 0


def native_height_meets_floor(witness, minimum):
    value = witness.get('nativeLetterHeightPixels')
    return type(value) in (int, float) and math.isfinite(value) and value >= minimum


def hard_minimum_font(body, minimum_letter, letter_per_em, native):
    return body if native else max(body, minimum_letter / letter_per_em)


def anchored_witness_iou(width, height, ink_width, ink_height, dx, dy):
    overlap_x = max(0, min(width / 2, dx + ink_width / 2) - max(-width / 2, dx - ink_width / 2))
    overlap_y = max(0, min(height / 2, dy + ink_height / 2) - max(-height / 2, dy - ink_height / 2))
    common = overlap_x * overlap_y
    return common / (width * height + ink_width * ink_height - common)


def hard_center_offset(anchor_x, anchor_y, bias_x, bias_y, compression, slant_deg):
    return (anchor_x + bias_x * compression + math.tan(math.radians(slant_deg)) * bias_y,
            anchor_y + bias_y)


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


def recognized_regions(target, data):
    # A context crop can include unrelated titles. Only actual OCR lettering establishes detection.
    footprint = polygon(target['footprint'])
    return [region for region in data.get('regions', [])
            if intersection(footprint, polygon(region['bounds'])) > 0]


def matched_region(target, data):
    regions = recognized_regions(target, data)
    if not regions:
        return None, 'no recognized-region overlap'
    def choose(context):
        scored = sorted(((iou(target['footprint'], (r.get('sourceEvidenceBounds') or r['bounds']) if context else r['bounds']), r)
                         for r in regions), key=lambda pair: pair[0], reverse=True)
        if scored[0][0] < 0.1:
            return None, 'no region overlap >= 0.1 IoU'
        if len(scored) > 1 and scored[0][0] - scored[1][0] < 0.05:
            return None, 'ambiguous region overlap'
        return scored[0][1], None
    own, reason = choose(False)
    if own:
        return own, None
    context, context_reason = choose(True)
    return (context, None) if context else (None, f'OCR bounds: {reason}; context: {context_reason}')


def changed_pixels(source, rendered, footprint, exclusions=()):
    points = polygon(footprint)
    box = (max(0, math.floor(min(p[0] for p in points))), max(0, math.floor(min(p[1] for p in points))),
           min(source.width, math.ceil(max(p[0] for p in points))), min(source.height, math.ceil(max(p[1] for p in points))))
    mask = Image.new('1', (box[2] - box[0], box[3] - box[1]))
    drawing = ImageDraw.Draw(mask)
    drawing.polygon([(x - box[0], y - box[1]) for x, y in points], fill=1)
    for x, y, width, height in exclusions:
        # OCR and lettering rectangles are half-open pixel bounds, unlike PIL's inclusive rectangles.
        left, top, right, bottom = math.ceil(x), math.ceil(y), math.ceil(x + width) - 1, math.ceil(y + height) - 1
        if right >= left and bottom >= top:
            drawing.rectangle((left - box[0], top - box[1], right - box[0], bottom - box[1]), fill=0)
    selected = np.asarray(mask, dtype=bool)
    changed = np.any(np.asarray(source.crop(box).convert('RGB')) != np.asarray(rendered.crop(box).convert('RGB')), axis=2)
    return int((changed & selected).sum()), int(selected.sum())


def latin_eligibility(target, data):
    own = recognized_regions(target, data)
    if not own:
        return 'undetected', None, 'no recognized-region overlap'
    region, reason = matched_region(target, data)
    # A single merged/split OCR box can intersect a small Latin label while having low IoU.
    if region is None and len(own) == 1:
        region, reason = own[0], 'single OCR bounds intersect the label'
    if region is None:
        return 'unresolved', None, reason
    text = region.get('recognizedText')
    if not isinstance(text, str) or not text.strip():
        return 'unresolved', region, 'recognized text missing'
    characters = [ord(character) for character in text if not character.isspace()]
    japanese = sum(any(low <= value <= high for low, high in (
        (0x3000, 0x30ff), (0x31f0, 0x31ff), (0x3400, 0x4dbf), (0x4e00, 0x9fff),
        (0xf900, 0xfaff), (0xff61, 0xff9f), (0x1b000, 0x1b16f), (0x20000, 0x2fa1f), (0x30000, 0x323af)))
        for value in characters)
    kept = japanese == 0 or japanese <= 2 and japanese * 5 < len(characters)
    return ('eligible' if kept else 'recognition-failure'), region, reason


def known_lettering_bounds(region):
    # Context crops are not lettering ownership and must never excuse renderer spill.
    x, y, width, height = region['bounds']
    result = [[x, y, width, height]]
    for part in region.get('coverParts') or []:
        lettering = part.get('lettering')
        if (isinstance(lettering, list) and len(lettering) == 4
                and all(type(value) in (int, float) and math.isfinite(value) for value in lettering)
                and lettering[2] > 0 and lettering[3] > 0):
            result.append([x + lettering[0], y + lettering[1], lettering[2], lettering[3]])
    return result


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


def checked_identity(identity, name):
    if (not isinstance(identity, dict) or not isinstance(identity.get('path'), str)
            or not re.fullmatch(r'[0-9a-fA-F]{64}', identity.get('sha256') or '')
            or not Path(identity['path']).is_file() or sha256(identity['path']).lower() != identity['sha256'].lower()):
        raise ValueError('Missing or stale fit proof ' + name)
    return identity['sha256'].lower()


def hard_iou_bound(footprint, domain):
    width, height = footprint['width'], footprint['height']
    lo_w, hi_w = domain['minimumWidthPerEm'], domain['maximumWidthPerEm']
    lo_h, hi_h = domain['minimumHeightPerEm'], domain['maximumHeightPerEm']
    body, cap = domain.get('minimumFontPixels', domain['bodyFloorPixels']), domain['fontCapPixels']
    if cap < body:
        return 0
    area, minimum_area = width * height, lo_w * lo_h
    sine = math.sin(math.radians(3))
    vertical, horizontal = hi_h + sine * hi_w, hi_w + sine * hi_h
    old = min(1, (area * vertical ** 2 / (height ** 2 * minimum_area)) ** (1 / 3),
              (area * horizontal ** 2 / (width ** 2 * minimum_area)) ** (1 / 3),
              cap * vertical / height, cap * horizontal / width, hi_w * hi_h * cap ** 2 / area)
    em = max(body, min(cap, math.sqrt(area / minimum_area)))
    common = min(area, min(width * vertical, height * horizontal) * em)
    tight = common / (area + max(minimum_area * em ** 2, common) - common)
    return min(1, old + 1e-10, tight + 1e-10)


def centered_hard_optimum(footprint, domain, paint):
    body, cap = domain.get('minimumFontPixels', domain['bodyFloorPixels']), domain['fontCapPixels']
    if cap < body or paint['hardMinimumRadiusPixels'] > paint['hardRadiusPerEm'] * body:
        return None
    width, height = footprint['width'], footprint['height']
    skew = abs(math.tan(math.radians(paint['slantDeg'])))
    ink_height = domain['minimumHeightPerEm']
    ink_width = (domain['minimumWidthPerEm'] - skew * ink_height) / .85
    narrow, wide = domain['minimumWidthPerEm'], ink_width + skew * ink_height
    sizes = (body, cap, width / narrow, width / wide, height / ink_height,
             math.sqrt(width * height / (narrow * ink_height)), math.sqrt(width * height / (wide * ink_height)))
    best = None
    for size in sizes:
        em = max(body, min(cap, size))
        h = ink_height * em
        compression = max(.85, min(1, (width - skew * h) / (ink_width * em)))
        w = ink_width * em * compression + skew * h
        common = min(width, w) * min(height, h)
        candidate = dict(fontPixels=em, compression=compression, width=w, height=h,
                         iou=common / (width * height + w * h - common))
        if best is None or candidate['iou'] > best['iou']:
            best = candidate
    return best


def native_painted_extent(candidate, paint, em, compression):
    return native_painted_from_ink(candidate['widthPerEm'] * em, candidate['heightPerEm'] * em,
                                   paint, em, compression)


def native_painted_from_ink(ink_width, ink_height, paint, em, compression):
    padding = paint['padding']
    hard = padding['hardPerEm'] * em
    left = right = top = bottom = max(hard, padding['legacyPerEm'] * em)
    for prefix, stroke in (('glow', hard), ('shadow', 0)):
        if padding[prefix + 'RadiusPerEm'] <= 0:
            continue
        radius = stroke + padding[prefix + 'RadiusPerEm'] * em
        dx, dy = padding[prefix + 'DxPerEm'] * em, padding[prefix + 'DyPerEm'] * em
        left, right = max(left, radius - dx), max(right, radius + dx)
        top, bottom = max(top, radius - dy), max(bottom, radius + dy)
    height = ink_height + 2 * max(math.ceil(top), math.ceil(bottom))
    width = (ink_width + 2 * max(math.ceil(left), math.ceil(right))) * compression \
        + abs(math.tan(math.radians(paint['slantDeg']))) * height
    return width, height


def validate_native_witness_paint(witness, paint, maximum_letter):
    fill_width, fill_height = witness.get('nativeFillWidth'), witness.get('nativeFillHeight')
    if any(type(value) not in (int, float) or not math.isfinite(value) or value <= 0
           for value in (fill_width, fill_height)):
        raise ValueError('Arranged native witness has no finite actual fill dimensions')
    slot, required, effective = (witness.get('nativeSlotWidth'), witness.get('nativeRequiredWidth'),
                                 witness.get('nativeFormatWidth'))
    if (any(type(value) not in (int, float) or not math.isfinite(value) or value <= 0
            for value in (slot, required, effective)) or effective < slot or effective <= required
            or not witness.get('nativeTopology') or witness.get('nativeTopology') != witness.get('nativeFullTopology')):
        raise ValueError('Arranged native witness does not preserve complete no-wrap geometry')
    actual_width, actual_height = native_painted_from_ink(fill_width, fill_height, paint,
        witness['fontPixels'], witness['compression'])
    actual_x, actual_y = hard_center_offset(0, 0, witness['placementBiasX'], witness['placementBiasY'],
                                             witness['compression'], paint['slantDeg'])
    if (witness.get('nativePaintedWidth') != actual_width or witness.get('nativePaintedHeight') != actual_height
            or actual_width + 2 * abs(actual_x) > paint['sourceFootprint']['width']
            or actual_height + 2 * abs(actual_y) > paint['sourceFootprint']['height']
            or witness['nativeLetterHeightPixels'] > maximum_letter):
        raise ValueError('Arranged native witness exceeds its full-paint footprint or letter-height cap')


def native_painted_maximum(candidate, source, paint):
    low, high = 0, candidate['fontCapPixels']
    for _ in range(48):
        mid = (low + high) / 2
        width, height = native_painted_extent(candidate, paint, mid, .85)
        if width <= source['width'] and height <= source['height']:
            low = mid
        else:
            high = mid
    em = low
    width, height = native_painted_extent(candidate, paint, em, .85)
    return dict(fontPixels=em, compression=.85, letterHeightPixels=em * candidate['letterHeightPerEm'],
                paintedWidth=width, paintedHeight=height)


def validate_native_height(entry, eligible):
    native = entry.get('nativeCandidates') or []
    maximum = entry.get('nativeMaximumLetterHeightPixels')
    if not native:
        if maximum is not None or entry.get('bestNativeHeight') is not None:
            raise ValueError('Native fit ceiling lacks candidates')
        return
    paint = entry.get('sourcePaint') or {}
    source, padding = paint.get('sourceFootprint'), paint.get('padding')
    padding_names = ('hardPerEm', 'glowRadiusPerEm', 'glowDxPerEm', 'glowDyPerEm',
                     'shadowRadiusPerEm', 'shadowDxPerEm', 'shadowDyPerEm', 'legacyPerEm')
    if (entry['facePolicy']['kind'] != 'kanit-bold-abstention' or len(native) != len(eligible)
            or not isinstance(source, dict) or not isinstance(padding, dict)
            or any(type(source.get(key)) not in (int, float) or not math.isfinite(source[key])
                   for key in ('x', 'y', 'width', 'height', 'angleDeg'))
            or source['width'] <= 0 or source['height'] <= 0
            or any(type(padding.get(key)) not in (int, float) or not math.isfinite(padding[key]) for key in padding_names)
            or any(padding[key] < 0 for key in ('hardPerEm', 'glowRadiusPerEm', 'shadowRadiusPerEm', 'legacyPerEm'))
            or padding['legacyPerEm'] not in (0, .09)):
        raise ValueError('Native fit proof has invalid source geometry or paint padding')
    for candidate, raw in zip(native, eligible):
        if (any(candidate.get(key) != raw.get(key) for key in ('family', 'weight', 'fontSha256', 'lines'))
                or any(type(candidate.get(key)) not in (int, float) or not math.isfinite(candidate[key]) or candidate[key] <= 0
                       for key in ('widthPerEm', 'heightPerEm', 'letterHeightPerEm', 'fontCapPixels'))
                or abs(candidate['widthPerEm'] - raw['width'] / (raw['fontPixels'] * raw['compression'])) > 1e-8
                or abs(candidate['heightPerEm'] - raw['height'] / raw['fontPixels']) > 1e-8
                or abs(candidate['letterHeightPerEm'] - raw['letterHeightPixels'] / raw['fontPixels']) > 1e-8
                or abs(candidate['fontCapPixels'] - min(entry['fontCapPixels'],
                    1.25 * entry['sourceLetterHeight'] / candidate['letterHeightPerEm'])) > 1e-8):
            raise ValueError('Native fit candidate differs from its independently shaped raw face')
        expected = native_painted_maximum(candidate, source, paint)
        if any(type(candidate.get(key)) not in (int, float) or abs(candidate[key] - value) > 1e-8
               for key, value in expected.items()):
            raise ValueError('Native painted height maximum cannot be reproduced')
    if (maximum != max(candidate['letterHeightPixels'] for candidate in native)
            or entry.get('bestNativeHeight') not in native or entry['bestNativeHeight']['letterHeightPixels'] != maximum):
        raise ValueError('Native height witness is not the maximum eligible painted fit')


def validate_actual_height(entry):
    native = entry.get('nativeCandidates') or []
    actual = entry.get('actualCandidates') or []
    if len(actual) != len(native):
        raise ValueError('Actual native fit omitted a legal face or line partition')
    paint = entry['sourcePaint']
    best = []
    for candidate, nominal in zip(actual, native):
        if (any(candidate.get(k) != nominal.get(k) for k in ('family', 'weight', 'lines', 'fontCapPixels'))
                or len(candidate.get('samples', [])) != 40):
            raise ValueError('Actual native fit domain is incomplete')
        low, high = 0, candidate['fontCapPixels']
        passing = []
        for sample in candidate['samples']:
            font = (low + high) / 2
            if (sample.get('fontPixels') != font or any(type(sample.get(k)) not in (int, float)
                    or not math.isfinite(sample[k]) or sample[k] <= 0
                    for k in ('letterHeightPixels', 'fillWidth', 'fillHeight', 'slotWidth', 'requiredWidth',
                              'formatWidth', 'searchWidth', 'searchHeight'))
                    or any(type(sample.get(k)) not in (int, float) or not math.isfinite(sample[k])
                           for k in ('placementBiasX', 'placementBiasY'))
                    or sample['formatWidth'] < sample['slotWidth'] or sample['formatWidth'] <= sample['requiredWidth']
                    or not sample.get('topology') or not sample.get('fullTopology')):
                raise ValueError('Actual native fit sample is invalid')
            width, height = native_painted_from_ink(sample['fillWidth'], sample['fillHeight'], paint, font, .85)
            dx, dy = hard_center_offset(0, 0, sample['placementBiasX'], sample['placementBiasY'], .85, paint['slantDeg'])
            search_width, search_height = native_painted_from_ink(sample['searchWidth'], sample['searchHeight'], paint, font, .85)
            search_fits = (search_width <= paint['sourceFootprint']['width']
                           and search_height <= paint['sourceFootprint']['height']
                           and sample['letterHeightPixels'] <= 1.25 * entry['sourceLetterHeight'])
            fits = (sample['topology'] == sample['fullTopology']
                    and width + 2 * abs(dx) <= paint['sourceFootprint']['width']
                    and height + 2 * abs(dy) <= paint['sourceFootprint']['height']
                    and sample['letterHeightPixels'] <= 1.25 * entry['sourceLetterHeight'])
            if (sample.get('paintedWidth') != width or sample.get('paintedHeight') != height
                    or sample.get('searchFits') is not search_fits or sample.get('fits') is not fits):
                raise ValueError('Actual native sample paint or fit cannot be reproduced')
            if fits:
                passing.append(sample)
            if search_fits:
                low = font
            else:
                high = font
        expected = max(passing, key=lambda item: item['letterHeightPixels']) if passing else None
        if candidate.get('best') != expected:
            raise ValueError('Actual native fit did not retain its best feasible sample')
        if expected is not None:
            best.append(expected['letterHeightPixels'])
    maximum = max(best) if best else None
    if entry.get('actualMaximumLetterHeightPixels') != maximum:
        raise ValueError('Actual native height ceiling cannot be reproduced')


def policy_candidates(entry, candidates):
    policy = entry.get('facePolicy')
    decision = (entry.get('sourcePaint') or {}).get('faceDecision') or {}
    restricted = (decision.get('family') == 'Kanit' and decision.get('weight') == 700
                  and isinstance(decision.get('abstainReason'), str) and bool(decision['abstainReason']))
    expected = dict(kind='kanit-bold-abstention', family='Kanit', weight=700) if restricted else \
        dict(kind='all-bundled', family=None, weight=None)
    if policy != expected:
        raise ValueError('Fit proof face policy does not match the independently prepared decision')
    result = [item for item in candidates if not restricted or (item['family'] == 'Kanit' and item['weight'] == 700)]
    if candidates and not result:
        raise ValueError('Fit proof has no policy-eligible candidates')
    return result


def body_floor_ceiling(entry):
    """A physical conflict needs every legal native painted fit, not a high source-height floor."""
    if not entry.get('nativeCandidates'):
        return None
    words, paint = entry.get('words'), entry.get('sourcePaint') or {}
    if (not isinstance(words, list) or not words or ''.join(words) != entry.get('text')
            or not isinstance(paint.get('bodyFontPixels'), (int, float)) or paint['bodyFontPixels'] <= 0):
        raise ValueError('Native body-floor proof lacks its exact segmentation or body calibration')
    partitions = [(entry['text'],)]
    partitions.extend((''.join(words[:i]).rstrip(), ''.join(words[i:]).lstrip()) for i in range(1, len(words))
                      if ''.join(words[:i]).strip() and ''.join(words[i:]).strip())
    partitions.extend((''.join(words[:i]).rstrip(), ''.join(words[i:j]).strip(), ''.join(words[j:]).lstrip())
                      for i in range(1, len(words) - 1) for j in range(i + 1, len(words)))
    eligible = policy_candidates(entry, entry.get('hardCandidates', []))
    if (entry['facePolicy']['kind'] != 'kanit-bold-abstention' or len(eligible) != len(partitions)
            or sorted(tuple(candidate['lines']) for candidate in eligible) != sorted(partitions)):
        raise ValueError('Native body-floor proof omitted or duplicated an eligible legal partition')
    maxima = []
    for candidate in eligible:
        native = candidate.get('nativeFit')
        if (not isinstance(native, dict) or any(native.get(key) != candidate.get(key) for key in ('family', 'weight', 'lines'))):
            raise ValueError('Native body-floor proof lacks an eligible painted fit')
        expected = native_painted_maximum(native, paint['sourceFootprint'], paint)
        if any(type(native.get(key)) not in (int, float) or abs(native[key] - value) > 1e-8
               for key, value in expected.items()):
            raise ValueError('Native body-floor ceiling cannot be reproduced')
        maxima.append(native['fontPixels'])
    return max(maxima)


def load_fit_proof(path, labels_path, candidate_folder=None, layout_bench=False):
    proof = json.loads(Path(path).read_text(encoding='utf-8'))
    if (proof.get('schemaVersion') != 1 or proof.get('method') != 'bundled-filled-ink-two-line-v1'
            or proof.get('labelsSha256', '').lower() != sha256(labels_path).lower()):
        raise ValueError('Fit proof method or frozen labels hash mismatch')
    labels = json.loads(Path(labels_path).read_text(encoding='utf-8'))
    source_hashes = {view['id']: view['sourceSha256'].lower() for view in labels['views']}
    application_hash = checked_identity(proof.get('applicationAssembly'), 'application binary')
    checked_identity(proof.get('replayAssembly'), 'oracle binary')
    checked_identity(dict(path=proof.get('inputsPath'), sha256=proof.get('inputsSha256')), 'input manifest')
    inputs = read_json(proof['inputsPath'])
    input_targets = {(item['view'], item['target']): item for item in inputs['targets']}
    checked_files = set()
    reports = [read_json(report) for report in Path(candidate_folder).rglob('*report.json')] if candidate_folder else []
    if candidate_folder and not layout_bench:
        if not any(report.get('identity', {}).get('applicationAssembly', {}).get('sha256', '').lower() == application_hash
                   for report in reports):
            raise ValueError('Fit proof application binary differs from the candidate replay')
    scene_ids = {view['id']: read_json(local_path(Path(labels_path).parent, view['scenePath']))['id'] for view in labels['views']}
    entries = {}
    for entry in proof.get('entries', []):
        key = (entry['view'], entry['target'])
        frozen = input_targets.get(key)
        if (not frozen or any(entry.get(name) != frozen.get(name) for name in ('regionId', 'text', 'savedPath', 'savedSha256'))):
            raise ValueError('Fit proof does not match its frozen input manifest')
        if entry['savedPath'] not in checked_files:
            checked_identity(dict(path=entry['savedPath'], sha256=entry['savedSha256']), 'frozen OCR')
            checked_files.add(entry['savedPath'])
        if candidate_folder and layout_bench:
            matching = [report for report in reports if report.get('succeeded') is True
                        and report.get('assembly', {}).get('sha256', '').lower() == application_hash
                        and any(item.get('sha256', '').lower() == entry['savedSha256'].lower() for item in report.get('inputs', []))
                        and any(view.get('id') == scene_ids[entry['view']] for view in report.get('views', []))]
            if not matching:
                raise ValueError('Fit proof binary/frozen OCR does not match a completed candidate layout report: ' + '/'.join(key))
        if (key in entries or entry.get('faceCount') != 12 or entry.get('lineLimit') != 2
                or type(entry.get('maximumLetterHeightPixels')) not in (int, float)
                or not math.isfinite(entry['maximumLetterHeightPixels']) or entry['maximumLetterHeightPixels'] <= 0
                or entry.get('textSha256', '').lower() != hashlib.sha256(entry['text'].encode('utf-8')).hexdigest()):
            raise ValueError('Incomplete, duplicate or invalid fit proof entry')
        candidates = entry.get('candidates', [])
        eligible = policy_candidates(entry, candidates)
        if (len(candidates) != 12 * entry.get('partitionCount', 0) or not candidates
                or len({(candidate['family'], candidate['weight'], candidate['fontSha256']) for candidate in candidates}) != 12
                or any(not 1 <= len(candidate['lines']) <= 2 or candidate['fontPixels'] <= 0
                       or not .85 <= candidate['compression'] <= 1 for candidate in candidates)
                or abs(max(candidate['letterHeightPixels'] for candidate in eligible) - entry['maximumLetterHeightPixels']) > 1e-8
                or abs(max(candidate['letterHeightPixels'] for candidate in candidates) - entry['allBundledMaximumLetterHeightPixels']) > 1e-8):
            raise ValueError('Fit proof does not contain the complete two-line candidate domain')
        if (entry.get('bestHeight') not in eligible or entry['bestHeight']['letterHeightPixels'] != entry['maximumLetterHeightPixels']
                or entry.get('bestArea') not in eligible
                or entry['bestArea']['containedIou'] != max(item['containedIou'] for item in eligible)):
            raise ValueError('Fit proof retained a witness outside its eligible face policy')
        validate_native_height(entry, eligible)
        validate_actual_height(entry)
        minimum_letter = min(.75 * entry['sourceLetterHeight'], entry['maximumLetterHeightPixels'],
                             entry['fontCapPixels'] if entry['role'] in ('Title', 'Banner') else math.inf,
                             entry.get('actualMaximumLetterHeightPixels') or math.inf)
        if abs(entry.get('minimumLetterHeightPixels', math.inf) - minimum_letter) > 1e-8:
            raise ValueError('Hard fit proof does not use the independently established letter-height floor')
        paint = entry.get('sourcePaint')
        hard = entry.get('hardCandidates', [])
        eligible_hard = policy_candidates(entry, hard)
        if paint is not None:
            if (paint.get('sourceSha256', '').lower() != source_hashes.get(entry['view'])
                    or any(type(paint.get(name)) not in (int, float) or not math.isfinite(paint[name]) for name in
                           ('hardRadiusPerEm', 'hardMinimumRadiusPixels', 'slantDeg', 'bodyFontPixels', 'capturePixelsPerDip'))
                    or paint['hardRadiusPerEm'] < 0 or paint['hardMinimumRadiusPixels'] < 0 or paint['bodyFontPixels'] <= 0
                    or paint['capturePixelsPerDip'] <= 0
                    or abs(paint['slantDeg']) > 20 or type(paint.get('miter')) is not bool
                    or len(hard) != 12 * entry.get('hardPartitionCount', 0) or not hard
                    or any(not 1 <= len(candidate['lines']) <= 3
                           or not 0 <= candidate['iouUpperBound'] <= 1 for candidate in hard)
                    or abs(max(candidate['iouUpperBound'] for candidate in eligible_hard) - entry['hardIouUpperBound']) > 1e-8
                    or entry['hardIouImpossible'] != all(candidate['iouUpperBound'] < .6 - 1e-8 for candidate in eligible_hard)):
                raise ValueError('Hard IoU proof has incomplete candidates or mismatched source provenance')
            width, height = entry['footprint']['width'], entry['footprint']['height']
            for candidate in hard:
                domain = candidate.get('domain')
                native_fit = candidate.get('nativeFit')
                if (entry['facePolicy']['kind'] == 'kanit-bold-abstention' and candidate['family'] == 'Kanit'
                        and candidate['weight'] == 700 and entry.get('nativeCandidates') and native_fit is None):
                    raise ValueError('Eligible hard fit omitted its native painted constraint')
                if native_fit is not None:
                    if (entry['facePolicy']['kind'] != 'kanit-bold-abstention'
                            or candidate['family'] != 'Kanit' or candidate['weight'] != 700
                            or any(native_fit.get(name) != candidate.get(name) for name in ('family', 'weight', 'lines'))
                            or any(type(native_fit.get(name)) not in (int, float) or not math.isfinite(native_fit[name]) or native_fit[name] <= 0
                                   for name in ('widthPerEm', 'heightPerEm', 'letterHeightPerEm', 'fontCapPixels'))):
                        raise ValueError('Invalid native hard fit domain')
                    native_expected = native_painted_maximum(native_fit, paint['sourceFootprint'], paint)
                    if any(type(native_fit.get(name)) not in (int, float) or abs(native_fit[name] - value) > 1e-8
                           for name, value in native_expected.items()):
                        raise ValueError('Hard fit native painted cap cannot be reproduced')
                    if len(candidate['lines']) <= 2 and native_fit not in entry['nativeCandidates']:
                        raise ValueError('Hard and height witnesses disagree on the native fit')
                expected_cap = min(entry['fontCapPixels'], 1.25 * entry['sourceLetterHeight'] / domain['letterHeightPerEm'])
                if native_fit is not None:
                    actual_fit = next((item['best'] for item in entry.get('actualCandidates', [])
                                       if all(item.get(k) == candidate.get(k) for k in ('family', 'weight', 'lines'))), None)
                    expected_cap = min(expected_cap, max(paint['bodyFontPixels'],
                        actual_fit['fontPixels'] if actual_fit else native_fit['fontPixels']))
                names = ('minimumWidthPerEm', 'maximumWidthPerEm', 'minimumHeightPerEm', 'maximumHeightPerEm',
                         'fontCapPixels', 'bodyFloorPixels', 'letterHeightPerEm', 'minimumFontPixels')
                if (not isinstance(domain, dict) or any(type(domain.get(name)) not in (int, float)
                        or not math.isfinite(domain[name]) or domain[name] <= 0 for name in names)
                        or domain['minimumWidthPerEm'] > domain['maximumWidthPerEm']
                        or domain['minimumHeightPerEm'] > domain['maximumHeightPerEm']
                        or domain['fontCapPixels'] > entry['fontCapPixels'] + 1e-8
                        or abs(domain['fontCapPixels'] - expected_cap) > 1e-8
                        or domain['bodyFloorPixels'] != paint['bodyFontPixels']
                        or abs(domain['minimumFontPixels'] - hard_minimum_font(paint['bodyFontPixels'],
                               minimum_letter, domain['letterHeightPerEm'], native_fit is not None)) > 1e-8
                        or abs(hard_iou_bound(entry['footprint'], domain) - candidate['iouUpperBound']) > 1e-8):
                    raise ValueError('Hard IoU proof bound cannot be reproduced from its domain')
                skew = abs(math.tan(math.radians(paint['slantDeg'])))
                body_width = (.85 * (domain['maximumWidthPerEm'] - skew * domain['maximumHeightPerEm'])
                              + skew * domain['maximumHeightPerEm']) * domain['minimumFontPixels']
                body_height = domain['maximumHeightPerEm'] * domain['minimumFontPixels']
                body_fits = (domain['fontCapPixels'] >= domain['minimumFontPixels']
                             and body_width <= width + 1e-8 and body_height <= height + 1e-8
                             and (native_fit is None or domain['minimumFontPixels'] <= native_fit['fontPixels'] + 1e-8))
                if candidate.get('fitsAtBodyFloor') is not body_fits:
                    raise ValueError('Hard IoU proof has an invalid body-floor containment certificate')
                expected_overflow = centered_hard_optimum(entry['footprint'], domain, paint)
                overflow = candidate.get('centeredOverflowWitness')
                if ((expected_overflow is None) != (overflow is None) or overflow is not None and any(
                        not isinstance(overflow.get(name), (int, float)) or abs(overflow[name] - value) > 1e-7
                        for name, value in expected_overflow.items())):
                    raise ValueError('Hard IoU overflow witness is not the independent continuous optimum')
                for witness in (candidate.get('containedWitness'), overflow):
                    if witness and ((not native_fit and witness['letterHeightPixels'] + 1e-8 < minimum_letter)
                            or abs(witness['letterHeightPixels'] - witness['fontPixels'] * domain['letterHeightPerEm']) > 1e-8):
                        raise ValueError('Hard IoU witness violates the jointly required letter-height floor')
                contained = candidate.get('containedWitness')
                if contained:
                    if native_fit and not native_height_meets_floor(contained, minimum_letter):
                        raise ValueError('Arranged witness does not meet the native letter-height floor')
                    native_source = paint.get('sourceFootprint') if native_fit else None
                    expected_dx = (native_source['x'] + native_source['width'] / 2
                                   - entry['footprint']['x'] - width / 2) if native_source else 0
                    expected_dy = (native_source['y'] + native_source['height'] / 2
                                   - entry['footprint']['y'] - height / 2) if native_source else 0
                    bias_x, bias_y = contained.get('hardCenterBiasX'), contained.get('hardCenterBiasY')
                    placement_x, placement_y = contained.get('placementBiasX'), contained.get('placementBiasY')
                    bias_bound = max(paint['hardRadiusPerEm'] * contained['fontPixels'],
                                     paint['hardMinimumRadiusPixels']) * (2.5 if paint['miter'] else 1)
                    if any(type(bias) not in (int, float) or not math.isfinite(bias)
                           or abs(bias) > bias_bound + 1e-7 for bias in (bias_x, bias_y)):
                        raise ValueError('Native hard center bias exceeds its independently bounded stroke extent')
                    if any(type(bias) not in (int, float) or not math.isfinite(bias)
                           for bias in (placement_x, placement_y)):
                        raise ValueError('Native placement bias is missing or non-finite')
                    expected_dx, expected_dy = hard_center_offset(expected_dx, expected_dy,
                                                                 bias_x + placement_x, bias_y + placement_y,
                                                                 contained['compression'], paint['slantDeg'])
                    if (abs(contained.get('anchorOffsetX') - expected_dx) > 1e-10
                            or abs(contained.get('anchorOffsetY') - expected_dy) > 1e-10
                            or abs(contained['containedIou'] - anchored_witness_iou(width, height,
                                contained['width'], contained['height'], expected_dx, expected_dy)) > 1e-8):
                        raise ValueError('Hard IoU witness differs from its independently measured source anchor')
                if contained and native_fit:
                    validate_native_witness_paint(contained, paint, 1.25 * entry['sourceLetterHeight'])
            if entry.get('hardContainedImpossible') is not all(not candidate['fitsAtBodyFloor'] for candidate in eligible_hard):
                raise ValueError('Hard IoU proof has no complete floor-conflict certificate')
            overflow = [candidate['centeredOverflowWitness'] for candidate in eligible_hard if candidate.get('centeredOverflowWitness')]
            best_overflow = entry.get('bestCenteredOverflowWitness')
            if ((not overflow) != (best_overflow is None) or overflow and (best_overflow not in overflow
                    or best_overflow['iou'] != max(item['iou'] for item in overflow))):
                raise ValueError('Hard IoU proof did not retain its best independent overflow witness')
            witnesses = [candidate['containedWitness'] for candidate in eligible_hard if candidate.get('containedWitness')]
            witness = entry.get('bestContainedHardWitness')
            if witnesses:
                if witness not in witnesses or witness['containedIou'] != max(item['containedIou'] for item in witnesses):
                    raise ValueError('Hard IoU proof did not retain its best independent contained witness')
                width, height = entry['footprint']['width'], entry['footprint']['height']
                if any(item['fontPixels'] < paint['bodyFontPixels'] or item['width'] > width + 1e-7
                       or item['height'] > height + 1e-7
                       or abs(item['containedIou'] - anchored_witness_iou(width, height, item['width'], item['height'],
                           item['anchorOffsetX'], item['anchorOffsetY'])) > 1e-8
                       for item in witnesses):
                    raise ValueError('Hard IoU witness is not contained above the body floor')
            elif witness is not None:
                raise ValueError('Hard IoU witness is missing from the enumerated domain')
        body_floor_ceiling(entry)
        entries[key] = entry
    return entries


def measure_footprint(target, caption, proof=None, dpi=96, face_decision=None, source_footprint=None):
    geometry = caption.get('glyphGeometry')
    if not isinstance(geometry, dict):
        return {'footprintEvidenceMissing': 'missing glyphGeometry'}
    hard = geometry.get('hardFootprint')
    def finite(value):
        return type(value) in (int, float) and math.isfinite(value)
    # Source-image DPI is independent of the host WPF display transform. New exports
    # state the actual conversion; legacy exports retain their original DPI convention.
    capture_pixels_per_dip = geometry.get('capturePixelsPerDip', dpi / 96)
    if (not isinstance(hard, dict) or not all(finite(hard.get(key)) for key in ('x', 'y', 'width', 'height', 'angleDeg'))
            or hard['width'] <= 0 or hard['height'] <= 0
            or not all(finite(value) and value > 0 for value in
                       (target.get('letterHeight'), geometry.get('letterHeightPx'), geometry.get('pageBodyFontSize'), caption.get('fontSize')))
            or not finite(capture_pixels_per_dip) or capture_pixels_per_dip <= 0
            or type(geometry.get('clippedMarks')) is not bool):
        return {'footprintEvidenceMissing': 'invalid or incomplete glyphGeometry/letter-height evidence'}
    source = target['footprint']
    overlap = iou(source, hard)
    centre = math.hypot(hard['x'] + hard['width'] / 2 - source['x'] - source['width'] / 2,
                        hard['y'] + hard['height'] / 2 - source['y'] - source['height'] / 2)
    angle = abs((hard['angleDeg'] - source['angleDeg'] + 180) % 360 - 180)
    ratio = geometry['letterHeightPx'] / target['letterHeight']
    lower = .75 * target['letterHeight']
    iou_lower = .6
    limited = geometry.get('fitLimited') is True
    failures = []
    proof_error = None
    overflow_limited = False
    body_infeasible = False
    native_body_ceiling = None
    if proof is not None:
        expected_cap = (160 if target['role'] in ('Title', 'Banner') else 72) * dpi / 96
        policy = proof.get('facePolicy')
        expected_decision = (proof.get('sourcePaint') or {}).get('faceDecision')
        if policy and policy.get('kind') == 'kanit-bold-abstention' and (
                not isinstance(face_decision, dict) or not isinstance(expected_decision, dict)
                or any(face_decision.get(key) != expected_decision.get(key) for key in ('family', 'weight', 'abstainReason'))):
            proof_error = 'fit proof abstention policy differs from the candidate source decision'
        elif proof.get('nativeMaximumLetterHeightPixels') is not None and source_footprint != (proof.get('sourcePaint') or {}).get('sourceFootprint'):
            proof_error = 'fit proof native footprint differs from the candidate source evidence'
        elif ((proof.get('sourcePaint') or {}).get('capturePixelsPerDip') is not None
              and abs(proof['sourcePaint']['capturePixelsPerDip'] - capture_pixels_per_dip) > 1e-8):
            proof_error = 'fit proof host display scale differs from the candidate rendering'
        elif (proof.get('footprint') != source or proof.get('sourceLetterHeight') != target['letterHeight']
                or proof.get('role') != target['role'] or proof.get('dpi') != dpi
                or proof.get('fontCapPixels') != expected_cap
                or proof.get('regionId') != caption.get('regionId')
                or proof.get('text', '').replace('\r', '').replace('\n', '') != caption.get('text', '').replace('\r', '').replace('\n', '')):
            proof_error = 'fit proof does not match target, region, units or caption text'
        else:
            lower = min(lower, expected_cap if target['role'] in ('Title', 'Banner') else math.inf,
                        proof['maximumLetterHeightPixels'])
            if proof.get('actualMaximumLetterHeightPixels') is not None:
                lower = min(lower, proof['actualMaximumLetterHeightPixels'])
            witness = proof.get('bestContainedHardWitness')
            paint = proof.get('sourcePaint')
            try:
                native_body_ceiling = body_floor_ceiling(proof)
                if native_body_ceiling is not None:
                    if abs(paint['bodyFontPixels'] - geometry['pageBodyFontSize'] * capture_pixels_per_dip) > 1e-6:
                        proof_error = 'native body-floor proof differs from the candidate body calibration'
                    else:
                        body_infeasible = native_body_ceiling < paint['bodyFontPixels'] - 1e-6
            except (ValueError, KeyError, TypeError) as error:
                proof_error = str(error)
            if proof.get('hardIouImpossible') is True and not body_infeasible:
                iou_key = 'containedIou'
                if (not isinstance(witness, dict) or not isinstance(paint, dict)
                        or not finite(proof.get('hardIouUpperBound')) or not 0 < proof['hardIouUpperBound'] < .6
                        or not finite(witness.get(iou_key)) or not 0 < witness[iou_key] <= 1
                        or not finite(witness.get('fontPixels')) or not finite(paint.get('bodyFontPixels'))
                        or witness['fontPixels'] < paint['bodyFontPixels']
                        or abs(paint['bodyFontPixels'] - geometry['pageBodyFontSize'] * capture_pixels_per_dip) > 1e-6):
                    proof_error = 'hard IoU limit lacks a body-floor witness/complete containment-conflict proof or body calibration differs'
                else:
                    iou_lower = min(.6, witness[iou_key])
            if lower < .75 * target['letterHeight'] and geometry['letterHeightPx'] < .75 * target['letterHeight'] and not limited:
                failures.append('fit-limited-not-recorded')
            elif iou_lower < .6 and overlap < .6 and not limited:
                failures.append('fit-limited-not-recorded')
    elif limited:
        proof_error = 'fit-limited has no independent fit proof'
    if proof_error:
        failures.append('fit-proof')
    if overlap < iou_lower:
        failures.append('footprint-iou')
    if centre > .1 * target['letterHeight']:
        failures.append('footprint-centre')
    if angle > 3:
        failures.append('footprint-angle')
    if not lower <= geometry['letterHeightPx'] <= 1.25 * target['letterHeight']:
        failures.append('letter-height')
    if caption['fontSize'] < geometry['pageBodyFontSize']:
        failures.append('body-size-floor')
    if geometry['clippedMarks']:
        failures.append('clipped-marks')
    if target['role'] in ('Title', 'Heading') and caption.get('fallbackReason') == 'readable-margin':
        failures.append('margin-fallback')
    raw_failures = list(failures)
    if body_infeasible and not proof_error:
        failures = [failure for failure in failures if failure not in
                    ('footprint-iou', 'footprint-centre', 'footprint-angle', 'letter-height', 'margin-fallback')]
        if not limited and 'fit-limited-not-recorded' not in failures:
            failures.append('fit-limited-not-recorded')
    return dict(footprintIou=overlap, footprintIouLowerBound=iou_lower, centreErrorPx=centre, angleErrorDeg=angle,
                letterHeightPx=geometry['letterHeightPx'], letterHeightRatio=ratio,
                letterHeightLowerBoundPx=lower, fitLimited=limited, fitProofError=proof_error,
                pageBodyFontSize=geometry['pageBodyFontSize'], clippedMarks=geometry['clippedMarks'],
                capturePixelsPerDip=capture_pixels_per_dip,
                pageBodyFontPixels=geometry['pageBodyFontSize'] * capture_pixels_per_dip,
                captionFontPixels=caption['fontSize'] * capture_pixels_per_dip,
                fitOverflowLimited=overflow_limited,
                fitClassification='fit-limited:body-floor-infeasible' if body_infeasible and not proof_error else 'footprint',
                nativeBodyFontCeilingPixels=native_body_ceiling,
                rawFootprintFailures=raw_failures, marginFallback=caption.get('fallbackReason') == 'readable-margin',
                fitFacePolicy=proof.get('facePolicy') if proof else None,
                footprintFailures=failures)


def measure(view, saved, fit_proof=None):
    data = saved['data']
    targets = []
    with Image.open(view['sourcePath']) as source, Image.open(Path(saved['path']).with_suffix('.rendered.png')) as rendered:
        for target in view['targets']:
            row = {'id': target['id'], 'role': target['role'], 'faceClass': target['faceClass']}
            if target.get('latinKeep') or target['role'] == 'LatinKeep':
                eligibility, region, reason = latin_eligibility(target, data)
                changed, pixels = changed_pixels(source, rendered, target['footprint'])
                outside_known = changed_pixels(source, rendered, target['footprint'], known_lettering_bounds(region))[0] \
                    if eligibility == 'recognition-failure' else None
                overlap = [c for c in data.get('captions', []) if c['kind'] in ('cover', 'caption')
                           and intersection(polygon(target['footprint']), polygon(c['bounds'])) > 0]
                row.update(latinChangedPixels=changed, latinPixels=pixels,
                           latinOutsideKnownChangedPixels=outside_known,
                           latinModelFreeChangedPixels=outside_known if outside_known is not None else changed,
                           latinCovers=sum(c['kind'] == 'cover' for c in overlap),
                           latinCaptions=sum(c['kind'] == 'caption' for c in overlap),
                           latinEligibility=eligibility, latinRegionId=region['id'] if region else None,
                           latinRecognizedText=region.get('recognizedText') if region else None, latinMatchReason=reason)
            else:
                region, reason = matched_region(target, data)
                captions = [c for c in data.get('captions', []) if region and c['kind'] == 'caption' and c['regionId'] == region['id']]
                row.update(regionId=region['id'] if region else None, matchReason=reason, captionCount=len(captions))
                if target['role'] in FIT_ROLES:
                    row['detectionCoverage'] = 'detected' if recognized_regions(target, data) else 'undetected'
                    proof = (fit_proof or {}).get((view['id'], target['id']))
                    index = data.get('regions', []).index(region) if region else -1
                    outcomes = data.get('layoutOutcomes', [])
                    decision = outcomes[index].get('faceMatch') if 0 <= index < len(outcomes) else None
                    evidence = (outcomes[index].get('measuredStyle') or {}) if 0 <= index < len(outcomes) else {}
                    native = evidence.get('footprint')
                    source_footprint = dict((key, native[key]) for key in ('x', 'y', 'width', 'height')) if native else None
                    if source_footprint is not None:
                        source_footprint['angleDeg'] = evidence.get('rotationDeg') or 0
                    row.update(measure_footprint(target, captions[0], proof, view['dpi'], decision, source_footprint) if len(captions) == 1 else
                               {'footprintEvidenceMissing': reason or f'expected one caption, found {len(captions)}'})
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
    footprints = [target for target in targets if target['role'] in FIT_ROLES]
    latin = [target for target in targets if 'latinPixels' in target]
    strict_latin = [target for target in latin if target['latinEligibility'] != 'recognition-failure']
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
            'footprintTargetsDetected': sum(t.get('detectionCoverage') == 'detected' for t in footprints),
            'footprintTargetsUndetected': sum(t.get('detectionCoverage') == 'undetected' for t in footprints),
            'footprintTargetsUnresolved': sum(t.get('detectionCoverage') == 'detected' and t.get('regionId') is None
                                              for t in footprints),
            'footprintTargetsMeasured': sum('footprintFailures' in t for t in footprints),
            'footprintTargetsFailed': sum(bool(t.get('footprintFailures')) for t in footprints),
            'footprintTargetsFitLimited': sum(t.get('fitLimited', False) for t in footprints),
            'footprintTargetsBodyFloorInfeasible': sum(t.get('fitClassification') == 'fit-limited:body-floor-infeasible' for t in footprints),
            'footprintIouMedian': median('footprintIou'),
            'centreErrorMedianPx': median('centreErrorPx'),
            'letterHeightRatioMedian': median('letterHeightRatio'),
            'latinTargets': sum('latinPixels' in t for t in targets),
            'latinChangedPixels': sum(t.get('latinChangedPixels', 0) for t in targets),
            'latinCovers': sum(t.get('latinCovers', 0) for t in targets),
            'latinCaptions': sum(t.get('latinCaptions', 0) for t in targets),
            'latinEligibleTargets': sum(t['latinEligibility'] == 'eligible' for t in latin),
            'latinUndetectedTargets': sum(t['latinEligibility'] == 'undetected' for t in latin),
            'latinRecognitionFailures': sum(t['latinEligibility'] == 'recognition-failure' for t in latin),
            'latinUnresolvedTargets': sum(t['latinEligibility'] == 'unresolved' for t in latin),
            'latinModelFreeChangedPixels': sum(t['latinModelFreeChangedPixels'] for t in latin),
            'latinOutsideKnownChangedPixels': sum(t['latinOutsideKnownChangedPixels'] or 0 for t in latin),
            'latinModelFreeCovers': sum(t['latinCovers'] for t in strict_latin),
            'latinModelFreeCaptions': sum(t['latinCaptions'] for t in strict_latin),
            'latinUndetectedChangedPixels': sum(t['latinChangedPixels'] for t in latin if t['latinEligibility'] == 'undetected'),
            'fallbackSquares': sum(v['fallbackSquares'] for v in views),
            'controlsMeasured': sum(v['controlDisplayPromotions'] is not None for v in views),
            'controlDisplayPromotions': sum(v['controlDisplayPromotions'] or 0 for v in views)}


def gates(summary, complete, layout_bench, candidate=False):
    unavailable = {
        'faceMatch': 'Matcher decisions, abstentions and source class evidence arrive in unit 6; family class is only a proxy.',
        'measuredColour': 'No labelled layer pixels or measured layered colours in baseline diagnostics (units 4-5).',
        'boundaryContrast': 'Declared fill/outline contrast is not a sample of the rendered glyph boundary (unit 7).',
        'cleaning': 'Saved layout has no patches.' if layout_bench else 'No glyph hole, separate patch, layer masks or clean ground truth (units 4 and 9).',
        'syntheticAndRoundTrip': 'Requires the synthetic measurement/render/cleaning harnesses in later units.',
        'grader': 'Requires a specialist to open and score every sheet.',
        'budgets': 'Requires paired layout timings, body render digests and GPU peak evidence.',
    }
    result = {name: {'status': 'unavailable', 'reason': reason} for name, reason in unavailable.items()}
    undetected = summary['footprintTargetsUndetected']
    excluded = undetected if layout_bench else 0
    missing = summary['footprintTargetsMissing'] - excluded
    failed = summary['footprintTargetsFailed']
    footprint_complete = complete and summary['footprintTargets'] > 0 and missing == 0
    result['detectionCoverage'] = {
        'status': 'unavailable' if not complete else 'fail' if undetected else 'pass',
        'reason': 'Actual OCR bounds must intersect each labelled footprint. Detection gaps are reported but excluded '
                  'only from model-free check-fit; they fail check-accept and fresh/GPU footprint validation.',
        'requiredFor': 'check-accept', 'expectedTargets': summary['footprintTargets'],
        'detectedTargets': summary['footprintTargetsDetected'], 'undetectedTargets': undetected,
        'unknownTargets': summary['footprintTargetsDetectionUnknown'],
    }
    result['renderedFootprint'] = {
        'status': 'fail' if failed or candidate and not footprint_complete else 'pass' if footprint_complete else 'unavailable',
        'reason': 'Hard lettering: IoU >= 0.6; centre <= 0.1 source letter height; angle <= 3 degrees; '
                  'letter-height lower bound min(0.75*source, role cap, independent 2-line bundled fit proof), '
                  'upper bound 1.25*source; explicit fit-limited marker; body floor; no clipped marks or Title/Heading margin fallback. '
                  f'{missing} required targets lack exact geometry; {failed} measured targets fail; '
                  f'{excluded} detection gaps excluded from model-free fit; '
                  f"{summary['footprintTargetsBodyFloorInfeasible']} independently proven body-floor conflicts grade safe fallback separately.",
        'expectedTargets': summary['footprintTargets'], 'measuredTargets': summary['footprintTargetsMeasured'],
        'requiredTargets': summary['footprintTargets'] - excluded, 'detectionExcludedTargets': excluded,
        'bodyFloorInfeasibleTargets': summary['footprintTargetsBodyFloorInfeasible'],
        'failedTargets': failed, 'missingTargets': missing,
    }
    latin_upstream = summary['latinUndetectedTargets'] + summary['latinRecognitionFailures'] + summary['latinUnresolvedTargets']
    result['latinSourceCoverage'] = {'status': 'unavailable' if not complete else 'fail' if latin_upstream else 'pass',
        'requiredFor': 'check-accept', 'detectedKeptTargets': summary['latinEligibleTargets'],
        'undetectedTargets': summary['latinUndetectedTargets'], 'recognitionFailures': summary['latinRecognitionFailures'],
        'unresolvedTargets': summary['latinUnresolvedTargets']}
    latin_keys = ('latinModelFreeChangedPixels', 'latinModelFreeCovers', 'latinModelFreeCaptions') if layout_bench else (
        'latinChangedPixels', 'latinCovers', 'latinCaptions')
    latin_failed = any(summary[key] for key in latin_keys) or summary['latinUnresolvedTargets'] or not layout_bench and latin_upstream
    result['latin'] = {'status': 'unavailable' if not complete or not summary['latinTargets'] else 'fail' if latin_failed else 'pass',
        'reason': 'Latin-only/dominant recognized text remains strict. Model-free replay excludes labels recognized/grouped '
                  'as Japanese/mixed only inside known OCR/lettering bounds; these fail check-accept. Changes outside '
                  'those bounds still fail. Undetected labels are counted separately, but renderer changes or overlays '
                  'on them still fail. Unknown recognized text is never an exemption.',
        'requiredTargets': summary['latinEligibleTargets'] + summary['latinUnresolvedTargets'] if layout_bench else summary['latinTargets'],
        'recognitionExcludedTargets': summary['latinRecognitionFailures'] if layout_bench else 0,
        'detectionExcludedTargets': summary['latinUndetectedTargets'] if layout_bench else 0}
    result['controlDisplayPromotion'] = {'status': 'unavailable' if not complete or summary['controlsMeasured'] != 4 else
                                         'pass' if summary['controlDisplayPromotions'] == 0 else 'fail'}
    return result


def compare(baseline, candidate, labels, labels_path, layout_bench=False, fit_proof=None):
    result = {'schemaVersion': 1, 'dataset': labels['dataset'], 'labelsPath': str(Path(labels_path).resolve()),
              'labelsSha256': sha256(labels_path), 'baselineSelfComparison': Path(baseline).resolve() == Path(candidate).resolve(),
              'measurement': 'saved-layout' if layout_bench else 'GPU replay',
              'matching': 'Exact scene path from replay trial, decoded RGB pixels and DPI; otherwise scene ID plus exact pixels. '
                          'Own OCR bounds first, then context only among intersecting OCR regions; IoU >= 0.1; top-two gap >= 0.05.',
              'limitations': ['Proxy metrics are not T19 acceptance gates.', 'Unavailable evidence never counts as pass.',
                              'Region matching can miss merged/split OCR regions; inspect target sheets.']}
    for name, folder in (('baseline', baseline), ('candidate', candidate)):
        found, inventory = collect_views(folder, labels, layout_bench)
        views = [measure(view, found[view['id']], fit_proof if name == 'candidate' else None)
                 for view in labels['views'] if view['id'] in found]
        summary = summarize(views)
        summary['displayTargetsMeasured'] = summary['displayTargets']
        summary['displayTargets'] = sum(target['role'] in DISPLAY_ROLES for view in labels['views'] for target in view['targets'])
        summary['footprintTargets'] = sum(target['role'] in FIT_ROLES for view in labels['views'] for target in view['targets'])
        summary['footprintTargetsMissing'] = summary['footprintTargets'] - summary['footprintTargetsMeasured']
        summary['footprintTargetsDetectionUnknown'] = (summary['footprintTargets'] - summary['footprintTargetsDetected']
                                                      - summary['footprintTargetsUndetected'])
        summary['latinTargetsDeclared'] = sum(target.get('latinKeep') or target['role'] == 'LatinKeep'
                                              for view in labels['views'] for target in view['targets'])
        result[name] = {'inventory': inventory, 'summary': summary, 'views': views,
                        'gates': gates(summary, not inventory['missing'], layout_bench, name == 'candidate')}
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
        candidate_gate = result['candidate']['gates'][name]
        reason = gate.get('reason', '')
        if candidate_gate.get('reason', '') != reason:
            reason = 'Baseline: ' + reason + ' Candidate: ' + candidate_gate.get('reason', '')
        lines.append(f"| {name} | {gate['status']} | {candidate_gate['status']} | {reason} |")
    for name in ('baseline', 'candidate'):
        inventory = result[name]['inventory']
        lines += ['', f"{name}: {inventory['completeViews']}/{inventory['expectedViews']} views; replay {json.dumps(inventory['replay'])}"]
        lines += [f"- Missing {item['view']}: {item['reason']}" for item in inventory['missing']]
    return '\n'.join(lines) + '\n'


def self_check():
    literal_paint = {'padding': dict(hardPerEm=.1, legacyPerEm=0, glowRadiusPerEm=0, glowDxPerEm=0,
                                    glowDyPerEm=0, shadowRadiusPerEm=0, shadowDxPerEm=0, shadowDyPerEm=0),
                     'slantDeg': 0}
    assert native_painted_from_ink(80, 50, literal_paint, 10, .85) == (69.7, 52)
    literal_paint['sourceFootprint'] = dict(width=10, height=10)
    literal_native = dict(family='Kanit', weight=700, lines=['x'], fontCapPixels=20)
    samples, low, high = [], 0, 20
    for _ in range(40):
        font = (low + high) / 2
        width, height = native_painted_from_ink(font, font, literal_paint, font, .85)
        fits = width <= 10 and height <= 10 and font <= 100
        samples.append(dict(fontPixels=font, letterHeightPixels=font, fillWidth=font, fillHeight=font,
                            placementBiasX=0, placementBiasY=0, paintedWidth=width, paintedHeight=height,
                            slotWidth=font, requiredWidth=font, formatWidth=font + 1,
                            topology='complete', fullTopology='complete', searchWidth=font, searchHeight=font,
                            searchFits=fits, fits=fits))
        if fits: low = font
        else: high = font
    best = max((sample for sample in samples if sample['fits']), key=lambda item: item['letterHeightPixels'])
    actual = {**literal_native, 'samples': samples, 'best': best}
    certificate = dict(nativeCandidates=[literal_native], actualCandidates=[actual], sourcePaint=literal_paint,
                       sourceLetterHeight=80, actualMaximumLetterHeightPixels=best['letterHeightPixels'])
    validate_actual_height(certificate)
    incomplete_samples = [dict(sample) for sample in samples]
    first_pass = next(sample for sample in incomplete_samples if sample['searchFits'])
    first_pass.update(topology='missing-glyph', fits=False)
    complete_best = max((sample for sample in incomplete_samples if sample['fits']),
                        key=lambda item: item['letterHeightPixels'])
    validate_actual_height({**certificate, 'actualCandidates': [{**actual, 'samples': incomplete_samples,
        'best': complete_best}], 'actualMaximumLetterHeightPixels': complete_best['letterHeightPixels']})
    try:
        validate_actual_height({**certificate, 'actualMaximumLetterHeightPixels': 10})
        assert False, 'An unmeasured height ceiling must fail'
    except ValueError:
        pass
    assert native_height_meets_floor({'nativeLetterHeightPixels': 81.33813285827637}, 81.33813259572518)
    assert not native_height_meets_floor({'nativeLetterHeightPixels': 81.3381325}, 81.33813259572518)
    assert not native_height_meets_floor({}, 81.33813259572518)
    assert hard_minimum_font(20, 18.405996322631836, .861985, True) == 20
    assert hard_minimum_font(20, 30, 1, False) == 30
    assert native_height_meets_floor({'nativeLetterHeightPixels': 18.405996322631836}, 18.405996322631836)
    assert not native_height_meets_floor({'nativeLetterHeightPixels': 18.3794617653}, 18.405996322631836)
    actual_paint = {**literal_paint, 'sourceFootprint': dict(width=69.7, height=52)}
    actual_witness = dict(nativeFillWidth=80, nativeFillHeight=50, fontPixels=10, compression=.85,
                          placementBiasX=0, placementBiasY=0, nativePaintedWidth=69.7,
                          nativePaintedHeight=52, nativeLetterHeightPixels=18.405996322631836,
                          nativeSlotWidth=60, nativeRequiredWidth=60, nativeFormatWidth=61,
                          nativeTopology='complete', nativeFullTopology='complete')
    validate_native_witness_paint(actual_witness, actual_paint, 20)
    for bad in ({**actual_witness, 'nativePaintedWidth': 69.699},
                {**actual_witness, 'placementBiasX': .001},
                {**actual_witness, 'nativeFormatWidth': 60},
                {**actual_witness, 'nativeTopology': 'missing-glyph'},
                {**actual_witness, 'nativeLetterHeightPixels': 20.001}):
        try:
            validate_native_witness_paint(bad, actual_paint, 20)
            assert False, 'Incorrect actual paint, displaced paint, or an excessive height must fail'
        except ValueError:
            pass
    assert anchored_witness_iou(100, 100, 60, 20, 0, 0) == .12
    hard_center = hard_center_offset(2, -3, .25, -.5, .85, 45)
    assert abs(hard_center[0] - 1.7125) < 1e-12 and hard_center[1] == -3.5
    placed = hard_center_offset(2, -3, .25 + .5, -.5 + .25, .85, 45)
    assert abs(placed[0] - 2.3875) < 1e-12 and placed[1] == -3.25
    assert abs(anchored_witness_iou(100, 100, 60, 20, -30, 0) - 5 / 51) < 1e-12
    box = {'x': 1, 'y': 1, 'width': 4, 'height': 4, 'angleDeg': 0}
    assert abs(iou(box, [1, 1, 4, 4]) - 1) < 1e-10
    assert iou(box, [9, 9, 4, 4]) == 0
    assert abs(iou({**box, 'angleDeg': 45}, [1, 1, 4, 4]) - math.sqrt(0.5)) < 1e-10
    first = dict(x=0, y=0, width=100, height=40, angleDeg=37)
    second = dict(x=10, y=5, width=50, height=20, angleDeg=37)
    shifted = lambda item: {**item, 'x': item['x'] + 2**40, 'y': item['y'] - 2**40}
    assert iou(first, second) == iou(shifted(first), shifted(second))
    assert iou(first, {**second, 'angleDeg': 397}) == iou(first, second)
    assert nominal_contrast('#FF000000', '#FFFFFFFF') == 21
    assert nominal_contrast('#80000000', '#FFFFFFFF') is None
    def latin(text, bounds=None, context=None):
        return latin_eligibility({'footprint': box}, {'regions': [dict(id='nav', bounds=bounds or [1, 1, 4, 4],
            recognizedText=text, sourceEvidenceBounds=context)]})[0]
    assert latin('Kineingotame_Nokichoneが') == 'eligible'
    assert latin('Series / Next chapter') == 'eligible' and latin('1.73m') == 'eligible'
    assert latin('がABCDE') == 'eligible' and latin('がABCD') == 'recognition-failure'
    assert latin('がかABCDEFGHI') == 'eligible' and latin('がかABCDEFGH') == 'recognition-failure'
    assert latin('日本語ABCDEFGHIJKLMNOPQRSTUVWXYZ') == 'recognition-failure'
    assert latin('Alex君') == 'recognition-failure' and latin('Alexさん') == 'recognition-failure'
    assert latin('日本語') == 'recognition-failure'
    assert latin('Alex君', [0, 0, 100, 100]) == 'recognition-failure'
    assert latin('Alex君', [1, 1, 1, 1], [1, 1, 4, 4]) == 'recognition-failure'
    assert latin(None) == 'unresolved' and latin('') == 'unresolved'
    assert latin_eligibility({'footprint': box}, {'regions': []}) == ('undetected', None, 'no recognized-region overlap')
    source = Image.new('RGB', (8, 8), 'white')
    rendered = source.copy()
    rendered.putpixel((2, 2), (0, 0, 0))
    assert changed_pixels(source, rendered, box)[0] == 1
    assert changed_pixels(source, rendered, {**box, 'x': 4})[0] == 0
    assert changed_pixels(source, rendered, box, [[2, 2, 1, 1]]) == (0, 15)
    assert changed_pixels(source, rendered, box, [[1, 1, 1, 1]]) == (1, 15)
    assert known_lettering_bounds(dict(bounds=[10, 20, 4, 5], sourceEvidenceBounds=[0, 0, 100, 100],
                                      coverParts=[dict(lettering=[-1, -2, 6, 9])])) == [[10, 20, 4, 5], [9, 18, 6, 9]]
    target = {'footprint': box}
    assert matched_region(target, {'regions': [{'id': 'a', 'bounds': [1, 1, 4, 4]}]})[0]['id'] == 'a'
    assert matched_region(target, {'regions': [{'id': 'a', 'bounds': [1, 1, 4, 4]}, {'id': 'b', 'bounds': [1, 1, 4, 4]}]})[0] is None
    # Literal saved-input counterexamples: context-first missed this title and picked the adjacent series for the other.
    ty_v01 = {'footprint': dict(x=1190, y=563, width=122, height=378, angleDeg=0)}
    assert matched_region(ty_v01, {'regions': [dict(id='0', bounds=[1189, 557, 123, 470],
                                                   sourceEvidenceBounds=[697, 189, 1107, 1330])]})[0]['id'] == '0'
    ty_v00 = {'footprint': dict(x=1427, y=280, width=240, height=717, angleDeg=0)}
    assert matched_region(ty_v00, {'regions': [
        dict(id='0', bounds=[1678, 285, 57, 387], sourceEvidenceBounds=[1564, 171, 285, 615]),
        dict(id='2', bounds=[1318, 275, 336, 835], sourceEvidenceBounds=[982, 0, 1008, 1446])]})[0]['id'] == '2'
    context_only = {'regions': [dict(id='other', bounds=[6, 1, 1, 4], sourceEvidenceBounds=[0, 0, 8, 8])]}
    assert recognized_regions(target, context_only) == []
    assert matched_region(target, context_only) == (None, 'no recognized-region overlap')
    ambiguous_context = {'regions': [dict(id=identity, bounds=[0, 0, 100, 100], sourceEvidenceBounds=[1, 1, 4, 4])
                                      for identity in ('a', 'b')]}
    assert len(recognized_regions(target, ambiguous_context)) == 2
    assert matched_region(target, ambiguous_context)[0] is None
    assert 'ambiguous region overlap' in matched_region(target, ambiguous_context)[1]
    context_fallback = {'regions': [dict(id='partial', bounds=[4.9, 1, .1, 4], sourceEvidenceBounds=[1, 1, 4, 4])]}
    assert matched_region(target, context_fallback)[0]['id'] == 'partial'
    fit_box = dict(x=0, y=0, width=100, height=20, angleDeg=0)
    fit_target = dict(role='Title', footprint=fit_box, letterHeight=20)
    geometry = dict(hardFootprint=fit_box, letterHeightPx=20, clippedMarks=False, pageBodyFontSize=20)
    caption = dict(fontSize=20, glyphGeometry=geometry)
    def fit(changes=None, bounds=None, **caption_changes):
        return measure_footprint(fit_target, {**caption, **caption_changes,
            'glyphGeometry': {**geometry, **(changes or {}), 'hardFootprint': bounds or fit_box}})
    assert fit()['footprintFailures'] == []
    at_iou = fit(bounds={**fit_box, 'x': 20, 'width': 60})
    assert at_iou['footprintIou'] == .6 and at_iou['footprintFailures'] == []
    assert fit(bounds={**fit_box, 'x': 20.001, 'width': 59.998})['footprintFailures'] == ['footprint-iou']
    assert fit(bounds={**fit_box, 'x': 2})['centreErrorPx'] == 2
    assert fit(bounds={**fit_box, 'x': 2})['footprintFailures'] == []
    assert fit(bounds={**fit_box, 'x': 2.001})['footprintFailures'] == ['footprint-centre']
    assert fit(bounds={**fit_box, 'angleDeg': 3})['angleErrorDeg'] == 3
    assert fit(bounds={**fit_box, 'angleDeg': 3})['footprintFailures'] == []
    assert fit(bounds={**fit_box, 'angleDeg': 3.001})['footprintFailures'] == ['footprint-angle']
    assert fit({'letterHeightPx': 15})['letterHeightRatio'] == .75
    assert fit({'letterHeightPx': 15})['footprintFailures'] == []
    assert fit({'letterHeightPx': 25})['letterHeightRatio'] == 1.25
    assert fit({'letterHeightPx': 25})['footprintFailures'] == []
    assert fit({'letterHeightPx': 14.999})['footprintFailures'] == ['letter-height']
    assert fit({'letterHeightPx': 25.001})['footprintFailures'] == ['letter-height']
    assert fit(fontSize=19.999)['footprintFailures'] == ['body-size-floor']
    assert fit({'clippedMarks': True})['footprintFailures'] == ['clipped-marks']
    assert fit(fallbackReason='readable-margin')['footprintFailures'] == ['margin-fallback']
    assert 'footprintEvidenceMissing' in measure_footprint(fit_target, {'fontSize': 20})
    assert 'footprintEvidenceMissing' in fit({'clippedMarks': None})
    assert 'footprintEvidenceMissing' in fit({'letterHeightPx': float('nan')})
    wrapped = {**fit_box, 'height': 40}
    two_lines = measure_footprint({**fit_target, 'footprint': wrapped},
        {**caption, 'glyphGeometry': {**geometry, 'hardFootprint': wrapped, 'letterHeightPx': 15}})
    assert two_lines['letterHeightRatio'] == .75 and two_lines['footprintFailures'] == []
    limited_caption = {**caption, 'regionId': 'column', 'text': 'Thai text',
                       'glyphGeometry': {**geometry, 'letterHeightPx': 12, 'fitLimited': True}}
    proof = dict(footprint=fit_box, sourceLetterHeight=20, role='Title', dpi=96,
                 fontCapPixels=160, regionId='column', text='Thai text', maximumLetterHeightPixels=12)
    limited = measure_footprint(fit_target, limited_caption, proof)
    assert limited['letterHeightLowerBoundPx'] == 12 and limited['footprintFailures'] == []
    assert measure_footprint(fit_target, {**limited_caption, 'glyphGeometry': {
        **limited_caption['glyphGeometry'], 'letterHeightPx': 11.999}}, proof)['footprintFailures'] == ['letter-height']
    assert measure_footprint(fit_target, {**limited_caption, 'fontSize': 19.999}, proof)['footprintFailures'] == ['body-size-floor']
    assert measure_footprint(fit_target, {**limited_caption, 'glyphGeometry': {
        **limited_caption['glyphGeometry'], 'fitLimited': False}}, proof)['footprintFailures'] == ['fit-limited-not-recorded']
    assert measure_footprint(fit_target, limited_caption)['footprintFailures'] == ['fit-proof', 'letter-height']
    assert measure_footprint(fit_target, limited_caption, {**proof, 'text': 'different'})['footprintFailures'] == ['fit-proof', 'letter-height']
    assert measure_footprint(fit_target, limited_caption, {**proof, 'dpi': 144})['footprintFailures'] == ['fit-proof', 'letter-height']
    assert measure_footprint(fit_target, limited_caption, {**proof, 'regionId': 'other'})['footprintFailures'] == ['fit-proof', 'letter-height']
    # A small area in a valid fit proof cannot relax the independently required hard-footprint IoU.
    low_iou_caption = {**limited_caption, 'glyphGeometry': {**limited_caption['glyphGeometry'],
                       'hardFootprint': {**fit_box, 'x': 25, 'width': 50}}}
    assert measure_footprint(fit_target, low_iou_caption, {**proof, 'maximumContainedIou': .5})['footprintFailures'] == ['footprint-iou']
    hard_proof = {**proof, 'hardIouImpossible': True, 'hardIouUpperBound': .55,
                  'sourcePaint': {'bodyFontPixels': 20},
                  'bestContainedHardWitness': {'containedIou': .5, 'fontPixels': 20}}
    limited_area = measure_footprint(fit_target, low_iou_caption, hard_proof)
    assert limited_area['footprintIouLowerBound'] == .5 and limited_area['footprintFailures'] == []
    default_decision = dict(family='Kanit', weight=700, abstainReason='insufficient-dimensions')
    policy_entry = dict(facePolicy=dict(kind='kanit-bold-abstention', family='Kanit', weight=700),
                        sourcePaint=dict(faceDecision=default_decision))
    available_faces = [dict(family='Kanit', weight=700), dict(family='Kanit', weight=400), dict(family='Trirong', weight=400)]
    assert policy_candidates(policy_entry, available_faces) == [dict(family='Kanit', weight=700)]
    unrestricted = dict(facePolicy=dict(kind='all-bundled', family=None, weight=None),
                        sourcePaint=dict(faceDecision=dict(family='Kanit', weight=700, abstainReason=None)))
    assert policy_candidates(unrestricted, available_faces) == available_faces
    for forged in ({**policy_entry, 'facePolicy': dict(kind='kanit-bold-abstention', family='Trirong', weight=400)},
                   {**policy_entry, 'sourcePaint': dict(faceDecision=dict(family='Kanit', weight=400, abstainReason='noise'))},
                   {**policy_entry, 'sourcePaint': dict(faceDecision=dict(family='Kanit', weight=700, abstainReason=None))},
                   {**policy_entry, 'facePolicy': dict(kind='all-bundled', family=None, weight=None)}):
        try:
            policy_candidates(forged, available_faces)
            assert False, 'A forged face eligibility domain must fail'
        except ValueError:
            pass
    policy_proof = {**hard_proof, 'facePolicy': policy_entry['facePolicy'],
                    'sourcePaint': {**hard_proof['sourcePaint'], 'faceDecision': default_decision}}
    assert measure_footprint(fit_target, low_iou_caption, policy_proof, face_decision=default_decision)['footprintFailures'] == []
    assert 'fit-proof' in measure_footprint(fit_target, low_iou_caption, policy_proof,
        face_decision=dict(family='Trirong', weight=400, abstainReason='noise'))['footprintFailures']
    assert measure_footprint(fit_target, low_iou_caption, {**hard_proof, 'hardIouUpperBound': .6})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    assert measure_footprint(fit_target, low_iou_caption, {**hard_proof, 'bestContainedHardWitness': None})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    assert measure_footprint(fit_target, low_iou_caption, {**hard_proof,
        'bestContainedHardWitness': {'containedIou': .5, 'fontPixels': 19.999}})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    assert measure_footprint(fit_target, low_iou_caption, {**hard_proof,
        'sourcePaint': {'bodyFontPixels': 19}})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    # A 96-DPI captured image replayed on a 144-DPI desktop still has a 20-pixel
    # native body floor. The desktop's 13 1/3 DIP is not a 13 1/3-pixel source floor.
    other_desktop = {**low_iou_caption, 'fontSize': 40 / 3, 'glyphGeometry': {
        **low_iou_caption['glyphGeometry'], 'pageBodyFontSize': 40 / 3, 'capturePixelsPerDip': 1.5}}
    other_desktop_result = measure_footprint(fit_target, other_desktop, hard_proof, dpi=96)
    assert other_desktop_result['footprintFailures'] == []
    assert other_desktop_result['pageBodyFontPixels'] == 20
    assert other_desktop_result['captionFontPixels'] == 20
    assert measure_footprint(fit_target, {**other_desktop, 'fontSize': 13.333}, hard_proof)['footprintFailures'] == ['body-size-floor']
    assert measure_footprint(fit_target, {**other_desktop, 'glyphGeometry': {
        **other_desktop['glyphGeometry'], 'capturePixelsPerDip': 1}}, hard_proof)['footprintFailures'] == ['fit-proof', 'footprint-iou']
    for invalid_scale in (0, -1, float('nan'), None, True):
        assert 'footprintEvidenceMissing' in measure_footprint(fit_target, {**other_desktop, 'glyphGeometry': {
            **other_desktop['glyphGeometry'], 'capturePixelsPerDip': invalid_scale}}, hard_proof)
    overflow_proof = {**hard_proof, 'bestContainedHardWitness': None, 'hardContainedImpossible': True,
                      'bestCenteredOverflowWitness': {'iou': .5, 'fontPixels': 20}}
    overflow_limit = measure_footprint(fit_target, low_iou_caption, overflow_proof)
    assert overflow_limit['footprintFailures'] == ['fit-proof', 'footprint-iou'] and not overflow_limit['fitOverflowLimited']
    assert measure_footprint(fit_target, low_iou_caption, {**overflow_proof,
        'hardContainedImpossible': False})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    assert measure_footprint(fit_target, low_iou_caption, {**overflow_proof,
        'bestCenteredOverflowWitness': {'iou': .5, 'fontPixels': 19.999}})['footprintFailures'] == ['fit-proof', 'footprint-iou']
    assert measure_footprint(fit_target, {**low_iou_caption, 'glyphGeometry': {
        **low_iou_caption['glyphGeometry'], 'hardFootprint': {**fit_box, 'x': 25.001, 'width': 49.998}}}, hard_proof)['footprintFailures'] == ['footprint-iou']
    cap_target = {**fit_target, 'letterHeight': 300}
    cap_proof = {**proof, 'sourceLetterHeight': 300, 'maximumLetterHeightPixels': 180}
    cap_caption = {**limited_caption, 'glyphGeometry': {**limited_caption['glyphGeometry'], 'letterHeightPx': 160}}
    assert measure_footprint(cap_target, cap_caption, cap_proof)['letterHeightLowerBoundPx'] == 160
    assert measure_footprint(cap_target, cap_caption, cap_proof)['footprintFailures'] == []
    assert measure_footprint(cap_target, {**cap_caption, 'glyphGeometry': {
        **cap_caption['glyphGeometry'], 'letterHeightPx': 159.999}}, cap_proof)['footprintFailures'] == ['letter-height']
    domain = dict(minimumWidthPerEm=3.4, maximumWidthPerEm=4, minimumHeightPerEm=2, maximumHeightPerEm=2,
                  bodyFloorPixels=1, fontCapPixels=160)
    column = dict(width=45, height=404)
    assert .16466241 < hard_iou_bound(column, domain) < .16466243
    fixed_paint = dict(slantDeg=0, hardRadiusPerEm=.07, hardMinimumRadiusPixels=0)
    optimum = centered_hard_optimum(column, domain, fixed_paint)
    assert abs(optimum['fontPixels'] - 51.70618349641275) < 1e-9 and optimum['compression'] == .85
    assert .14677005 < optimum['iou'] < .14677006
    assert centered_hard_optimum(column, domain, {**fixed_paint, 'hardMinimumRadiusPixels': .6}) is None
    assert hard_iou_bound(column, {**domain, 'bodyFloorPixels': 200}) == 0
    assert centered_hard_optimum(column, {**domain, 'bodyFloorPixels': 200}, fixed_paint) is None
    joint = centered_hard_optimum(column, {**domain, 'minimumFontPixels': 60}, fixed_paint)
    assert joint['fontPixels'] == 60 and abs(joint['iou'] - .14492753623188406) < 1e-12
    assert joint['iou'] < optimum['iou']
    native_paint = dict(slantDeg=0, padding=dict(hardPerEm=0, glowRadiusPerEm=0, glowDxPerEm=0,
        glowDyPerEm=0, shadowRadiusPerEm=0, shadowDxPerEm=0, shadowDyPerEm=0, legacyPerEm=.09))
    native_max = native_painted_maximum(dict(widthPerEm=4, heightPerEm=2.05, letterHeightPerEm=1,
        fontCapPixels=160), dict(width=180, height=700), native_paint)
    assert abs(native_max['fontPixels'] - 50.44117647058824) < 1e-10
    assert abs(native_max['paintedWidth'] - 180) < 1e-10
    assert abs(native_max['paintedHeight'] - 113.40441176470588) < 1e-10
    native_source = dict(x=0, y=0, width=180, height=700, angleDeg=0)
    native_shape = dict(family='Kanit', weight=700, widthPerEm=4, heightPerEm=2.05,
                        letterHeightPerEm=1, fontCapPixels=160, **native_max)
    physical_proof = {**policy_proof, 'hardIouImpossible': False, 'hardContainedImpossible': True,
        'words': ['Thai ', 'text'], 'nativeMaximumLetterHeightPixels': native_max['letterHeightPixels'],
        'sourcePaint': {**native_paint, 'sourceFootprint': native_source,
                        'faceDecision': default_decision, 'bodyFontPixels': 60},
        'nativeCandidates': [native_shape],
        'hardCandidates': [dict(family='Kanit', weight=700, lines=lines, nativeFit={**native_shape, 'lines': lines})
                           for lines in (['Thai text'], ['Thai', 'text'])]}
    physical_caption = {**low_iou_caption, 'fontSize': 60, 'fallbackReason': 'readable-margin',
        'glyphGeometry': {**low_iou_caption['glyphGeometry'], 'pageBodyFontSize': 60}}
    def physical_measure(candidate=physical_caption, certificate=physical_proof):
        return measure_footprint(fit_target, candidate, certificate,
                                 face_decision=default_decision, source_footprint=native_source)
    physical = physical_measure()
    assert abs(body_floor_ceiling(physical_proof) - 50.44117647058824) < 1e-10
    assert physical['fitClassification'] == 'fit-limited:body-floor-infeasible'
    assert physical['footprintFailures'] == [] and physical['rawFootprintFailures'] == ['footprint-iou', 'margin-fallback']
    assert physical_measure({**physical_caption, 'fontSize': 59.999})['footprintFailures'] == ['body-size-floor']
    assert physical_measure({**physical_caption, 'glyphGeometry': {**physical_caption['glyphGeometry'],
        'clippedMarks': True}})['footprintFailures'] == ['clipped-marks']
    assert 'fit-limited-not-recorded' in physical_measure({**physical_caption, 'glyphGeometry': {
        **physical_caption['glyphGeometry'], 'fitLimited': False}})['footprintFailures']
    for incomplete in ({**physical_proof, 'hardCandidates': physical_proof['hardCandidates'][:1]},
                       {**physical_proof, 'hardCandidates': [physical_proof['hardCandidates'][0]] * 2}):
        assert 'fit-proof' in physical_measure(certificate=incomplete)['footprintFailures']
    wider_shape = {**native_shape, 'widthPerEm': 1, 'heightPerEm': 1}
    wider_shape.update(native_painted_maximum(wider_shape, native_source, native_paint))
    higher_floor_only = {**physical_proof, 'hardCandidates': [dict(family='Kanit', weight=700,
        lines=lines, nativeFit={**wider_shape, 'lines': lines}) for lines in (['Thai text'], ['Thai', 'text'])]}
    assert body_floor_ceiling(higher_floor_only) > 60
    assert physical_measure(certificate=higher_floor_only)['fitClassification'] == 'footprint'
    assert physical_measure(certificate=higher_floor_only)['footprintFailures'] == ['footprint-iou', 'margin-fallback']
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        (root / 'proof-binary').write_bytes(b'abc')
        identity = dict(path=str(root / 'proof-binary'), sha256='BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD')
        assert checked_identity(identity, 'literal fixture') == identity['sha256'].lower()
        (root / 'proof-binary').write_bytes(b'abcd')
        try:
            checked_identity(identity, 'literal fixture')
            raise AssertionError('A stale binary must not validate a fit proof')
        except ValueError:
            pass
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
        assert result['baseline']['summary']['latinUndetectedTargets'] == 1
        assert result['baseline']['summary']['latinUndetectedChangedPixels'] == 1
        assert result['baseline']['gates']['latinSourceCoverage']['status'] == 'fail'
        # A bad frozen OCR/grouping result is an upstream count, never a pass in fresh/check-accept evidence.
        bad_ocr = dict(id='view-00', dpi=96, regions=[dict(id='a', bounds=[1, 1, 4, 4], recognizedText='Alex君')], captions=[])
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        excluded = compare(out, out, labels, label_path, True)['candidate']
        assert excluded['summary']['latinChangedPixels'] == 1 and excluded['summary']['latinRecognitionFailures'] == 1
        assert excluded['summary']['latinModelFreeChangedPixels'] == 0
        assert excluded['gates']['latin']['status'] == 'pass' and excluded['gates']['latin']['recognitionExcludedTargets'] == 1
        assert excluded['gates']['latinSourceCoverage']['status'] == 'fail'
        assert gates(excluded['summary'], True, False, candidate=True)['latin']['status'] == 'fail'
        # A bad OCR core does not excuse paint elsewhere in its broad source-evidence crop.
        bad_ocr['regions'][0].update(bounds=[1, 1, 1, 1], sourceEvidenceBounds=[0, 0, 8, 8])
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        spilled = compare(out, out, labels, label_path, True)['candidate']
        assert spilled['summary']['latinRecognitionFailures'] == 1
        assert spilled['summary']['latinOutsideKnownChangedPixels'] == 1 and spilled['gates']['latin']['status'] == 'fail'
        bad_ocr['regions'][0]['coverParts'] = [dict(lettering=[0, 0, 2, 2])]
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        lettering = compare(out, out, labels, label_path, True)['candidate']
        assert lettering['summary']['latinOutsideKnownChangedPixels'] == 0 and lettering['gates']['latin']['status'] == 'pass'
        bad_ocr['regions'][0].update(bounds=[1, 1, 4, 4], coverParts=[])
        bad_ocr['regions'][0]['recognizedText'] = 'Kineingotame_Nokichoneが'
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        eligible = compare(out, out, labels, label_path, True)['candidate']
        assert eligible['summary']['latinEligibleTargets'] == 1 and eligible['summary']['latinRecognitionFailures'] == 0
        assert eligible['summary']['latinModelFreeChangedPixels'] == 1 and eligible['gates']['latin']['status'] == 'fail'
        source.save(out / 'view-00.rendered.png')
        bad_ocr['captions'] = [dict(kind='cover', bounds=[1, 1, 4, 4], regionId='a')]
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        assert compare(out, out, labels, label_path, True)['candidate']['gates']['latin']['status'] == 'fail'
        bad_ocr['captions'][0]['kind'] = 'caption'
        (out / 'view-00.json').write_text(json.dumps(bad_ocr), encoding='utf-8')
        assert compare(out, out, labels, label_path, True)['candidate']['gates']['latin']['status'] == 'fail'
        rendered.save(out / 'view-00.rendered.png')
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
        fit_out = root / 'fit'
        fit_out.mkdir()
        source.save(fit_out / 'view-00.captured-view.png')
        source.save(fit_out / 'view-00.rendered.png')
        fit_labels = {**labels, 'views': [{**labels['views'][0], 'targets': [
            dict(id='title', faceClass='serif', role='Title', footprint=box, letterHeight=4),
            dict(id='latin', faceClass='body', role='LatinKeep', footprint={**box, 'x': 6, 'width': 1}, letterHeight=4)]}]}
        fit_data = dict(id='view-00', dpi=96, regions=[{'id': 'a', 'bounds': [1, 1, 4, 4]}],
            captions=[dict(kind='caption', regionId='a', bounds=[1, 1, 4, 4], fontSize=20,
                glyphGeometry={**geometry, 'hardFootprint': box, 'letterHeightPx': 4})])
        (fit_out / 'view-00.json').write_text(json.dumps(fit_data), encoding='utf-8')
        result = compare(fit_out, fit_out, fit_labels, label_path, True)
        assert result['candidate']['gates']['renderedFootprint']['status'] == 'pass'
        assert result['candidate']['gates']['latin']['status'] == 'pass'
        fit_labels['views'][0]['targets'].append(dict(id='undetected', faceClass='serif', role='Heading',
                                                     footprint={**box, 'x': 6, 'width': 1}, letterHeight=4))
        result = compare(fit_out, fit_out, fit_labels, label_path, True)
        summary = result['candidate']['summary']
        assert summary['footprintTargets'] == 2 and summary['footprintTargetsDetected'] == 1
        assert summary['footprintTargetsUndetected'] == 1 and summary['footprintTargetsDetectionUnknown'] == 0
        assert summary['footprintTargetsMeasured'] == 1 and summary['footprintTargetsMissing'] == 1
        gate = result['candidate']['gates']['renderedFootprint']
        assert gate['status'] == 'pass' and gate['expectedTargets'] == 2 and gate['requiredTargets'] == 1
        assert gate['detectionExcludedTargets'] == 1 and gate['missingTargets'] == 0
        assert result['candidate']['gates']['detectionCoverage']['status'] == 'fail'
        fresh = gates(summary, True, False, candidate=True)
        assert fresh['renderedFootprint']['status'] == 'fail' and fresh['renderedFootprint']['requiredTargets'] == 2
        assert fresh['renderedFootprint']['detectionExcludedTargets'] == 0 and fresh['renderedFootprint']['missingTargets'] == 1
        assert fresh['detectionCoverage']['status'] == 'fail'
        original_regions = fit_data['regions']
        fit_data['regions'] = ambiguous_context['regions']
        (fit_out / 'view-00.json').write_text(json.dumps(fit_data), encoding='utf-8')
        ambiguous = compare(fit_out, fit_out, fit_labels, label_path, True)['candidate']
        assert ambiguous['summary']['footprintTargetsDetected'] == 2 and ambiguous['summary']['footprintTargetsUndetected'] == 0
        assert ambiguous['summary']['footprintTargetsUnresolved'] == 2
        assert ambiguous['gates']['renderedFootprint']['status'] == 'fail'
        assert ambiguous['gates']['renderedFootprint']['detectionExcludedTargets'] == 0
        fit_data['regions'] = original_regions
        fit_data['captions'][0]['glyphGeometry'] = None
        (fit_out / 'view-00.json').write_text(json.dumps(fit_data), encoding='utf-8')
        result = compare(fit_out, fit_out, fit_labels, label_path, True)
        assert result['baseline']['gates']['renderedFootprint']['status'] == 'unavailable'
        assert result['candidate']['gates']['renderedFootprint']['status'] == 'fail'
        assert result['candidate']['summary']['footprintTargetsMissing'] == 2
        assert result['candidate']['gates']['renderedFootprint']['missingTargets'] == 1
        # A missing render is incomplete evidence, never an undetected-target exemption.
        (fit_out / 'view-00.rendered.png').unlink()
        missing_render = compare(fit_out, fit_out, fit_labels, label_path, True)['candidate']
        assert missing_render['summary']['footprintTargetsUndetected'] == 0
        assert missing_render['summary']['footprintTargetsDetectionUnknown'] == 2
        assert missing_render['gates']['renderedFootprint']['status'] == 'fail'
        assert missing_render['gates']['renderedFootprint']['detectionExcludedTargets'] == 0
        source.save(fit_out / 'view-00.rendered.png')
        fit_labels['views'].append({**fit_labels['views'][0], 'id': 'missing-view', 'scenePath': str(root / 'absent.json')})
        (root / 'absent.json').write_text('{"id":"absent"}', encoding='utf-8')
        result = compare(fit_out, fit_out, fit_labels, label_path, True)
        assert result['candidate']['summary']['footprintTargets'] == 4
        assert result['candidate']['summary']['footprintTargetsMissing'] == 4
        assert result['candidate']['summary']['footprintTargetsUndetected'] == 1
        assert result['candidate']['summary']['footprintTargetsDetectionUnknown'] == 2
        assert result['candidate']['gates']['renderedFootprint']['missingTargets'] == 3
        assert result['candidate']['summary']['latinTargetsDeclared'] == 2
        assert result['candidate']['gates']['renderedFootprint']['status'] == 'fail'
        assert result['candidate']['gates']['latin']['status'] == 'unavailable'
    print('style-metrics self-check passed')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('baseline', nargs='?')
    parser.add_argument('candidate', nargs='?')
    parser.add_argument('--labels')
    parser.add_argument('--out', type=Path)
    parser.add_argument('--layout-bench', action='store_true')
    parser.add_argument('--check-fit', action='store_true')
    parser.add_argument('--fit-proof', type=Path, help='Independent bundled 2-line fit-probe report; frozen labels/text must match.')
    parser.add_argument('--self-check', action='store_true')
    args = parser.parse_args()
    if args.self_check:
        self_check()
        return
    if not all((args.baseline, args.candidate, args.labels)):
        parser.error('baseline, candidate and --labels are required')
    labels = load_labels(args.labels)
    proof = load_fit_proof(args.fit_proof, args.labels, args.candidate, args.layout_bench) if args.fit_proof else None
    result = compare(args.baseline, args.candidate, labels, args.labels, args.layout_bench, proof)
    if args.fit_proof:
        result['fitProof'] = {'path': str(args.fit_proof.resolve()), 'sha256': sha256(args.fit_proof),
                              'method': 'bundled-filled-ink-two-line-v1', 'entries': len(proof)}
    text = markdown(result)
    if args.out:
        args.out.mkdir(parents=True, exist_ok=True)
        (args.out / 'style-metrics.json').write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding='utf-8')
        (args.out / 'style-metrics.md').write_text(text, encoding='utf-8')
    print(text)
    if any(result[name]['inventory']['missing'] or not args.layout_bench and result[name]['inventory']['replay']['status'] != 'pass'
           for name in ('baseline', 'candidate')):
        raise SystemExit(1)
    if args.check_fit and any(result['candidate']['gates'][gate]['status'] != 'pass' for gate in ('renderedFootprint', 'latin')):
        raise SystemExit(1)


if __name__ == '__main__':
    main()
