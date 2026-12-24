"""Model-free recognition geometry and protocol checks; optional private saved-pixel root."""
import argparse
from copy import deepcopy
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from threading import Event

import cv2
import numpy as np

import worker


KEYS = ('x', 'y', 'width', 'height')


def check_cover(image, region, parts, margin=2):
    x, y, width, height = (region[key] for key in KEYS)
    owners = np.zeros((height, width), np.uint8)
    for crop, (left, top, w, h) in parts:
        assert x <= left < left+w <= x+width and y <= top < top+h <= y+height
        owners[top-y:top-y+h, left-x:left-x+w] += 1
        pad_left = min(margin, x) if left == x else 0
        pad_top = min(margin, y) if top == y else 0
        assert np.array_equal(crop[pad_top:pad_top+h, pad_left:pad_left+w], image[top:top+h, left:left+w])
    assert np.all(owners == 1), 'Recognition must retain every source pixel exactly once inside the owner.'


def check_horizontal_lines():
    """A paragraph of long horizontal lines is read line by line, slanted or not; nothing of it is left out."""
    def paragraph(slope, lines=5, count=25, small=False):
        page = np.full((420, 700, 3), 255, np.uint8)
        for line in range(lines):
            for index in range(count):
                left, size = 60+index*20, 9 if small and line == lines-1 else 16
                top = int(110+line*30+left*slope)
                page[top:top+size, left:left+size] = 0
        ys, xs = np.nonzero(page[:, :, 0] == 0)
        return page, dict(x=int(xs.min()), y=int(ys.min()), width=int(np.ptp(xs))+1, height=int(np.ptp(ys))+1, vertical=False)

    for slope, small in ((0, False), (-.0875, False), (.0875, False), (0, True)):
        page, region = paragraph(slope, small=small)
        parts = worker.reading_parts(page, region)
        assert len(parts) in (15, 20), (slope, small, [box for _, box in parts])
        inked = sum(int(np.count_nonzero(crop[:, :, 0] < 128)) for crop, _ in parts)
        assert abs(inked-np.count_nonzero(page[:, :, 0] < 128)) <= .06*inked, (slope, small, inked)
        for _, (left, top, width, height) in parts:
            assert (region['x'] <= left and region['y'] <= top and left+width <= region['x']+region['width']
                    and top+height <= region['y']+region['height'] and min(width, height) > 0)
    # The tail of the paragraph above, cut by the box, is not a line of this one.
    page, region = paragraph(0)
    page[80:96, 60:300:20] = 0
    page[80:96, 61:300:20] = 0
    region.update(y=91, height=region['height']+region['y']-91)
    for index in range(12):
        page[80:96, 60+index*20:76+index*20] = 0
    assert len(worker.reading_parts(page, region)) == 20
    # One long line keeps its context, and so does a title whose ruby alone would pass for a paragraph.
    page, region = paragraph(0, lines=1); region.update(y=region['y']-12, height=40)
    assert len(worker.reading_parts(page, region)) == 1
    title = np.full((80, 500, 3), 255, np.uint8)
    for index in range(12):
        title[34:70, 19+index*38:55+index*38] = 0
        title[38:66, 23+index*38:51+index*38] = 255
        title[6:16, 22+index*38:32+index*38] = title[6:16, 36+index*38:46+index*38] = 0
        title[20:30, 22+index*38:32+index*38] = title[20:30, 36+index*38:46+index*38] = 0
    assert len(worker.reading_parts(title, dict(x=18, y=4, width=456, height=68, vertical=False))) == 1
    # Lines the encoder still resolves are read together: the reader needs their context.
    page, region = paragraph(0, count=11)
    assert len(worker.reading_parts(page, region)) == 1


def check_geometry():
    check_horizontal_lines()
    image = np.full((260, 360, 3), 255, np.uint8)
    for left in range(20, 340, 40):
        for top in range(20, 240, 24):
            image[top:top+20, left:left+20] = 0
            image[top:top+6, left+22:left+28] = 0  # Ruby stays beside its base column.
    region = dict(x=18, y=18, width=312, height=220, vertical=True)
    before = image.copy(), deepcopy(region)
    parts = worker.reading_parts(image, region)
    assert len(parts) == 8, [box for _, box in parts]
    assert [b[0] for _, b in parts] == sorted((b[0] for _, b in parts), reverse=True)
    check_cover(image, region, parts, margin=8)
    for _, (left, top, width, height) in parts:
        # No glyph or ruby component crosses a seam.
        assert not np.any(image[top:top+height, left] < 220)
    assert np.array_equal(image, before[0]) and region == before[1]
    assert len(worker.recognition_parts(image, region)) == 1, 'Visual/membership geometry stays unchanged.'
    # A component spanning a proposed column gap prevents that recognition split.
    image[25:28, 35:65] = 0
    assert len(worker.reading_parts(image, region)) == 1
    # Transform crops and dark backgrounds keep the existing preparation path.
    dark = np.zeros((260, 360, 3), np.uint8)
    assert len(worker.reading_parts(dark, region)) == 1
    # Disconnected strokes of one glyph (二) do not authorize a cut inside that glyph.
    column = np.full((290, 80, 3), 255, np.uint8)
    for top in (10, 40, 70, 100, 170, 200, 230):
        column[top:top+25, 20:46] = 0
    column[130:135, 20:46] = 0
    column[148:152, 20:46] = 0
    parts = worker.reading_parts(column, dict(x=18, y=8, width=30, height=250, vertical=True))
    assert all(not 130 < box[1] < 152 for _, box in parts)
    # Narrow paragraphs can still crush character height below 12 pixels at the encoder.
    for rows, expected in ((12, 1), (24, 3)):
        paragraph = np.full((rows*24+4, 110, 3), 255, np.uint8)
        for left in (4, 40, 76):
            for top in range(2, rows*24, 24):
                paragraph[top:top+20, left:left+20] = 0
                paragraph[top:top+6, left+22:left+27] = 0
        region = dict(x=0, y=0, width=110, height=len(paragraph), vertical=True)
        parts = worker.reading_parts(paragraph, region)
        assert len(parts) == expected, (rows, [box for _, box in parts])
        check_cover(paragraph, region, parts, margin=8)
        for _, (left, top, width, height) in parts:
            assert left == 0 or np.all(paragraph[:, left] == 255), 'Keep ruby with its column.'
    # Two paragraphs stacked in one box, the lower one a column to the left: read the upper, then the lower. No strip
    # runs through both, whether a paragraph is read whole (12 rows) or in column strips (24 rows).
    for rows, expected in ((12, 1), (24, 3)):
        tall, gap = rows*24, 30
        stacked = np.full((tall*2+gap+4, 146, 3), 255, np.uint8)
        for start, lefts in ((2, (40, 76, 112)), (2+tall+gap, (4, 40, 76))):
            for left in lefts:
                for top in range(start, start+tall, 24):
                    stacked[top:top+20, left:left+20] = 0
                    stacked[top:top+6, left+22:left+27] = 0
        region = dict(x=0, y=0, width=146, height=len(stacked), vertical=True)
        parts = worker.reading_parts(stacked, region)
        boxes = [box for _, box in parts]
        assert len(boxes) == expected*2, (rows, boxes)
        check_cover(stacked, region, parts, margin=8)
        upper, lower = boxes[:expected], boxes[expected:]
        seam = upper[0][1]+upper[0][3]
        assert tall-4 < seam < tall+gap+2 and all(box[1] == 0 and box[1]+box[3] == seam for box in upper), (rows, boxes)
        assert all(box[1] == seam and box[1]+box[3] == len(stacked) for box in lower), (rows, boxes)
        for group in (upper, lower):
            assert [box[0] for box in group] == sorted((box[0] for box in group), reverse=True), (rows, boxes)
    print('PASS: ordered columns retain ruby and every source pixel; uncertain seams abstain; source geometry unchanged; '
          'stacked paragraphs are read one after the other.')


def check_batching():
    image = np.full((100, 400, 3), 255, np.uint8)
    regions = [dict(x=10+i*100, y=10, width=30, height=70, vertical=True) for i in range(3)]
    detector = SimpleNamespace(detect=lambda _: deepcopy(regions))
    events, calls = [], []

    def parts(_image, region):
        return [(np.full((3, 3, 3), i, np.uint8), None) for i in range(70)]

    def recognize(crops):
        calls.append(len(crops))
        assert len(crops) <= 64
        return [str(int(crop[0, 0, 0]))+'|' for crop in crops]

    with patch.object(worker, 'visual_regions', side_effect=lambda _image, rows, **_: rows), \
            patch.object(worker, 'split_chart_regions', side_effect=lambda _image, rows: rows), \
            patch.object(worker, 'annotate_source_evidence', side_effect=lambda _image, rows: rows), \
            patch.object(worker, 'classify_patch_need'), \
            patch.object(worker, 'reading_parts', side_effect=parts), \
            patch.object(worker, 'prepare_recognition_images', side_effect=lambda crops: crops):
        recognizer = SimpleNamespace(recognize=recognize)
        result = worker.process_image(image, 'ja', None, detector, lambda: recognizer, True, events.append)
        expected = ''.join(str(i)+'|' for i in range(70))
        assert calls == [64, 64, 64, 18], calls
        assert all(region['text'] == expected for region in result['regions'])
        detected = next(e['detected'] for e in events if 'detected' in e)
        assert [tuple(r[k] for k in KEYS) for r in detected] == [tuple(r[k] for k in KEYS) for r in regions]
        assert [r['index'] for e in events for r in e.get('recognized', [])] == [0, 1, 2]
        for bad in (lambda crops: ['x'], lambda crops: [None]*len(crops)):
            recognizer.recognize = bad
            try:
                worker.process_image(image, 'ja', None, detector, lambda: recognizer)
            except ValueError:
                pass
            else:
                raise AssertionError('Invalid result count/type accepted')
        recognizer.recognize = lambda crops: ['']*len(crops)
        result = worker.process_image(image, 'ja', None, detector, lambda: recognizer)
        assert all(not r.get('text') for r in result['regions'])
        stop = Event()
        def cancel(crops):
            stop.set()
            return ['x']*len(crops)
        recognizer.recognize = cancel
        try:
            worker.process_image(image, 'ja', None, detector, lambda: recognizer, stop=stop)
        except worker.Cancelled:
            pass
        else:
            raise AssertionError('Cancellation ignored between crop batches')
    print('PASS: 210 crops batch as 64/64/64/18, join in order, preserve progressive geometry, reject invalid/partial reads.')


def check_saved(root):
    cases = [
        ('three columns', 'out-v23a/sen-fix/trial-07/view-05', (1466, 1278, 99, 268), 1),
        ('outlined long column', 'out-v23a/sen-fix/trial-17/view-09', (1489, 321, 82, 552), 2),
    ]
    for name, relative, bounds, count in cases:
        image = cv2.imread(str(root / relative)+'.captured-view.png')
        assert image is not None, relative
        region = dict(zip(KEYS, bounds), vertical=True)
        original = deepcopy(region)
        parts = worker.reading_parts(image, region)
        assert len(parts) == count, (name, [b for _, b in parts])
        check_cover(image, region, parts)
        assert region == original
        if count > 1:
            cut = parts[1][1][1]
            x, y, width, height = bounds
            gray = cv2.cvtColor(image[y:y+height, x:x+width], cv2.COLOR_BGR2GRAY)
            threshold, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY+cv2.THRESH_OTSU)
            assert np.all(gray[cut-y] > threshold), 'A cut must not cross base or ruby ink.'
            assert parts[0][1][1] < parts[1][1][1]
        print(f'PASS: {name}: {[box for _, box in parts]}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', nargs='?', type=Path)
    args = parser.parse_args()
    check_geometry()
    check_batching()
    if args.root:
        check_saved(args.root)
