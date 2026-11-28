"""Private saved-pixel ownership checks; fake OCR, no models or copied capture assets."""
import argparse
import json
from copy import deepcopy
from pathlib import Path

import cv2
import numpy as np

import worker


KEYS = ('x', 'y', 'width', 'height')
CASES = [
    (8, 7, [(2179, 604, 59, 102), (2196, 489, 55, 201)],
     [(2233, 489, 18, 97), (2185, 611, 53, 99)]),
    (100, 3, [(1518, 459, 221, 270), (1522, 465, 217, 260)],
     [(1611, 465, 129, 114), (1522, 582, 85, 143)]),
]


def boxes(regions):
    return [tuple(region[key] for key in KEYS) for region in regions]


def run(root):
    for trial, view, inputs, expected in CASES:
        path = root / f'out-v22n/sen-dev/trial-{trial:02}/view-{view:02}.captured-view.png'
        source = cv2.imread(str(path))
        assert source is not None, path
        detections = [dict(zip(KEYS, box)) for box in inputs]
        before = worker.visual_regions(source, detections)
        after = worker.reconcile_lettering_owners(source, before)
        assert boxes(after) == expected, boxes(after)
        assert [r['passageOrder'] for r in after] == [0, 1]
        assert {r['passageCount'] for r in after} == {2}
        assert len({r['passageId'] for r in after}) == 1
        worker.validate_passages(after)
        assert boxes(worker.reconcile_lettering_owners(source, after)) == expected
        # Annotated lettering rectangles exclude the observed balloon/narration rules.
        # Include full connected components, so clipped boundary strokes cannot silently pass.
        x, y, w, h = after[0]['sourceEvidenceBounds']
        ink = np.uint8(source[y:y+h, x:x+w].min(axis=2) < 220)
        _, labels = cv2.connectedComponents(ink)
        annotation = np.zeros_like(ink, dtype=bool)
        coverage = np.zeros_like(ink)
        old_coverage = np.zeros_like(ink)
        for bx, by, bw, bh in expected:
            ids = np.unique(labels[by-y:by-y+bh, bx-x:bx-x+bw])
            annotation |= np.isin(labels, ids[ids != 0])
        for regions, counts in ((before, old_coverage), (after, coverage)):
            for bx, by, bw, bh in boxes(regions):
                counts[by-y:by-y+bh, bx-x:bx-x+bw] += 1
        missing = int(np.count_nonzero(annotation & (coverage == 0)))
        duplicate = int(np.count_nonzero(annotation & (coverage > 1)))
        assert missing == duplicate == 0, (missing, duplicate)

        class Detector:
            def detect(self, image, **options):
                return deepcopy(detections)

        class Recognizer:
            def __init__(self):
                self.count = 0

            def recognize(self, crops):
                assert len(crops) <= 64
                result = [f'line-{self.count+i}' for i in range(len(crops))]
                self.count += len(crops)
                return result

        events = []
        recognizer = Recognizer()
        final = worker.process_image(source, 'ja', None, Detector(), lambda: recognizer,
                                     True, lambda event: events.append(deepcopy(event)))
        assert boxes(events[0]['detected']) == boxes(final['regions']) == expected
        recognized = [r for event in events[1:] for r in event['recognized']]
        assert [r['index'] for r in recognized] == [0, 1]
        assert [r['text'] for r in recognized] == [r['text'] for r in final['regions']]
        legacy_recognizer = Recognizer()
        legacy = worker.process_image(source, 'ja', None, Detector(), lambda: legacy_recognizer)
        assert legacy == final
        # The former cached tight crop must neither replace geometry nor supply stale text.
        known = [dict(before[-1], text='stale')]
        fresh_recognizer = Recognizer()
        fresh = worker.process_image(source, 'ja', known, Detector(), lambda: fresh_recognizer)
        assert boxes(fresh['regions']) == expected
        assert all(r['text'] != 'stale' for r in fresh['regions'])
        # Same association/text, intersecting boxes and distinct physical lettering are insufficient.
        disjoint = [dict(r, text='repeated', sourceAssociationId='same') for r in after]
        assert len(worker.reconcile_lettering_owners(source, disjoint)) == 2
        unrelated = deepcopy(before)
        for r in unrelated:
            r['containerCompleteness'] = 'Unknown'
        assert worker.reconcile_lettering_owners(source, unrelated) == unrelated
        print(f'PASS Sen {trial}/{view:02}: owners {len(before)} -> {len(after)}; '
              f'unowned glyph pixels {np.count_nonzero(annotation & (old_coverage == 0))} -> {missing}; '
              f'duplicate glyph pixels {np.count_nonzero(annotation & (old_coverage > 1))} -> {duplicate}; '
              'ordered passage, cache invalidation and detected/progressive/final inventories agree.')
        if trial == 100:
            # Fresh detector retains a broad frame-touching envelope beside the two children.
            children = [r for r in worker.visual_regions(source, [dict(zip(KEYS, inputs[1]), vertical=True)])
                        if r.get('passageId')]
            broad = dict(zip(KEYS, inputs[0]), vertical=True,
                         sourceEvidenceBounds=[1076, 17, 1105, 1154], containerCompleteness='Unknown')
            fresh = [broad] + children
            assert worker.reconcile_lettering_owners(source, fresh) == children
            # Removing a child or adding independent interior ink must preserve the envelope.
            assert worker.reconcile_lettering_owners(source, fresh[:2]) == fresh[:2]
            extra = source.copy()
            extra[590:596, 1640:1646] = 0
            assert worker.reconcile_lettering_owners(extra, fresh) == fresh
            assert worker.reconcile_lettering_owners(source, children) == children
            print('PASS Sen 100 fresh envelope: distinct paper evidence, complete unique child ink; '
                  'missing child and additional lettering abstain.')
    for name, trial, view in [('ty', 4, 3), ('ty', 6, 5), ('ty', 17, 16), ('ty', 19, 18), ('kj', 10, 9)]:
        path = root / f'out-v22n/{name}/trial-{trial:02}/view-{view:02}'
        saved = json.loads(path.with_suffix('.json').read_text(encoding='utf-8-sig'))
        source = cv2.imread(str(path.with_suffix('.captured-view.png')))
        assert source is not None, path
        inputs = saved['detectedRegions'] or [r['bounds'] for r in saved['regions']]
        assert inputs, path
        before = worker.visual_regions(source, [dict(zip(KEYS, box)) for box in inputs])
        assert worker.reconcile_lettering_owners(source, before) == before, (name, trial)
        print(f'PASS {name} {trial}/{view:02}: {len(before)} visual owners and all passage evidence unchanged '
              f'({"detected" if saved["detectedRegions"] else "final saved"} input bounds).')
    print('Geometry and fake recognition only; fresh OCR, cleaning and Thai require coordinator inference.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    run(parser.parse_args().root)
