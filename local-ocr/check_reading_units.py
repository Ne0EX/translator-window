"""Pending D regressions: saved pixels and fake recognition, without models.

These are minimum inventory gates, not the full component/transform acceptance test.
Keep failures visible until complete reading-unit extraction is implemented.
"""
import argparse
from copy import deepcopy
from pathlib import Path

import cv2

import worker


KEYS = ('x', 'y', 'width', 'height')
CASES = [
    ('framed paragraph', 29, 4,
     [(1666, 1214, 57, 143), (1699, 1214, 58, 167), (1732, 1214, 57, 143)], [4]),
    ('upper slanted paragraph', 96, 11,
     [(1615, 1188, 380, 86), (1453, 1199, 172, 86)], [3]),
    ('lower slanted paragraphs', 96, 11,
     [(1481, 1483, 232, 69), (1479, 1543, 631, 265), (1491, 1570, 479, 264)], [2, 7, 1]),
    ('profile header/body', 14, 1, [(1400, 998, 64, 352)], None),
]


def run(root):
    failures = []
    for name, trial, view, inputs, expected in CASES:
        source = cv2.imread(str(root / f'out-v22n/sen-dev/trial-{trial:02}/view-{view:02}.captured-view.png'))
        assert source is not None, (trial, view)

        class Detector:
            def detect(self, image, **options):
                return [dict(zip(KEYS, box)) for box in inputs]

        class Recognizer:
            def recognize(self, crops):
                assert 0 < len(crops) <= 64
                return [f'line-{i}' for i in range(len(crops))]

        events = []
        result = worker.process_image(source, 'ja', None, Detector(), Recognizer, True,
                                      lambda event: events.append(deepcopy(event)))
        counts = [len(worker.recognition_parts(source, region)) for region in result['regions']]
        passed = counts == expected if expected is not None else len(counts) == 1 and counts[0] > 1
        print(f'{"PASS" if passed else "FAIL"} Sen {trial}/{view:02} {name}: '
              f'crops per owner {counts}; required {expected or "one owner with header and body crops"}')
        if not passed:
            failures.append(name)
    print('Geometry/fake-recognition only. Component ownership, inverse transforms, polarity, ruby, '
          'batching, OCR and Thai remain separate acceptance obligations.')
    assert not failures, failures


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    run(parser.parse_args().root)
