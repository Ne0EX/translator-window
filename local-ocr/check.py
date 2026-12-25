"""Check detector protocol with sockets blocked and a user-supplied local test page."""
import argparse
import base64
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import threading


def check_device_selection():
    import types
    from unittest.mock import patch
    import worker

    class Session:
        def __init__(self, providers): self.providers = providers

    class Runtime:
        def __init__(self, fail_cuda=False): self.calls, self.fail_cuda = [], fail_cuda
        def get_available_providers(self): return ["CUDAExecutionProvider", "CPUExecutionProvider"]
        def SessionOptions(self): return types.SimpleNamespace()
        def InferenceSession(self, model, options, providers):
            self.calls.append(providers)
            if self.fail_cuda and providers[0] != "CPUExecutionProvider": raise RuntimeError("simulated CUDA OOM")
            return Session(providers)

    cpu = Runtime()
    Session.get_inputs = lambda self: [types.SimpleNamespace(name="image")]
    with tempfile.NamedTemporaryFile() as model, patch.object(worker, "ort", cpu),             patch.dict(worker.os.environ, {"LOCAL_OCR_DETECTOR_DEVICE": "cpu"}, clear=True):
        worker.Detector(model.name)
    assert cpu.calls == [["CPUExecutionProvider"]], cpu.calls
    auto = Runtime()
    with tempfile.NamedTemporaryFile() as model, patch.object(worker, "ort", auto),             patch.dict(worker.os.environ, {}, clear=True), patch.object(worker, "load_cuda_dlls", lambda: True):
        assert worker.Detector(model.name).device == "cuda"
    assert auto.calls[0][0][0] == "CUDAExecutionProvider", auto.calls

    # A CUDA run failure (for example out of memory) retries that graph on CPU and keeps the CPU session.
    class Failing:
        def get_providers(self): return ["CUDAExecutionProvider", "CPUExecutionProvider"]
        def get_inputs(self): return [types.SimpleNamespace(name="image")]
        def run(self, *args): raise RuntimeError("simulated CUDA OOM")
    class Cpu(Failing):
        def get_providers(self): return ["CPUExecutionProvider"]
        def run(self, outputs, feed): return ["cpu"]
    detector = worker.Detector.__new__(worker.Detector)
    detector.line_session, detector.full_model_path, detector.options = Failing(), "full", None
    with patch.object(worker.ort, "InferenceSession", lambda *args, **kwargs: Cpu()):
        assert detector._run("line_session", ["seg"], None) == ["cpu"] and isinstance(detector.line_session, Cpu)

    cuda = Runtime(fail_cuda=True)
    with patch.object(worker, "load_cuda_dlls", lambda: True):
        session = worker.create_session(cuda, "model", None, "cuda")
    with patch.object(worker, "load_cuda_dlls", lambda: False):
        assert worker.create_session(Runtime(fail_cuda=True), "model", None, "cuda").providers == ["CPUExecutionProvider"]
    assert len(cuda.calls) == 2 and cuda.calls[1] == ["CPUExecutionProvider"], cuda.calls
    assert session.providers == ["CPUExecutionProvider"]
    print("PASS: detector prefers CUDA, honours LOCAL_OCR_DETECTOR_DEVICE=cpu, and retries CPU after CUDA creation or run fails.")


def check_wide_detection():
    from types import SimpleNamespace
    from unittest.mock import patch
    import cv2
    import numpy as np
    import worker

    calls = []

    def infer(_outputs, inputs):
        canvas = inputs['image'][0].transpose(1, 2, 0)
        marker = np.uint8((canvas[:, :, 0] > .8) & (canvas[:, :, 1] < .2))
        _, _, stats, _ = cv2.connectedComponentsWithStats(marker)
        # A simulated detector cannot see a text block smaller than nine model pixels.
        boxes = [[x+w/2, y+h/2, w, h, .9, 1] for x, y, w, h, _ in stats[1:] if min(w, h) >= 9]
        calls.append(len(boxes))
        return [np.asarray(boxes, np.float32).reshape(1, -1, 6)]

    detector = worker.Detector.__new__(worker.Detector)
    detector.input_name = 'image'
    detector.session = SimpleNamespace(run=infer)
    image = np.full((2088, 3840, 3), 255, np.uint8)
    expected = [(1600, 1100, 1000, 80), (2555, 613, 30, 56), (1910, 100, 30, 60),
                (1970, 100, 30, 60), (2040, 300, 30, 60), (3810, 500, 30, 60)]
    for x, y, width, height in expected:
        image[y:y+height, x:x+width] = (0, 0, 255)
    original = image.copy()
    with patch.object(detector, 'refine_regions', side_effect=lambda _, regions, **kw: regions) as refine, \
            patch.object(worker, 'outlined_regions', return_value=[]), \
            patch.object(worker, 'narrow_container_regions', return_value=[]):
        regions = detector.detect(image)
        assert len(regions) == len(expected), regions
        for box in expected:
            matches = [region for region in regions if worker.overlap(box,
                [region[key] for key in ('x', 'y', 'width', 'height')]) >= box[2]*box[3]*.8]
            assert len(matches) == 1 and matches[0]['width']*matches[0]['height'] <= box[2]*box[3]*1.4, (box, matches)
        assert len(calls) == 3 and calls[0] == 1 and refine.call_count == 1, calls
        assert np.array_equal(image, original)
        json.dumps(regions)
        calls.clear()
        detector.detect(image[:, :2048])
        assert len(calls) == 1, 'Ordinary captures must keep one full-view detection pass.'
        calls.clear()
        detector.detect(np.pad(image, ((0, 0), (0, 256), (0, 0)), constant_values=255))
        assert len(calls) == 3, 'A slightly wider image must not create near-duplicate edge strips.'
        calls.clear()
        try:
            detector.detect(np.zeros((3, 50, 3), np.uint8))
        except ValueError:
            pass
        else:
            raise AssertionError('Invalid dimensions reached inference.')
        assert calls == []
        existing = dict(x=80, y=20, width=200, height=100, vertical=False)
        partial = dict(x=250, y=30, width=40, height=60, vertical=True)
        duplicate = dict(existing, x=82, width=198)
        with patch.object(detector, '_detect_regions', side_effect=[[existing], [partial, duplicate], []]):
            assert detector.detect(image) == [existing, dict(partial, stripOnly=True)], 'Partial overlap is not proof that a new text block was detected already.'
        existing = dict(x=100, y=20, width=100, height=100, vertical=True)
        lettering = np.full((160, 3000, 3), 255, np.uint8)
        lettering[40:90, 165:175] = 0
        for left in (140, 135, 125):  # 60%, 65% and 75% smaller-box overlap, identical lettering.
            shifted = dict(existing, x=left)
            with patch.object(detector, '_detect_regions', side_effect=[[existing], [shifted], []]):
                assert detector.detect(lettering) == [existing], 'Padding differences must not duplicate lettering.'
        shifted = dict(existing, x=140)
        with patch.object(detector, '_detect_regions', side_effect=[[existing], [shifted], []]):
            assert detector.detect(255-lettering) == [existing], 'Light lettering uses the same agreement test.'
        lettering[40:90, 220:230] = 0
        with patch.object(detector, '_detect_regions', side_effect=[[existing], [shifted], []]):
            assert detector.detect(lettering) == [existing, dict(shifted, stripOnly=True)], 'A strip with new lettering must survive.'

        full = dict(x=120, y=110, width=40, height=20, vertical=False)
        toolbar = dict(x=3200, y=110, width=40, height=20, vertical=False)
        balloon = dict(x=1500, y=700, width=32, height=56, vertical=True)
        # A page-sized scope gets one pass over its columns (strip resolution) instead of frame + strips.
        with patch.object(detector, '_detect_regions', side_effect=[[dict(balloon, x=balloon['x']-872)]]) as single:
            scoped = detector.detect(image, reading_scope=[(1000, 300, 1600, 1600)])
            assert scoped == [balloon] and single.call_count == 1, scoped
            assert single.call_args[0][0].shape[1] == 2728 - 872, 'The pass must cover the padded scope columns only'
        assert worker.scope_span([(1000, 300, 1600, 1600)], 3840, 2088) == (872, 2728)
        assert worker.scope_span([(100, 0, 3000, 900)], 3840, 2088) is None, 'A wider scope keeps the strip passes'
        with patch.object(detector, '_detect_regions', side_effect=[[full], [balloon], [dict(toolbar, x=toolbar['x']-1792)]]):
            scoped = detector.detect(image, reading_scope=[(1000, 300, 1600, 1600), (2700, 300, 400, 400)])
            assert scoped == [full, dict(balloon, stripOnly=True)], scoped
        with patch.object(detector, '_detect_regions', side_effect=[[full], [balloon], [dict(toolbar, x=toolbar['x']-1792)]]):
            assert detector.detect(image, chrome_bands=(180, 2088)) == [full, dict(balloon, stripOnly=True)]
        assert not worker.outside_chrome((10, 180, 30, 20), (180, 2000), 2088)
        assert not worker.outside_chrome((10, 1980, 30, 20), (180, 2000), 2088)
        assert worker.outside_chrome((10, 181, 30, 20), (180, 2000), 2088)
        assert worker.inside_scope((990, 500, 30, 30), [(1000, 300, 1600, 1600)])
        assert not worker.inside_scope((979, 500, 30, 30), [(1000, 300, 1600, 1600)])
        known = [dict(toolbar, text='toolbar', stripOnly=True), dict(full, text='full', stripOnly=False)]
        retained, count = worker.reconcile_known_regions([], known, 3840, 2088, [(1000, 300, 1600, 1600)])
        assert len(retained) == count == 1 and retained[0]['text'] == 'full', retained
        retained, count = worker.reconcile_known_regions([], known, 3840, 2088)
        assert len(retained) == count == 2, retained
        retained, count = worker.reconcile_known_regions([], known, 3840, 2088, chrome_bands=(180, 2088))
        assert len(retained) == count == 1 and retained[0]['text'] == 'full', retained
        joined = [dict(x=1500, y=500, width=30, height=40, text='inside', stripOnly=True,
                       passageId='joined', passageOrder=0, passageCount=2),
                  dict(x=2700, y=500, width=30, height=40, text='outside', stripOnly=True,
                       passageId='joined', passageOrder=1, passageCount=2)]
        retained, count = worker.reconcile_known_regions([], joined, 3840, 2088, [(1000, 300, 1600, 1600)])
        assert len(retained) == count == 2 and all(region['stripOnly'] for region in retained), retained
        retained, count = worker.reconcile_known_regions([], joined, 3840, 2088, [])
        assert retained == [] and count == 0, retained
        detected_inside = {key: value for key, value in joined[0].items() if key != 'text'}
        retained, count = worker.reconcile_known_regions([detected_inside], joined[1:], 3840, 2088, [(1000, 300, 1600, 1600)])
        assert len(retained) == 2 and count == 1 and retained[1]['text'] == 'outside', retained
        chart = [dict(x=1500, y=500, width=30, height=40, stripOnly=True),
                 dict(x=2700, y=500, width=30, height=40, stripOnly=True),
                 dict(x=2700, y=600, width=30, height=40)]
        assert worker.keep_strip_regions(chart + joined, [(1000, 300, 1600, 1600)]) == [chart[0], chart[2], *joined]
        assert worker.keep_strip_regions(chart + joined, []) == [chart[2]]
        assert worker.keep_strip_regions([joined[1]], [(1000, 300, 1600, 1600)], [joined[0]]) == [joined[1]]
        # Grouping may create an off-scope chart child after initial strip admission.
        grouped = [dict(region, text=region.get('text', f'chart-{i}')) for i, region in enumerate(chart + [dict(part, y=700) for part in joined])]
        fake = SimpleNamespace(detect=lambda _image, **_options: [grouped[0]])
        with patch.object(worker, 'split_chart_regions', return_value=grouped), \
                patch.object(worker, 'visual_regions', side_effect=lambda _image, items, **_: items), \
                patch.object(worker, 'annotate_source_evidence', side_effect=lambda _image, items: items), \
                patch.object(worker, 'classify_patch_need'):
            result = worker.process_image(image, 'ja', None, fake, lambda: None,
                                          reading_scope=[(1000, 300, 1600, 1600)])
            assert [r['text'] for r in result['regions']] == ['chart-0', 'chart-2', 'inside', 'outside']
            # A divided part under a box of its own is not read twice, and its partner is a passage by itself.
            grouped[3]['y'] = 500
            texts = {r['text']: r.get('passageId') for r in worker.process_image(
                image, 'ja', None, fake, lambda: None, reading_scope=[(1000, 300, 3000, 1600)])['regions']}
            assert 'inside' not in texts and texts['outside'] is None, texts
        try:
            worker.reconcile_known_regions([], [dict(full, text='bad', stripOnly='yes')], 3840, 2088, [])
        except ValueError:
            pass
        else:
            raise AssertionError('Malformed strip provenance must be rejected.')
        for invalid in ([[-1, 0, 10, 10]], [[0, 0, 0, 10]], [[0, 0, 10, True]],
                        [[0, 0, 3841, 10]], [[0, 0, 10]], 'scope', [[0, 0, 1, 1]] * 4097):
            try:
                worker.protected_regions(invalid, 3840, 2088)
            except ValueError:
                pass
            else:
                raise AssertionError(f'Malformed scope accepted: {invalid!r}')
        assert worker.protected_regions([], 3840, 2088) == ()
        assert worker.protected_regions([[1, 2, 3, 4], [5, 6, 7, 8]], 3840, 2088) == ((1, 2, 3, 4), (5, 6, 7, 8))
    print('PASS: wide captures recover small text once, preserve full-context blocks and map overlapping strips without source changes.')
    page = np.full((2088, 3840, 3), 255, np.uint8)
    for x, y in ((1200, 400), (1500, 400), (1800, 900)):
        page[y:y+120, x:x+40] = (0, 0, 255)
    with patch.object(worker, 'outlined_regions', return_value=[]),             patch.object(worker, 'narrow_container_regions', return_value=[]):
        calls.clear()
        scoped = detector.detect(page, reading_scope=[(1000, 300, 1600, 1600)])
        assert len(calls) == 1 and len(scoped) == 3, 'Refinement must reuse the scoped page pass, not rerun blocks.'
        calls.clear()
        assert detector.refine_regions(page, scoped) == scoped and len(calls) == 1, 'Unscoped refinement still runs.'


def check_mapping_validation():
    import base64
    import cv2
    import numpy as np
    import worker

    valid = {"name": "Local\\TsuzukiOcr-" + "a" * 32, "width": 4, "height": 4,
             "stride": 16, "length": 64, "pixelFormat": "bgra32"}
    invalid = [
        {**valid, "width": True},
        {**valid, "width": 3},
        {**valid, "width": 20001},
        {**valid, "stride": 15},
        {**valid, "length": 63},
        {**valid, "pixelFormat": "rgba32"},
        {**valid, "name": "Global\\untrusted"},
    ]
    for frame in invalid:
        try:
            worker.decode_request_image({"mapping": frame})
        except ValueError:
            continue
        raise AssertionError(f"Invalid mapped frame was accepted: {frame}")
    try:
        worker.decode_request_image({"mapping": valid, "image": "also-present"})
    except ValueError:
        pass
    else:
        raise AssertionError("Ambiguous mapped and PNG request was accepted")
    legacy = np.arange(4 * 4 * 3, dtype=np.uint8).reshape(4, 4, 3)
    encoded, png = cv2.imencode(".png", legacy)
    assert encoded and np.array_equal(worker.decode_request_image(
        {"image": base64.b64encode(png).decode("ascii")}), legacy)
    print("PASS: mapped BGRA dimensions, stride, byte count, format and name are validated before open; legacy PNG remains exact.")


def check_progress_protocol():
    import numpy as np
    import worker
    from unittest.mock import patch

    for request, expected in (({}, False), ({"progress": False}, False), ({"progress": True}, True)):
        assert worker.request_progress(request) is expected
    for value in (None, 0, 1, "true", [], {}):
        try:
            worker.request_progress({"progress": value})
        except ValueError:
            continue
        raise AssertionError(f"Invalid progress value was accepted: {value!r}")

    detected = [{"x": 1 + index * 10, "y": 4, "width": 4, "height": 8,
                 "vertical": True} for index in range(18)]
    image = np.zeros((32, 192, 3), dtype=np.uint8)
    known = [{"x": 1, "y": 4, "width": 4, "height": 8, "text": "cached"}]

    class FakeDetector:
        def detect(self, _image, **_options):
            return [region.copy() for region in detected]

    class FakeRecognizer:
        def __init__(self):
            self.calls = []
            self.next = 1

        def recognize(self, crops):
            self.calls.append(len(crops))
            texts = [f"text-{index}" for index in range(self.next, self.next + len(crops))]
            self.next += len(crops)
            return texts

    progressive_recognizer = FakeRecognizer()
    events = []
    final = worker.process_image(
        image, "ja", known, FakeDetector(), lambda: progressive_recognizer, True,
        lambda event: events.append(json.loads(json.dumps(event))),
    )
    assert progressive_recognizer.calls == [8, 8, 1], progressive_recognizer.calls
    assert list(events[0]) == ["detected"] and len(events[0]["detected"]) == 18, events
    assert events[0]["detected"][0]["text"] == "cached"
    assert all(type(item["vertical"]) is bool for item in events[0]["detected"])
    assert all("text" not in item for item in events[0]["detected"][1:])
    assert [len(event["recognized"]) for event in events[1:]] == [8, 8, 1], events
    recognized = [item for event in events[1:] for item in event["recognized"]]
    assert [item["index"] for item in recognized] == list(range(1, 18)), recognized
    assert final["reused"] == 1 and [item.get("text") for item in final["regions"]] == [
        "cached", *(f"text-{index}" for index in range(1, 18)),
    ]
    assert [(item["x"], item["y"], item["width"], item["height"])
            for item in final["regions"]] == [(item["x"], item["y"], item["width"], item["height"])
                                         for item in events[0]["detected"]]

    def support_only(_image, _regions, candidates, _detector, used, *_args, **_kwargs):
        for candidate in candidates:
            candidate['styleSupport'] = {'png': 'support', 'scale': 1}
            candidate['rotationDeg'] = 12.0
        return used
    support_events = []
    with patch.object(worker, 'attach_ownership', side_effect=support_only):
        worker.process_image(image, 'ja', None, FakeDetector(), lambda: FakeRecognizer(), True,
                             support_events.append, ownership=True)
    support_items = [item for event in support_events[1:] for item in event['recognized']]
    assert support_items and all(item.get('vertical') is True and item.get('rotationDeg') == 12.0
                                 and 'styleSupport' in item and 'ownership' not in item for item in support_items), support_items

    final_recognizer = FakeRecognizer()
    legacy_events = []
    legacy = worker.process_image(
        image, "ja", known, FakeDetector(), lambda: final_recognizer, False, legacy_events.append,
    )
    assert final_recognizer.calls == [17] and not legacy_events
    assert legacy == final, (legacy, final)

    passthrough_events = []
    passthrough = worker.process_image(
        image, "en", None, FakeDetector(), lambda: (_ for _ in ()).throw(
            AssertionError("Non-Japanese request loaded the manga recognizer")), True,
        lambda event: passthrough_events.append(json.loads(json.dumps(event))),
    )
    assert len(passthrough_events) == 1 and "detected" in passthrough_events[0]
    assert passthrough['reused'] == 0
    assert [{key: item[key] for key in detected[index]} for index, item in enumerate(passthrough['regions'])] == detected
    assert all(item['textCompleteness'] == 'Complete' and item['containerCompleteness'] == 'Unknown'
               and len(item['sourceAssociationId']) == 64 for item in passthrough['regions'])
    print("PASS: progressive OCR emits ordered geometry then 8-crop indexed chunks; final-only and non-Japanese paths remain stable.")


def check_passage_evidence():
    import numpy as np
    import worker
    image = np.full((180, 220, 3), 255, np.uint8)
    complete = dict(x=40, y=40, width=30, height=60, containerCompleteness='Incomplete')
    clipped = dict(x=0, y=40, width=30, height=60)
    rows = worker.annotate_source_evidence(image, [complete, clipped])
    assert rows[0]['textCompleteness'] == 'Complete' and rows[0]['containerCompleteness'] == 'Incomplete'
    assert rows[1]['textCompleteness'] == 'Incomplete'
    moved = np.full_like(image, 255)
    original = dict(x=40, y=40, width=30, height=60)
    image[55:80, 48:60] = 0
    moved[75:100, 48:60] = 0
    a = worker.annotate_source_evidence(image, [original])[0]
    b = worker.annotate_source_evidence(moved, [{**original, 'y': 60}])[0]
    assert a['sourceAssociationId'] == b['sourceAssociationId'], 'Pure verified movement must not key source identity by coordinates'
    moved[80, 50] = 255
    c = worker.annotate_source_evidence(moved, [{**original, 'y': 60}])[0]
    assert c['sourceAssociationId'] != b['sourceAssociationId'], 'Changed source at same bounds must revise identity'
    for members in [
        [dict(x=20,y=20,width=20,height=20,passageId='x',passageOrder=0,passageCount=17)],
        [dict(passageId='x',passageOrder=0,passageCount=2)]*2,
        [dict(passageId='x',passageOrder=2,passageCount=2)],
        [dict(passageId='x',passageOrder=0,passageCount=2), dict(passageId='x',passageOrder=1,passageCount=3)],
    ]:
        try: worker.validate_passages(members)
        except ValueError: pass
        else: raise AssertionError('Invalid passage contract was accepted')
    native = {**complete, 'membershipEvidence': 'NativeParagraph', 'membershipConfidence': 'Confirmed'}
    assert worker.passage_metadata(native)['membershipEvidence'] == 'NativeParagraph', 'Native known-region metadata must roundtrip'
    lettering = {**complete, 'membershipEvidence': 'SharedLettering', 'membershipConfidence': 'Confirmed'}
    assert worker.passage_metadata(lettering)['membershipEvidence'] == 'SharedLettering', 'Measured title grouping must survive known-region reuse'
    shifted, _ = worker.reconcile_known_regions(
        [{"x": 20, "y": 20, "width": 30, "height": 40, "text": "new", "sourceEvidenceBounds": [20, 20, 30, 40]}],
        [{"x": 14, "y": 16, "width": 30, "height": 40, "text": "cached"}], 100, 100)
    assert shifted[0]['sourceEvidenceBounds'] == [14, 16, 36, 44], 'A known box inside its guard must stay inside its evidence'
    worker.validate_passages(shifted)
    # After a scroll, a reused member must take this frame's passage id, or its fresh partner is orphaned.
    fresh = [{"x": 20, "y": 20, "width": 30, "height": 40, "passageId": "joined:20:20", "passageOrder": 0, "passageCount": 2},
             {"x": 20, "y": 70, "width": 30, "height": 20, "passageId": "joined:20:20", "passageOrder": 1, "passageCount": 2}]
    scrolled, _ = worker.reconcile_known_regions(fresh, [{"x": 18, "y": 18, "width": 32, "height": 42, "text": "cached",
        "passageId": "joined:20:420", "passageOrder": 0, "passageCount": 2}], 100, 100)
    assert {region['passageId'] for region in scrolled} == {"joined:20:20"}, 'Reused passage member kept a stale id'
    worker.validate_passages(scrolled)
    try: worker.passage_metadata({**complete, 'sourceEvidenceBounds': [10, 10, 10, 10]})
    except ValueError: pass
    else: raise AssertionError('Support bounds excluding lettering were accepted')
    print('PASS: separate text/container completeness, coordinate-independent source evidence, native metadata and bounded ordered passage validation.')


def check_chart_split():
    import cv2
    import numpy as np
    import worker

    image = np.full((400, 600, 3), 255, np.uint8)
    cv2.line(image, (100, 100), (400, 100), (0, 0, 0), 2)
    for center in (150, 250, 350):
        cv2.line(image, (center, 100), (center, 122), (0, 0, 0), 2)
        for index, top in enumerate(range(130, 230, 8)):
            left = center - 8 if index % 2 == 0 else center
            cv2.rectangle(image, (left, top), (left + 8, top + 6), (0, 0, 0), -1)
    before = image.copy()
    chart = {"x": 125, "y": 125, "width": 250, "height": 120, "vertical": False}
    dialogue = {"x": 460, "y": 100, "width": 50, "height": 100, "vertical": True}
    output = worker.split_chart_regions(image, [chart, dialogue])
    assert len(output) == 4 and output[-1] == dialogue, output
    assert all(item["vertical"] and 20 <= item["width"] <= 25 and item["height"] >= 100
               for item in output[:3]), output
    assert [item["x"] for item in output[:3]] == sorted(item["x"] for item in output[:3])
    assert np.array_equal(image, before), "Chart refinement modified source pixels"
    assert worker.split_chart_regions(image, [dialogue]) == [dialogue]
    # Stepped narration: a text column with no connector inside the same region must not be dropped by a partial split.
    stepped = image.copy()
    for index, top in enumerate(range(150, 250, 8)):
        cv2.rectangle(stepped, (420 + (index % 2) * 8, top), (428 + (index % 2) * 8, top + 6), (0, 0, 0), -1)
    wide = {"x": 125, "y": 125, "width": 330, "height": 130, "vertical": True}
    assert worker.split_chart_regions(stepped, [wide]) == [wide], worker.split_chart_regions(stepped, [wide])
    # A label hanging from the label above it (no shared bar) stays a label instead of blocking the whole split.
    family = np.full((500, 600, 3), 255, np.uint8)
    cv2.line(family, (100, 100), (500, 100), (0, 0, 0), 2)
    for center, top_y, stem in [(150, 130, 100), (250, 130, 100), (350, 130, 100), (450, 130, 100), (150, 300, 240)]:
        cv2.line(family, (center, stem), (center, top_y - 8), (0, 0, 0), 2)
        for index, top in enumerate(range(top_y, top_y + 100, 8)):
            left = center - 8 if index % 2 == 0 else center
            cv2.rectangle(family, (left, top), (left + 8, top + 6), (0, 0, 0), -1)
    tree = {"x": 125, "y": 125, "width": 350, "height": 290, "vertical": True}
    labels = worker.split_chart_regions(family, [tree])
    assert len(labels) == 5 and any(label["y"] >= 290 for label in labels), labels
    # A nearby stem in the gap must not attach to both adjacent text columns.
    stem, bar = [(1516, 786, 2, 18, 31)], [(1306, 785, 509, 6, 3052)]
    assert worker._chart_connector_bars((1463, 803, 41, 82, 368), stem, bar, 1) == []
    assert worker._chart_connector_bars((1505, 803, 38, 82, 425), stem, bar, 1) == []
    assert worker._chart_connector_bars((1505, 803, 38, 82, 425), stem, [(1306, 785, 509, 2, 1018)], 1) == [0]
    print("PASS: thin chart connectors split labels; gap stems and thick panel borders cannot attach narration columns.")


def check_line_parts():
    import numpy as np
    import worker

    # A web title over its small date line (28 px, 18 px gap, 16 px) is recognized line by line; one line stays whole.
    image = np.full((120, 560, 3), 255, np.uint8)
    image[20:48, 40:480] = 0
    image[66:82, 40:200] = 0
    region = {"x": 30, "y": 15, "width": 500, "height": 75}
    parts = [bounds for _, bounds in worker.recognition_parts(image, region)]
    assert len(parts) == 2 and parts[0][3] + parts[1][3] == 75 and 48 <= parts[1][1] <= 66, parts
    image[66:82] = 255
    assert len(worker.recognition_parts(image, region)) == 1
    print("PASS: a wide block's lines of different sizes are recognized one line at a time.")


def check_page_candidate_lines():
    import numpy as np
    import worker

    image = np.full((220, 400, 3), 255, np.uint8)
    image[30:55, 20:300] = 0
    image[85:101, 20:160] = 0
    image[146:166, 20:340] = 0
    regions = [dict(x=10, y=10, width=370, height=180, text='canonical text'),
               dict(x=20, y=195, width=100, height=20, text='separate'),
               dict(x=150, y=195, width=100, height=20, text='x')]
    original = [region.copy() for region in regions]
    calls = []

    class Recognizer:
        def recognize(self, crops):
            calls.append(len(crops))
            return ['title']

    assert len(worker.recognition_parts(image, regions[0])) == 1
    candidates = worker.page_candidate_texts(image, regions, Recognizer())
    assert candidates == {0: ['title']}, candidates
    assert calls == [1] and regions == original
    print('PASS: independent page-line candidates retain canonical text and source region indices.')


def check_title_accent_lines():
    import cv2
    import numpy as np
    import worker

    title = 'まだ君を見上げてる'
    image = np.full((120, 160, 3), 255, np.uint8)
    for top in (12, 72):
        for left in (15, 45, 75, 105):
            cv2.rectangle(image, (left, top), (left+8, top+30), (0, 0, 0), -1)
    region = dict(x=0, y=0, width=160, height=120, vertical=False)

    class Recognizer:
        def __init__(self, reads, mode='good'):
            self.reads, self.mode, self.row = reads, mode, 0
        def recognize(self, crops):
            assert len(crops) == len(self.reads)
            return self.reads
        def score_candidates(self, crop, options):
            expected = ['まだ君を', '見上げてる'][self.row]
            self.row += 1
            if self.mode == 'invalid': return [None] * len(options)
            if self.mode == 'ambiguous': return [-1.] * len(options)
            return [-1. if option == expected else -2. for option in options]

    lines = worker.title_accent_lines(image, region, title, Recognizer(['まだ君を', '見上げてる']))
    assert [line['text'] for line in lines] == ['まだ君を', '見上げてる'], lines
    assert lines[0]['bounds'][1] < 12 < 42 < sum((lines[0]['bounds'][1], lines[0]['bounds'][3]))
    assert lines[1]['bounds'][1] < 72 < 102 < sum((lines[1]['bounds'][1], lines[1]['bounds'][3]))
    noisy = ['まだ、と', '見つけてる']
    measured = worker.title_accent_lines(image, region, title, Recognizer(noisy))
    assert [line['text'] for line in measured] == ['まだ君を', '見上げてる'], measured
    for mode in ('ambiguous', 'invalid'):
        assert worker.title_accent_lines(image, region, title, Recognizer(noisy, mode)) is None
    for reads in (['違う文章', '別の文章'], ['見上げてる', 'まだ君を']):
        assert worker.title_accent_lines(image, region, title, Recognizer(reads)) is None
    assert worker.title_accent_lines(np.full_like(image, 255), region, title, Recognizer([])) is None
    assert worker.title_order_margin('abcd', 'aaaa') <= 0
    assert worker.title_order_margin('abc', 'abcdef') == 0

    # Synthetic rows cover both axes, either polarity and more than the former two-line special case.
    alphabet = 'あいうえおかきくけこさしすせそた'
    for count in (1, 2, 3, 4):
        reads = [alphabet[n*len(alphabet)//count:(n+1)*len(alphabet)//count] for n in range(count)]
        page = np.full((count*60, 160, 3), 255, np.uint8)
        for row in range(count):
            for left in (15, 45, 75, 105):
                cv2.rectangle(page, (left, row*60+12), (left+8, row*60+42), (0, 0, 0), -1)
        for vertical in (False, True):
            source = cv2.rotate(page, cv2.ROTATE_90_CLOCKWISE) if vertical else page
            # Right-to-left columns preserve the original top-to-bottom row order.
            for source in (source, 255-source):
                h, w = source.shape[:2]
                r = dict(x=0, y=0, width=w, height=h, vertical=vertical)
                found = worker.title_accent_lines(source, r, ''.join(reads), Recognizer(reads))
                assert found is not None and [line['text'] for line in found] == reads, (count, vertical, found)
                assert all(line['vertical'] == vertical for line in found)
                starts = [line['bounds'][0 if vertical else 1] for line in found]
                assert starts == sorted(starts, reverse=vertical), starts
    # Thin bridges and heavy horizontal strokes form one glyph, not independent title rows.
    for count in (1, 2, 3, 4):
        page = np.full((count*70, 180, 3), 255, np.uint8)
        for row in range(count):
            top = row*70+10
            for left in (15, 50, 85, 120):
                page[top:top+41, left+4:left+6] = 0
                for dy in (0, 12, 24, 36):
                    page[top+dy:top+dy+5, left:left+24] = 0
            # A tiny subtitle between large lines must not become another title line.
            if row < count-1:
                for left in range(20, 150, 5):
                    page[top+50:top+53, left:left+2] = 0
        for vertical in (False, True):
            source = cv2.rotate(page, cv2.ROTATE_90_CLOCKWISE) if vertical else page
            for source in (source, 255-source):
                h, w = source.shape[:2]
                r = dict(x=0, y=0, width=w, height=h, vertical=vertical)
                parts = worker.title_line_parts(source, r)
                assert len(parts) == count, (count, vertical, [box for _, box in parts])
                for _, box in parts:
                    assert box[2 if vertical else 3] >= 41, box
    print('PASS: title lines support both axes/polarities; tied boundaries require finite, unique model evidence.')


def check_title_progress():
    import numpy as np
    import threading
    import worker
    from unittest.mock import patch

    image = np.full((120, 1200, 3), 255, dtype=np.uint8)
    source = ['普通の長い文章です' * 4, 'ドン', '大きな本文', '第一の題名', '第二の題名'] + ['本文です'] * 6
    regions = [dict(x=10 + i*100, y=10, width=80 if i < 5 else 20,
                    height=80 if i < 5 else 20, membershipEvidence='IndependentDetection',
                    containerCompleteness='Unknown') for i in range(len(source))]
    events = []
    stop = threading.Event()
    cancel_first = False

    class Detector:
        def detect(self, *_args, **_kwargs): return [r.copy() for r in regions]
    class Recognizer:
        def recognize(self, crops):
            indices = [int(crop[0, 0, 0]) for crop in crops]
            events.append(('read', indices))
            return [source[i] for i in indices]
        def score_candidates(self, *_args): raise AssertionError('Verifier is mocked')

    def parts(_image, region):
        index = (region['x'] - 10) // 100
        crop = np.full((20, 20, 3), index, dtype=np.uint8)
        return [(crop, None)] * (2 if index == 2 else 1)
    def candidates(_image, current, _recognizer, _check):
        assert all(r.get('text') for r in current), 'Title candidates require the complete page context'
        events.append(('candidates', None))
        return {10: ['本当の題名']}
    def verify(_image, index, _regions, candidates, _crops, _recognizer, _context):
        assert index in (3, 4), 'An impossible title candidate must not enter verification'
        assert candidates == {10: ['本当の題名']}
        if index == 4:
            assert any(kind == 'emit' and item['index'] == 3 for kind, item in events), \
                'Each verified title must publish before the next title is verified'
        events.append(('verify', index))
        return {'from': source[index], 'to': '本当の題名', 'source': 'page:10'}, -.25
    def emit(event):
        for item in event.get('recognized', []):
            events.append(('emit', json.loads(json.dumps(item))))
            if cancel_first and item['index'] == 3: stop.set()

    with patch.object(worker, 'split_chart_regions', side_effect=lambda _image, items: items), \
            patch.object(worker, 'visual_regions', side_effect=lambda _image, items, **_: items), \
            patch.object(worker, 'annotate_source_evidence', side_effect=lambda _image, items: items), \
            patch.object(worker, 'classify_patch_need'), \
            patch.object(worker, 'recognition_parts', side_effect=parts), \
            patch.object(worker, 'prepare_recognition_images', side_effect=lambda crops: crops), \
            patch.object(worker, 'page_candidate_texts', side_effect=candidates), \
            patch.object(worker, 'verify_page_title', side_effect=verify), \
            patch.object(worker, 'title_accent_lines', return_value=None):
        final = worker.process_image(image, 'ja', None, Detector(), Recognizer, True, emit, stop=stop)
        second_read = [i for i, event in enumerate(events) if event[0] == 'read'][1]
        early = {item['index'] for kind, item in events[:second_read] if kind == 'emit'}
        assert {0, 1, 2} <= early, 'Long, short and multi-crop text must publish in its original OCR chunk'
        emitted = [item for kind, item in events if kind == 'emit']
        assert sorted(item['index'] for item in emitted) == list(range(len(regions))), emitted
        assert [item['index'] for item in emitted[-2:]] == [3, 4]
        for item in emitted:
            assert item['text'] == final['regions'][item['index']]['text']
            if item['index'] in (3, 4):
                assert item['titleSubstitution'] == final['regions'][item['index']]['titleSubstitution']
        events.clear()
        cancel_first = True
        try:
            worker.process_image(image, 'ja', None, Detector(), Recognizer, True, emit, stop=stop)
            assert False, 'Cancellation after the first title must stop later verification'
        except worker.Cancelled:
            assert [item for kind, item in events if kind == 'verify'] == [3]
            assert not any(kind == 'emit' and item['index'] == 4 for kind, item in events)
    print('PASS: ordinary text streams early; titles publish individually with final metadata and cancellation.')


def check_title_verification():
    import numpy as np
    import worker
    from unittest.mock import patch

    beam, title = 'とてはまったま見', 'まだ君を見上げてる'
    image = np.full((300, 400, 3), 255, dtype=np.uint8)
    regions = [dict(x=10, y=10, width=80, height=80),
               dict(x=120, y=10, width=40, height=20),
               dict(x=180, y=10, width=40, height=20),
               dict(x=240, y=10, width=40, height=20)]
    known = [{**regions[2], 'text': '既知の文字'}]
    line_parts = [(image[:20, :80], [0, 0, 80, 20]), (image[:20, :80], [0, 40, 80, 20])]

    class Recognizer:
        def __init__(self, reads=None): self.reads = reads or ['まだ君を', '見上げてる']
        def recognize(self, crops): return self.reads
        def score_candidates(self, crop, texts): return [-1.2 if text == title else -0.84 for text in texts]

    # A one-line logo needs consistent split reads on either writing axis.
    for vertical in (False, True):
        region = dict(regions[0], vertical=vertical)
        assert not worker.unstable_recovered_title(image, region, title, Recognizer([title[:5], title[4:]]))
        assert worker.unstable_recovered_title(image, region, title, Recognizer(['wrong', 'reads']))
        assert worker.unstable_recovered_title(image, region, title, Recognizer([title]))

    source = [dict(regions[0], text=beam), regions[1], regions[2]]
    crop = [object()]
    with patch.object(worker, 'title_line_parts', return_value=line_parts):
        verified, score = worker.verify_page_title(image, 0, source, {1: [title]}, crop, Recognizer())
        assert verified['from'] == beam and verified['to'] == title
        assert score == -.84 and verified['source'] == 'page:1'
        assert worker.verify_page_title(image, 0, source, {}, crop, Recognizer(), [title])[0]['source'] == 'context'
        for bad in ('あ', 'あい', 'あいう', '!?'):
            assert worker.verify_page_title(image, 0, [dict(source[0], text=bad), *source[1:]],
                                            {1: [title]}, crop, Recognizer()) == (None, None)
        assert worker.verify_page_title(image, 0, source, {1: [title]}, crop*2, Recognizer()) == (None, None)
        assert worker.verify_page_title(image, 0, source, {0: [title]}, crop, Recognizer()) == (None, None)
        assert worker.verify_page_title(image, 0, source, {1: ['2026年04月12日', 'COMIC DAYS']}, crop, Recognizer()) == (None, None)
        for reads in (['違う文章', '別の文章'], ['見上げてる', 'まだ君を']):
            assert worker.verify_page_title(image, 0, source, {1: [title]}, crop, Recognizer(reads)) == (None, None)
        # A chapter suffix is a different string, even when every logo character aligns.
        assert worker.verify_page_title(image, 0, source, {1: [title + '第3話']}, crop, Recognizer()) == (None, None)
        # A correct beam cannot be displaced by a nearby, almost identical misread heading.
        confident = [dict(source[0], text=title), *source[1:]]
        assert worker.verify_page_title(image, 0, confident, {1: ['まだ君を見下げてる']}, crop,
                                        Recognizer()) == (None, None)
        assert worker.verify_page_title(image, 0, source, {1: ['まだ君を見下げてる'], 2: [title]}, crop,
                                        Recognizer())[0]['to'] == title
        assert not worker.title_read_support('あいうえ', 'あいかき')
        assert not worker.title_read_support(title, title + '第3話')
        # Four OCR substitutions may leave an ordered majority of each nine-letter read.
        aligned, corrected = '春夏秋山川森月星空', '春夏秋海島湖月星虹'
        assert worker.title_aligned_length(aligned, corrected) == 5
        assert worker.title_read_support(aligned, corrected)
        assert worker.verify_page_title(image, 0, source, {1: [corrected]}, crop,
                                        Recognizer([aligned[:4], aligned[4:]]))[0]['to'] == corrected
        assert not worker.title_read_support('春夏火山川森月星空', corrected)
        assert not worker.title_read_support(aligned, corrected + '第3話')

        with patch.object(Recognizer, 'score_candidates', return_value=[float('nan'), -.84]):
            assert worker.verify_page_title(image, 0, source, {1: [title]}, crop, Recognizer()) == (None, None)

        class BatchRecognizer(Recognizer):
            def recognize(self, crops):
                return [beam, title, '本文です'] if len(crops) == 3 else super().recognize(crops)
        class Detector:
            def detect(self, *_args, **_kwargs): return [r.copy() for r in regions]
        events = []
        original_parts = worker.recognition_parts
        def parts(page, region):
            return [(page[10:30, 10:90], (10, 10, 80, 20))] if region['x'] == 10 else original_parts(page, region)
        with patch.object(worker, 'split_chart_regions', side_effect=lambda _image, items: items), \
                patch.object(worker, 'visual_regions', side_effect=lambda _image, items, **_: items), \
                patch.object(worker, 'recognition_parts', side_effect=parts), \
                patch.object(worker, 'page_candidate_texts', return_value={1: [title]}):
            detector = Detector()
            final = worker.process_image(image, 'ja', known, detector, BatchRecognizer, True,
                                         lambda event: events.append(json.loads(json.dumps(event))))
            def forbidden(): raise AssertionError('Verified title was re-OCRed')
            repeated = worker.process_image(image, 'ja', final['regions'], detector, forbidden)
            assert repeated['reused'] == len(regions) and repeated['regions'][0]['text'] == title
            # Both crop pixels and candidate context must invalidate trusted substitutions.
            for changed_image, context in ((image, ['別の題名よ']), (image.copy(), [])):
                if changed_image is not image:
                    changed_image[12, 12] = 0
                try:
                    worker.process_image(changed_image, 'ja', final['regions'], detector, forbidden,
                                         title_candidates=context)
                    assert False, 'Changed title evidence reused a verified substitution'
                except AssertionError as error:
                    assert str(error) == 'Verified title was re-OCRed', error
    chunks = [item for event in events[1:] for item in event['recognized']]
    assert chunks[-1]['text'] == final['regions'][0]['text'] == title, chunks
    assert chunks[-1]['titleSubstitution'] == verified
    assert chunks[-1]['accentLines'] == [{'text': title, 'bounds': [0, 0, 80, 20], 'vertical': False}]
    assert final['regions'][2]['text'] == '既知の文字' and final['reused'] == 1
    original = {**regions[0], 'text': title, 'titleSubstitution': verified,
                'recognitionScore': -.84, 'accentLines': chunks[-1]['accentLines']}
    reused, count = worker.reconcile_known_regions([regions[0]], [original], 400, 300)
    assert count == 0 and 'text' not in reused[0]  # A prior heuristic substitution must be independently re-read.
    plain = {key: value for key, value in original.items() if key != 'titleSubstitution'}
    reused, count = worker.reconcile_known_regions([regions[0]], [plain], 400, 300)
    assert count == 1 and reused[0]['accentLines'] == original['accentLines']
    reused, count = worker.reconcile_known_regions([regions[0]], [{**plain, 'titleUnreadable': True}], 400, 300)
    assert count == 1 and reused[0]['titleUnreadable'] and reused[0]['recognitionScore'] == -.84
    for bad in [[{'text': title, 'bounds': [79, 0, 2, 20], 'vertical': False}],
                [{'text': '別', 'bounds': [0, 0, 80, 20], 'vertical': False}]]:
        try:
            worker.accent_lines({**original, 'accentLines': bad})
            assert False, 'invalid accent evidence was accepted'
        except ValueError: pass
        try:
            worker.reconcile_known_regions([regions[0]], [{**original, 'accentLines': bad}], 400, 300)
            assert False, 'discarded title cache still requires metadata validation'
        except ValueError: pass
    # Failed title verification, including short SFX, remains ordinary recognized text.
    for text in (beam, 'ドン', '怖いよ！'):
        class DisplayRecognizer(Recognizer):
            def recognize(self, crops): return [text, '本文です', '別の本文'][:len(crops)]
        small = [regions[0], dict(x=120, y=10, width=10, height=10), dict(x=180, y=10, width=10, height=10)]
        with patch.object(worker, 'split_chart_regions', side_effect=lambda _image, items: items), \
                patch.object(worker, 'visual_regions', side_effect=lambda _image, items, **_: items), \
                patch.object(worker, 'page_candidate_texts', return_value={}):
            result = worker.process_image(image, 'ja', None,
                type('Detector', (), {'detect': lambda self, *_args, **_kwargs: [r.copy() for r in small]})(),
                DisplayRecognizer)
        assert result['regions'][0]['text'] == text and not result['regions'][0].get('titleUnreadable', False), result
    check_title_progress()
    print('PASS: independent title reads/order margin, short-beam floor, bounded candidates, progress/reuse and no SFX keep.')


def check_unsure_readings():
    """An unsure reading over art is held back, a balloon whole or not at all, and the page keeps what was decided."""
    import numpy as np
    import worker
    from onnx_recognizer import Reading
    from unittest.mock import patch

    image = np.full((60, 1400, 3), 255, np.uint8)
    image[:, 100:] = np.arange(1300)[:, None] % 251  # Art, but for the first region.
    def balloon(name, order): return dict(passageId=name, passageOrder=order, passageCount=2)
    # Text, letters mean and balloon of each region, from left to right. The tall fourth one goes through the title check.
    page = [('かみのうえ', -.9, {}), ('えのうえ…', -.55, {}), ('はっきり', -.5499, {}), ('なまえだよ', -.9, {}),
            ('うん', -.9, balloon('sure', 0)), ('そうだとおもう', -.1, balloon('sure', 1)),
            ('ええ', -.2, balloon('torn', 0)), ('ひとつ', -.3, {}), ('ふたつ', -.3, {}),
            ('よくよめないところ', -.8, balloon('torn', 1)), ('……！？', None, {})]
    boxes = [dict(x=20 + 120 * index, y=12, width=40, height=36 if index == 3 else 20, **passage)
             for index, (*_, passage) in enumerate(page)]
    name = {'from': 'なまえだよ', 'to': 'なまえです', 'score': -.2, 'beamScore': -.9, 'source': 'page:7'}
    reads = []

    class Detector:
        def detect(self, _image, **_options): return [dict(box) for box in current]
    class Recognizer:
        score_candidates = None
        def recognize(self, crops):
            texts = []
            for index in (int(crop[0, 0, 0]) for crop in crops):
                reads.append(index)
                texts.append(Reading(page[index][0]))
                texts[-1].letters = [page[index][1]] * sum(map(str.isalnum, texts[-1]))
            return texts

    def scan(known=None, emit=None, found=(None, None)):
        reads.clear()
        with patch.object(worker, 'split_chart_regions', side_effect=lambda _image, items: items), \
                patch.object(worker, 'visual_regions', side_effect=lambda _image, items, **_: items), \
                patch.object(worker, 'reading_parts', side_effect=lambda _image, region:
                             [(np.full((8, 8, 3), region['x'] // 120, np.uint8), None)]), \
                patch.object(worker, 'prepare_recognition_images', side_effect=lambda crops: crops), \
                patch.object(worker, 'title_accent_lines', return_value=None), \
                patch.object(worker, 'page_candidate_texts', return_value={}), \
                patch.object(worker, 'verify_page_title', return_value=found):
            return worker.process_image(image, 'ja', known, Detector(), Recognizer, emit is not None, emit)['regions']
    def held(regions): return {region['x'] // 120 for region in regions if region.get('titleUnreadable')}

    # The guess itself must be in a picture. A balloon outline that runs through the margin makes no picture, nor does a dark plate.
    ground = np.full((100, 700, 3), 255, np.uint8)
    ground[:, 300:500] = np.arange(200)[:, None] % 251
    ground[:, 500:] = 51
    ground[:, 30:36] = 0
    def part(x, text, score): return dict(x=x, y=30, width=40, height=40, text=text, recognitionScore=score)
    def guess(x): return part(x, 'うんうん', -.9)
    assert worker.over_art(ground, *worker.patch_box(guess(40)), (40, 30, 40, 40)), 'The eraser keeps its own, stricter test'
    assert [worker.unsure(ground, [guess(x)]) for x in (40, 380, 580)] == [False, True, False]
    assert worker.unsure(ground, [guess(380), part(150, 'うん', -.5)]) and not worker.unsure(ground, [guess(150), part(380, 'うん', -.5)])

    current, lines = boxes, []
    first = scan(None, lambda event: lines.append(json.loads(json.dumps(event.get('recognized', [])))), (name, -.9))
    assert held(first) == {1, 6, 9} and first[3]['text'] == name['to'], first
    assert [region.get('recognitionScore') for region in first] == [score for _, score, _ in page]
    items = [item for line in lines for item in line]
    assert sorted(item['index'] for item in items) == list(range(len(page))), items
    for item in items:
        assert all(item.get(key) == first[item['index']].get(key)
                   for key in ('text', 'recognitionScore', 'titleUnreadable', 'titleSubstitution')), item
    assert any({6, 9} <= {item['index'] for item in line} for line in lines), 'Both parts of a balloon arrive together'

    # On the next scan everything stays. Only the renamed title is read again; what proved its name has left the page.
    image[0, 0] = 0
    again = scan(first)
    assert reads == [3] and [(region['text'], region.get('titleUnreadable')) for region in again] == [
        (region['text'], region.get('titleUnreadable')) for region in first], (reads, again)
    # A balloon that comes further into view is decided anew, by all its letters.
    current, page[4] = boxes[4:6], ('うんうん', -.9, balloon('sure', 0))
    assert held(scan([{**again[5], 'text': 'そう', 'recognitionScore': -.1}])) == {4, 5} and reads == [4]
    assert held(scan([{**again[4], 'titleUnreadable': True}])) == set() and reads == [5]
    print('PASS: unsure lettering over art is held back, balloons whole, in the batch line, the reply and the next scan.')


def check_joined_crops():
    import numpy as np
    import worker

    # A joined passage's 29-row separator is narrower than width/4.
    image = np.zeros((363, 139, 3), np.uint8)
    region = dict(x=8, y=8, width=123, height=347)
    image[240:269, 8:131] = 255
    before = image.copy()
    parts = worker.recognition_crops(image, region)
    assert len(parts) == 2 and sum(p.shape[0] for p in parts) == 363
    assert np.array_equal(np.concatenate(parts), before)
    # Ordinary inter-character spacing and interior ink are not separators.
    image[240:269, 8:131] = 0
    image[240:251, 8:131] = 255
    assert len(worker.recognition_crops(image, region)) == 1
    image[240:269, 8:131] = 255
    image[240:269, 65:69] = 0
    assert len(worker.recognition_crops(image, region)) == 1
    print("PASS: a narrow clear joined-passage gap splits without altering pixels or splitting ordinary spacing/interior ink.")


def check_open_balloon_independent():
    from types import SimpleNamespace
    import numpy as np
    import worker

    # An open shout balloon: its paper reaches the page edge and its outline is ragged, with no lettering partition.
    image = np.full((600, 400, 3), 255, np.uint8)
    image[:, :60] = 40
    for row in range(0, 600, 24):
        image[row:row+12, 60:60 + (row // 24) % 3 * 18] = 40
    for top in range(140, 420, 40):
        image[top:top+28, 200:228] = 0
    region = dict(x=196, y=136, width=36, height=290)
    calls = []
    recognizer = SimpleNamespace(recognize=lambda crops: calls.append(len(crops)) or ['shout'] * len(crops))
    block, = worker.process_image(image, 'ja', None, SimpleNamespace(detect=lambda _: [region.copy()]), lambda: recognizer)['regions']
    assert block.get('passageId') is None, block
    assert (block['membershipEvidence'], block['membershipConfidence']) == ('IndependentDetection', 'Confirmed'), block
    print("PASS: a column on open, ragged paper without a lettering partition stays an independent confirmed bubble.")


def check_long_column_glyph_gap():
    from types import SimpleNamespace
    import numpy as np
    import worker

    # Development-page geometry: a 36px column whose 二 has a 13px gap between its two thin strokes.
    def column(runs):
        # runs: (ink rows, clear rows after) from the top of the column.
        image = np.full((440, 100, 3), 255, np.uint8)
        top = 30
        for ink, clear in runs:
            image[top:top+ink, 35:61] = 0
            top += ink + clear
        return image, dict(x=30, y=30, width=36, height=380)

    calls = []
    recognizer = SimpleNamespace(recognize=lambda crops: calls.append(len(crops)) or ['column'] * len(crops))
    image, region = column([(25, 5)]*5 + [(5, 13), (4, 5)] + [(25, 5)]*7)
    saved = image.copy()
    assert len(worker.recognition_crops(image, region)) == 1, 'A gap inside one glyph is not a recognition seam.'
    result = worker.process_image(image, 'ja', None, SimpleNamespace(detect=lambda _: [region.copy()]), lambda: recognizer)
    block, = result['regions']
    assert (block['membershipEvidence'], block['membershipConfidence'], block['textCompleteness']) == ('IndependentDetection', 'Confirmed', 'Complete'), block
    assert block.get('passageId') is None and block['text'] == 'column' and calls == [1], (block, calls)
    assert np.array_equal(image, saved)
    # The same gap between full-height glyphs is ordinary character spacing: it splits recognition only.
    image, region = column([(25, 5)]*5 + [(25, 13)] + [(25, 5)]*6)
    assert len(worker.recognition_crops(image, region)) == 2
    block, = worker.process_image(image, 'ja', None, SimpleNamespace(detect=lambda _: [region.copy()]), lambda: recognizer)['regions']
    assert (block['membershipEvidence'], block['membershipConfidence']) == ('IndependentDetection', 'Confirmed'), block
    # Blank paper wider than 1.5 character cells inside one detection may separate two thoughts.
    image, region = column([(25, 5)]*5 + [(25, 60)] + [(25, 5)]*4)
    assert len(worker.recognition_crops(image, region)) == 2
    block, = worker.process_image(image, 'ja', None, SimpleNamespace(detect=lambda _: [region.copy()]), lambda: recognizer)['regions']
    assert block['membershipConfidence'] == 'Unknown', block
    print("PASS: a long column keeps one crop and independent membership across a glyph-internal gap; a real separator still splits.")


def without_source_evidence(regions):
    import worker
    for region in regions:
        worker.passage_metadata(region)
    return [{key: value for key, value in region.items() if key != 'sourceEvidenceBounds'} for region in regions]


def check_independent_evidence():
    import cv2
    import numpy as np
    import worker

    image = np.full((300, 240, 3), 100, np.uint8)
    cv2.rectangle(image, (80, 80), (180, 299), (0, 0, 0), -1)
    image[83:280, 83:178] = 255
    image[280:] = 0  # Fixed chrome closes the visible part of a cropped balloon.
    region = dict(x=110, y=220, width=20, height=40)
    image[225:233, 115:122] = 0
    image[245:253, 115:122] = 0
    original = image.copy()
    observed = worker.visual_regions(image, [region])
    assert without_source_evidence(observed) == [region], observed
    x, y, width, height = observed[0]['sourceEvidenceBounds']
    assert y < region['y'] and y+height == 280 > region['y']+region['height'], observed
    assert np.array_equal(image, original)

    unqualified = np.full_like(image, 100)
    edge_region = dict(x=100, y=245, width=30, height=35)
    observed = worker.visual_regions(unqualified, [edge_region])
    assert without_source_evidence(observed) == [edge_region], observed
    x, y, width, height = observed[0]['sourceEvidenceBounds']
    assert x < edge_region['x'] and y < edge_region['y'] and y+height == image.shape[0], observed

    large = np.full((1600, 2000, 3), 100, np.uint8)
    folded = dict(x=400, y=400, width=1040, height=600, foldColumn=True)
    observed = worker.visual_regions(large, [folded])
    assert without_source_evidence(observed) == [folded]
    qualified = worker.annotate_source_evidence(large, observed)
    x, y, width, height = qualified[0]['sourceEvidenceBounds']
    assert (width+16)*(height+16) <= 2_000_000, qualified
    print('PASS: independent regions retain cropped-container support and unqualified context within the padded restore-proof budget.')


def check_missing_lobe_lettering():
    import cv2
    import numpy as np
    import worker

    image = np.full((480, 440, 3), 100, np.uint8)
    for cy in (140, 330):
        cv2.ellipse(image, (220, cy), (65, 100), 0, 0, 360, (0, 0, 0), -1)
        cv2.ellipse(image, (220, cy), (62, 97), 0, 0, 360, (255, 255, 255), -1)
    image[230:240, 206:234] = 255
    for top in range(285, 360, 25):
        image[top:top+13, 205:216] = 0
        image[top:top+13, 225:236] = 0
    region = dict(x=195, y=280, width=50, height=90)
    empty = image.copy()
    for top in range(95, 132, 7):
        image[top:top+3, 225:228] = 0
    original = image.copy()
    blocks = worker.visual_regions(image, [region])
    assert len(blocks) == 2 and all(block.get('membershipConfidence') == 'Confirmed' for block in blocks), blocks
    assert all(block.get('containerCompleteness') == 'Complete' for block in blocks)
    assert blocks[0]['y'] <= 95 and blocks[0]['y']+blocks[0]['height'] >= 133, blocks
    assert blocks[1]['y'] >= 280 and [block['passageOrder'] for block in blocks] == [0, 1]
    assert np.array_equal(image, original), 'Recovering missed lettering must not change source pixels.'
    moved = worker.visual_regions(cv2.copyMakeBorder(image, 300, 0, 300, 0, cv2.BORDER_REPLICATE), [dict(region, x=495, y=580)])
    assert [(block['x']-300, block['y']-300) for block in moved] == [(block['x'], block['y']) for block in blocks], moved
    toned = np.where(image == 100, 231, image).astype(np.uint8)
    toned[130:150, 270:300] = np.where(toned[130:150, 270:300] == 0, 231, toned[130:150, 270:300])
    assert worker.visual_regions(toned, [region]) == blocks, 'Light tone beyond a gap in the outline is not paper.'

    outside = empty.copy()
    outside[95:133, 60:63] = 0
    lone = empty.copy()
    lone[95:98, 225:228] = 0
    attached = image.copy()
    attached[40:134, 225:228] = 0
    sweat = empty.copy()
    for top in (90, 107, 124):
        cv2.ellipse(sweat, (225, top+4), (4, 5), 0, 0, 180, (0, 0, 0), 1)
        sweat[top:top+5, 221] = 0
        sweat[top:top+5, 229] = 0
    opened = [image.copy() for _ in range(4)]
    for picture, way_out in zip(opened, (
            np.s_[:95, 215:225], np.s_[380:, 215:225], np.s_[135:145, :165], np.s_[135:145, 275:])):
        picture[way_out] = 255
    tone = empty.copy()
    for top in range(95, 132, 7):
        for left in (211, 218, 225):
            tone[top:top+3, left:left+3] = 0
    hearts = empty.copy()
    drops = empty.copy()
    large_marks = empty.copy()
    for top in (80, 104, 128):
        cv2.circle(hearts, (223, top+2), 2, (0, 0, 0), -1)
        cv2.circle(hearts, (227, top+2), 2, (0, 0, 0), -1)
        cv2.fillPoly(hearts, [np.array([[221, top+3], [229, top+3], [225, top+9]])], (0, 0, 0))
        cv2.fillPoly(drops, [np.array([[225, top], [221, top+8], [225, top+11], [229, top+8]])], (0, 0, 0))
        large_marks[top:top+17, 216:233] = 0
    for control in (outside, lone, attached, sweat, *opened, tone, hearts, drops, large_marks):
        assert len(worker.visual_regions(control, [region])) == 1, 'Unqualified marks must not create a lobe.'
    irregular = empty.copy()
    for top in (80, 87, 100, 107):
        irregular[top:top+3, 225:228] = 0
    assert len(worker.visual_regions(irregular, [region])) == 1, 'Scattered dots are not punctuation.'
    known = dict(x=225, y=95, width=3, height=38)
    independent = worker.visual_regions(image, [region, known])
    assert len(independent) == 2 and not any('passageId' in block for block in independent), independent
    joined = np.full_like(image, 100)
    for colour, radii in ((0, (65, 100)), (255, (62, 97))):
        for cy in (140, 290):
            cv2.ellipse(joined, (220, cy), radii, 0, 0, 360, (colour,)*3, -1)
    joined[:60, 215:225] = 255
    for top in (95, 120, 145, 245, 270, 295):
        joined[top:top+13, 205:216] = joined[top:top+13, 225:236] = 0
    lobes = worker.visual_regions(joined, [dict(x=195, y=90, width=50, height=240)])
    assert [lobe['containerCompleteness'] for lobe in lobes] == ['Incomplete']*2, 'The look at the corners must know that the paper is open.'
    print('PASS: missed lettering is recovered only across a verified closed lobe neck; unclaimed marks stay independent.')


def check_visual_blocks():
    from types import SimpleNamespace
    import cv2
    import numpy as np
    import worker

    for count in (2, 3):
        image = np.full((750, 500, 3), 100, np.uint8)
        for index in range(count):
            center = (220, 140 + index * 190)
            cv2.ellipse(image, center, (65, 100), 0, 0, 360, (0, 0, 0), -1)
            cv2.ellipse(image, center, (62, 97), 0, 0, 360, (255, 255, 255), -1)
            for top in range(95 + index * 190, 170 + index * 190, 25):
                image[top:top+13, 205:216] = 0
                image[top:top+13, 225:236] = 0
        disconnected = image.copy()
        for index in range(count-1):
            image[230+index*190:240+index*190, 206:234] = 255
        region = dict(x=195, y=90, width=50, height=(count-1)*190+90)
        original = image.copy()
        blocks = worker.visual_regions(image, [region])
        assert len(blocks) == count and np.array_equal(image, original), blocks
        assert len({block['passageId'] for block in blocks}) == 1
        assert [block['passageOrder'] for block in blocks] == list(range(count))
        assert all(block['passageCount'] == count for block in blocks)
        assert all(a['y']+a['height'] < b['y'] for a, b in zip(blocks, blocks[1:]))
        for index, block in enumerate(blocks):
            assert block['x'] <= 205 and block['x']+block['width'] >= 236
            assert block['y'] <= 95+index*190 and block['y']+block['height'] >= 158+index*190
        # Separate balloons under one detector box are one independent region each, not a passage.
        separate = worker.visual_regions(disconnected, [region])
        assert len(separate) == count and not any('passageId' in block for block in separate), separate
        folded = dict(region, foldColumn=True)
        assert without_source_evidence(worker.visual_regions(image, [folded])) == [folded]
        # A narration box can have the same recognition gaps without a lobe neck.
        box = np.full_like(image, 100)
        box[40:region['y']+region['height']+50, 155:286] = 0
        box[43:region['y']+region['height']+47, 158:283] = 255
        for block in blocks:
            top, stop = block['y'], block['y']+block['height']
            box[top:stop, 195:245] = original[top:stop, 195:245]
        assert without_source_evidence(worker.visual_regions(box, [region])) == [region]
        horizontal = cv2.rotate(original, cv2.ROTATE_90_CLOCKWISE)
        horizontal_region = dict(x=original.shape[0]-region['y']-region['height'], y=region['x'],
                                 width=region['height'], height=region['width'])
        horizontal_blocks = worker.visual_regions(horizontal, [horizontal_region])
        assert len(horizontal_blocks) == count, horizontal_blocks
        assert [block['passageOrder'] for block in horizontal_blocks] == list(range(count))
        assert all(a['x'] > b['x'] for a, b in zip(horizontal_blocks, horizontal_blocks[1:]))
        assert sum(block['width'] for block in horizontal_blocks) < horizontal_region['width']
        events = []
        detector = SimpleNamespace(detect=lambda _: [region.copy()])
        recognizer = SimpleNamespace(recognize=lambda crops: [f'clause-{index}' for index in range(len(crops))])
        final = worker.process_image(original, 'ja', None, detector, lambda: recognizer, True, events.append)
        assert len(final['regions']) == count, final
        for detected, recognized in zip(events[0]['detected'], final['regions']):
            assert worker.passage_metadata(detected) == worker.passage_metadata(recognized)
            assert all(detected[key] == recognized[key] for key in ('x', 'y', 'width', 'height'))
        warmed = worker.process_image(original, 'ja', final['regions'], detector, lambda: recognizer)
        assert warmed['reused'] == count and warmed['regions'] == final['regions'], warmed
        json.dumps(blocks)  # Coordinates and metadata must be ordinary JSON scalars.
    diagonal = np.full((420, 500, 3), 100, np.uint8)
    silhouette = np.zeros(diagonal.shape[:2], np.uint8)
    cv2.ellipse(silhouette, (290, 120), (50, 75), 0, 0, 360, 255, -1)
    cv2.ellipse(silhouette, (200, 235), (100, 100), 0, 0, 360, 255, -1)
    diagonal[silhouette != 0] = 0
    diagonal[cv2.erode(silhouette, np.ones((5, 5), np.uint8)) != 0] = 255
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        diagonal[top:top+45, left:left+9] = 0
    region = dict(x=145, y=80, width=180, height=190)
    original = diagonal.copy()
    blocks = worker.visual_regions(diagonal, [region])
    assert len(blocks) == 2 and np.array_equal(diagonal, original), blocks
    assert blocks[0]['x'] > blocks[1]['x'] and blocks[0]['y'] < blocks[1]['y']
    assert [block['passageOrder'] for block in blocks] == [0, 1]
    assert all(block['passageCount'] == 2 for block in blocks)
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        assert sum(b['x'] <= left and b['x']+b['width'] >= left+9
                   and b['y'] <= top and b['y']+b['height'] >= top+45 for b in blocks) == 1
    enlarged = np.full((3000, 3000, 3), 100, np.uint8)
    enlarged[600:1860, 600:2100] = cv2.resize(original, (1500, 1260), interpolation=cv2.INTER_NEAREST)
    scaled = dict(x=1035, y=840, width=540, height=570)
    enlarged_blocks = worker.visual_regions(enlarged, [scaled])
    assert len(enlarged_blocks) == 2, 'Oversized padding must shrink without discarding a bounded joined contour.'
    assert [b['passageOrder'] for b in enlarged_blocks] == [0, 1]
    assert all(b['passageCount'] == 2 for b in enlarged_blocks)
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        assert sum(b['x'] <= 600+left*3 and b['x']+b['width'] >= 600+(left+9)*3
                   and b['y'] <= 600+top*3 and b['y']+b['height'] >= 600+(top+45)*3
                   for b in enlarged_blocks) == 1
    assert np.array_equal(enlarged[600:1860, 600:2100], cv2.resize(original, (1500, 1260), interpolation=cv2.INTER_NEAREST))
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        assert sum(b['x'] <= 600+left*3 and b['x']+b['width'] >= 600+(left+9)*3
                   and b['y'] <= 600+top*3 and b['y']+b['height'] >= 600+(top+45)*3
                   for b in enlarged_blocks) == 1
    assert np.array_equal(enlarged[600:1860, 600:2100], cv2.resize(original, (1500, 1260), interpolation=cv2.INTER_NEAREST))
    bridged = original.copy()
    cv2.line(bridged, (250, 185), (285, 150), (0, 0, 0), 3)
    assert without_source_evidence(worker.visual_regions(bridged, [region])) == [region], 'Never cut lettering across a neck.'
    narration = np.full_like(original, 100)
    narration[40:335, 100:345] = 0
    narration[43:332, 103:342] = 255
    narration[80:270, 145:325] = original[80:270, 145:325]
    # Copy only the lettering into a convex narration box, not the former bubble borders.
    narration[80:270, 145:325][silhouette[80:270, 145:325] == 0] = 255
    assert without_source_evidence(worker.visual_regions(narration, [region])) == [region]
    tailed = silhouette.copy()
    cv2.fillPoly(tailed, [np.array([(135, 170), (65, 150), (120, 200)], np.int32)], 255)
    tailed_image = np.full_like(original, 100)
    tailed_image[tailed != 0] = 0
    tailed_image[cv2.erode(tailed, np.ones((5, 5), np.uint8)) != 0] = 255
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        tailed_image[top:top+45, left:left+9] = 0
    for stretch in (1, 2):
        image = cv2.resize(tailed_image, (500, 420*stretch), interpolation=cv2.INTER_NEAREST)
        saved = image.copy()
        bounds = dict(region, y=80*stretch, height=190*stretch)
        children = worker.visual_regions(image, [bounds])
        assert len(children) == 2, 'A speech tail or tall offset must not hide an unambiguous lobe neck.'
        assert [(b['x'], b['y'], b['width'], b['height']) for b in children] == [
            (285, 85*stretch, 29, 45*stretch), (150, 205*stretch, 69, 45*stretch)]
        assert np.array_equal(image, saved)
        cv2.line(image, (250, 185*stretch), (285, 150*stretch), (0, 0, 0), 3)
        assert without_source_evidence(worker.visual_regions(image, [bounds])) == [bounds], 'A tail must not supply a false neck through lettering.'
    single = np.zeros_like(silhouette)
    cv2.ellipse(single, (220, 185), (130, 160), 0, 0, 360, 255, -1)
    cv2.fillPoly(single, [np.array([(115, 170), (65, 150), (105, 210)], np.int32)], 255)
    image = np.full_like(original, 100)
    image[single != 0] = 0
    image[cv2.erode(single, np.ones((5, 5), np.uint8)) != 0] = 255
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        image[top:top+45, left:left+9] = 0
    assert without_source_evidence(worker.visual_regions(image, [region])) == [region], 'A tail alone is not a lobe neck.'
    cloud = np.zeros_like(silhouette)
    cv2.ellipse(cloud, (220, 185), (120, 150), 0, 0, 360, 255, -1)
    for angle in range(0, 360, 30):
        cv2.circle(cloud, (int(220+125*np.cos(np.radians(angle))), int(185+155*np.sin(np.radians(angle)))), 34, 255, -1)
    image = np.full_like(original, 100)
    image[cloud != 0] = 0
    image[cv2.erode(cloud, np.ones((5, 5), np.uint8)) != 0] = 255
    for left, top in [(285, 85), (305, 85), (150, 205), (180, 205), (210, 205)]:
        image[top:top+45, left:left+9] = 0
    assert without_source_evidence(worker.visual_regions(image, [region])) == [region], 'Offset columns of one scalloped thought cloud are not lobes.'
    shallow = np.zeros_like(silhouette)
    for center in (175, 285):
        cv2.ellipse(shallow, (center, 200), (80, 120), 0, 0, 360, 255, -1)
    image = np.full_like(original, 100)
    image[shallow != 0] = 0
    image[cv2.erode(shallow, np.ones((5, 5), np.uint8)) != 0] = 255
    for left, top in [(300, 140), (320, 140), (140, 150), (160, 150)]:
        image[top:top+90, left:left+9] = 0
    joined = worker.visual_regions(image, [dict(x=135, y=135, width=200, height=110)])
    assert len(joined) == 2 and joined[0]['x'] > joined[1]['x'], 'Lobes joined along a wide, shallow notch are two balloons.'
    stepped = np.full((420, 460, 3), 100, np.uint8)
    for x0, y0, x1, y1 in [(200, 40, 340, 210), (140, 190, 290, 380)]:
        stepped[y0:y1, x0:x1] = 0
    for x0, y0, x1, y1 in [(200, 40, 340, 210), (140, 190, 290, 380)]:
        stepped[y0+3:y1-3, x0+3:x1-3] = 255
    for left, tops in [(300, range(60, 170, 22)), (270, range(60, 170, 22)), (240, range(60, 170, 22)),
                       (230, range(220, 340, 22)), (200, range(220, 340, 22))]:
        for top in tops:
            stepped[top:top+14, left:left+11] = 0
    boxes = worker.visual_regions(stepped, [dict(x=200, y=60, width=111, height=278)])
    assert [(b['x'], b['y'], b['passageOrder']) for b in boxes] == [(240, 60, 0), (200, 220, 1)], \
        'Stepped narration boxes that overlap into one shape are two blocks, the upper box first.'
    # A staircase of four narration boxes (one stepped outline): each box steps where its lettering starts and ends
    # offset from the next; column spacing inside one box is no step.
    staircase = np.full((330, 480, 3), 100, np.uint8)
    rects = [(50, 110, 156, 290), (150, 52, 221, 205), (215, 52, 346, 250), (340, 52, 440, 225)]
    for x0, y0, x1, y1 in rects:
        staircase[y0:y1, x0:x1] = 0
    for x0, y0, x1, y1 in rects:
        staircase[y0+3:y1-3, x0+3:x1-3] = 255
    for lefts, tops in [((410, 385, 360), range(75, 170, 22)), ((300, 270, 240), range(100, 200, 22)),
                        ((175,), range(70, 160, 22)), ((120, 90), range(135, 270, 22))]:
        for left in lefts:
            for top in tops:
                staircase[top:top+14, left:left+11] = 0
    boxes = worker.visual_regions(staircase, [dict(x=90, y=70, width=332, height=212)])
    assert [(b['x'], b['passageOrder'], b['passageCount']) for b in boxes] == [(360, 0, 4), (240, 1, 4), (175, 2, 4), (90, 3, 4)],         'A staircase of narration boxes is one block per box, right to left.'
    stacked = np.full((460, 360, 3), 100, np.uint8)
    for x0, y0, x1, y1 in [(150, 40, 250, 206), (140, 196, 290, 420)]:
        stacked[y0:y1, x0:x1] = 0
    for x0, y0, x1, y1 in [(150, 40, 250, 206), (140, 196, 290, 420)]:
        stacked[y0+3:y1-3, x0+3:x1-3] = 255
    for left, tops in [(190, range(60, 150, 22)), (240, range(230, 360, 22)), (210, range(230, 360, 22))]:
        for top in tops:
            stacked[top:top+14, left:left+11] = 0
    boxes = worker.visual_regions(stacked, [dict(x=190, y=60, width=61, height=294)])
    assert [(b['x'], b['y'], b['passageOrder']) for b in boxes] == [(190, 60, 0), (210, 230, 1)], \
        'A narrow box stacked on a wider one steps at its edge: two blocks, not a taper.'
    from unittest.mock import patch
    with patch.object(worker.cv2, 'convexityDefects', side_effect=cv2.error('non-monotonic hull')):
        assert without_source_evidence(worker.visual_regions(original, [region])) == [region], 'Invalid contours must preserve the unsplit source region.'
    assert np.array_equal(diagonal, original)
    print('PASS: vertical, right-to-left and offset two/three-lobe chains keep ordered visual blocks; independent bubbles, narration and folded crops stay distinct.')


def check_visual_neck_regressions():
    import cv2
    import numpy as np
    import worker

    narrow = np.zeros((500, 400), np.uint8)
    cv2.ellipse(narrow, (250, 140), (100, 100), 0, 0, 360, 255, -1)
    cv2.ellipse(narrow, (130, 340), (90, 100), 0, 0, 360, 255, -1)
    cv2.line(narrow, (215, 205), (170, 280), 255, 12)
    tailed = np.zeros((500, 320), np.uint8)
    cv2.fillPoly(tailed, [np.array([(40, 20), (220, 20), (220, 240), (140, 240), (150, 300),
        (120, 350), (260, 410), (125, 375), (100, 450), (20, 420), (20, 210), (40, 200), (20, 160)], np.int32)], 255)
    panel = np.zeros((440, 430), np.uint8)
    cv2.fillPoly(panel, [np.array([(80, 40), (80, 255), (105, 268), (155, 240), (183, 203),
        (178, 279), (220, 310), (374, 376), (374, 40), (203, 40), (186, 61), (173, 40)], np.int32)], 255)
    for silhouette, seed, glyphs, expected in (
        (narrow, dict(x=115, y=85, width=155, height=310), [(250, 90, 15, 90), (120, 310, 15, 80)],
         [(250, 90, 15, 90), (120, 310, 15, 80)]),
        (tailed, dict(x=55, y=55, width=115, height=300),
         [(left, top, 12, 15) for left in (90, 120, 150) for top in (60, 85, 110, 135)]
         + [(left, top, 12, 15) for left in (60, 80, 100) for top in (260, 285, 310, 335)],
         [(90, 60, 72, 90), (60, 260, 52, 90)]),
        (panel, dict(x=110, y=60, width=221, height=227),
         [(111, top, 20, 18) for top in (68, 98, 128, 158, 188)]
         + [(left, top, 20, 18) for left in (252, 292) for top in (76, 106, 136, 166, 196, 226, 256)],
         [(252, 76, 60, 198), (111, 68, 20, 138)])):
        image = np.full((*silhouette.shape, 3), 100, np.uint8)
        image[silhouette != 0] = 0
        image[cv2.erode(silhouette, np.ones((5, 5), np.uint8)) != 0] = 255
        for x, y, width, height in glyphs:
            image[y:y+height, x:x+width] = 0
        for scale in (1, 2):
            source = cv2.resize(image, None, fx=scale, fy=scale, interpolation=cv2.INTER_NEAREST)
            original = source.copy()
            blocks = worker.visual_regions(source, [{key: value*scale for key, value in seed.items()}])
            assert [tuple(block[key] for key in ('x', 'y', 'width', 'height')) for block in blocks] == [
                tuple(value*scale for value in box) for box in expected], blocks
            assert len({block['passageId'] for block in blocks}) == 1
            assert [block['passageOrder'] for block in blocks] == [0, 1]
            assert all(block['passageCount'] == 2 and block['membershipConfidence'] == 'Confirmed'
                       and block['containerCompleteness'] == 'Complete' for block in blocks)
            assert np.array_equal(source, original)
    print('PASS: narrow observed necks and qualified paragraphs behind a tail keep ordered source blocks at two scales.')



def check_empty_mixed_lettering():
    import cv2
    import numpy as np
    import worker

    # TY view 19: a 116x142 detector box with a glyph beside enclosed white space,
    # plus open-paper lettering below. The enclosed support contains no glyph ink.
    image = np.full((200, 160, 3), 255, np.uint8)
    image[35:105, 35:125] = 225
    image[40:100, 40:120] = 255
    image[60:74, 40:54] = 0
    image[115:131, 66:77] = 0
    seed = dict(x=25, y=20, width=116, height=142)
    for rotate in (False, True):
        source = cv2.rotate(image, cv2.ROTATE_90_CLOCKWISE) if rotate else image
        region = dict(x=38, y=25, width=142, height=116) if rotate else seed
        blocks = worker.visual_regions(source, [region])
        for block in blocks:
            x, y, w, h = (block[key] for key in ('x', 'y', 'width', 'height'))
            assert all(type(value) is int for value in (x, y, w, h)), block
            assert w > 0 and h > 0 and x >= 0 and y >= 0, block
            assert x+w <= source.shape[1] and y+h <= source.shape[0], block
        assert without_source_evidence(blocks) == [region], blocks
    print('PASS: empty mixed-paper lettering retains the detector box within the progress coordinate contract.')


def check_mixed_visual_blocks():
    import cv2
    import numpy as np
    import worker

    # Open narration beside a closed, three-lobe balloon in one detector box.
    image = np.full((800, 650, 3), 255, np.uint8)
    support = np.zeros(image.shape[:2], np.uint8)
    for center in ((460, 170), (380, 370), (300, 570)):
        cv2.ellipse(support, center, (85, 125), 0, 0, 360, 255, -1)
    image[support != 0] = 0
    image[cv2.erode(support, np.ones((5, 5), np.uint8)) != 0] = 255
    expected = [(445, 115, 30, 93), (365, 315, 30, 93), (285, 515, 30, 93)]
    for x, y, w, h in expected + [(100, 115, 30, 93)]:
        for top in range(y, y+h, 25):
            image[top:top+18, x:x+w] = 0
    seed = dict(x=90, y=105, width=400, height=520)
    original = image.copy()
    blocks = worker.visual_regions(image, [seed])
    joined = [block for block in blocks if block.get('passageId')]
    assert len(joined) == 3, blocks
    assert [tuple(block[key] for key in ('x', 'y', 'width', 'height')) for block in joined] == expected
    residual = [block for block in blocks if not block.get('passageId')]
    assert len(residual) == 1 and residual[0]['x'] == 100, blocks
    assert residual[0]['sourceEvidenceBounds'][0] <= seed['x']
    assert np.array_equal(image, original)
    known = dict(x=95, y=110, width=40, height=105)
    owned = worker.visual_regions(image, [seed, known])
    assert len(owned) == 4 and without_source_evidence([b for b in owned if not b.get('passageId')]) == [known], owned
    # An independently detected column does not claim another, still-unclaimed narration column.
    for top in range(315, 408, 25):
        image[top:top+18, 100:130] = 0
    unclaimed = worker.visual_regions(image, [seed, known])
    residual = [b for b in unclaimed if not b.get('passageId') and b['y'] >= 300]
    assert len(residual) == 1 and residual[0]['x'] == 100 and residual[0]['y'] == 315, unclaimed
    for source in (np.full_like(image, 255), image.copy()):
        source[100:650, 80:150] = 255
        for left, top in ((90, 120), (120, 155)):
            for row in range(top, top+300, 30):
                source[row:row+18, left:left+18] = 0
        narration = dict(x=85, y=110, width=65, height=360)
        assert without_source_evidence(worker.visual_regions(source, [narration])) == [narration]
    print('PASS: mixed closed lobes retain open narration separately; genuine open/staggered narration stays independent.')


def check_shallow_notches():
    import cv2
    import numpy as np
    import worker

    for scale in (1, 2):
        ink = np.ones(4, dtype=bool)
        across = np.array([0, 1, -1, 0]) * scale
        distant = np.array([168, 200, 250, 309]) * scale
        assert not worker.ink_crosses_segment(ink, across, distant, 16*scale, 2*scale), 'Adjacent tail corners must not veto a neck using distant lettering.'
        assert worker.ink_crosses_segment(ink, across, np.array([8, 9, 10, 11])*scale, 16*scale, 2*scale), 'A finite neck crossed by lettering must still veto a wider cut.'
        assert worker.ink_crosses_segment(ink, across, np.full(4, 18*scale), 16*scale, 2*scale), 'Keep the endpoint tolerance.'
        assert not worker.ink_crosses_segment(ink, across, np.full(4, 19*scale), 16*scale, 2*scale), 'Stop beyond the endpoint tolerance.'
    paper = np.ones((100, 100), np.uint8)
    left = np.zeros_like(paper, bool); left[20:40, 20:30] = True
    right = np.zeros_like(paper, bool); right[20:40, 70:80] = True
    for a, b in (([50, 60], [50, 99]), ([50, 0], [50, 10])):
        assert worker.finite_neck_components(paper, a, b, (left, right), (0, 0)) is None, 'Art concavity below or above narration does not divide its paper.'
    assert worker.finite_neck_components(paper, [50, 0], [50, 99], (left, right), (0, 0)) is not None
    seed = dict(x=90, y=90, width=220, height=105)
    lettering = np.zeros((300, 400), bool)
    for x in (95, 130, 280):
        for y in (95, 130, 165):
            lettering[y:y+24, x:x+24] = True
    lettering[190:193, 282:285] = True  # Punctuation belongs to the right lobe too.
    for depth in (10, 30, None):
        image = np.full((300, 400, 3), 100, np.uint8)
        if depth is None:
            cv2.ellipse(image, (200, 150), (175, 125), 0, 0, 360, (0, 0, 0), -1)
            cv2.ellipse(image, (200, 150), (172, 122), 0, 0, 360, (255, 255, 255), -1)
        else:
            outline = np.array([(40, 75), (90, 40), (150, 40), (200, 40+depth),
                (250, 40), (310, 40), (360, 75), (370, 150), (350, 220), (300, 255),
                (250, 255), (200, 205), (150, 255), (90, 255), (40, 220), (30, 150)], np.int32)
            cv2.fillPoly(image, [outline], (255, 255, 255))
            cv2.polylines(image, [outline], True, (0, 0, 0), 3)
        image[lettering] = 0
        blocks = worker.visual_regions(image, [seed])
        assert len(blocks) == (1 if depth is None else 2), (depth, blocks)
        if depth is None:
            assert not blocks[0].get('passageId'), blocks
        else:
            assert len({b['passageId'] for b in blocks}) == 1
            assert [b['passageOrder'] for b in blocks] == [0, 1]
            assert all(b['passageCount'] == 2 and b['membershipConfidence'] == 'Confirmed'
                       and b['containerCompleteness'] == 'Complete' for b in blocks)
            assert blocks[0]['x'] > blocks[1]['x']
        owners = np.zeros(lettering.shape, np.uint8)
        for b in blocks:
            owners[b['y']:b['y']+b['height'], b['x']:b['x']+b['width']] += 1
        assert np.all(owners[lettering] == 1), (depth, 'lost or duplicate lettering/punctuation')
    print('PASS: shallow/deep opposing notches and single oval preserve ordered, exclusive lettering ownership.')


def check_visual_sources(root):
    """Optional private, saved-pixel regressions; no detection, recognition or model calls."""
    import cv2
    import numpy as np
    import worker

    # Hand-annotated lettering areas in the marked sources, independent of emitted child bounds.
    cases = [
        (20, (2145, 358, 184, 126), [(2303, 369, 24, 88), (2147, 368, 68, 116)]),
        (10, (1547, 1306, 236, 191), [(1650, 1310, 133, 187), (1547, 1310, 78, 85)]),
        (12, (703, 308, 174, 253), [(845, 308, 32, 130), (703, 400, 135, 161)]),
        (14, (2375, 1364, 221, 227), [(2510, 1370, 86, 221), (2375, 1364, 38, 150)]),
        (17, (1012, 1441, 398, 260), [(1330, 1441, 80, 260), (1150, 1441, 120, 240), (1012, 1500, 78, 195)]),
        (16, (2765, 273, 320, 741), [(3020, 300, 60, 290), (2920, 420, 80, 280), (2795, 750, 122, 264)]),
    ]
    for view, seed, areas in cases:
        path = root / f'trial-{view+1:02}' / f'view-{view:02}.captured-view.png'
        image = cv2.imread(str(path))
        assert image is not None, path
        for scale in (1, 2) if view == 14 else (1,):
            source = cv2.resize(image, None, fx=scale, fy=scale, interpolation=cv2.INTER_NEAREST)
            bounds = dict(zip(('x', 'y', 'width', 'height'), (v*scale for v in seed)))
            if view == 20:
                bounds['sourceEvidenceBounds'] = [2084, 325, 299, 231]
            blocks = worker.visual_regions(source, [bounds])
            joined = [block for block in blocks if block.get('passageId')]
            assert len(joined) == len(areas), (view, scale, blocks)
            assert len({block['passageId'] for block in joined}) == 1
            assert [block['passageOrder'] for block in joined] == list(range(len(areas)))
            assert all(block['passageCount'] == len(areas) and block['membershipConfidence'] == 'Confirmed' for block in joined)
            for block, area in zip(joined, areas):
                x, y, w, h = [v*scale for v in area]
                bx, by, bw, bh = (block[key] for key in ('x', 'y', 'width', 'height'))
                assert x-25*scale <= bx and y-25*scale <= by and bx+bw <= x+w+25*scale and by+bh <= y+h+25*scale, (view, block, area)
                ink = source[y:y+h, x:x+w].min(axis=2) < 220
                covered = np.zeros_like(ink)
                covered[max(0, by-y):min(h, by-y+bh), max(0, bx-x):min(w, bx-x+bw)] = True
                assert not np.any(ink & ~covered), (view, 'lost lettering/punctuation', np.count_nonzero(ink & ~covered))
                owners = np.zeros_like(ink, dtype=np.uint8)
                for other in blocks:
                    ox, oy, ow, oh = (other[key] for key in ('x', 'y', 'width', 'height'))
                    left, top = max(0, ox-x), max(0, oy-y)
                    right, bottom = min(w, ox+ow-x), min(h, oy+oh-y)
                    if left < right and top < bottom:
                        owners[top:bottom, left:right] += 1
                assert np.all(owners[ink] == 1), (view, 'lost or duplicate lettering/punctuation')
            if view == 20:
                assert len(blocks) == 2 and all(b['containerCompleteness'] == 'Complete' for b in blocks)
                assert [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in blocks] == areas
                x, y, w, h = seed
                ink = source[y:y+h, x:x+w].min(axis=2) < 220
                owners = np.zeros_like(ink, dtype=np.uint8)
                for b in blocks:
                    owners[b['y']-y:b['y']-y+b['height'], b['x']-x:b['x']-x+b['width']] += 1
                assert np.all(owners[ink] == 1), 'Every native region-11 ink pixel needs exactly one owner.'
            if view == 16:
                residual = [block for block in blocks if not block.get('passageId')]
                assert len(residual) == 1 and residual[0]['sourceEvidenceBounds'] == [2445, 0, 960, 1334]
                # Face starts to the right of the residual and below the middle lobe.
                face = (3005, 710, 95, 130)
                assert all(not (b['x'] < face[0]+face[2] and b['x']+b['width'] > face[0]
                               and b['y'] < face[1]+face[3] and b['y']+b['height'] > face[1]) for b in blocks)
                narration = dict(x=2675, y=330, width=120, height=400)
                assert without_source_evidence(worker.visual_regions(image, [narration])) == [narration]
                known = dict(x=2669, y=322, width=120, height=428)
                owned = worker.visual_regions(image, [bounds, known])
                assert len(owned) == 4 and len([b for b in owned if b.get('passageId')]) == 3, owned
                assert without_source_evidence([b for b in owned if not b.get('passageId')]) == [known], owned
        print(f'PASS: saved v{view} ordered lobes, complete annotated lettering, passage identity and local recognition crops.')

    # V9 boundaries and the unmarked ordinary balloon, from the same saved captured views.
    for view, seed, expected in [
        (16, (1477, 1245, 290, 246), [(1620, 1248, 143, 241), (1483, 1272, 29, 112)]),
        (17, (2412, 891, 428, 234), [(2773, 891, 67, 204), (2664, 934, 31, 191), (2416, 906, 181, 211)]),
        (7, (2367, 338, 315, 246), [(2561, 341, 121, 238), (2370, 342, 105, 224)]),
        (15, (2112, 326, 453, 301), [(2426, 331, 139, 210), (2287, 334, 66, 271), (2116, 348, 83, 133)]),
        (15, (2520, 1003, 188, 420), [(2564, 1004, 143, 163), (2521, 1229, 68, 194)]),
        (14, (1254, 1538, 145, 242), [(1254, 1538, 145, 242)]),
        (22, (2575, 877, 144, 198), [(2575, 877, 144, 198)]),
    ]:
        image = cv2.imread(str(root / f'trial-{view+1:02}' / f'view-{view:02}.captured-view.png'))
        bounds = dict(zip(('x', 'y', 'width', 'height'), seed))
        blocks = worker.visual_regions(image, [bounds])
        actual = [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in blocks]
        assert actual == expected, (view, actual)
        if len(expected) > 1:
            assert [b['passageOrder'] for b in blocks] == list(range(len(expected)))
            assert all(b['passageCount'] == len(expected) and b['membershipConfidence'] == 'Confirmed' for b in blocks)
        else:
            assert not blocks[0].get('passageId'), blocks
            crop = worker.recognition_parts(image, blocks[0])
            assert crop, 'The intact ordinary balloon must still reach recognition.'
        print(f'PASS: saved v{view} negative control {seed}: intact lettering and {len(expected)} visual blocks.')

def membership_source_cases():
    """Authored source geometry/order, independent of detector/recognizer output."""
    import cv2
    import numpy as np
    for count in (2, 3):
        image = np.full((750, 500, 3), 100, np.uint8)
        glyphs = []
        silhouette = np.zeros(image.shape[:2], np.uint8)
        for index in range(count):
            center = (220, 140 + index * 190)
            axes = [(52, 90), (78, 110), (62, 98)][index]
            cv2.ellipse(silhouette, center, axes, 0, 0, 360, 255, -1)
            glyphs.append((205, 95+index*190, 31, 63))
        image[silhouette != 0] = 0
        image[cv2.erode(silhouette, np.ones((5, 5), np.uint8)) != 0] = 255
        for index in range(count):
            for top in range(95+index*190, 170+index*190, 25):
                image[top:top+13, 205:216] = 0
                image[top:top+13, 225:236] = 0
        region = dict(x=195, y=90, width=50, height=(count-1)*190+90)
        yield f'unequal-vertical-{count}', image, region, glyphs
        rotated = cv2.rotate(image, cv2.ROTATE_90_CLOCKWISE)
        bounds = dict(x=image.shape[0]-region['y']-region['height'], y=region['x'], width=region['height'], height=region['width'])
        rotated_glyphs = [(image.shape[0]-y-h, x, h, w) for x, y, w, h in glyphs]
        yield f'unequal-horizontal-rtl-{count}', rotated, bounds, rotated_glyphs
    for count in (2, 3):
        image = np.full((600, 650, 3), 100, np.uint8)
        silhouette = np.zeros(image.shape[:2], np.uint8)
        centers = [(430, 120), (340, 235), (220, 360)][:count]
        axes = [(50, 75), (100, 100), (100, 100)][:count]
        glyphs = []
        for (cx, cy), radius in zip(centers, axes):
            cv2.ellipse(silhouette, (cx, cy), radius, 0, 0, 360, 255, -1)
            glyphs.append((cx-5 if len(glyphs) == 0 else cx-50, cy-35 if len(glyphs) == 0 else cy-30, 29 if len(glyphs) == 0 else 69, 45))
        image[silhouette != 0] = 0
        image[cv2.erode(silhouette, np.ones((5, 5), np.uint8)) != 0] = 255
        for left, top, _, _ in glyphs:
            image[top:top+45, left:left+9] = 0
            image[top:top+45, left+20:left+29] = 0
            if left != glyphs[0][0]:
                image[top:top+45, left+60:left+69] = 0
        left, top = min(g[0] for g in glyphs)-5, min(g[1] for g in glyphs)-5
        right, bottom = max(g[0]+g[2] for g in glyphs)+5, max(g[1]+g[3] for g in glyphs)+5
        yield f'unequal-diagonal-{count}', image, dict(x=left, y=top, width=right-left, height=bottom-top), glyphs


def check_membership_matrix():
    import hashlib
    import math
    from types import SimpleNamespace
    import cv2
    import numpy as np
    import worker
    golden = json.loads((Path(__file__).resolve().parent.parent / 'tests/replay/fixtures/passage-membership-source-v1.json').read_text())
    sources = list(membership_source_cases())
    assert [case[0] for case in sources] == [case['id'] for case in golden['cases']]
    for (name, image, region, glyphs), expected in zip(sources, golden['cases']):
        assert hashlib.sha256(image.tobytes()).hexdigest() == expected['rawBgrSha256'], name
        assert region == expected['detectorRegion'] and list(image.shape) == expected['shape'], name
        assert [list(box) for box in glyphs] == expected['expected']['orderedSourceInkBounds'], name
        count = expected['expected']['count']
        # Fresh observations at each zoom: transformed pixels do not reuse old source hashes.
        for scale in expected['zoomSequence']:
            frame = cv2.resize(image, None, fx=scale, fy=scale, interpolation=cv2.INTER_NEAREST)
            bounds = {key: round(value*scale) for key, value in region.items()}
            saved = frame.copy()
            detector = SimpleNamespace(detect=lambda _: [bounds.copy()])
            recognizer = SimpleNamespace(recognize=lambda crops: [f'clause-{i}' for i in range(len(crops))])
            events = []
            result = worker.process_image(frame, 'ja', None, detector, lambda: recognizer, True, events.append)
            blocks = result['regions']
            assert len(blocks) == count, (name, scale, blocks)
            assert [b['passageOrder'] for b in blocks] == list(range(count)), (name, scale, blocks)
            assert all(b['passageCount'] == count and b['membershipConfidence'] == 'Confirmed' for b in blocks)
            for block, glyph in zip(blocks, glyphs):
                gx, gy = [math.ceil(v*scale) for v in glyph[:2]]
                right, bottom = [math.ceil((glyph[i]+glyph[i+2])*scale) for i in (0, 1)]
                assert block['x'] <= gx and block['y'] <= gy and block['x']+block['width'] >= right and block['y']+block['height'] >= bottom, (name, scale, block, glyph)
            assert np.array_equal(frame, saved)
            assert result['reused'] == 0
            assert [worker.passage_metadata(b) for b in events[0]['detected']] == [worker.passage_metadata(b) for b in blocks]
    # Fresh first-two lettering crop cannot invent completeness for the unseen third.
    cropped = image[:300].copy()
    cropped_bounds = dict(x=285, y=80, width=174, height=175)
    detector = SimpleNamespace(detect=lambda _: [cropped_bounds.copy()])
    result = worker.process_image(cropped, 'ja', None, detector, lambda: recognizer)
    assert all(b['membershipConfidence'] == 'Unknown' for b in result['regions']), result
    assert all(b['textCompleteness'] == 'Complete' for b in result['regions']), result
    assert not any(b.get('passageCount') == 2 and b['membershipConfidence'] == 'Confirmed' for b in result['regions']), result
    # Plain shared paper never supplies grouping evidence or an unknown continuation.
    for role in ('narration', 'chart-label', 'sign'):
        paper = np.full((300, 400, 3), 255, np.uint8)
        paper[95:140, 180:189] = 0
        paper[95:140, 200:209] = 0
        bounds = dict(x=175, y=90, width=39, height=55)
        result = worker.process_image(paper, 'ja', None, SimpleNamespace(detect=lambda _: [bounds.copy()]), lambda: recognizer)
        assert len(result['regions']) == 1 and result['regions'][0]['membershipConfidence'] == 'Confirmed' and result['regions'][0]['textCompleteness'] == 'Complete', (role, result)
        assert result['regions'][0].get('passageId') is None, (role, result)
    single = np.full((300, 400, 3), 100, np.uint8)
    cv2.ellipse(single, (200, 30), (100, 125), 0, 0, 360, (0, 0, 0), -1)
    cv2.ellipse(single, (200, 30), (97, 122), 0, 0, 360, (255, 255, 255), -1)
    single[95:140, 180:189] = 0
    single[95:140, 200:209] = 0
    result = worker.process_image(single, 'ja', None, SimpleNamespace(detect=lambda _: [bounds.copy()]), lambda: recognizer)
    assert result['regions'][0]['textCompleteness'] == 'Complete' and result['regions'][0]['membershipConfidence'] == 'Confirmed', result
    print('PASS: source-annotated unequal two/three-lobe vertical/horizontal/diagonal membership and order survive fresh zoom observations; hidden-third source stays unresolved; neutral narration/chart/sign paper and complete lettering in a clipped single container remain eligible.')


def check_pixel_arithmetic():
    """Rewritten pixel arithmetic against the plain form it stands for, or against a drawn answer."""
    import numpy as np
    import lettering
    import ownership
    import worker

    page = np.random.default_rng(7).integers(0, 256, (60, 90, 3), np.uint8)
    page[10:40, 20:70] = page[10:40, 20:70] // 96 * 96
    assert np.array_equal(worker.darkest(page), page.min(axis=2))
    modes, counts = np.unique((page[::2, ::2]//16).reshape(-1, 3), axis=0, return_counts=True)
    assert lettering.common_colours(page) == [(modes[i]*16+7).tolist() for i in np.argsort(counts)[-6:][::-1]]
    lab = np.float32(page) / 7
    assert np.array_equal(ownership.squared_distance(lab, lab[0, 0]), np.sum((lab-lab[0, 0])**2, axis=-1))
    crop = np.full((100, 200, 3), 255, np.uint8)
    crop[40:60, 60:120] = (30, 30, 200)
    assert worker.prepare_recognition_images([crop])[0].size == (76, 36), 'Enclosed coloured lettering keeps its own margin.'
    letters = np.zeros((140, 260), np.uint8)
    sheet = np.full((140, 260, 3), (190, 215, 235), np.uint8)
    for left, colour in ((30, (20, 20, 20)), (100, (40, 40, 200)), (170, (200, 60, 30))):
        letters[30:110, left:left+60] = 1
        sheet[30:110, left:left+60] = colour
    support = np.float32(letters) * .9
    ownership.hysteresis(support)[:] = 5
    assert np.array_equal(ownership.hysteresis(support), letters), 'Callers mark the plane they are given.'
    ink, reason = ownership.ink_plane(sheet, support, 20)
    assert reason is None and np.array_equal(ink, letters), 'Ink is what differs from the paper around the lettering.'
    print('PASS: darkest channel, colour counts, distances, coloured crops, remembered support and ink equal their plain forms.')


def check_box_selection():
    import numpy as np
    import worker

    # Two columns, a third beside them and one elsewhere; a paragraph over the first two and a larger one over all three.
    boxes = [(100, 100, 80, 200, .9), (190, 100, 80, 200, .85), (280, 100, 100, 200, .8), (600, 100, 80, 200, .7),
             (100, 100, 170, 200, .6), (100, 100, 280, 200, .5)]
    kept = worker.select_text_boxes(np.array([[x+w/2, y+h/2, w, h, score, 1] for x, y, w, h, score in boxes], np.float32))
    assert np.rint(kept).tolist() == [[600, 100, 80, 200], [100, 100, 280, 200]], kept
    print('PASS: a paragraph takes in its columns and the smaller paragraph found before it; a column elsewhere stays.')


def check_paragraph_refinement():
    import types
    import numpy as np
    import worker

    image = np.full((400, 1000, 3), 255, np.uint8)
    regions = [dict(x=100, y=100, width=80, height=100, vertical=True),
               dict(x=196, y=100, width=44, height=55, vertical=True),
               dict(x=300, y=280, width=30, height=80, vertical=True)]
    detector = worker.Detector.__new__(worker.Detector)
    detector.input_name = 'image'
    # The existing focused view starts eight pixels before the first column.
    scale = 1024/400
    proposal = [(100-92+140/2)*scale, 150*scale, 140*scale, 100*scale, .3, 1]
    detector.session = types.SimpleNamespace(run=lambda *_: [np.array([[proposal]], np.float32)])
    before = image.copy()
    refined = detector.refine_regions(image, regions)
    assert len(refined) == 2 and refined[-1] == dict(x=100, y=100, width=140, height=100, vertical=False), refined
    assert np.array_equal(image, before) and len(regions) == 3
    # A divider separates white bubble interiors; a dark background is unsupported.
    image[100:200, 188:192] = 0
    assert detector.refine_regions(image, regions) == regions
    image[:] = 128
    assert detector.refine_regions(image, regions) == regions
    print('PASS: supported adjacent paper columns merge without changing source pixels; separated bubbles and dark art stay distinct.')


def check_narrow_container():
    import cv2
    import numpy as np
    import worker

    image = np.full((700, 250, 3), 255, np.uint8)
    cv2.rectangle(image, (50, 30), (92, 650), (160, 160, 160), 1)
    for y in range(42, 635, 17):
        image[y:y+10, 62:73] = (y//17, y//17, y//17)
        image[y:y+4, 79:82] = (40, 40, 40)
    before = image.copy()
    regions = worker.narrow_container_regions(image, [])
    assert len(regions) == 1, regions
    region = regions[0]
    assert region['foldColumn'] and region['height'] > region['width'] * 12
    assert worker.narrow_container_regions(image, [region]) == []
    folded, = worker.recognition_crops(image, region)
    x, y, width, height = (region[k] for k in ('x', 'y', 'width', 'height'))
    crop = image[y:y+height, x:x+width]
    assert folded.shape[0] < height / 2 and folded.shape[1] > width * 2
    assert np.count_nonzero(folded < 220) == np.count_nonzero(crop < 220)
    count = (folded.shape[1]-16) // (width+8)
    columns = [folded[:, 8+i*(width+8):8+i*(width+8)+width] for i in range(count-1, -1, -1)]
    actual_rows = np.concatenate([column[np.any(column < 220, axis=(1, 2))] for column in columns])
    assert np.array_equal(actual_rows, crop[np.any(crop < 220, axis=(1, 2))]), 'Column reading order changed'
    assert np.array_equal(image, before)
    image[29:32, 65:77] = 255
    assert worker.narrow_container_regions(image, []) == [], 'Open border accepted'
    image[:] = 255
    cv2.rectangle(image, (50, 30), (92, 650), (160, 160, 160), 1)
    assert worker.narrow_container_regions(image, []) == [], 'Empty frame accepted'
    # At the limits: the smallest frame, as thick as it may be, and the squarest one.
    for width, thick in ((18, 3), (25, 1)):
        image[:] = 255
        image[30:330, 50:50+width] = 160
        image[30+thick:330-thick, 50+thick:50+width-thick] = 255
        for y in range(45, 315, 12):
            image[y:y+4, 56:44+width] = 40
        region, = worker.narrow_container_regions(image, [])
        assert [region[k] for k in ('x', 'y', 'width', 'height')] == [53, 33, width-6, 294], region
    print('PASS: closed narrow text columns recover once and fold without losing ink; open and empty frames stay excluded.')


def check_angled_crop():
    import types
    from unittest.mock import patch
    import cv2
    import numpy as np
    import worker

    quad = worker.vertical_quad([[40, 280], [70, 30], [90, 32], [60, 282]])
    assert quad.tolist() == [[70, 30], [90, 32], [60, 282], [40, 280]]
    image = np.full((320, 150, 3), 128, np.uint8)
    segmentation = np.zeros(image.shape[:2], np.float32)
    for y in range(60, 250, 20):
        x = round(80 - .12 * (y - 30))
        image[y:y+8, x-5:x+5] = 255
        segmentation[y:y+8, x-5:x+5] = 1
    # A thin end stroke can be absent from the trained segmentation.
    image[43:45, 72:89] = 255
    before = image.copy()
    region = worker.angled_region(image, segmentation, quad)
    assert region is not None and region['y'] <= 43
    crop = worker.recognition_crops(image, region)[0]
    assert crop.shape[:2] == tuple(reversed(region['recognitionSize']))
    assert (cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) >= 230).any()
    assert set(np.unique(crop)) == {0, 255}, 'Qualified bright lettering must have a clean recognition background.'
    plain, = worker.recognition_crops(image, dict(region, recognitionSize=[2000, 1001]))
    assert plain.shape[:2] == (min(320, region['y']+region['height']+8)-max(0, region['y']-8),
                               min(150, region['x']+region['width']+8)-max(0, region['x']-8)), 'Over-budget rectification must use the plain crop.'
    assert np.array_equal(image, before)
    assert worker.angled_region(image, segmentation, worker.vertical_quad(
        [[70, 30], [90, 30], [90, 280], [70, 280]])) is None
    # A one-column gap separates supported passages; sparse strokes stay excluded.
    columns = np.full((160, 100, 3), 128, np.uint8)
    support = np.zeros(columns.shape[:2], np.float32)
    for left in (10, 23, 50):
        for y in range(30, 130, 10):
            depth = 4 if left < 50 else 1
            columns[y:y+depth, left:left+12] = 255
            support[y:y+depth, left:left+12] = .95
    quads = worker.angled_columns(columns, support, [[0, 0, 100, 160]], 0)
    assert len(quads) == 2 and quads[0][:, 0].max() < quads[1][:, 0].max()
    columns[:] = 128
    support[:] = 0
    for left, end in ((10, 140), (30, 80)):
        for y in range(20, end, 10):
            columns[y:y+2, left:left+12] = 255
            support[y:y+2, left:left+12] = .95
    quads = worker.angled_columns(columns, support, [[0, 0, 100, 160]], 0)
    assert len(quads) == 1 and quads[0][:, 0].max() < 30, 'Lower-density recovery requires a long column.'
    detector = worker.Detector.__new__(worker.Detector)
    detector.input_name = 'image'
    detector.session = types.SimpleNamespace(run=lambda *args: [np.array(
        [[[240, 512, 100, 400, .9, 1]]], np.float32)])
    with patch.object(detector, 'refine_regions', side_effect=RuntimeError('simulated recovery failure')):
        assert len(detector.detect(image)) == 1
    with patch.object(detector, 'refine_regions', side_effect=lambda _image, regions, **kw: regions + [dict(x=0, y=0, width=1, height=1)]), \
            patch.object(worker, 'outlined_regions', side_effect=RuntimeError('simulated outline failure')):
        assert len(detector.detect(image)) == 2
    print('PASS: tilted vertical corners, unsupported end stroke and source pixels survive rectification; upright lines remain unchanged.')


def check_shared_bands():
    """A block box that cuts the first line of the box below it ends where that box begins."""
    import numpy as np
    import worker

    keys = ('x', 'y', 'width', 'height')
    plate = np.full((260, 300, 3), (127, 135, 230), np.uint8)
    plate[:, 20:28] = plate[:, 272:280] = (72, 84, 220)       # the plate's frame runs through both boxes
    for top in (30, 80):                                      # the block's two rows
        for left in range(60, 240, 40):
            plate[top:top+30, left:left+30] = 255
    for left in range(50, 250, 20):                           # the line below, with a blended first row
        plate[149, left:left+14] = (170, 175, 240)
        plate[150:180, left:left+14] = 0
    block, line = dict(x=20, y=20, width=260, height=140), dict(x=40, y=149, width=220, height=40)

    def boxes(image, regions):
        return [tuple(region[key] for key in keys) for region in worker.part_shared_bands(image, regions)]

    assert boxes(plate, [block, line]) == [(20, 20, 260, 129), (40, 149, 220, 40)], boxes(plate, [block, line])
    assert boxes(plate, [line, block]) == [(40, 149, 220, 40), (20, 20, 260, 129)]
    # The same pair lying on its side (columns shared instead of rows), and both mirrored (the line comes first).
    turned = [dict(x=r['y'], y=r['x'], width=r['height'], height=r['width']) for r in (block, line)]
    assert boxes(plate.transpose(1, 0, 2).copy(), turned) == [(20, 20, 129, 260), (149, 40, 40, 220)]
    flipped = [dict(r, y=260-r['y']-r['height']) for r in (block, line)]
    assert boxes(plate[::-1].copy(), flipped) == [(20, 111, 260, 129), (40, 71, 220, 40)], boxes(plate[::-1].copy(), flipped)
    # Lettering of the block's own beside the shared rows: the block keeps its box.
    own = plate.copy()
    own[150:158, 262:270] = 255
    assert boxes(own, [block, line]) == [(20, 20, 260, 140), (40, 149, 220, 40)]
    # A line the block holds whole (its edge cuts nothing) has no single owner by this rule.
    whole = dict(block, height=165)
    assert boxes(plate, [whole, line]) == [(20, 20, 260, 165), (40, 149, 220, 40)]
    # No clear band where the lower box begins (it starts inside the block's second row).
    inside = dict(line, y=100, height=89)
    assert boxes(plate, [block, inside]) == [(20, 20, 260, 140), (40, 100, 220, 89)]
    # Lobes of one passage are parted by their own rule.
    lobes = [dict(block, passageId='p'), dict(line, passageId='p')]
    assert boxes(plate, lobes) == [(20, 20, 260, 140), (40, 149, 220, 40)]
    print('PASS: a box that cuts another box\'s line ends where that box begins; unclear cases keep their boxes.')


def check_visual_paragraphs():
    from types import SimpleNamespace
    import cv2
    import numpy as np
    import worker

    def balloon(columns, rows):
        image = np.full((420, 400, 3), 100, np.uint8)
        cv2.ellipse(image, (200, 210), (175, 185), 0, 0, 360, (0, 0, 0), -1)
        cv2.ellipse(image, (200, 210), (172, 182), 0, 0, 360, (255, 255, 255), -1)
        for left in columns:
            for top in rows:
                image[top:top+20, left:left+20] = 0
        return image

    region = dict(x=65, y=90, width=245, height=190)
    image = balloon((70, 100, 130, 220, 250, 280), range(100, 250, 28))
    original = image.copy()
    expected = [(220, 100, 80, 160), (70, 100, 80, 160)]
    blocks = worker.visual_regions(image, [region])
    assert [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in blocks] == expected, blocks
    assert len({tuple(b['sourceEvidenceBounds']) for b in blocks}) == 1
    assert all(b['membershipConfidence'] == 'Confirmed' and b['containerCompleteness'] == 'Complete' for b in blocks)
    assigned = np.zeros(image.shape[:2], np.uint8)
    for b in blocks:
        assigned[b['y']:b['y']+b['height'], b['x']:b['x']+b['width']] += 1
    for left in (70, 100, 130, 220, 250, 280):
        for top in range(100, 250, 28):
            assert np.all(assigned[top:top+20, left:left+20] == 1)
    assert np.array_equal(image, original)
    events = []
    detector = SimpleNamespace(detect=lambda _: [region.copy()])
    recognizer = SimpleNamespace(recognize=lambda crops: [f'paragraph-{index}' for index in range(len(crops))])
    final = worker.process_image(image, 'ja', None, detector, lambda: recognizer, True, events.append)
    assert [b['text'] for b in final['regions']] == ['paragraph-0', 'paragraph-1'], final
    assert len({b['passageId'] for b in final['regions']}) == 1
    assert [b['passageOrder'] for b in final['regions']] == [0, 1]
    assert all(b['passageCount'] == 2 for b in final['regions'])
    for detected, recognized in zip(events[0]['detected'], final['regions']):
        assert worker.passage_metadata(detected) == worker.passage_metadata(recognized)
        assert all(detected[key] == recognized[key] for key in ('x', 'y', 'width', 'height', 'sourceAssociationId'))
    # One sentence running on across the gap (評価5はくだらない|出来栄え) stays two lobes of one passage: translated
    # whole, its Thai distributed (the reader marks a merged two-lobe balloon as a split error).
    run_on = SimpleNamespace(recognize=lambda crops: ['くだらない'] * (len(crops) - 1) + ['出来栄え'])
    lobes = worker.process_image(image, 'ja', None, detector, lambda: run_on)['regions']
    assert [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in lobes] == expected, lobes
    assert len({b['passageId'] for b in lobes}) == 1 and all('paragraphOf' not in b for b in lobes)

    ruby = original.copy()
    for top in range(105, 250, 14):
        ruby[top:top+8, 155:163] = 0
    ruby_blocks = worker.visual_regions(ruby, [region])
    assert len(ruby_blocks) == 2 and ruby_blocks[1]['x']+ruby_blocks[1]['width'] == 163, ruby_blocks
    for top in range(100, 250, 28):
        ruby[top:top+20, 220:300] = 255
    assert without_source_evidence(worker.visual_regions(ruby, [region])) == [region], 'Ruby beside one body group is not a paragraph.'

    bridged = original.copy()
    bridged[170:173, 140:230] = 0
    assert without_source_evidence(worker.visual_regions(bridged, [region])) == [region], 'A paragraph separator cannot cross lettering.'
    even = balloon(range(70, 300, 30), range(100, 250, 28))
    assert without_source_evidence(worker.visual_regions(even, [region])) == [region], 'Ordinary column spacing is not a paragraph.'
    punctuation = balloon((70, 100, 130), range(100, 250, 28))
    punctuation[110:118, 220:228] = 0
    punctuation[140:148, 220:228] = 0
    assert without_source_evidence(worker.visual_regions(punctuation, [region])) == [region], 'A punctuation island is not a paragraph.'
    for key, value in [('foldColumn', True), ('recognitionPerspective', np.eye(3).tolist()),
                       ('recognitionAffine', [[1, 0, 0], [0, 1, 0]])]:
        transformed = dict(region, **{key: value}, recognitionSize=[245, 190])
        assert without_source_evidence(worker.visual_regions(original, [transformed])) == [transformed]
    opened = original.copy()
    opened[:105, 165:205] = 255
    assert without_source_evidence(worker.visual_regions(opened, [region])) == [region], 'Open page paper cannot confirm paragraph membership.'
    clipped = original[90:]
    clipped_region = dict(region, y=0)
    assert without_source_evidence(worker.visual_regions(clipped, [clipped_region])) == [clipped_region], 'A clipped container cannot confirm paragraphs.'

    horizontal = balloon((), ())
    for columns, rows in [((160, 190), (80, 108, 136)), ((130, 160), (220, 248, 276, 304))]:
        for left in columns:
            for top in rows:
                horizontal[top:top+20, left:left+20] = 0
    horizontal_region = dict(x=125, y=75, width=90, height=255)
    blocks = worker.visual_regions(horizontal, [horizontal_region])
    assert [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in blocks] == [
        (160, 80, 50, 76), (130, 220, 50, 104)], blocks
    ordinary = balloon((130, 160, 190), range(80, 310, 28))
    assert without_source_evidence(worker.visual_regions(ordinary, [horizontal_region])) == [horizontal_region]
    single_column = balloon((160,), (80, 108, 136, 220, 248, 276, 304))
    assert without_source_evidence(worker.visual_regions(single_column, [horizontal_region])) == [horizontal_region], 'A pause in one column is not a paragraph.'
    stepped = np.full((420, 360, 3), 100, np.uint8)
    containers = [(100, 30, 200, 190), (80, 180, 220, 380)]
    for left, top, right, bottom in containers:
        stepped[top:bottom, left:right] = 0
    for left, top, right, bottom in containers:
        stepped[top+3:bottom-3, left+3:right-3] = 255
    for top in (60, 88, 116, 230, 258, 286, 314):
        for left in (120, 150):
            stepped[top:top+20, left:left+20] = 0
    blocks = worker.visual_regions(stepped, [dict(x=115, y=55, width=60, height=285)])
    assert [tuple(b[key] for key in ('x', 'y', 'width', 'height')) for b in blocks] == [
        (120, 60, 50, 76), (120, 230, 50, 104)], 'Rejecting paragraph evidence must retain the vertical contour path.'
    print('PASS: closed visual paragraphs retain ordered passage metadata and ruby; a sentence running on across the gap stays two lobes of one passage; ordinary spacing, punctuation, crossed ink, transformed inputs and open containers stay unsplit.')


def check_grouped_lobes():
    import cv2
    import numpy as np
    import worker

    def balloon(gap):
        # Two lobes overlapping so deeply that they pinch less than a neck, three glyph columns in each.
        image = np.full((420, 560, 3), 200, np.uint8)
        for cx in (190, 310):
            cv2.ellipse(image, (cx, 210), (110, 140), 0, 0, 360, (0, 0, 0), 4)
        for cx in (190, 310):
            cv2.ellipse(image, (cx, 210), (106, 136), 0, 0, 360, (255, 255, 255), -1)
        left = 250 - gap / 2
        for start in (left - 3*27 + 8, left + gap):
            for column in range(3):
                for glyph in range(6):
                    x, y = int(start + column*27), 130 + glyph*28
                    cv2.rectangle(image, (x, y), (x+19, y+19), (0, 0, 0), -1)
        ink = np.argwhere(image.min(axis=2) < 50)
        return image, dict(x=int(ink[:, 1].min()), y=125, width=int(np.ptp(ink[:, 1]) + 1), height=180, vertical=True)

    image, region = balloon(34)
    parts = worker.visual_regions(image, [region])
    assert len(parts) == 2 and parts[0]['x'] > parts[1]['x'] and parts[0]['passageId'] == parts[1]['passageId'], parts
    image, region = balloon(8)
    assert len(worker.visual_regions(image, [region])) == 1, 'Evenly spaced columns are one balloon.'
    print('PASS: column groups apart by a wide gap split at a shallow pinch into one joined passage; even columns stay whole.')


def check_separate_balloons():
    import cv2
    import numpy as np
    import worker

    # One detector column over a line in a tall balloon and a short reply in a small balloon below-left of it.
    image = np.full((420, 360, 3), 150, np.uint8)
    for (cx, cy), (ax, ay) in (((220, 140), (60, 120)), ((120, 330), (45, 60))):
        cv2.ellipse(image, (cx, cy), (ax, ay), 0, 0, 360, (0, 0, 0), 3)
        cv2.ellipse(image, (cx, cy), (ax-3, ay-3), 0, 0, 360, (255, 255, 255), -1)
    for y in range(60, 200, 30):
        cv2.rectangle(image, (225, y), (245, y+20), (0, 0, 0), -1)
    for y in (300, 330):
        cv2.rectangle(image, (112, y), (128, y+16), (0, 0, 0), -1)
    parts = worker.visual_regions(image, [dict(x=112, y=60, width=134, height=286, vertical=True)])
    assert len(parts) == 2 and parts[0]['x'] >= 225 and parts[1]['x'] <= 112 and 'passageId' not in parts[0], parts
    print('PASS: one column box over two separate balloons becomes one region per balloon.')


def check_outlined_heading():
    import cv2
    import numpy as np
    import worker

    image = np.full((260, 360, 3), 255, np.uint8)
    for x, y in ((50, 160), (130, 140), (210, 120)):
        cv2.rectangle(image, (x, y), (x+60, y+40), (0, 0, 0), 3)
    before = image.copy()
    regions = worker.outlined_regions(image, [])
    assert len(regions) == 1 and not regions[0]['vertical']
    region = regions[0]
    crop = worker.recognition_crops(image, region)[0]
    assert crop.shape[:2] == tuple(reversed(region['recognitionSize']))
    assert np.array_equal(image, before) and not worker.outlined_regions(image, regions)
    image[110:175, 205:280] = 255
    assert not worker.outlined_regions(image, []), 'Two isolated outline shapes are insufficient.'
    lattice = np.full((300, 360, 3), 255, np.uint8)
    for row in range(3):
        for x, y in ((50, 160), (130, 140), (210, 120)):
            cv2.rectangle(lattice, (x, y - 50 * row), (x+60, y+40 - 50 * row), (0, 0, 0), 3)
    assert not worker.outlined_regions(lattice, []), 'A window lattice is rows of holes, not outlined lettering.'
    print('PASS: repeated slanted outline interiors rectify once without changing the source; isolated pairs and lattices stay excluded.')


def check_heading_rows():
    import cv2
    import numpy as np
    import worker

    def row(tops, size=50, left=14, pitch=100, shape=(84, 400), tone=255):
        crop = np.full((*shape, 3), tone, np.uint8)
        for index, top in enumerate(tops):
            x = left+index*pitch
            cv2.rectangle(crop, (x, top), (x+size, top+size), (0, 0, 0), 8)
            cv2.line(crop, (x, top+size//2), (x+size, top+size//2), (0, 0, 0), 6)
        return crop
    slanted = row((26, 21, 16, 11))
    assert worker.is_heading_row(slanted), 'A row of even large glyphs on plain paper is a heading'
    assert not worker.is_heading_row(slanted[::2, ::2]), 'A small line of a web page is none'
    assert not worker.is_heading_row(row((26, 5, 28, 8))), 'Marks that jump up and down are art'
    assert not worker.is_heading_row(row((20, 20))), 'Two marks are no row'
    assert not worker.is_heading_row(row((26, 21, 16, 11), tone=200)), 'Tone is no plain paper'
    art = slanted.copy()
    cv2.line(art, (0, 80), (399, 60), (0, 0, 0), 9)
    assert not worker.is_heading_row(art), 'Heavy art among the marks'
    print('PASS: a weak proposal is a heading only as an even row of large marks on plain paper.')


def check_stepped_lobes():
    import cv2
    import numpy as np
    import worker

    def page(ovals, columns, size=(440, 440)):
        image = np.full((*size, 3), 255, np.uint8)
        for center, axes in ovals:
            cv2.ellipse(image, center, (axes[0] + 3, axes[1] + 3), 0, 0, 360, (0, 0, 0), -1)
        for center, axes in ovals:
            cv2.ellipse(image, center, axes, 0, 0, 360, (255, 255, 255), -1)
        for left, top, glyphs in columns:
            for index in range(glyphs):
                image[top + index * 26:top + index * 26 + 20, left:left + 20] = 0
        return image
    # Two lobes whose columns step at the waist (ふるさとへ戻ります。| 大切にしてくださって…): the straight cut between the
    # waist's corners clips the lower lobe's first glyphs, so the lettering is split by whole columns.
    lobes = page([((270, 150), (75, 115)), ((160, 280), (95, 125))],
                 [(285, 70, 6), (250, 70, 6), (190, 170, 7), (155, 170, 7), (120, 170, 7)])
    split = worker.visual_regions(lobes, [dict(x=115, y=65, width=195, height=330)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(250, 70, 55, 150), (120, 170, 90, 176)], split
    # The same balloon in black with white lettering.
    dark = worker.visual_regions(255 - lobes, [dict(x=115, y=65, width=195, height=330)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in dark] == [(250, 70, 55, 150), (120, 170, 90, 176)], dark
    assert len({b['passageId'] for b in split}) == 1 and [b['passageOrder'] for b in split] == [0, 1]
    # One oval whose sentence has a short first line (縁談は | 断わられたことに…) stays one region.
    oval = page([((200, 200), (110, 150))], [(240, 90, 3), (205, 90, 8), (170, 90, 8), (135, 90, 7)])
    assert len(worker.visual_regions(oval, [dict(x=130, y=85, width=135, height=215)])) == 1
    # Three lobes side by side, the left one lower (それー… | 完成したなら… | ネットに…): the rotated pass cuts only the deeper
    # neck and returns two lobes, so each lobe is examined once more upright.
    chain = page([((421, 178), (89, 111)), ((300, 165), (95, 120)), ((157, 220), (100, 140))],
                 [(446, 103, 6), (411, 103, 6), (376, 103, 5), (305, 95, 6), (275, 121, 3), (152, 165, 4), (117, 191, 4)], (420, 640))
    split = worker.visual_regions(chain, [dict(x=112, y=90, width=359, height=204)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(376, 103, 90, 150), (275, 95, 50, 150), (117, 165, 55, 124)], split
    assert len({b['passageId'] for b in split}) == 1 and [b['passageOrder'] for b in split] == [0, 1, 2]
    # Two caption boxes joined at a corner: half of the lettering's bounds lies outside their paper.
    steps = np.full((560, 480, 3), 255, np.uint8)
    steps[::12] = 90  # speed lines around the boxes
    for grow, tone in ((3, 0), (0, 255)):
        cv2.rectangle(steps, (230 - grow, 60 - grow), (400 + grow, 290 + grow), (tone,) * 3, -1)
        cv2.rectangle(steps, (100 - grow, 255 - grow), (255 + grow, 500 + grow), (tone,) * 3, -1)
    for left, top, glyphs in ((350, 100, 6), (310, 100, 6), (270, 100, 5), (150, 290, 7)):
        for index in range(glyphs):
            steps[top + index * 26:top + index * 26 + 20, left:left + 20] = 0
    split = worker.visual_regions(steps, [dict(x=145, y=95, width=230, height=375)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(270, 100, 100, 150), (150, 290, 20, 176)], split
    assert len({b['passageId'] for b in split}) == 1 and [b['passageOrder'] for b in split] == [0, 1]
    # Two boxes that overlap at a corner: the lettering parts inside the overlap, in line with neither inward corner.
    overlap = np.full((480, 420, 3), 255, np.uint8)
    for grow, tone in ((3, 0), (0, 255)):
        cv2.rectangle(overlap, (230 - grow, 60 - grow), (330 + grow, 210 + grow), (tone,) * 3, -1)
        cv2.rectangle(overlap, (100 - grow, 130 - grow), (290 + grow, 420 + grow), (tone,) * 3, -1)
    for left, top, glyphs in ((275, 78, 3), (257, 168, 5), (222, 168, 8), (187, 168, 8), (152, 168, 3)):
        for index in range(glyphs):
            overlap[top + index * 26:top + index * 26 + 20, left:left + 20] = 0
    split = worker.visual_regions(overlap, [dict(x=147, y=73, width=153, height=302)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(275, 78, 20, 72), (152, 168, 125, 202)], split
    # The same with lettering so close across the overlap that only a cut from corner to corner clears it.
    close = np.full((480, 420, 3), 255, np.uint8)
    for grow, tone in ((3, 0), (0, 255)):
        cv2.rectangle(close, (195 - grow, 60 - grow), (375 + grow, 215 + grow), (tone,) * 3, -1)
        cv2.rectangle(close, (100 - grow, 120 - grow), (258 + grow, 320 + grow), (tone,) * 3, -1)
    for left, top, glyphs in ((335, 78, 4), (300, 78, 4), (265, 78, 4), (226, 78, 4), (202, 174, 5), (167, 174, 5), (132, 174, 3)):
        for index in range(glyphs):
            close[top + index * 24:top + index * 24 + 20, left:left + 20] = 0
    split = worker.visual_regions(close, [dict(x=127, y=73, width=233, height=226)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(226, 78, 129, 92), (132, 174, 90, 116)], split
    # Two lobes one above the other on a page seam: the outline is gone on one side, and the second column of the lower lobe
    # stands higher, in the way of a cut from the notch that is left.
    seam = page([((200, 130), (95, 120)), ((180, 350), (95, 125))],
                [(240, 60, 4), (205, 60, 5), (170, 60, 4), (210, 250, 5), (175, 266, 6), (140, 266, 5)], (560, 440))
    cv2.floodFill(seam, None, (0, 0), (120, 120, 120))  # art around the balloon
    seam[150:, :136] = 255
    seam[195:262, :165] = 255
    pair = worker.visual_regions(seam, [dict(x=136, y=56, width=128, height=374)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in pair] == [(170, 60, 90, 124), (140, 250, 90, 166)], pair
    # Cut by the bottom of the view, the lower one is no part of the upper one's passage.
    pair = worker.visual_regions(seam[:430], [dict(x=136, y=56, width=128, height=374)])
    assert len(pair) == 2 and not any('passageId' in part for part in pair), pair
    # The same under the browser's bar, where the picture itself does not end.
    # The bar cuts a glyph and the detector's box reaches a little into the bar, at the bottom and at the top.
    for rows, box in ((slice(413, None), (56, 358)), (slice(0, 63), (62, 368))):
        cut = seam.copy()
        cut[rows] = 32
        pair = worker.visual_regions(cut, [dict(x=136, y=box[0], width=128, height=box[1])])
        assert len(pair) == 2 and not any('passageId' in part for part in pair), pair
    # Whole lettering with free paper before the cut is one passage, also in a box with a wide margin.
    pair = worker.visual_regions(seam[:443], [dict(x=120, y=40, width=160, height=403)])
    assert len(pair) == 2 and all('passageId' in part for part in pair), pair
    barred = seam.copy()
    barred[:50] = 32
    pair = worker.visual_regions(barred, [dict(x=136, y=56, width=128, height=374)])
    assert len(pair) == 2 and not any('passageId' in part for part in pair), pair
    # A column whose glyphs touch the outline by their blur belongs to its lobe, and bites no false notch into the paper.
    edge = page([((270, 150), (75, 115)), ((160, 280), (95, 125))],
                [(288, 70, 6), (258, 70, 6), (190, 170, 6), (155, 170, 7), (120, 170, 6)])
    for top in (108, 134, 160):
        edge[top:top + 20, 318:338] = 0
        edge[top + 6:top + 14, 338:346] = np.minimum(edge[top + 6:top + 14, 338:346], 226)  # paler than ink, darker than paper
    split = worker.visual_regions(edge, [dict(x=115, y=65, width=227, height=290)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(258, 70, 80, 150), (120, 170, 90, 176)], split
    # Not under the browser's bar: the glyphs it cuts bite notches of their own.
    gray = worker.darkest(edge)
    assert worker.edge_glyphs(gray, (115, 65, 227, 290), np.arange(290 * 227).reshape(290, 227) % 227 < 200).any()
    gray[:68] = 32
    assert not worker.edge_glyphs(gray, (115, 65, 227, 290), np.arange(290 * 227).reshape(290, 227) % 227 < 200).any()
    # Lettering that runs on over tone is not cut: a lobe would lose the glyphs that stand off the paper.
    toned = seam.copy()
    toned[54:92, :290][toned[54:92, :290] > 128] = 200
    assert len(worker.visual_regions(toned, [dict(x=136, y=56, width=128, height=374)])) == 1
    # One column with a pause, in line with the same notch, is a line of verse.
    verse = seam.copy()
    cv2.rectangle(verse, (136, 56), (208, 420), (255, 255, 255), -1)
    assert len(worker.visual_regions(verse, [dict(x=206, y=56, width=28, height=344)])) == 1
    # A poem with the same pause in a plain frame stays whole.
    poem = np.full((560, 440, 3), 255, np.uint8)
    cv2.rectangle(poem, (100, 30), (300, 460), (0, 0, 0), 3)
    for left, top, glyphs in ((240, 60, 4), (205, 60, 5), (170, 60, 4), (240, 266, 5), (205, 266, 6), (170, 266, 5)):
        for index in range(glyphs):
            poem[top + index * 26:top + index * 26 + 20, left:left + 20] = 0
    assert len(worker.visual_regions(poem, [dict(x=166, y=56, width=98, height=374)])) == 1
    # A box over one balloon and part of its neighbour, which has a box of its own: the first is a passage by itself.
    def part(x, y, width, height, **passage):
        return dict(x=x, y=y, width=width, height=height, **passage)
    first, second = (part(10, y, 100, 80, passageId='joined:10:10', passageOrder=order, passageCount=2, membershipConfidence='Confirmed')
                     for order, y in enumerate((10, 200)))
    assert worker.one_owner([dict(first), dict(second), part(0, 190, 120, 100)]) == [part(10, 10, 100, 80), part(0, 190, 120, 100)]
    # A box over both is the balloon itself: nothing is given away.
    whole = [dict(first), dict(second), part(0, 0, 120, 300)]
    assert worker.one_owner([dict(r) for r in whole]) == whole
    # A balloon of two lobes whose outline has a break: its white runs on into the page.
    broken = page([((270, 150), (75, 115)), ((160, 280), (95, 125))],
                  [(285, 70, 6), (250, 70, 6), (190, 170, 7), (155, 170, 7), (120, 170, 7)])
    broken[140:154, 340:356] = 255
    split = worker.visual_regions(broken, [dict(x=115, y=65, width=195, height=330)])
    assert [(b['x'], b['y'], b['width'], b['height']) for b in split] == [(250, 70, 55, 150), (120, 170, 90, 176)], split
    assert len({b['passageId'] for b in split}) == 1 and [b['passageOrder'] for b in split] == [0, 1]
    # One oval with such a break stays one region.
    oval = page([((200, 200), (110, 150))], [(240, 90, 3), (205, 90, 8), (170, 90, 8), (135, 90, 7)])
    oval[190:204, 305:320] = 255
    assert len(worker.visual_regions(oval, [dict(x=130, y=85, width=135, height=215)])) == 1
    # A white badge inside a button is not the paper of the button's text.
    button = np.full((200, 420, 3), 255, np.uint8)
    button[70:130, 60:360] = (70, 130, 220)
    button[80:120, 75:135] = 255
    for left in (85, 110):
        button[90:110, left:left + 16] = (40, 40, 200)
    for left in range(150, 330, 30):
        button[88:112, left:left + 20] = 255
    box = dict(x=70, y=78, width=265, height=44)
    assert worker.visual_regions(button, [box])[0]['sourceEvidenceBounds'] == [0, 0, 420, 200], worker.visual_regions(button, [box])
    # The white rim of display lettering on dark art is closed white too, but no balloon: one word stays one region.
    ink = np.zeros((420, 200), np.uint8)
    for top in (60, 113):
        cv2.rectangle(ink, (82, top), (118, top + 36), 1, 5)
        cv2.line(ink, (82, top + 18), (118, top + 18), 1, 5)
        cv2.circle(ink, (100, top + 9), 2, 1, -1)
    for top in (171, 193, 215):
        cv2.circle(ink, (100, top), 5, 1, -1)
    rimmed = np.zeros((420, 200, 3), np.uint8)
    rimmed[cv2.dilate(ink, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (17, 17))) > 0] = 255
    rimmed[ink > 0] = 0
    assert len(worker.visual_regions(rimmed, [dict(x=74, y=52, width=53, height=174)])) == 1
    print("PASS: lobes whose columns step at a waist split by whole columns into one passage; a short first line stays; "
          "a chain of three lobes side by side keeps one visual block per lobe.")


def check_notch_lobes():
    import cv2
    import numpy as np
    import worker

    def page(ovals, columns, frame=None, marks=(), dots=()):
        image = np.full((440, 440, 3), 255, np.uint8)
        for center, axes in ovals:
            cv2.ellipse(image, center, (axes[0] + 3, axes[1] + 3), 0, 0, 360, (0, 0, 0), -1)
        for center, axes in ovals:
            cv2.ellipse(image, center, axes, 0, 0, 360, (255, 255, 255), -1)
        if frame is not None:  # a panel frame cuts the balloon; art lies beyond it
            image[:, frame:frame + 4] = 0
            image[:, frame + 4:] = 150
        for left, top, glyphs in columns:
            for index in range(glyphs):
                image[top + index * 26:top + index * 26 + 20, left:left + 20] = 0
        for left, top, count in dots:
            for index in range(count):
                image[top + index * 14:top + index * 14 + 6, left:left + 6] = 0
        for left, top, right, bottom in marks:
            image[top:bottom, left:right] = 0
        return image

    def blocks(image, **region):
        return [(b['x'], b['y'], b['width'], b['height'], b.get('passageOrder')) for b in worker.visual_regions(image, [region])]
    # Two lobes cut by the panel frame (まったく。| クソみたいな…) show one notch only: the corridor from that notch splits them.
    cut = [((230, 140), (70, 105)), ((180, 300), (85, 110))]
    box = dict(x=135, y=55, width=95, height=335, vertical=True)
    split = blocks(page(cut, [(205, 60, 4), (175, 235, 6), (140, 235, 6)], frame=250), **box)
    assert split == [(205, 60, 20, 98, 0), (140, 235, 55, 150, 1)], split
    # A lobe holding only pause dots is punctuation of the same balloon.
    assert len(blocks(page(cut, [(205, 60, 4)], frame=250, dots=[(180, 240, 4)]), x=175, y=55, width=55, height=235, vertical=True)) == 1
    # Lettering that runs on under a full glyph away is one sentence in a dented balloon.
    assert len(blocks(page(cut, [(205, 60, 5), (175, 196, 7), (140, 196, 7)], frame=250), **dict(box, height=328))) == 1
    # A glyph-sized mark among the lobes that the paper does not hold: lettering on art, whose notches are no junction.
    assert len(blocks(page(cut, [(205, 60, 4), (175, 235, 6), (140, 235, 6)], frame=250, marks=[(142, 70, 160, 90)]), **box)) == 1
    # Diagonal lobes (皆さん…！| ご覧になって！): the straight line between the two notches clips the lower lobe's first glyphs.
    diagonal = [((270, 150), (75, 115)), ((160, 280), (95, 125))]
    split = blocks(page(diagonal, [(285, 70, 6), (190, 170, 7), (155, 170, 7)]), x=150, y=65, width=160, height=330, vertical=True)
    assert split == [(285, 70, 20, 150, 0), (155, 170, 55, 176, 1)], split
    # A mixed detector box: two closed lobes, lettering on open paper, and a small mark in a pocket of paper beside the
    # upper lobe. The mark must not stretch that lobe's block over the lower lobe.
    mixed = page(diagonal, [(285, 70, 6), (250, 70, 6), (190, 170, 7), (155, 170, 7), (120, 170, 7), (380, 150, 5)])
    cv2.circle(mixed, (183, 76), 10, (0, 0, 0), 2)
    mixed[74:79, 181:186] = 0
    split = blocks(mixed, x=115, y=60, width=290, height=292, vertical=True)
    assert split == [(380, 150, 20, 124, None), (250, 70, 55, 150, 0), (120, 170, 90, 176, 1)], split
    # One balloon, two columns with a pause in the middle: a dent of the outline beside another glyph gap is not the
    # neck, which lies beside the lettering gap.
    dented = np.full((330, 320, 3), 255, np.uint8)
    cv2.ellipse(dented, (160, 165), (75, 138), 0, 0, 360, (0, 0, 0), -1)
    cv2.ellipse(dented, (160, 165), (72, 135), 0, 0, 360, (255, 255, 255), -1)
    for left in (165, 135):
        for top in (60, 86, 112, 138, 164, 200, 226, 252):
            dented[top:top + 20, left:left + 20] = 0
    dented[157:165, 188:240] = 0
    assert len(blocks(dented, x=130, y=55, width=60, height=222, vertical=True)) == 1
    # Handwriting in two lobes whose lettering overlaps both ways, so no corridor passes: a loose stroke of the lower
    # lobe's first glyph lies on the line between the two notch points. Each mark keeps the paper it lies on, and the
    # two boxes are parted where the least lettering changes sides: the reader gives each lobe its own rectangle.
    neck = dict(x=148, y=55, width=113, height=280, vertical=True)
    columns, pause = [(236, 60, 6), (188, 205, 5), (153, 205, 5)], [(248, 216, 2)]
    split = blocks(page(diagonal, columns, marks=[(233, 235, 243, 241)], dots=pause), **neck)
    assert split == [(236, 60, 20, 176, 0), (153, 205, 83, 124, 1)], split
    # A run of ruby along that line is lettering through the neck: one balloon.
    ruby = [(222, 207, 230, 213), (228, 221, 236, 227), (233, 235, 243, 241)]
    assert len(blocks(page(diagonal, columns, marks=ruby, dots=pause), **neck)) == 1
    print("PASS: a notch point splits frame-cut and diagonal lobes; pause dots, near lettering, lettering off the paper and "
          "a dented single balloon stay whole; a stray mark cannot stretch a lobe over its neighbour; a neck between two "
          "notch points may touch a loose stroke but not a run of ruby.")


def check_inpainting():
    import cv2
    import numpy as np
    import worker
    from inpainter import MODEL_FILE, Inpainter

    page = np.full((240, 320, 3), 255, np.uint8)
    page[:, 160:] = np.linspace(40, 200, 240, dtype=np.uint8)[:, None, None]
    cv2.rectangle(page, (40, 60), (70, 180), (0, 0, 0), -1)
    cv2.rectangle(page, (220, 60), (250, 180), (255, 255, 255), -1)
    cv2.rectangle(page, (226, 66), (244, 174), (0, 0, 0), -1)
    assert not worker.over_art(page, 30, 50, 50, 140), "Lettering on white paper keeps its paper cover"
    assert worker.over_art(page, 210, 50, 50, 140), "Lettering on a gradient is over art"

    class Fake:
        calls = 0

        def clean_patch(self, image, proposal, check):
            Fake.calls += 1
            x, y, w, h = proposal.box
            return (x, y, np.full((h, w, 3), 128, np.uint8))
    regions = [{"x": 40, "y": 60, "width": 31, "height": 121, "text": "白"},
               {"x": 220, "y": 60, "width": 31, "height": 121, "text": "絵"},
               {"x": 220, "y": 60, "width": 31, "height": 121}]
    cache = {}
    worker.attach_inpainting(page, regions, Fake(), cache)
    worker.attach_inpainting(page, [dict(region) for region in regions], Fake(), cache)
    assert "inpaint" not in regions[0] and "inpaint" not in regions[2], regions
    patch = regions[1]["inpaint"]
    decoded = cv2.imdecode(np.frombuffer(base64.b64decode(patch["png"]), np.uint8), cv2.IMREAD_COLOR)
    assert patch["x"] < 220 and patch["y"] < 60 and decoded.shape[1] > 31 and decoded.shape[0] > 121, patch
    assert Fake.calls == 1, "Repeated pixels must reuse the cached patch"

    weights = Path(__file__).resolve().parent.parent / "models" / "inpainting" / MODEL_FILE
    if weights.is_file():
        from cleaning import plan
        clean = np.repeat(np.linspace(40, 200, 240, dtype=np.uint8)[:, None], 320, 1)[..., None].repeat(3, 2)
        x, y, rebuilt = Inpainter(weights).clean_patch(page, plan(page, (214, 54, 43, 133)))
        error = np.abs(rebuilt.astype(int) - clean[y:y + rebuilt.shape[0], x:x + rebuilt.shape[1]].astype(int)).mean()
        assert error < 20, f"Inpainted gradient differs from the art by {error:.1f}"
        print(f"PASS: inpainting rebuilds art under lettering (mean error {error:.1f}); paper and unrecognized boxes skipped.")
    else:
        print("PASS: inpainting skips paper and unrecognized boxes and reuses patches (weights absent; model not run).")


def check_patch_outcomes():
    import threading
    import weakref
    from types import SimpleNamespace
    from unittest.mock import Mock, patch
    import numpy as np
    import worker

    paper = np.full((200, 200, 3), 255, np.uint8)
    paper[40:140, 40:80] = 0
    dark = np.full((200, 200, 3), 60, np.uint8)
    dark[40:140, 40:80] = 0
    noise = np.random.default_rng(18).integers(0, 256, (200, 200, 3), dtype=np.uint8)
    box = dict(x=40, y=40, width=40, height=100)
    for page, expected in ((paper, False), (dark, True), (noise, True)):
        regions = [box.copy()]
        worker.classify_patch_need(page, regions)
        assert regions == [dict(box, needsPatch=expected, letteringBounds=[35, 35, 50, 110])]
    pale_art = paper.copy()
    pale_art[35:145:2, 35:85] = 238
    regions = [box.copy()]
    worker.classify_patch_need(pale_art, regions)
    assert regions[0]['needsPatch'], 'Pale texture inside the lettering margin is art even when the outer ring is white'
    edge = [dict(x=0, y=0, width=20, height=20)]
    worker.classify_patch_need(dark, edge)
    assert edge[0]['letteringBounds'] == [0, 0, 24, 24]
    stop = threading.Event()
    regions = [dict(box, text='kept'), dict(box, x=110, text='second'), box.copy()]
    worker.classify_patch_need(dark, regions)
    owner = worker.Inpainting(Path(tempfile.gettempdir()) / 't18-no-such-model', 'cpu')
    owner.finish(dark, regions, True)
    assert [r['patchMissing'] for r in regions] == ['weights-missing'] * 3
    with tempfile.NamedTemporaryFile() as weights:
        loader = Mock(side_effect=RuntimeError('load failed'))
        with patch.dict(sys.modules, {'inpainter': SimpleNamespace(Inpainter=loader)}):
            owner = worker.Inpainting(weights.name, 'cpu')
            for _ in range(2):
                owner.finish(dark, regions, True)
                assert [r['patchMissing'] for r in regions] == ['load-failed'] * 3
                assert regions[0]['text'] == 'kept'
            assert loader.call_count == 1
            events = []
            final = worker.process_image(dark, '', None, SimpleNamespace(detect=lambda _: [dict(box, text='kept')]),
                                         lambda: None, True, events.append,
                                         lambda image, items: owner.finish(image, items, True))
            assert events[0]['detected'][0]['needsPatch'] is True
            assert events[0]['detected'][0]['letteringBounds'] == [35, 35, 50, 110]
            assert 'patchMissing' not in events[0]['detected'][0]
            assert final['regions'][0]['text'] == 'kept'
            assert final['regions'][0]['patchMissing'] == 'load-failed'
            stop.set()
            loader.reset_mock()
            try:
                worker.Inpainting(weights.name, 'cpu').finish(dark, regions, True, stop=stop)
                assert False, 'Expected cancellation'
            except worker.Cancelled:
                pass
            assert loader.call_count == 0
            stop.clear()

        class Fake:
            calls = 0
            def clean_patch(self, image, proposal, check):
                self.calls += 1
                if self.calls == 1:
                    raise RuntimeError('one bad region')
                x, y, w, h = proposal.box
                return (x, y, np.full((h, w, 3), 128, np.uint8))
        with patch.dict(sys.modules, {'inpainter': SimpleNamespace(Inpainter=lambda *a, **k: Fake()), 'torch': None}):
            owner = worker.Inpainting(weights.name, 'cpu')
            owner.finish(dark, regions, True)
            assert regions[0]['patchMissing'] == 'inference-failed' and regions[0]['text'] == 'kept'
            assert set(regions[1]['inpaint']) == {'x', 'y', 'png'} and 'patchMissing' not in regions[1]
            assert regions[1]['inpaint']['x'] == 105 and regions[1]['inpaint']['y'] == 35
            assert regions[2]['patchMissing'] == 'not-produced'
            ref = weakref.ref(owner.model)
            assert owner.unload() == {'modelReleased': True, 'reservedBytesBefore': None, 'reservedBytesAfter': None}
            assert ref() is None and owner.cache == {} and owner.failure is None
            assert owner.unload() == {'modelReleased': False, 'reservedBytesBefore': None, 'reservedBytesAfter': None}

    cuda = SimpleNamespace(is_initialized=lambda: True, memory_reserved=Mock(side_effect=[1073741824, 402653184]),
                           empty_cache=Mock())
    with patch.dict(sys.modules, {'torch': SimpleNamespace(cuda=cuda)}):
        assert owner.unload() == {'modelReleased': False, 'reservedBytesBefore': 1073741824,
                                  'reservedBytesAfter': 402653184}
        assert cuda.empty_cache.call_count == 1

    calls = []
    def recognize(crops):
        calls.append(len(crops))
        stop.set()
        return ['text'] * len(crops)
    detector = SimpleNamespace(detect=lambda _: [dict(box, x=i * 20, width=10) for i in range(9)])
    with patch.object(worker, 'split_chart_regions', side_effect=lambda _, r: r), patch.object(worker, 'visual_regions', side_effect=lambda _, r, **_kw: r), \
            patch.object(worker, 'prepare_recognition_images', wraps=worker.prepare_recognition_images) as prepared:
        try:
            worker.process_image(dark, 'ja', None, detector, lambda: SimpleNamespace(recognize=recognize),
                                 True, lambda _: None, stop=stop)
            assert False, 'Expected cancellation between batches'
        except worker.Cancelled:
            pass
        assert prepared.call_count == 8, 'The first recognition batch must not prepare later regions before cancellation.'
    assert len(calls) == 1
    stop.clear()
    model = SimpleNamespace(clean_patch=lambda *a: (stop.set() or None))
    try:
        worker.attach_inpainting(dark, regions, model, {}, stop)
        assert False, 'Expected cancellation between regions'
    except worker.Cancelled:
        pass
    print('PASS: patch classification, all missing reasons, load failure containment, stop checkpoints and model release.')


def run_worker(requests):
    """Run worker.main() on these requests in this process; stdin ends once each of them has. Returns what it wrote."""
    import io
    import threading
    import time
    from types import SimpleNamespace
    from unittest.mock import patch
    import worker

    ended = threading.Semaphore(0)

    class Replies(io.StringIO):
        def reconfigure(self, **_):
            pass

        def write(self, text):
            if text.startswith('{') and json.loads(text)['ev'] != 'progress':
                ended.release()
            done = super().write(text)
            time.sleep(.0002)  # The other thread gets its turn between a line and its end.
            return done

    def lines():
        asked = 0
        for number, request in enumerate(requests, 1):
            request = {'v': 2, 'id': number, 'op': 'read', **request}
            asked += request['op'] != 'cancel'
            yield json.dumps(request).encode() + b'\n'
        for _ in range(asked):
            assert ended.acquire(timeout=30), 'A request never ended.'

    with patch.object(sys, 'argv', ['worker.py', '--model', 'unused']), \
            patch.object(sys, 'stdin', SimpleNamespace(buffer=lines())), patch.object(sys, 'stdout', Replies()) as replies:
        worker.main()
    return replies.getvalue()


def check_two_threads():
    """Through main(): a cancel reaches the read in hand, and the two threads do not write into each other's lines."""
    import base64
    import threading
    from types import SimpleNamespace
    from unittest.mock import patch
    import cv2
    import numpy as np
    import worker

    page = base64.b64encode(cv2.imencode('.png', np.full((200, 900, 3), 255, np.uint8))[1]).decode('ascii')
    boxes = [dict(x=10 + 60 * index, y=10, width=30, height=80) for index in range(12)]
    reading, told, calls = threading.Event(), threading.Event(), []

    def recognize(crops):
        calls.append(len(crops))
        if len(calls) == 1:
            reading.set()
            assert told.wait(5)
        return ['字'] * len(crops)

    def turned():
        yield dict(image=page, language='ja', progress=True)
        assert reading.wait(5)
        yield {'op': 'cancel', 'ids': [1]}
        told.set()
    detector = SimpleNamespace(detect=lambda *_, **__: [dict(box) for box in boxes])
    with patch.object(worker, 'Detector', return_value=detector), \
            patch.object(worker, 'visual_regions', lambda _, regions, **_kw: regions), \
            patch.object(worker, 'split_chart_regions', lambda _, regions: regions), \
            patch.dict(sys.modules, {'manga_recognizer': SimpleNamespace(MangaRecognizer=lambda *_, **__: SimpleNamespace(recognize=recognize))}):
        answers = [json.loads(line) for line in run_worker(turned()).splitlines()]
        assert answers[-1] == {'id': 1, 'ev': 'canceled'} and len(calls) == 1, (answers[-1], calls)
        # No picture: the main thread answers. No ids: the reading thread does.
        refused = run_worker([{'language': 'ja'}, {'op': 'cancel'}] * 60).splitlines()
    assert sum(json.loads(line)['ev'] == 'error' for line in refused) >= 60
    print('PASS: a cancel stops the read in hand, and both threads write whole lines.')


def check_inpaint_only():
    from types import SimpleNamespace
    from unittest.mock import Mock, patch
    import numpy as np
    import worker

    for request, expected in (({}, (False, False)), ({'inpaint': False}, (False, False)),
                              ({'inpaint': True}, (True, False)),
                              ({'inpaint': True, 'inpaintOnly': True}, (True, True))):
        assert worker.request_inpainting(request) == expected
    invalid_requests = [{key: value} for key in ('inpaint', 'inpaintOnly') for value in (None, 0, 1, 'true', [], {})]
    invalid_requests += [{'inpaintOnly': True}, {'inpaint': False, 'inpaintOnly': True},
                         {'inpaint': True, 'inpaintOnly': True, 'warm': True},
                         {'inpaint': True, 'inpaintOnly': True, 'progress': True}]
    for request in invalid_requests:
        try:
            worker.request_inpainting(request)
        except ValueError:
            pass
        else:
            raise AssertionError(f'Invalid inpaint-only request accepted: {request}')

    image = np.full((160, 220, 3), 60, np.uint8)
    image[44:95, 152:165] = 0
    image[50:80, 45:55] = 16
    known = [dict(x=x, y=40, width=20, height=60, text=text, textCompleteness='Complete',
                  containerCompleteness='Unknown', membershipEvidence='IndependentDetection', membershipConfidence='Confirmed',
                  sourceAssociationId=text, sourceEvidenceBounds=[x, 40, 20, 60]) for x, text in ((150, 'first'), (40, 'second'))]
    original, original_known = image.copy(), json.loads(json.dumps(known))
    calls = []
    def clean_patch(page, proposal, check):
        x, y, w, h = proposal.box
        calls.append(proposal.box)
        return (x, y, np.full((h, w, 3), 128, np.uint8))
    owner = worker.Inpainting('unused', 'cpu')
    owner.model = SimpleNamespace(clean_patch=clean_patch)
    forbidden = Mock(side_effect=AssertionError('Patch-only processing must not detect, group, annotate or recognize.'))
    detector = SimpleNamespace(detect=forbidden)
    with patch.object(worker, 'split_chart_regions', forbidden), patch.object(worker, 'visual_regions', forbidden), \
            patch.object(worker, 'annotate_source_evidence', forbidden):
        result = worker.process_image(image, 'ja', known, detector, forbidden,
                                      finish=lambda page, items: owner.finish(page, items, True), inpaint_only=True)
    assert result['reused'] == 2 and len(result['regions']) == 2
    for before, after in zip(known, result['regions']):
        assert all(after[key] == value for key, value in before.items()), (before, after)
        assert after['needsPatch'] and 'inpaint' in after and 'patchMissing' not in after
    assert calls == [(146, 36, 28, 68), (36, 36, 28, 68)], calls
    assert np.array_equal(image, original) and known == original_known
    detector.strip_scope = []  # A previous text request's scope cannot remove a patch-only request.
    cached_strip = [dict(known[0], stripOnly=True)]
    patch_only = worker.process_image(image, 'ja', cached_strip, detector, forbidden, inpaint_only=True)
    assert patch_only['reused'] == 1 and patch_only['regions'][0]['stripOnly'], patch_only

    encoded = base64.b64encode(worker.cv2.imencode('.png', image)[1]).decode('ascii')
    request = dict(image=encoded, language='ja', known=known, inpaint=True, inpaintOnly=True)
    with patch.object(worker, 'Detector', return_value=detector), patch.object(worker, 'Inpainting', return_value=owner), \
            patch.dict(sys.modules, {'manga_recognizer': SimpleNamespace(MangaRecognizer=forbidden)}):
        replies = run_worker([request, dict(request, inpaintOnly='true'), dict(request, known=[dict(known[0], x=999)])])
    protocol = [json.loads(line) for line in replies.splitlines()]
    assert protocol[0] == {'id': 1, 'ev': 'result', **result}, protocol
    assert [(reply['id'], reply['ev'], reply['code']) for reply in protocol[1:]] == [
        (2, 'error', 'invalid'), (3, 'error', 'invalid')], protocol

    for invalid in ({}, [dict(known[0], x=-1)], [dict(known[0], width=0)],
                    [dict(known[0], width=100)], [dict(known[0], x=True)], [dict(known[0], text='')],
                    [dict(known[0], sourceEvidenceBounds=[150, 40, 1, 1])]):
        try:
            worker.process_image(image, 'ja', invalid, detector, forbidden, inpaint_only=True)
        except ValueError:
            pass
        else:
            raise AssertionError(f'Invalid patch-only known region accepted: {invalid}')
    empty = worker.process_image(image, 'ja', [], detector, forbidden, inpaint_only=True)
    assert empty == {'regions': [], 'reused': 0}
    ordinary_detector = Mock(return_value=[dict(x=150, y=40, width=20, height=60, text='first')])
    fast = worker.process_image(image, '', None, SimpleNamespace(detect=ordinary_detector), forbidden,
                                finish=lambda page, items: owner.finish(page, items, False))
    assert ordinary_detector.call_count == 1 and len(calls) == 2
    assert fast['regions'][0]['patchMissing'] == 'disabled' and 'inpaint' not in fast['regions'][0]
    print('PASS: inpaint-only validates flags and known regions, preserves source order/evidence, skips OCR, and leaves Fast unchanged.')


def check_warm_inpainting():
    from contextlib import redirect_stdout
    import io
    import threading
    from types import SimpleNamespace
    from unittest.mock import Mock, patch
    import numpy as np
    import worker

    encoded = base64.b64encode(worker.cv2.imencode('.png', np.full((64, 64, 3), 255, np.uint8))[1]).decode('ascii')
    warm = dict(image=encoded, language='ja', warm=True)
    recognize = Mock(return_value=[''])
    model = SimpleNamespace(clean_patch=Mock(side_effect=AssertionError('Warmup has no lettering to patch.')))
    loader = Mock(return_value=model)
    with tempfile.NamedTemporaryFile() as weights:
        owner = worker.Inpainting(weights.name, 'cpu')
        def run(requests):
            with patch.object(worker, 'Detector', return_value=SimpleNamespace(detect=lambda _: [])), \
                    patch.object(worker, 'Inpainting', return_value=owner), \
                    patch.dict(sys.modules, {'inpainter': SimpleNamespace(Inpainter=loader), 'torch': None,
                        'manga_recognizer': SimpleNamespace(MangaRecognizer=lambda *a, **k: SimpleNamespace(recognize=recognize))}):
                return [json.loads(line) for line in run_worker(requests).splitlines()]

        done = {'ev': 'result', 'regions': [], 'reused': 0}
        assert run([warm]) == [{'id': 1, **done}]
        assert loader.call_count == 0 and owner.model is None, 'Fast warmup must not load LaMa.'
        assert run([dict(warm, inpaint=True), dict(warm, inpaint=True)]) == [{'id': 1, **done}, {'id': 2, **done}]
        assert loader.call_count == 1 and owner.model is model, 'Best warmup must load and reuse LaMa before a page.'
        assert recognize.call_count == 3

        loading, canceled = threading.Event(), threading.Event()
        def load(*_, **__):
            # onnx_recognizer turns sys.stdout away like this as it loads: the reader's answers must not go there.
            with redirect_stdout(io.StringIO()):
                loading.set()
                assert canceled.wait(10)
            return model
        def requests():
            yield dict(warm, inpaint=True)
            assert loading.wait(10)
            yield warm
            yield {'op': 'cancel', 'ids': [1, 2]}
            canceled.set()
        owner.model, loader.side_effect = None, load
        assert run(requests()) == [{'id': 2, 'ev': 'canceled'}, {'id': 1, 'ev': 'canceled'}]
        assert recognize.call_count == 3, 'A warmup cancelled while one model loads must not load the next.'
    print('PASS: Best warmup preloads LaMa once before any page; Fast warmup keeps it unloaded; a cancel ends it between two loads.')


def check_request_protocol():
    import queue
    import threading
    import worker

    lines, answers, begun, ran = queue.Queue(), queue.Queue(), queue.Queue(), []
    done = {'ev': 'result', 'regions': [], 'reused': 0}

    def handle(request, stop):
        ran.append(request['id'])
        begun.put(request['id'])
        if request['op'] == 'unload':
            return {'unloaded': {}}
        if 'fault' in request:
            raise {'request': ValueError, 'worker': RuntimeError, 'file': FileNotFoundError}[request['fault']]('made up')
        if 'page' in request:  # work that ends at its next stop check
            assert stop.wait(10)
            worker.stop_check(stop)()
        return {'regions': [], 'reused': 0}

    def send(line):
        lines.put(line if isinstance(line, bytes) else json.dumps({'v': 2, **line}).encode())

    def read(number, **fields):
        send({'id': number, 'op': 'read', **fields})
        if 'page' in fields:
            while begun.get(timeout=10) != number:
                pass

    def answer():
        return answers.get(timeout=10)

    class Long(bytes):
        def __len__(self):
            return 150_000_001

    loop = threading.Thread(target=worker.serve, args=(iter(lines.get, None), answers.put, handle), daemon=True)
    loop.start()
    for line, number in ((b'no json', 0), (b'', 0), (b'[]', 0), (b'"\xff"', 0), (b'[' * 100_000, 0), (Long(b'{}'), 0),
                         ({'v': 1, 'id': 1, 'op': 'read'}, 1), ({'id': 2, 'op': 'write'}, 2),
                         ({'op': 'read'}, 0), ({'id': 0, 'op': 'read'}, 0), ({'id': True, 'op': 'read'}, 0),
                         ({'id': '3', 'op': 'read'}, 0), ({'op': 'cancel'}, 0), ({'op': 'cancel', 'ids': ['3']}, 0)):
        send(line)
        reply = answer()
        message = reply.pop('message')
        assert reply == {'id': number, 'ev': 'error', 'code': 'protocol'}, (line[:30] if isinstance(line, bytes) else line, reply)
        assert '150 MB' in message or not isinstance(line, Long), 'A line is measured before it is parsed.'
    read(3)
    read(4, fault='request')
    read(5, fault='worker')
    read(2, fault='file')
    assert [answer() for _ in range(4)] == [{'id': 3, **done}, *({'id': number, 'ev': 'error', 'code': code, 'message': 'made up'}
                                            for number, code in ((4, 'invalid'), (5, 'failed'), (2, 'missing')))]
    read(5)
    assert answer() == {'id': 5, **done}, 'A request that failed may come again under its own id.'

    read(6, page=True)
    read(6)
    assert answer() == {'id': 6, 'ev': 'error', 'code': 'protocol', 'message': 'Expected a positive request id that is not open.'}
    read(7)
    read(8)
    send({'op': 'cancel', 'ids': [3, 7, 99]})  # one that has ended, one that waits, one that never came
    assert answer() == {'id': 7, 'ev': 'canceled'}, 'A waiting request ends while the page before it is still in hand.'
    send({'op': 'cancel', 'ids': [6, 7]})
    assert [answer(), answer()] == [{'id': 6, 'ev': 'canceled'}, {'id': 8, **done}]

    read(9, page=True)
    read(10)
    send({'id': 11, 'op': 'unload'})
    read(12)
    ends = [answer() for _ in range(4)]
    assert sorted(ends[:2], key=lambda end: end['id']) == [{'id': 9, 'ev': 'canceled'}, {'id': 10, 'ev': 'canceled'}], ends
    assert ends[2:] == [{'id': 11, 'ev': 'result', 'unloaded': {}}, {'id': 12, **done}], ends
    assert ran == [3, 4, 5, 2, 5, 6, 8, 9, 11, 12], 'A cancelled request that waited must never run: its frame is gone.'

    # A cancel right behind its request: one of the two threads takes it, and only that one answers. They take turns so
    # often that either can come between two steps of the other.
    interval = sys.getswitchinterval()
    sys.setswitchinterval(1e-6)
    for number in range(100, 300):
        read(number)
        send({'op': 'cancel', 'ids': [number]})
    ends = [answer() for _ in range(200)]
    sys.setswitchinterval(interval)
    assert sorted(end['id'] for end in ends) == list(range(100, 300))
    assert all((end['ev'] == 'result') == (end['id'] in ran) for end in ends), ends

    read(300, page=True)
    read(301)
    lines.put(None)
    loop.join(10)
    assert not loop.is_alive() and 301 not in ran, 'The end of stdin cancels everything and ends the worker.'
    assert sorted((answer()['id'], answer()['id'])) == [300, 301] and answers.empty()
    print('PASS: unusable lines, error codes, cancels of waiting, running, ended and unknown requests, unload order, '
          'one answer per request, end of stdin.')


def check_slow_parts():
    from types import SimpleNamespace
    from unittest.mock import patch
    import worker

    cuda, cpu = (SimpleNamespace(get_providers=lambda names=names: [*names, 'CPUExecutionProvider']) for names in (['CUDAExecutionProvider'], []))

    def slow(gpu=True, device='cuda', session=cuda, line_session=cuda, on_cuda=True, by_itself=True, failure=None):
        with patch.dict(sys.modules, torch=SimpleNamespace(cuda=SimpleNamespace(is_available=lambda: gpu))):
            return worker.slow_parts(SimpleNamespace(device=device, session=session, line_session=line_session),
                                     SimpleNamespace(allow_cpu_fallback=by_itself, using_cuda=on_cuda), SimpleNamespace(failure=failure))

    assert slow() == slow(line_session=None) == []
    assert slow(session=cpu) == slow(line_session=cpu) == ['detection']
    assert slow(on_cuda=False) == ['recognition']
    assert slow(session=cpu, on_cuda=False, failure='load-failed') == ['detection', 'recognition', 'cleaning']
    assert slow(device='cpu', session=cpu, line_session=cpu, on_cuda=False, by_itself=False) == [], 'The CPU was asked for.'
    assert slow(gpu=False, session=cpu, line_session=cpu, on_cuda=False, failure='load-failed') == ['cleaning'], 'There is no GPU to lose.'
    print('PASS: a part that lost its better way in a failure is named, and one that never had it is not.')


def check_fault_switch():
    import contextlib
    import io
    import itertools
    import os
    import queue
    import signal
    import threading
    from unittest.mock import patch
    import cv2
    import numpy as np
    import worker

    image = base64.b64encode(cv2.imencode('.png', np.zeros((8, 8, 3), np.uint8))[1]).decode('ascii')
    runner = """import os, sys
print(os.getpid(), flush=True)
sys.path.insert(0, sys.argv.pop(1))
import worker
def page(image, language, known, detector, get_recognizer, progress, emit, *rest):
    for name in ('detected', 'recognized', 'recognized'):
        if progress: emit({name: []})
    return {'regions': [], 'reused': 0}
worker.Detector, worker.process_image = (lambda _: None), page
worker.main()
"""

    def talk(fault, *requests):
        """How the worker ends, if it does, and what it says until then or until it is silent."""
        said, heard, line = [], queue.Queue(), ''
        with subprocess.Popen([sys.executable, '-B', '-c', runner, str(Path(__file__).parent.resolve()), '--model', 'unused'],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, env={**os.environ, 'TSUZUKI_OCR_FAULT': fault}) as process:
            worker_id = int(process.stdout.readline())  # python.exe of a virtual environment only starts the real one
            threading.Thread(target=lambda: [heard.put(line) for line in itertools.chain(process.stdout, [None])], daemon=True).start()
            for number, request in enumerate(requests, 1):
                process.stdin.write(json.dumps({'v': 2, 'id': number, 'op': 'read', 'image': image, **request}) + '\n')
            process.stdin.flush()
            with contextlib.suppress(queue.Empty):
                while (line := heard.get(timeout=2 if said else 60)) is not None:
                    reply = json.loads(line)
                    said.append((reply['id'], reply.get('code', reply['ev'])))
            silent = process.poll() is None and line is not None
            if silent:
                os.kill(worker_id, signal.SIGTERM)
            ended = process.wait(10)
        return None if silent else ended, said

    first, spoken = [(1, 'result')], [(2, 'progress')] * 2
    assert talk('failed@2', {}, {'progress': True}, {}) == (None, [*first, *spoken, (2, 'failed'), (3, 'result')])
    assert talk('exit@2', {}, {'progress': True}, {}) == (3, first + spoken)
    assert talk('hang@2', {}, {}, {}) == (None, first), 'A request without progress ends so where its result would be.'
    for typed in ('exit', 'exit@', 'exit@0', 'exit@2x', 'Exit@2', 'output-limit@1', '@1', ' '):
        with patch.dict(os.environ, {'TSUZUKI_OCR_FAULT': typed}), patch('sys.argv', ['worker.py', '--model', 'unused']), \
             patch.object(worker, 'Detector', side_effect=AssertionError(f'{typed!r} passed for a clean run')), \
             contextlib.redirect_stderr(io.StringIO()) as errors:
            try:
                worker.main()
            except SystemExit as stop:
                assert stop.code == 2 and 'TSUZUKI_OCR_FAULT' in errors.getvalue()
    print('PASS: the fault switch ends one read, or the worker with it, and a typing error stops the worker.')


def check_unload_protocol():
    runner = r"""import json, sys
sys.path.insert(0, sys.argv[1])
import numpy as np
import worker
owner = worker.Inpainting('unused', 'cpu')
page = np.full((200, 200, 3), 255, np.uint8)
page[:, 100:] = 60
regions = [dict(x=20, y=40, width=20, height=100), dict(x=140, y=40, width=20, height=100)]
worker.classify_patch_need(page, regions)
owner.finish(page, regions, False)
assert 'inpaint' not in regions[0] and 'patchMissing' not in regions[0]
assert regions[1]['patchMissing'] == 'disabled'
assert 'inpainter' not in sys.modules
def emit(reply): print(json.dumps(reply), flush=True)
def handle(request, stop):
    if request['op'] == 'unload':
        return {'unloaded': owner.unload()}
    emit({'id': request['id'], 'ev': 'progress', 'detected': []})
    assert stop.wait(5)
    worker.stop_check(stop)()
worker.serve(sys.stdin.buffer, emit, handle)
assert 'inpainter' not in sys.modules
"""
    with subprocess.Popen([sys.executable, '-B', '-c', runner, str(Path(__file__).parent.resolve())],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          text=True, encoding='utf-8') as process:
        def send(number, op):
            process.stdin.write(json.dumps({'v': 2, 'id': number, 'op': op}) + '\n')
            process.stdin.flush()
        def answer():
            return json.loads(process.stdout.readline())
        send(1, 'read')
        assert answer() == {'id': 1, 'ev': 'progress', 'detected': []}
        send(2, 'unload')
        assert answer() == {'id': 1, 'ev': 'canceled'}
        assert answer() == {'id': 2, 'ev': 'result', 'unloaded': {
            'modelReleased': False, 'reservedBytesBefore': None, 'reservedBytesAfter': None}}
        send(3, 'read')
        assert answer() == {'id': 3, 'ev': 'progress', 'detected': []}
        process.stdin.close()
        assert answer() == {'id': 3, 'ev': 'canceled'}
        assert process.wait(timeout=10) == 0, process.stderr.read()
        assert process.stdout.read() == ''
    print('PASS: disabled never imports inpainter; the page ends before the unload does; the worker lives until stdin closes.')


def cancel_everywhere(image, detector, recognizer, painter):
    """Cancel a request at each place that looks at its stop flag; the next ones must get the replies of a fresh worker.

    Returns the names of the functions that looked.
    """
    import numpy as np
    import worker

    built, looked = list(vars(detector)), set()  # what a start gives the detector; the rest is left there by requests
    # The next request is for other pixels with another scope, or what a cancelled one left behind could pass for its own.
    height, width = image.shape[:2]
    turned = np.ascontiguousarray(image[:, ::-1])
    read = dict(progress=True, ownership=True, cleaning_masks=True)
    scoped = dict(read, reading_scope=((width // 4, 0, width // 2, height),))

    class StopAt:
        """A stop flag that is set from one look on. It keeps where each look came from."""
        def __init__(self, turn=None):
            self.turn, self.places = turn, []

        def is_set(self):
            frame, place = sys._getframe(1), []
            while frame.f_code.co_name != 'process_image':
                place.append((frame.f_code.co_name, frame.f_lineno))
                frame = frame.f_back
            self.places.append((*place, frame.f_lineno))
            return self.turn is not None and len(self.places) > self.turn

    def cleaner():
        owner = worker.Inpainting('unused', 'cpu')
        owner.model = painter
        return owner

    def fresh():
        started = worker.Detector.__new__(worker.Detector)
        vars(started).update((name, getattr(detector, name)) for name in built)
        return started, cleaner()

    def ask(state, page, request, stop=None):
        events, enabled = [], request.get('inpaint_only', False)
        final = worker.process_image(
            page, 'ja', detector=state[0], get_recognizer=lambda: recognizer, emit=events.append, stop=stop,
            finish=lambda page, items: state[1].finish(page, items, enabled, getattr(state[0], 'cleaning_cache', None), stop=stop),
            **{'known': None, **request})
        return json.loads(json.dumps([*events, final]))

    def agree(reply, expected):
        # A title verified before stays known, as after a whole request: its text then comes with the detection.
        reused, titles = reply[-1]['reused'], sum('titleSubstitution' in region for region in expected[-1]['regions'])
        return reply == expected or 0 < reused <= titles and reply[-1] == dict(expected[-1], reused=reused)

    def in_turn(request, renew):
        probe = StopAt()
        expected = ask((detector, cleaner()), image, request, probe)
        # Of a loop the last round: the earlier ones have left something behind by then.
        turns = {place: turn for turn, place in enumerate(probe.places)}
        for place, turn in turns.items():
            state = renew()
            try:
                ask(state, image, request, StopAt(turn))
            except worker.Cancelled:
                pass
            else:
                raise AssertionError(f'A cancel was swallowed at {place}')
            assert agree(ask(state, turned, scoped), elsewhere), f'After a cancel at {place} another page is read differently'
            assert agree(ask(state, image, request), expected), f'After a cancel at {place} the same page is read differently'
        looked.update(name for place in turns for name, _ in place[:-1])
        print(f'  {len(probe.places)} looks at the stop flag from {len(turns)} places')
        return expected[-1]['regions']

    elsewhere = ask(fresh(), turned, scoped)
    assert elsewhere[-1]['regions'], 'The page turned round shows nothing in its middle.'
    known = [region for region in in_turn(read, fresh) if region.get('text', '').strip()]
    in_turn(dict(known=known, inpaint_only=True), lambda: (detector, cleaner()))
    title = max(known, key=lambda region: min(region['width'], region['height']))
    x, y, width, height = (title[key] for key in ('x', 'y', 'width', 'height'))
    in_turn(dict(known=[title], lettering=[dict(role='Title', height=min(width, height), colour=[0, 0, 0], stroke=None,
                                                extent=[x, y, width, height])]), lambda: (detector, cleaner()))
    return looked


def check_cancel():
    from types import SimpleNamespace
    import cv2
    import numpy as np
    import worker
    from check_inpainter_channels import FakeTorch, Tensor
    from inpainter import Inpainter

    page = np.full((320, 2080, 3), 255, np.uint8)  # wide enough for the strips
    page[:, 1200:] = np.linspace(60, 160, 880, dtype=np.uint8)[None, :, None]  # art: lettering here needs a patch

    def letters(x, y, count, size, colour, down=False):
        """Squares with a slot. The darkest channel tells the reader below which lettering a crop shows."""
        for step in range(0, count * size * 4 // 3, size * 4 // 3):
            a, b = (x, y + step) if down else (x + step, y)
            page[b:b+size, a:a+size] = colour
            page[b+size//3:b+size//2, a+size//4:a+size*3//4] = page[0, a]
    for index, x in enumerate((100, 160, 220, 1300, 1600)):
        letters(x, 40 + 10 * index, 8 - index // 3, 21, index, down=True)
    letters(560, 40, 4, 48, (16, 16, 200))  # one title in two halves
    letters(816, 40, 4, 48, (17, 17, 200))
    letters(560, 150, 5, 27, 18)  # the same title as the heading of a paragraph
    letters(560, 186, 9, 15, 20)
    letters(560, 210, 9, 15, 20)

    def network(outputs, feed):
        canvas = next(iter(feed.values()))[0].transpose(1, 2, 0)
        ink = np.uint8(canvas.min(axis=2) < .15)
        _, _, stats, _ = cv2.connectedComponentsWithStats(cv2.dilate(ink, np.ones((13, 13), np.uint8)))
        boxes = [[x + w/2, y + h/2, w - 12, h - 12, .9, 1] for x, y, w, h, _ in stats[1:] if min(w, h) > 14]
        planes = {'blk': np.float32([boxes]), 'seg': np.float32(ink)[None, None], 'det': np.float32(ink)[None, None]}
        return [planes[name] for name in outputs]

    class Reader:
        def recognize(self, crops):
            texts = {16: 'みほんの', 17: 'だいめい', 18: 'みほんのだいめい'}
            shades = [np.bincount(np.asarray(crop).ravel(), minlength=256)[:30].tolist() for crop in crops]
            # Both halves in one crop: the whole title, and it is misread.
            return ['ほみのんめだいい' if min(shade[16:18]) > max(shade[16:18]) / 2 else
                    texts.get(shade.index(max(shade)), 'あいうえお'[shade.index(max(shade)) % 5] * 5) for shade in shades]

        def score_candidates(self, _crop, texts):
            return [-1.2, -.8]

    detector = worker.Detector.__new__(worker.Detector)
    detector.session = detector.line_session = SimpleNamespace(run=network, get_inputs=lambda: [SimpleNamespace(name='image')])
    detector.input_name = 'image'
    painter = Inpainter.__new__(Inpainter)
    painter.torch, painter.device, painter.generator = FakeTorch(), 'cpu', lambda pixels, _holes: Tensor(1 - pixels.array)
    looked = cancel_everywhere(page, detector, Reader(), painter)
    assert detector.verified_title_cache, 'The made-up page must bring a verified title.'
    missing = {'_detect_regions', 'refine_regions', 'detect', 'sibling_boxes', 'recover', 'visual_regions', 'attach_ownership',
               'page_candidate_texts', 'resolve', 'plan', 'key', 'render', 'attach_inpainting', 'finish', 'recover_lettering'} - looked
    assert not missing, f'The made-up page no longer reaches the stop checks of {missing}'
    print('PASS: a cancel at any stop check ends the request and leaves the next one the reply of a fresh worker (stand-in models).')


def check_cancel_models(model, image):
    import cv2
    import worker
    from inpainter import Inpainter
    from manga_recognizer import MangaRecognizer

    models = model.resolve().parent.parent
    cancel_everywhere(cv2.imread(str(image)), worker.Detector(model), MangaRecognizer(models / 'manga-ocr', device='auto'),
                      Inpainter(models / 'inpainting/lama_large_512px.ckpt', device='auto'))
    print('PASS: a cancel at any stop check ends the request and leaves the next one the reply of a fresh worker (real models).')


def check_telemetry():
    import io
    import os
    import threading
    from types import SimpleNamespace
    from unittest.mock import Mock, patch
    import cv2
    import numpy as np
    import cleaning
    import worker
    from check_inpainter_channels import FakeTorch, Tensor
    from inpainter import Inpainter

    spoken = 'つくりばなし'
    boxes = [dict(x=40 + 75 * index, y=300, width=30, height=80) for index in range(10)]
    page = np.full((1024, 1024, 3), 60, np.uint8)
    for index, box in enumerate(boxes):  # no two alike, or their patches would come from the cache
        page[box['y']+5:box['y']+75:20, box['x']+5:box['x']+25] = 230 + index
    image = base64.b64encode(cv2.imencode('.png', page)[1]).decode('ascii')
    blocks = np.float32([[[box['x']+15, box['y']+40, 30, 80, .9, 1] for box in boxes]])
    support = np.zeros((1, 1, 1024, 1024), np.float32)
    read = dict(image=image, language='ja', progress=True, cleaningMasks=True, inpaint=True)
    clean = dict(image=image, language='ja', inpaint=True, inpaintOnly=True)
    owners = [{'id': number, 'gen': 4, 'pass': 2} for number in range(1, 5)] + [{'id': 5, 'pass': 7}]
    requests = [dict(read, **owners[0]), dict(clean, known=[dict(box, text=spoken) for box in boxes[:2]], **owners[1]),
                dict(read, **owners[2]), dict(clean, known=[dict(boxes[9], text=spoken)], **owners[3]),
                dict(image=image, **owners[4], gen=spoken)]  # an owner field that is not an integer is left out
    clock = [0.0]
    inpainting = worker.Inpainting

    def costs(seconds, work):
        """The same work, taking this long on the check's own clock."""
        def timed(*args, **kwargs):
            clock[0] += seconds
            return work(*args, **kwargs)
        return timed

    class Errors:
        def __init__(self, broken): self.broken, self.pending, self.lines = broken, [], []
        def write(self, text):
            self.pending.append(text)
            if self.broken:
                raise (OSError if len(self.pending) % 2 else ValueError)('simulated closed stderr')
        def flush(self): self.lines, self.pending = self.lines + self.pending, []

    def run(setting, broken=False):
        clock[0], painted, painting, canceled = 0.0, [], threading.Event(), threading.Event()
        network = SimpleNamespace(run=costs(1, lambda outputs, _: [blocks, support][:len(outputs)]),
                                  get_inputs=lambda: [SimpleNamespace(name='image')])
        detector = worker.Detector.__new__(worker.Detector)
        detector.session, detector.line_session = network, None  # the full graph is loaded when a page first asks for ownership
        detector.input_name, detector.full_model_path, detector.options = 'image', 'full', None
        # One crop of the second batch stays unread; the third page fails with the text in its message.
        recognizer = SimpleNamespace(recognize=costs(10, Mock(side_effect=[
            [spoken] * 8, [spoken, ''], RuntimeError(spoken)])))

        def generator(pixels, _holes):
            painted.append(pixels)
            if len(painted) == 9:  # the last patch of the first request; a failed run is LaMa's time as well
                raise RuntimeError(spoken)
            if len(painted) == 10:  # the fourth request
                painting.set()
                assert canceled.wait(5)
            return Tensor(np.zeros_like(pixels.array))
        lama = Inpainter.__new__(Inpainter)
        lama.torch, lama.device, lama.generator = FakeTorch(), 'cpu', costs(100, generator)

        def cleaner(*args):
            owner = inpainting(*args)
            owner.model = lama
            return owner

        def incoming():
            yield from requests[:4]
            assert painting.wait(5)
            yield {'op': 'cancel', 'ids': [4]}
            canceled.set()
            yield requests[4]
        errors = Errors(broken)
        with patch.dict(os.environ), patch.object(sys, 'stderr', errors), \
                patch.object(worker.time, 'perf_counter', lambda: clock[0]), \
                patch.object(worker, 'Detector', return_value=detector), patch.object(worker, 'Inpainting', cleaner), \
                patch.object(worker, 'create_session', costs(4, lambda *_: network)), \
                patch.object(worker, 'split_chart_regions', lambda _, regions: regions), \
                patch.object(worker, 'visual_regions', costs(.5, lambda _, regions, **_kw: regions)), \
                patch.object(worker, 'reading_parts', costs(.25, worker.reading_parts)), \
                patch.object(worker, 'attach_ownership', costs(.125, lambda *args, **_: args[4])), \
                patch.object(cleaning, 'plan', costs(.0625, cleaning.plan)), \
                patch.object(cleaning, 'render', costs(.03125, cleaning.render)), \
                patch.dict(sys.modules, {'manga_recognizer': SimpleNamespace(MangaRecognizer=lambda *_, **__: recognizer)}):
            os.environ.pop('TSUZUKI_EVENT_LOG', None)
            if setting is not None:
                os.environ['TSUZUKI_EVENT_LOG'] = setting
            replies = run_worker(incoming())
        return replies, errors.lines

    replies, silent = run(None)
    assert silent == [], silent
    answers = [json.loads(line) for line in replies.splitlines()]
    kinds = [(answer['id'], answer['ev'], *list(answer)[2:3]) for answer in answers]
    assert kinds == [(1, 'progress', 'detected'), (1, 'progress', 'recognized'), (1, 'progress', 'recognized'),
                     (1, 'result', 'regions'), (2, 'result', 'regions'), (3, 'progress', 'detected'), (3, 'error', 'code'),
                     (4, 'canceled'), (5, 'result', 'regions')], kinds
    assert answers[6] == {'id': 3, 'ev': 'error', 'code': 'failed', 'message': spoken}
    assert run('0') == (replies, []), 'Only the value 1 turns the timing lines on.'
    assert run('1', broken=True) == (replies, []), 'A stderr that cannot be written must not change a reply.'
    told, lines = run('1')
    assert told == replies, 'Timing lines must not change a reply.'
    assert all(line.isascii() and line.endswith('\n') and line.count('\n') == 1 for line in lines), lines

    def line(owner, stage, ms=None, **fields):
        return {**owner, 'ev': 't', 'stage': stage, **({} if ms is None else {'ms': ms}), **fields}
    detected = 2000.0, 500.0  # two network runs; grouping
    expected = [
        line({}, 'start', pid=os.getpid()),
        line(owners[0], 'request-start'), line(owners[0], 'detect-load', 4000.0),
        line(owners[0], 'detect-model', detected[0], runs=2), line(owners[0], 'detect-post', detected[1]),
        line(owners[0], 'read-crop', 2000.0, batch=0, count=8), line(owners[0], 'read-model', 10000.0, batch=0, count=8),
        line(owners[0], 'read-ownership', 1000.0, batch=0, count=8),
        line(owners[0], 'read-crop', 500.0, batch=1, count=2), line(owners[0], 'read-model', 10000.0, batch=1, count=2),
        line(owners[0], 'read-ownership', 125.0, batch=1, count=1),
        line(owners[0], 'clean-plan', 9 * 62.5, count=9), line(owners[0], 'clean-model', 900000.0, count=9),
        line(owners[0], 'clean-encode', 9 * 31.25, count=9),
        # 125 ms more than its stages: the masks of already known regions, looked up before the detected reply.
        line(owners[0], 'request-end', 931093.75, ok=True),
        line(owners[1], 'request-start'),  # both patches come from the cache
        line(owners[1], 'clean-plan', 125.0, count=2), line(owners[1], 'clean-model', 0.0, count=0),
        line(owners[1], 'clean-encode', 0.0, count=0), line(owners[1], 'request-end', 125.0, ok=True),
        line(owners[2], 'request-start'),
        line(owners[2], 'detect-model', detected[0], runs=2), line(owners[2], 'detect-post', detected[1]),
        line(owners[2], 'read-crop', 2000.0, batch=0, count=8),
        line(owners[2], 'request-end', 14625.0, ok=False, error='RuntimeError'),
        line(owners[3], 'request-start'),
        line(owners[3], 'clean-plan', 62.5, count=1), line(owners[3], 'clean-model', 100000.0, count=1),
        line(owners[3], 'clean-encode', 31.25, count=1),
        line(owners[3], 'request-end', 100093.75, ok=False, canceled=True),
        line(owners[4], 'request-start'),
        line(owners[4], 'detect-model', 2000.0, runs=2), line(owners[4], 'detect-post', 0.0),
        line(owners[4], 'request-end', 2000.0, ok=True)]
    events = [json.loads(line) for line in lines]
    assert events == expected, [pair for pair in zip(events, expected) if pair[0] != pair[1]] or len(events)
    print('PASS: timing lines are off by default, name their request, stage, batch and count, hold no page text, '
          'survive a cancel and a closed stderr, and leave every reply unchanged.')


def ask(process, request):
    """Send one line to a worker process and return the event that ends the request."""
    if isinstance(request, dict):
        request = json.dumps({"v": 2, "op": "read", **request})
    process.stdin.write(request + "\n")
    process.stdin.flush()
    while (reply := json.loads(process.stdout.readline()))["ev"] == "progress":
        pass
    return reply


def check_unload_gpu(model, image):
    import time

    def memory(pid):
        # Windows WDDM reports per-process GPU memory as N/A, so this reads the device total; run it with the GPU otherwise idle.
        result = subprocess.run(['nvidia-smi', '--query-gpu=memory.used', '--format=csv,noheader,nounits'],
                                capture_output=True, text=True, check=True, timeout=10)
        return int(result.stdout.splitlines()[0].strip())

    with subprocess.Popen([sys.executable, '-B', str(Path(__file__).with_name('worker.py')), '--model', str(model)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding='utf-8') as process:
        try:
            reply = ask(process, {'id': 1, 'image': base64.b64encode(image.read_bytes()).decode('ascii'), 'inpaint': True})
            assert 'regions' in reply, reply
            before = memory(process.pid)
            ack = ask(process, {'id': 2, 'op': 'unload'})['unloaded']
            assert ack['modelReleased'] is True and ack['reservedBytesAfter'] < ack['reservedBytesBefore'], ack
            after = memory(process.pid)
            deadline = time.monotonic() + 5
            # Per-page empty_cache already returns LaMa's ~0.7 GB working blocks; unload returns the ~0.2 GB of weights.
            while before - after < 150 and time.monotonic() < deadline:
                time.sleep(.1)
                after = memory(process.pid)
            assert process.poll() is None and before - after >= 150, (before, after)
            process.stdin.close()
            assert process.wait(timeout=10) == 0
            print(f'PASS: acknowledged unload released {before - after} MiB on the device (torch reserved '
                  f'{ack["reservedBytesBefore"] >> 20} -> {ack["reservedBytesAfter"] >> 20} MiB) while worker remained alive; exit code 0.')
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()


def check_block_graph(source, image_path):
    import cv2
    import numpy as np
    import onnx
    import onnxruntime as ort
    import worker

    blocks = source.with_name(source.stem + "-blocks" + source.suffix)
    assert worker.resolve_detector_model(source) == blocks, "Worker did not select the verified block-only graph"
    source_graph = onnx.load(source, load_external_data=False).graph
    block_graph = onnx.load(blocks, load_external_data=False).graph
    assert [output.name for output in block_graph.output] == ["blk"]
    assert len(block_graph.node) < len(source_graph.node), (len(source_graph.node), len(block_graph.node))

    image = cv2.imread(str(image_path))
    assert image is not None, image_path
    height, width = image.shape[:2]
    scale = 1024 / max(height, width)
    scaled_width, scaled_height = max(1, round(width * scale)), max(1, round(height * scale))
    canvas = np.zeros((1024, 1024, 3), dtype=np.uint8)
    canvas[:scaled_height, :scaled_width] = cv2.cvtColor(
        cv2.resize(image, (scaled_width, scaled_height), interpolation=cv2.INTER_LINEAR), cv2.COLOR_BGR2RGB,
    )
    blob = np.ascontiguousarray(canvas.transpose(2, 0, 1)[None], dtype=np.float32) / 255
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    options.inter_op_num_threads = 1
    original = ort.InferenceSession(str(source), options, providers=["CPUExecutionProvider"])
    optimized = ort.InferenceSession(str(blocks), options, providers=["CPUExecutionProvider"])
    expected = original.run(["blk"], {original.get_inputs()[0].name: blob})[0]
    actual = optimized.run(["blk"], {optimized.get_inputs()[0].name: blob})[0]
    assert np.array_equal(actual, expected), np.max(np.abs(actual - expected))
    print(f"PASS: block-only detector is bit-exact and prunes {len(source_graph.node) - len(block_graph.node)} graph nodes.")


def check_ownership():
    from types import SimpleNamespace
    from unittest.mock import patch
    import hashlib
    import cv2
    import numpy as np
    import ownership
    import worker

    hash_crop = np.arange(8 * 11 * 3, dtype=np.uint8).reshape(8, 11, 3)[1:7, 2:9]
    hash_geometry = ((6, 7, 3), -2, 5, 200, 60, 4, [(9, 11, 5, 10)])
    assert not hash_crop.flags.c_contiguous and worker.ownership_crop_key(hash_crop, hash_geometry) == \
        hashlib.sha256(hash_crop.tobytes() + repr(hash_geometry).encode()).digest() == \
        bytes.fromhex('a453d61564002fb81eb56fc49174323b9a25fdc2f07f810cdaace01f9e3d1a0d'), \
        'Row hashing must retain the literal native-pixel and geometry key for a noncontiguous crop.'

    image = np.full((80, 220, 3), (45, 80, 110), np.uint8)
    expected = np.zeros((80, 220), np.uint8)
    for x in (20, 85, 150):
        expected[18:62, x-6:x+30] = 3
        expected[21:59, x-3:x+27] = 2
        expected[24:56, x:x+24] = 1
    for label, color in ((1, (230, 240, 250)), (2, (10, 40, 210)), (3, (180, 220, 20))):
        image[expected == label] = color
    probability = np.where(expected == 1, .70, np.where(expected > 0, .35, 0)).astype(np.float32)
    actual = ownership.ownership_mask(image, probability)
    assert actual is not None and np.array_equal(actual, expected), 'Three hard layers must retain their literal labels.'
    palette = np.array([(45, 80, 110), (230, 240, 250), (10, 40, 210), (180, 220, 20)], np.uint8)
    for rows in (5, 6):
        gapped = expected.copy()
        for x in (20, 85, 150):
            gapped[30:30+rows, x-3:x] = 3
            gapped[30:30+rows, x+24:x+30] = 0
        actual = ownership.ownership_mask(palette[gapped], np.float32([0, .7, .35, .35])[gapped])
        assert (actual is None) if rows == 6 else np.array_equal(actual, gapped), 'A layer may miss its neighbours on a tenth of its outline.'
    lined = np.minimum(expected, 2)
    page = palette[lined]
    page[(lined != 0) & (cv2.erode(np.minimum(lined, 1), np.ones((3, 3), np.uint8)) == 0)] = (94, 40, 150)
    assert np.array_equal(ownership.ownership_mask(page, np.float32([0, .7, .35])[lined]), lined), 'A hairline at the edge is no layer.'
    single = np.zeros_like(expected)
    for x in (20, 85, 150):
        single[24:56, x:x+24] = 1
    solid = np.full_like(image, (45, 80, 110))
    solid[single == 1] = (230, 240, 250)
    assert np.array_equal(ownership.ownership_mask(solid, np.float32(single) * .9), single)
    thin = np.zeros((9, 17), np.uint8)   # Three thin strokes and a dot: one pixel is left of the core.
    for left in (2, 6, 10):
        thin[2:7, left:left + 2] = 1
    thin[2:5, 13:16] = 1
    for _ in range(3):
        assert np.array_equal(ownership.ownership_mask(np.where(thin[..., None], 0, 255).astype(np.uint8).repeat(3, 2), np.float32(thin)), thin)
    assert ownership.ownership_mask(image, np.minimum(probability, .699)) is None, 'Weak support cannot seed itself.'
    assert ownership.ownership_mask(image, np.zeros_like(probability)) is None, 'Art without segmentation is Unknown.'
    assert ownership.ownership_mask(image, np.full_like(probability, .9)) is None, 'Support over 70% is Unknown.'
    assert ownership.ownership_mask(image[:, 14:], probability[:, 14:]) is None, 'Clipped layers are Unknown.'
    assert ownership.ownership_mask(image[:, :140], probability[:, :140]) is None, 'Two glyphs are insufficient.'
    noise = np.random.default_rng(52).integers(0, 256, image.shape, np.uint8)
    assert ownership.ownership_mask(noise, probability) is None, 'Segmentation alone cannot turn noise into layers.'
    four = expected.copy()
    four[expected == 1] = 2
    four[expected == 2] = 3
    four[expected == 3] = 4
    for x in (20, 85, 150):
        four[27:53, x+3:x+21] = 1
    too_many = np.full_like(image, (45, 80, 110))
    for label, color in ((1, (255, 255, 255)), (2, (0, 0, 0)), (3, (0, 0, 255)), (4, (0, 255, 0))):
        too_many[four == label] = color
    assert ownership.ownership_mask(too_many, probability) is None, 'A fourth hard layer cannot be called halo.'
    distance = cv2.distanceTransform(1 - single, cv2.DIST_L2, cv2.DIST_MASK_PRECISE)
    halo = np.full_like(image, 40)
    halo[single == 1] = 240
    for step, value in ((1, 180), (2, 150), (3, 120), (4, 90), (5, 65)):
        halo[(distance >= step) & (distance < step + 1)] = value
    halo_expected = np.where((distance >= 1) & (distance < 6), 4, single).astype(np.uint8)
    halo_probability = np.where(single != 0, .9, np.where(halo_expected == 4, .5, 0)).astype(np.float32)
    recovered = ownership.ownership_mask(halo, halo_probability)
    assert recovered is not None and np.array_equal(recovered, halo_expected), 'A decaying halo is label 4.'

    frame_probability = np.float32(np.any(image != (45, 80, 110), axis=2)) * .9
    detector = SimpleNamespace(frame_segmentation=(frame_probability, 220, 80))
    region = dict(x=10, y=10, width=200, height=60, vertical=False, text='日本語')
    protected = dict(x=200, y=20, width=5, height=10, text='Latin')
    worker.classify_patch_need(image, [region])
    original = image.copy()
    used = worker.attach_ownership(image, [region, protected], [region], detector)
    assert used == 15836 and region['letteringBounds'] == [3, 3, 214, 74]
    assert region['maskKind'] == 'glyph' and region['text'] == '日本語'
    mask = cv2.imdecode(np.frombuffer(base64.b64decode(region['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
    protected_expected = expected[3:77, 3:217].copy()
    protected_expected[17:27, 197:202] = 5
    assert mask.dtype == np.uint8 and np.array_equal(mask, protected_expected)
    assert np.array_equal(original, image), 'Mask construction must not modify capture pixels.'
    worker.attach_ownership(image, [region, protected], [region], detector)
    assert detector.ownership_cache_hits == 1, 'A reused mask does not repeat layer extraction.'
    assert 'styleSupport' not in region
    with patch.object(ownership, 'ownership_mask', return_value=None), patch.object(ownership, 'ink_plane', return_value=(None, 'test')):
        worker.attach_ownership(image, [region, protected], [region], detector, style_support=True)
        support = region['styleSupport']
        plane = cv2.imdecode(np.frombuffer(base64.b64decode(support['png']), np.uint8), cv2.IMREAD_UNCHANGED)
        expected_support = np.uint8(frame_probability[3:77, 3:217] >= .35)
        expected_support[17:27, 197:202] = 5
        assert support['scale'] == 1 and np.array_equal(plane, expected_support)
        assert 'ownership' not in region, 'Style support must survive rejected ownership.'
        worker.attach_ownership(image, [region, protected], [region], detector, style_support=True)
        assert region['styleSupport'] == support, 'Cached support must match the original plane.'
        changed_probability = frame_probability.copy()
        changed_probability[30:40, 50:60] = .9
        detector.frame_segmentation = (changed_probability, 220, 80)
        worker.attach_ownership(image, [region, protected], [region], detector, style_support=True)
        assert region['styleSupport'] != support, 'Changed segmentation must not reuse stale support for the same crop.'
        detector.frame_segmentation = (frame_probability, 220, 80)
        region['sourceQuad'] = [[0, 0], [10, 2], [10, 10], [0, 10]]
        worker.attach_ownership(image, [region, protected], [region], detector, style_support=True)
        assert 'ownership' not in region and region.get('rotationDeg') == float(np.degrees(np.arctan2(2, 10)))
    paper = image.copy()
    paper[np.all(paper == (45, 80, 110), axis=2)] = 255
    paper_region = dict(x=10, y=10, width=200, height=60, vertical=False, text='日本語')
    worker.classify_patch_need(paper, [paper_region])
    assert paper_region['needsPatch'] is False
    paper_detector = SimpleNamespace(frame_segmentation=(np.float32(np.any(paper != 255, axis=2)) * .9, 220, 80))
    worker.attach_ownership(paper, [paper_region], [paper_region], paper_detector)
    assert paper_region['maskKind'] == 'glyph', 'Flat paper still needs fill geometry for style measurements.'
    bad = dict(region, text='kept')
    worker.attach_ownership(image, [bad], [bad], SimpleNamespace(frame_segmentation=(frame_probability, 219, 80)))
    assert bad['text'] == 'kept' and bad['maskKind'] == 'rect' and 'ownership' not in bad
    failed = dict(region, text='kept')
    worker.attach_ownership(image, [failed], [failed], SimpleNamespace(frame_segmentation=None))
    assert failed['text'] == 'kept' and failed['maskKind'] == 'rect' and 'ownership' not in failed
    # A plane from a scoped pass covers only its columns; masks must match a full-frame plane's.
    wide = cv2.copyMakeBorder(image, 0, 0, 100, 40, cv2.BORDER_REPLICATE)
    fresh = lambda **box: dict(dict(x=110, y=10, width=200, height=60, vertical=False, text='日本語'), **box)
    whole, scoped, outside = fresh(), fresh(), fresh(x=330, width=20)
    worker.classify_patch_need(wide, [whole, scoped, outside])
    worker.attach_ownership(wide, [whole], [whole], SimpleNamespace(frame_segmentation=(
        cv2.copyMakeBorder(frame_probability, 0, 0, 100, 40, cv2.BORDER_CONSTANT, value=0), 360, 80)))
    worker.attach_ownership(wide, [scoped], [scoped], SimpleNamespace(frame_segmentation=(frame_probability, 220, 80),
                                                                  segmentation_span=(100, 320)))
    assert scoped['maskKind'] == whole['maskKind'] == 'glyph' and scoped['ownership']['png'] == whole['ownership']['png'],         'An offset segmentation plane must give the same ownership mask'
    worker.attach_ownership(wide, [outside], [outside], SimpleNamespace(frame_segmentation=(frame_probability, 220, 80),
                                                                    segmentation_span=(100, 320)))
    assert outside['ownershipReason'] == 'segmentation-outside' and 'ownership' not in outside

    # A failed layer proof still transports bounded contrast ink independently of cleaning.
    ink_image = np.full((100, 240, 3), 255, np.uint8)
    ink_support = np.zeros((100, 240), np.float32)
    for ix, color in zip((40, 100, 160), ((0, 0, 0), (0, 0, 255), (255, 0, 0))):
        ink_image[30:70, ix:ix+20] = color
        ink_support[30:70, ix:ix+20] = .9
    ink_region = dict(x=25, y=20, width=170, height=60, text='test', letteringBounds=[20, 10, 180, 80])
    ink_detector = SimpleNamespace(frame_segmentation=(ink_support, 240, 100))
    with patch.object(ownership, 'ownership_mask', return_value=None):
        worker.attach_ownership(ink_image, [ink_region], [ink_region], ink_detector)
        first = ink_region['ownership']
        assert first['kind'] == 'ink' and ink_region['ownershipReason'] == 'ownership:layers;ink:accepted'
        worker.attach_ownership(ink_image, [ink_region], [ink_region], ink_detector)
        assert ink_detector.ownership_cache_hits == 1 and ink_region['ownership'] == first

    large_image = np.full((600, 600, 3), (45, 80, 110), np.uint8)
    bounded = dict(x=50, y=50, width=400, height=300, text='kept', needsPatch=True,
                   letteringBounds=[0, 0, 500, 400])
    large_detector = SimpleNamespace(frame_segmentation=(np.zeros((600, 600), np.float32), 600, 600))
    with patch.object(ownership, 'ownership_mask', wraps=ownership.ownership_mask) as measure:
        used = worker.attach_ownership(large_image, [], [dict(bounded) for _ in range(7)], large_detector)
        assert used == 1_000_000 and measure.call_count == 1, 'Five bounded masks share one crop computation; the sixth exceeds the frame budget.'
        measure.reset_mock()
        used = worker.attach_ownership(large_image, [], [dict(bounded, letteringBounds=[0, 0, 513, 512])], large_detector)
        assert used == 65_792 and measure.call_count == 1, 'An oversized native region uses a bounded categorical plane.'
        assert measure.call_args.args[0].shape == (256, 257, 3), 'Layer extraction must respect the decoded-pixel cap.'

    # Both the smaller region with an oversized padded crop and the larger region
    # must reach the same bounded glyph-mask path.
    for side in (500, 520):
        frame = np.full((800, 800, 3), 255, np.uint8)
        plane = np.zeros((800, 800), np.float32)
        for left in (200, 300, 400):
            frame[200:240, left:left+40] = 0
            plane[200:240, left:left+40] = .9
        item = dict(x=100, y=100, width=side, height=side, text='日本語',
                    letteringBounds=[100, 100, side, side])
        worker.attach_ownership(frame, [item], [item],
            SimpleNamespace(frame_segmentation=(plane, 800, 800)))
        mask = cv2.imdecode(np.frombuffer(base64.b64decode(item['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
        assert item['maskKind'] == 'glyph' and item['ownership']['scale'] == 2
        assert mask.shape == ((side + 1) // 2, (side + 1) // 2)
        assert np.count_nonzero(mask == 1) == 1200
        assert [int(mask[55, x]) for x in (55, 105, 155, 180)] == [1, 1, 1, 0]

    events = []
    detected = dict(x=10, y=10, width=200, height=60, vertical=False)
    detector.detect = lambda _, ownership=False: [detected.copy()]
    recognizer = SimpleNamespace(recognize=lambda _: ['日本語'])
    with patch.object(worker, 'split_chart_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'visual_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'recognition_images', return_value=[image]):
        final = worker.process_image(image, 'ja', None, detector, lambda: recognizer,
            progress=True, emit=lambda event: events.append(json.loads(json.dumps(event))), ownership=True)
        assert 'ownership' not in events[0]['detected'][0]
        item = events[1]['recognized'][0]
        assert item['index'] == 0 and item['text'] == '日本語' and item['vertical'] is False
        assert item['letteringBounds'] == [3, 3, 214, 74]
        assert 'ownership' not in final['regions'][0] and final['regions'][0]['maskKind'] == 'glyph'
        assert sum('ownership' in row for event in events for rows in event.values() for row in rows) == 1
        events.clear()
        reused = worker.process_image(image, 'ja', [dict(detected, text='日本語')], detector, lambda: recognizer,
            progress=True, emit=lambda event: events.append(json.loads(json.dumps(event))), ownership=True)
        assert events[0]['detected'][0]['text'] == '日本語'
        assert 'ownership' in events[0]['detected'][0] and 'ownership' not in reused['regions'][0], 'Reused text delivers ownership once, in its detected header.'
        final_only = worker.process_image(image, 'ja', None, detector, lambda: recognizer, ownership=True)
        assert final_only['regions'][0]['ownership'] == item['ownership'], 'Final-only clients still receive ownership.'
        with patch.object(worker, 'attach_ownership', side_effect=AssertionError('Off mode computed ownership.')):
            worker.process_image(image, 'ja', None, detector, lambda: recognizer, ownership=False)
        for value in (None, 0, 1, 'true', [], {}):
            try:
                worker.process_image(image, 'ja', None, detector, lambda: recognizer, ownership=value)
            except ValueError:
                pass
            else:
                raise AssertionError('Ownership flag must be boolean.')
    check_ownership_frame_budget(image, expected, frame_probability)
    check_ownership_large_title()
    check_ownership_evidence_sampling()
    check_ownership_many_regions()
    from ownership_core_checks import run as check_eroded_core
    check_eroded_core()
    print('PASS: check-ownership recovers nested layers and halo, abstains on art/noise/clipping, bounds allocation, preserves OCR and sends each transient PNG once.')


def check_ownership_many_regions():
    from types import SimpleNamespace
    import time
    import cv2
    import numpy as np
    import worker

    image = np.full((2160, 3840, 3), 220, np.uint8)
    plane = np.zeros((540, 960), np.float32)
    regions = []
    for i in range(20):
        x, y = 100 + (i % 5) * 700, 100 + (i // 5) * 500
        cv2.putText(image, str(i), (x + 10, y + 40), cv2.FONT_HERSHEY_SIMPLEX, 1, (0, 0, 0), 2)
        plane[y//4:(y+60)//4, x//4:(x+80)//4] = .9
        regions.append(dict(x=x, y=y, width=80, height=60, text=str(i)))
    crop_calls = []
    def forbidden_crop(*args):
        crop_calls.append(args)
        raise AssertionError('Per-region detector pass')
    detector = SimpleNamespace(frame_segmentation=(plane, 3840, 2160),
                               ownership_crop_segmentation=forbidden_crop)
    worker.classify_patch_need(image, regions)
    start = time.perf_counter()
    worker.attach_ownership(image, regions, regions, detector)
    elapsed = (time.perf_counter() - start) * 1000
    assert not crop_calls, 'Ownership must reuse the shared frame plane.'
    assert elapsed < 3000, f'20 cold ownership crops exceeded 3000 ms: {elapsed:.1f} ms'


def check_ownership_evidence_sampling():
    from types import SimpleNamespace
    from unittest.mock import patch
    import cv2
    import numpy as np
    import ownership
    import worker

    # A tall, narrow evidence box can inflate into a huge native padded crop.
    # The overlapping view makes this allocation test independent of host RAM.
    ramp = np.arange(12501, dtype=np.uint8)
    huge_frame = np.lib.stride_tricks.as_strided(ramp, (10000, 2500, 3), (1, 1, 0))
    huge = dict(x=1, y=1, width=90, height=100, text='literal',
                sourceEvidenceBounds=[0, 0, 100, 9000], letteringBounds=[1, 1, 90, 100])
    protected_virtual = dict(x=33, y=33, width=1, height=1, text='Latin')
    def virtual_layers(crop, probability):
        assert crop.shape == (1251, 183, 3) and crop.size // 3 <= ownership.REGION_PIXELS
        assert [int(crop[y, x, 0]) for y, x in ((0, 0), (1, 1), (2, 2))] == [0, 2, 18]
        result = np.zeros(crop.shape[:2], np.uint8)
        result[4, 4] = 1
        return result
    with patch.object(cv2, 'copyMakeBorder', side_effect=AssertionError('oversized native copy')), \
            patch.object(worker, 'ownership_crop_key', return_value=b'virtual'), \
            patch.object(ownership, 'ownership_mask', side_effect=virtual_layers):
        used = worker.attach_ownership(huge_frame, [huge, protected_virtual], [huge],
                                       SimpleNamespace(frame_segmentation=(np.zeros((1024, 256), np.float32), 2500, 10000)))
    assert used == 156 and huge['text'] == 'literal' and huge['maskKind'] == 'glyph'
    mask = cv2.imdecode(np.frombuffer(base64.b64decode(huge['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
    expected_virtual = np.zeros((13, 12), np.uint8)
    expected_virtual[3, 3] = 1
    expected_virtual[4, 4] = 5
    assert huge['ownership']['scale'] == 8 and np.array_equal(mask, expected_virtual), \
        'Virtual padding must preserve the native mask grid without allocating the padded crop.'

    image = np.full((900, 1300, 3), (45, 80, 110), np.uint8)
    region = dict(x=401, y=301, width=80, height=30, text='literal',
                  sourceEvidenceBounds=[100, 51, 1001, 700], letteringBounds=[397, 297, 88, 38])
    protected = dict(x=421, y=306, width=4, height=4, text='Latin')
    def layers(crop, _probability, crossing=False):
        result = np.zeros(crop.shape[:2], np.uint8)
        result[153, 210] = 1
        result[20, 20] = 2  # Disconnected support well outside the mask.
        if crossing:
            result[154, 198] = 3
        return result
    detector = SimpleNamespace(frame_segmentation=(np.zeros((900, 1300), np.float32), 1300, 900))
    with patch.object(ownership, 'ownership_mask', side_effect=layers):
        used = worker.attach_ownership(image, [region, protected], [region], detector)
    assert used == 836
    assert region['ownership']['scale'] == 2 and region['maskKind'] == 'glyph'
    actual = cv2.imdecode(np.frombuffer(base64.b64decode(region['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
    expected = np.zeros((19, 44), np.uint8)
    expected[4, 11] = 1
    expected[4:7, 12:14] = 5
    assert np.array_equal(actual, expected), 'The padded evidence grid and protected mask must align exactly at stride 2.'
    assert ((857 - 1) // 2 + 1) * ((1207 - 1) // 2 + 1) == 259_116 < ownership.REGION_PIXELS

    crossing = dict(region)
    with patch.object(ownership, 'ownership_mask', side_effect=lambda crop, probability: layers(crop, probability, True)):
        worker.attach_ownership(image, [crossing], [crossing], SimpleNamespace(frame_segmentation=(np.zeros((900, 1300), np.float32), 1300, 900)))
    assert crossing['maskKind'] == 'rect' and 'ownership' not in crossing, 'Support just outside the mask edge stays Unknown.'
    blocked = dict(region)
    with patch.object(ownership, 'ownership_mask', side_effect=AssertionError('Frame budget was exceeded.')):
        used = worker.attach_ownership(image, [blocked], [blocked], SimpleNamespace(frame_segmentation=(np.zeros((900, 1300), np.float32), 1300, 900)),
                                       used=1_048_576 - 835)
    assert used == 1_048_576 - 835 and blocked['maskKind'] == 'rect' and 'ownership' not in blocked


def check_ownership_large_title():
    from types import SimpleNamespace
    from unittest.mock import patch
    import time
    import cv2
    import numpy as np
    import ownership
    import worker

    image = np.full((2160, 3840, 3), (45, 80, 110), np.uint8)
    probability = np.zeros((2160, 3840), np.float32)
    expected = np.zeros((200, 800), np.uint8)
    for x in (80, 320, 560):
        expected[35:165, x-16:x+136] = 3
        expected[43:157, x-8:x+128] = 2
        expected[51:149, x:x+120] = 1
    for label, color in ((1, (230, 240, 250)), (2, (10, 40, 210)), (3, (180, 220, 20))):
        native = np.repeat(np.repeat(expected == label, 4, axis=0), 4, axis=1)
        image[200:1000, 320:3520][native] = color
        probability[200:1000, 320:3520][native] = .9
    region = dict(x=400, y=280, width=3040, height=640, text='日本語',
                  letteringBounds=[320, 200, 3200, 800])
    protected = dict(x=3280, y=280, width=40, height=80, text='Latin')
    expected[20:40, 740:750] = 5
    detector = SimpleNamespace(frame_segmentation=(probability, 3840, 2160))
    with patch.object(ownership, 'ownership_mask', wraps=ownership.ownership_mask) as measure:
        started = time.perf_counter()
        used = worker.attach_ownership(image, [region, protected], [region], detector)
        cold_ms = (time.perf_counter() - started) * 1000
        assert used == 160_000 and region['maskKind'] == 'glyph' and region['text'] == '日本語'
        assert region['ownership']['scale'] == 4 and measure.call_args.args[0].shape == (208, 808, 3)
        labels = cv2.imdecode(np.frombuffer(base64.b64decode(region['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
        assert np.array_equal(labels, expected), 'A 4K title must retain literal fill, two outline and protected labels, not rect.'
        assert cold_ms < 3000, f'4K title mask must finish within 3000 ms; got {cold_ms:.1f} ms.'
        payload = region['ownership'].copy()
        measure.reset_mock()
        started = time.perf_counter()
        worker.attach_ownership(image, [region, protected], [region], detector)
        reused_ms = (time.perf_counter() - started) * 1000
        assert measure.call_count == 0 and region['ownership'] == payload and detector.ownership_cache_hits == 1
        assert reused_ms < 300, f'Reused 4K title mask must finish within 300 ms; got {reused_ms:.1f} ms.'

    # Exercise real annotation, visual grouping, patch bounds and progressive delivery. The
    # 632px core preserves the existing 2M association budget; its padded mask is still >2.5M.
    processed_detector = SimpleNamespace(frame_segmentation=(probability, 3840, 2160),
        detect=lambda _, ownership=False: [dict(x=400, y=280, width=3040, height=632, vertical=False),
                                          dict(x=3280, y=280, width=40, height=80, vertical=False)])
    def recognize(crops):
        assert len(crops) == 2, 'Real source preparation must retain the title and protected neighbour.'
        return ['日本語', 'Latin']
    events = []
    started = time.perf_counter()
    final = worker.process_image(image, 'ja', None, processed_detector, lambda: SimpleNamespace(recognize=recognize),
        progress=True, emit=lambda event: events.append(json.loads(json.dumps(event))), ownership=True)
    process_ms = (time.perf_counter() - started) * 1000
    header = events[0]['detected'][0]
    assert header['sourceEvidenceBounds'] == [400, 280, 3040, 632]
    assert header['letteringBounds'] == [321, 201, 3198, 790] and 'ownership' not in header
    delivered = events[1]['recognized'][0]
    assert delivered['index'] == 0 and delivered['text'] == '日本語' and delivered['ownership']['scale'] == 4
    assert delivered['letteringBounds'] == [321, 201, 3198, 790]
    assert delivered['styleSupport']['scale'] == 4 and final['regions'][0]['styleSupport'] == delivered['styleSupport']
    support = cv2.imdecode(np.frombuffer(base64.b64decode(delivered['styleSupport']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
    assert support.shape == (198, 800) and set(np.unique(support)) <= {0, 1, 5}
    process_expected = np.zeros((198, 800), np.uint8)
    for x in (80, 320, 560):
        process_expected[35:165, x-16:x+136] = 3
        process_expected[43:157, x-8:x+128] = 2
        process_expected[51:149, x:x+120] = 1
    process_expected[19:40, 739:750] = 5
    process_labels = cv2.imdecode(np.frombuffer(base64.b64decode(delivered['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
    assert process_labels.size == 158_400 and np.array_equal(process_labels, process_expected), \
        'Real 4K preparation must deliver exact glyph labels through odd native mask edges.'
    assert final['regions'][0]['maskKind'] == 'glyph' and 'ownership' not in final['regions'][0]
    assert process_ms < 3000, f'4K model-free full preparation must finish within 3000 ms; got {process_ms:.1f} ms.'
    print(f'PASS: 4K title ownership 160000 decoded pixels, scale 4, literal glyph layers; {cold_ms:.1f} ms cold / {reused_ms:.1f} ms reused (3000 / 300 ms budgets).')
    print(f'PASS: 4K process_image annotation/progressive delivery: native3198x790, decoded800x198=158400, scale4, literal glyph labels; {process_ms:.1f} ms / 3000 ms.')


def check_refinement_reuse():
    from types import SimpleNamespace
    import numpy as np
    import worker
    image = np.full((1024, 1024, 3), 150, np.uint8)
    image[:, ::5] = 255
    regions = [dict(x=x, y=y, width=50, height=100, vertical=True)
               for x, y in ((200, 200), (260, 400), (320, 600))]
    calls = []
    def blocks(outputs, inputs):
        calls.append(next(iter(inputs.values())).copy())
        return [np.array([[[94, 700, 80, 200, .9, 1]]], np.float32)]
    detector = worker.Detector.__new__(worker.Detector)
    detector.input_name = 'image'
    detector.session = SimpleNamespace(run=blocks)
    line_calls = []
    def lines(outputs, inputs):
        line_calls.append(next(iter(inputs.values())).copy())
        return [np.zeros((1, 1, 1024, 1024), np.float32) for _ in outputs]
    detector.line_session = SimpleNamespace(run=lines, get_inputs=lambda: [SimpleNamespace(name='image')])
    assert detector.refine_regions(image, regions) == regions
    assert len(calls) == 1, 'Focused recovery must reuse unchanged block pixels from its parent refinement.'
    assert len(line_calls) == 2 and not np.array_equal(line_calls[0], line_calls[1]), \
        'Focused line inference must still run on its distinct crop.'
    image[500, 250] = 0
    assert detector.refine_regions(image, regions) == regions and len(calls) == 2, \
        'Refinement reuse must not survive into another frame.'
    print('PASS: focused recovery reuses its unchanged block canvas; distinct line crops and later frames still run.')


def check_ownership_frame_budget(tile, expected, probability):
    from contextlib import redirect_stderr
    from io import StringIO
    from types import SimpleNamespace
    from unittest.mock import patch
    import time
    import cv2
    import numpy as np
    import ownership
    import worker

    calls = []
    def infer(outputs, _inputs):
        calls.append(outputs)
        return [np.array([[[512, 512, 100, 100, .9, 1]]], np.float32),
                np.full((1, 1, 1024, 1024), .75, np.float32)]
    detector = worker.Detector.__new__(worker.Detector)
    detector.line_session = SimpleNamespace(run=infer, get_inputs=lambda: [SimpleNamespace(name='image')])
    detector.session = SimpleNamespace(run=lambda *_: (_ for _ in ()).throw(AssertionError('Duplicate block inference.')))
    detector.input_name = 'image'
    with patch.object(detector, 'refine_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'outlined_regions', return_value=[]), \
            patch.object(worker, 'narrow_container_regions', return_value=[]):
        regions = detector.detect(np.full((1024, 1024, 3), 255, np.uint8), ownership=True)
    assert calls == [['blk', 'seg']], 'Ownership uses the same frame inference as block detection.'
    assert len(regions) == 1 and detector.frame_segmentation[0].shape == (1024, 1024)
    assert float(detector.frame_segmentation[0][700, 700]) == .75
    detector.session = SimpleNamespace(run=lambda outputs, _: [np.array([[[512, 512, 100, 100, .9, 1]]], np.float32)])
    with patch.object(detector, 'refine_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'outlined_regions', return_value=[]), \
            patch.object(worker, 'narrow_container_regions', return_value=[]):
        detector.detect(np.full((1024, 1024, 3), 255, np.uint8))
        assert calls == [['blk', 'seg']] and detector.frame_segmentation is None, 'Off mode does not request segmentation.'
        detector.line_session.run = lambda *_: (_ for _ in ()).throw(RuntimeError('simulated head failure'))
        assert len(detector.detect(np.full((1024, 1024, 3), 255, np.uint8), ownership=True)) == 1
        assert detector.frame_segmentation is None, 'Unavailable segmentation must preserve block detection.'

    page = np.tile(tile, (6, 5, 1))
    page_probability = np.tile(probability, (6, 5))
    boxes = []
    for index in range(30):
        x, y = index % 5 * 220, index // 5 * 80
        crop = page[y:y+80, x:x+220]
        crop[np.all(crop == (45, 80, 110), axis=2)] = (45 + index, 80, 110)
        boxes.append(dict(x=x+10, y=y+10, width=200, height=60, vertical=False))
    detector = SimpleNamespace(frame_segmentation=(page_probability, 1100, 480),
                               ownership_detection_seconds=.025)
    detector.detect = lambda _, ownership=False: [box.copy() for box in boxes]
    recognizer = SimpleNamespace(recognize=lambda crops: ['日本語'] * len(crops))
    events = []
    log = StringIO()
    with patch.object(worker, 'split_chart_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'visual_regions', side_effect=lambda _, rows, **kw: rows), \
            patch.object(worker, 'recognition_images', return_value=[tile]), \
            patch.object(ownership, 'ownership_mask', wraps=ownership.ownership_mask) as measure, redirect_stderr(log):
        started = time.perf_counter()
        final = worker.process_image(page, 'ja', None, detector, lambda: recognizer,
            progress=True, emit=events.append, ownership=True)
        cold_ms = (time.perf_counter() - started) * 1000
        assert cold_ms < 3000, f'30-balloon ownership must finish within 3000 ms; got {cold_ms:.1f} ms.'
        assert measure.call_count == 30, 'Each distinct crop is measured once without per-region inference.'
        delivered = [row for event in events for rows in event.values() for row in rows if 'ownership' in row]
        assert len(delivered) == 30 and all('ownership' not in row for row in final['regions'])
        for row in delivered:
            mask = cv2.imdecode(np.frombuffer(base64.b64decode(row['ownership']['png']), np.uint8), cv2.IMREAD_UNCHANGED)
            assert np.array_equal(mask, expected[3:77, 3:217]), 'All 30 masks retain literal fill/outline labels.'
        measure.reset_mock()
        events.clear()
        started = time.perf_counter()
        worker.process_image(page, 'ja', [dict(box, text='日本語') for box in boxes], detector, lambda: recognizer,
            progress=True, emit=events.append, ownership=True)
        reused_ms = (time.perf_counter() - started) * 1000
        assert reused_ms < 300, f'30 reused ownership masks must finish within 300 ms; got {reused_ms:.1f} ms.'
        assert measure.call_count == 0 and detector.ownership_cache_hits == 30
        assert len(events) == 1 and sum('ownership' in row for row in events[0]['detected']) == 30
        assert sum(entry[0] for entry in detector.ownership_cache.values()) == 475080
        page[5, 5] = (44, 80, 110)
        worker.process_image(page, 'ja', [dict(box, text='日本語') for box in boxes], detector, lambda: recognizer, ownership=True)
        assert measure.call_count == 1 and detector.ownership_cache_hits == 29, 'Changed crop pixels invalidate only their mask.'
    assert 'shared detection 25.0 ms, 30 regions, 30 cache hits' in log.getvalue()
    print(f'PASS: 30-balloon ownership {cold_ms:.1f} ms cold / {reused_ms:.1f} ms reused; budgets 3000 / 300 ms; one shared detector inference, 30 cache hits.')


def check_cleaning(existing_checks=True):
    from cleaning_checks import run
    run(existing_checks=existing_checks)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", type=Path)
    parser.add_argument("--image", type=Path)
    parser.add_argument("--language", default="", choices=("", "ja", "ko", "en", "th"))
    parser.add_argument("--device-self-check", action="store_true")
    parser.add_argument("--unload-gpu-check", action="store_true")
    parser.add_argument("--check-cancel", action="store_true", help="Cancel at every stop check, with the real models")
    parser.add_argument("--check-ownership", action="store_true")
    parser.add_argument("--check-cleaning", action="store_true")
    parser.add_argument("--visual-source-check", type=Path)
    args = parser.parse_args()
    if args.visual_source_check:
        check_visual_sources(args.visual_source_check)
        return
    if args.check_cleaning:
        check_cleaning()
        return
    if args.check_ownership:
        check_ownership()
        return
    if args.unload_gpu_check:
        if not args.model or not args.image:
            parser.error("--unload-gpu-check requires --model and --image")
        check_unload_gpu(args.model, args.image)
        return
    if args.check_cancel:
        if not args.model or not args.image:
            parser.error("--check-cancel requires --model and --image")
        check_cancel_models(args.model, args.image)
        return
    if args.device_self_check or (not args.model and not args.image):
        check_device_selection()
        check_wide_detection()
        check_refinement_reuse()
        check_mapping_validation()
        check_progress_protocol()
        check_passage_evidence()
        check_chart_split()
        check_line_parts()
        check_page_candidate_lines()
        check_title_accent_lines()
        check_title_verification()
        check_unsure_readings()
        from check_onnx_recognizer import check_letter_scores
        check_letter_scores()
        from check_lettering import check as check_lettering
        check_lettering()
        from check_colour_regions import check as check_colour_regions
        check_colour_regions()
        from check_colour_regions import check_title, check_siblings
        check_title()
        check_siblings()
        check_joined_crops()
        check_long_column_glyph_gap()
        check_open_balloon_independent()
        check_independent_evidence()
        check_missing_lobe_lettering()
        check_visual_blocks()
        check_visual_neck_regressions()
        check_shallow_notches()
        check_mixed_visual_blocks()
        check_empty_mixed_lettering()
        check_membership_matrix()
        check_pixel_arithmetic()
        check_box_selection()
        check_paragraph_refinement()
        check_narrow_container()
        check_angled_crop()
        check_outlined_heading()
        check_visual_paragraphs()
        check_shared_bands()
        from check_recognition_units import check_geometry as check_reading_parts
        check_reading_parts()
        check_grouped_lobes()
        check_separate_balloons()
        check_heading_rows()
        check_stepped_lobes()
        check_notch_lobes()
        check_patch_outcomes()
        check_inpaint_only()
        check_cleaning(existing_checks=False)
        check_warm_inpainting()
        check_request_protocol()
        check_slow_parts()
        check_fault_switch()
        check_two_threads()
        check_unload_protocol()
        check_cancel()
        check_telemetry()
        check_ownership()
        check_inpainting()
        return
    if not args.model or not args.image:
        parser.error("--model and --image are required unless --device-self-check is used")
    check_block_graph(args.model, args.image)
    runner = """import socket, runpy, sys, pathlib
def deny_network(*a, **kw):
    raise AssertionError('Network attempted during local OCR')
socket.socket.connect = deny_network
socket.create_connection = deny_network
sys.argv = sys.argv[1:]
sys.path.insert(0, str(pathlib.Path(sys.argv[0]).resolve().parent))
runpy.run_path(sys.argv[0], run_name='__main__')
"""
    frame = base64.b64encode(args.image.read_bytes()).decode("ascii")
    page = {"image": frame, "language": args.language}
    with subprocess.Popen([sys.executable, "-c", runner, str(Path(__file__).with_name("worker.py")), "--model", str(args.model)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8") as process:
        watchdog = threading.Timer(120, process.kill)
        watchdog.daemon = True
        watchdog.start()
        replies = [ask(process, request) for request in (
            "invalid json", "[]", {"id": 1, "image": "not-base64"}, {"id": 2, **page}, {"id": 3, **page})]
        process.stdin.close()
        assert process.wait() == 0
        watchdog.cancel()
    assert [(reply["id"], reply["code"]) for reply in replies[:3]] == [(0, "protocol"), (0, "protocol"), (1, "invalid")], replies
    import cv2
    image = cv2.imread(str(args.image))
    height, width = image.shape[:2]
    for reply in replies[3:]:
        assert reply.get("regions"), reply
        for region in reply["regions"]:
            if args.language == "ja":
                assert region.get("text"), region
            assert 0 <= region["x"] < region["x"] + region["width"] <= width, region
            assert 0 <= region["y"] < region["y"] + region["height"] <= height, region
    assert replies[3]["regions"] == replies[4]["regions"], "Warmed detector changed regions for an identical frame"
    print(f"PASS: invalid requests recover, {len(replies[3]['regions'])} valid regions, repeat frame stable, sockets blocked.")


if __name__ == "__main__":
    main()
