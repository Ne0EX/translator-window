"""Counts caption placement failures in replay diagnostics, so treatment changes are compared on data.

Usage: placement-metrics.py <replay out dir> [...]   (each holds trial-*/view-*.json, *.captured-view.png, *.rendered.png)
Per Thai caption it flags:
  small     below 80% of the view's median caption size (the page-size floor)
  off-page  grows from on-page source lettering into a flat non-paper column (viewer chrome)
  ruled     a straight dark rule of 60% of the caption's width or height running through its text area
  margin    moved to the side margin (readable-margin fallback)
and sums 'art', the detailed source pixels hidden under opaque captions outside their own lettering, and
'fallback_square', the regions whose Japanese is hidden by a white fallback cover (an inpainting defect).
Prints totals per directory and the flagged captions.
"""
import glob
import json
import os
import statistics
import sys

import numpy as np
from PIL import Image


def luma(path):
    return np.asarray(Image.open(path).convert('L'), dtype=np.int16)


def grows_off_page(off_page, source, caption):
    """Match ReadablePlacement.GrowsOffPage; existing chrome-local lettering is allowed."""
    sx, _, sw, _ = source
    cx, _, cw, _ = caption
    source_first, source_end = max(0, sx) // 4, min(len(off_page), (max(0, sx + sw) + 3) // 4)
    if all(off_page[source_first:source_end]):
        return False
    caption_first, caption_end = max(0, cx) // 4, min(len(off_page), (max(0, cx + cw) + 3) // 4)
    return any(off_page[x] and (x < source_first or x >= source_end)
               for x in range(caption_first, caption_end))


def check_off_page():
    edge = [True] * 10 + [False] * 20
    assert not grows_off_page(edge, (8, 0, 12, 10), (4, 0, 20, 10)), 'Chrome-local captions may stay local'
    assert not grows_off_page(edge, (36, 0, 12, 10), (36, 0, 12, 10)), 'Existing chrome overlap is not growth'
    assert grows_off_page(edge, (36, 0, 12, 10), (32, 0, 16, 10)), 'Additional chrome overlap is rejected'
    assert grows_off_page(edge, (40, 0, 12, 10), (36, 0, 16, 10)), 'On-page lettering must not grow into chrome'
    assert not grows_off_page(edge, (40, 0, 12, 10), (44, 0, 16, 10)), 'On-page growth stays allowed'


def summarize(folder):
    totals = dict(captions=0, small=0, off_page=0, ruled=0, margin=0, art=0, fallback_square=0)
    treatments, flagged = {}, []
    for path in sorted(glob.glob(os.path.join(folder, 'trial-*', 'view-*.json'))):
        data = json.load(open(path, encoding='utf-8'))
        stem = path[:-5]
        if not os.path.exists(stem + '.rendered.png'):
            continue
        source, rendered = luma(stem + '.captured-view.png'), luma(stem + '.rendered.png')
        height, width = source.shape
        # Same rule as ReadablePlacement.OffPageColumns: 90% of the column within 6 of its median, below paper white.
        columns = source[::8, ::4]
        median = np.sort(columns, axis=0)[columns.shape[0] // 2]
        off_page = ((np.abs(columns - median) <= 6).mean(axis=0) >= 0.9) & (median < 236)
        regions = {region['id']: region['bounds'] for region in data['regions']}
        # Exports before coverKind existed count none.
        totals['fallback_square'] += sum(region.get('coverKind') == 'fallback-square' for region in data['regions'])
        captions =[caption for caption in data['captions'] if caption['kind'] == 'caption'
                    and any('฀' <= ch <= '๿' for ch in caption['text'] or '')]
        sizes = [caption['fontSize'] for caption in captions if caption['fontSize'] > 0]
        median = statistics.median(sizes) if sizes else 0
        view = os.path.basename(os.path.dirname(path))
        for caption in captions:
            totals['captions'] += 1
            kind = caption.get('treatment') or 'plain'
            treatments[kind] = treatments.get(kind, 0) + 1
            x, y, w, h = caption['bounds']
            x0, y0, x1, y1 = max(0, x), max(0, y), min(width, x + w), min(height, y + h)
            issues = []
            if caption['fontSize'] < median * 0.8 - 0.5:
                issues.append('small')
            if x1 > x0 and grows_off_page(off_page, regions[caption['regionId']], caption['bounds']) and caption.get('fallbackReason') != 'readable-margin':
                issues.append('off_page')
            inset = 8 if kind in ('caption-box', 'caption-rotated', 'caption-stack') else 5
            # A rule is thin: darker than the pixels 3 px to both sides across it. Dark fills are not rules.
            block = rendered[max(0, y0 + inset - 3):y1 - inset + 3, max(0, x0 + inset - 3):x1 - inset + 3]
            core = block[3:-3, 3:-3]
            vertical = (core < 200) & (block[3:-3, :-6] - core > 40) & (block[3:-3, 6:] - core > 40)
            horizontal = (core < 200) & (block[:-6, 3:-3] - core > 40) & (block[6:, 3:-3] - core > 40)
            # Text drawn across a rule interrupts it, so count the rule's pixels along the line, not one unbroken run.
            if core.size and (horizontal.sum(axis=1).max() >= max(40, 0.6 * core.shape[1])
                              or vertical.sum(axis=0).max() >= max(40, 0.6 * core.shape[0])):
                issues.append('ruled')
            if caption.get('fallbackReason') == 'readable-margin':
                issues.append('margin')
            if kind in ('caption-box', 'caption-rotated', 'caption-stack', 'caption-glass', 'caption-backing') or caption['background'].startswith('#FF'):
                patch = source[y0:y1, x0:x1].astype(np.int32)
                if patch.size:
                    gradient = np.zeros_like(patch, dtype=bool)
                    gradient[:-3, :-3] = (abs(patch[:-3, :-3] - patch[3:, :-3]) + abs(patch[:-3, :-3] - patch[:-3, 3:])) > 24
                    detailed = gradient | (patch < 90)
                    if caption['regionId'] in regions:
                        rx, ry, rw, rh = regions[caption['regionId']]
                        detailed[max(0, ry - y0):max(0, ry + rh - y0), max(0, rx - x0):max(0, rx + rw - x0)] = False
                    totals['art'] += int(detailed.sum())
            for issue in issues:
                totals[issue] += 1
            if issues:
                flagged.append((view, caption['regionId'], kind, caption['fontSize'], caption['bounds'], ','.join(issues),
                                (caption['text'] or '').replace('\n', '/')[:40]))
    return totals, treatments, flagged


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    if sys.argv[1:] == ['--self-check']:
        check_off_page()
        print('off-page placement self-check PASS')
        sys.exit(0)
    for folder in sys.argv[1:]:
        totals, treatments, flagged = summarize(folder)
        print(folder, json.dumps(totals), json.dumps(treatments))
        for row in flagged:
            print('  ', *row)
