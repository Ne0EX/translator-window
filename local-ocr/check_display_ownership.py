"""Private saved-pixel display regressions; no models or copied capture assets."""
import argparse
from pathlib import Path

import cv2
import numpy as np

import worker


KEYS = ('x', 'y', 'width', 'height')
# Reconstructed envelopes, not raw detector output. Coordinates come from debug-sen.md,
# except 180's full announcement envelope, inspected in the captured view.
CASES = [
    (75, 2, (1820, 1764, 502, 149), [(2046, 1816, 9, 14), (1870, 1910, 5, 3)]),
    (78, 5, (1466, 1278, 100, 270), [(1540, 1461, 7, 36), (1537, 1447, 3, 2), (1504, 1521, 2, 2)]),
    (144, 11, (1730, 1871, 510, 65), [(2026, 1895, 16, 13), (2107, 1895, 18, 22),
                                    (1775, 1902, 6, 8), (1911, 1913, 7, 6)]),
    (144, 11, (2057, 1871, 183, 61), [(2107, 1895, 18, 22)]),
    (168, 11, (1402, 1812, 243, 53), [(1623, 1836, 6, 9)]),
    (180, 11, (1665, 1988, 440, 58), [(1706, 1999, 12, 6), (1815, 2015, 11, 6)]),
    (190, 9, (1489, 335, 82, 538), [(1553, 367, 15, 11), (1531, 480, 2, 2)]),
]


def run(root):
    failures = []
    for trial, view, parent, scraps in CASES:
        folder = root / ('out-v22n/sen-dev' if trial <= 138 else 'out-v22t/sen-dev3')
        path = folder / f'trial-{trial if trial <= 138 else trial-138:02}' / f'view-{view:02}.captured-view.png'
        source = cv2.imread(str(path))
        assert source is not None, path
        blocks = worker.visual_regions(source, [dict(zip(KEYS, parent))])
        actual = [tuple(b[k] for k in KEYS) for b in blocks]
        x, y, w, h = parent
        ink = source[y:y+h, x:x+w].min(axis=2) < 220
        owners = np.zeros((h, w), np.uint8)
        for bx, by, bw, bh in actual:
            left, top = max(x, bx)-x, max(y, by)-y
            right, bottom = min(x+w, bx+bw)-x, min(y+h, by+bh)-y
            if left < right and top < bottom:
                owners[top:bottom, left:right] += 1
        missing = int(np.count_nonzero(ink & (owners == 0)))
        duplicate = int(np.count_nonzero(ink & (owners > 1)))
        ok = actual == [parent] and not missing and not duplicate and not set(scraps).intersection(actual)
        print(f'{"PASS" if ok else "FAIL"}: Sen {trial}/{view:02} parent={parent} boxes={actual} '
              f'unownedInk={missing} duplicateInk={duplicate}')
        if not ok:
            failures.append((trial, parent))
    assert not failures, failures
    print('Geometry only: complete reconstructed parents retained; OCR, Thai and detector-parent recovery unverified.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    run(parser.parse_args().root)
