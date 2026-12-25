"""Offline comic text detection. JSON-lines stdin/stdout, no model downloads.

Preprocessing and output interpretation follow dmMaze/comic-text-detector,
GPL-3.0; see LICENSE.comic-text-detector and README.md.
"""
import argparse
import base64
from collections import Counter
from copy import deepcopy
from functools import cache
import gc
import hashlib
import json
import mmap
import os
from pathlib import Path
import queue
import random
import re
import sys
import threading
import time
import unicodedata

import cv2
import numpy as np
import onnxruntime as ort
ort.disable_telemetry_events()

BLOCKS_SHA256 = "d92958fc0e73fbde5d26e4f8512b2298a7308cb70d2ba1303c4eec67d58aff03"
MAPPING_NAME = re.compile(r"Local\\TsuzukiOcr-[0-9a-f]{32}\Z")
# Rectified recognition pixels per region; a larger warp falls back to the plain detector crop.
RECOGNITION_TRANSFORM_PIXELS = 2_000_000
# id, gen and pass of the request in hand, repeated on its timing lines.
request_owner = {}


def telemetry(stage, seconds=None, **fields):
    """Write one timing line to stderr for the app's event log (docs/plans/pipeline/run-structure.md, section 4.10).

    Off unless the app asks for it: a script that never reads stderr would block the worker once the pipe is full.
    Fields are numbers, booleans and fixed names, never page text. Only the main thread writes, so no lock is needed.
    """
    if os.environ.get("TSUZUKI_EVENT_LOG") != "1":
        return
    duration = {} if seconds is None else {"ms": round(seconds * 1000, 3)}
    try:
        sys.stderr.write(json.dumps({**request_owner, "ev": "t", "stage": stage, **duration, **fields}) + "\n")
        sys.stderr.flush()
    except (OSError, ValueError):
        pass  # A lost timing line must not fail the request.


def resolve_detector_model(model):
    model = Path(model)
    if not model.is_file():
        raise ValueError("Local comic detector is missing. Run local-ocr/setup.ps1 first.")
    blocks = model.with_name(model.stem + "-blocks" + model.suffix)
    if blocks.is_file():
        with blocks.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() == BLOCKS_SHA256:
                return blocks
    return model


def darkest(image):
    # Same values as image.min(axis=2) on BGR, ~15x faster than a strided last-axis reduction.
    return np.minimum(np.minimum(image[..., 0], image[..., 1]), image[..., 2])


def same_strip_lettering(image, candidate, existing):
    shared = overlap(candidate, existing)
    smaller = min(candidate[2]*candidate[3], existing[2]*existing[3])
    if shared > .8*smaller:
        return True
    if shared < .6*smaller:
        return False
    x, y, width, height = candidate
    ox, oy, ow, oh = existing
    left, top = min(x, ox), min(y, oy)
    right, bottom = max(x+width, ox+ow), max(y+height, oy+oh)
    gray = image[top:bottom, left:right].min(axis=2)
    _, ink = cv2.threshold(gray, 0, 1, cv2.THRESH_BINARY_INV | cv2.THRESH_OTSU)
    if ink.sum() > ink.size/2:
        ink = 1-ink
    candidate_ink = np.count_nonzero(ink[y-top:y+height-top, x-left:x+width-left])
    shared_ink = np.count_nonzero(ink[max(y, oy)-top:min(y+height, oy+oh)-top,
                                    max(x, ox)-left:min(x+width, ox+ow)-left])
    # Padding may disagree while the strip contributes no new lettering to the full-context box.
    return candidate_ink >= 4 and shared_ink >= .9*candidate_ink


def inside_scope(box, scope):
    # Match ReadingScope.Keep: a third of the text box can straddle the page edge.
    return any(overlap(box, area) * 3 >= box[2] * box[3] for area in scope)


def strip_origin(region):
    return {'stripOnly': True} if region.get('stripOnly', False) else {}


def outside_chrome(box, bands, height):
    if bands is None:
        return True
    top, bottom = bands
    return (top == 0 or box[1] > top) and (bottom == height or box[1] + box[3] < bottom)


def scope_span(scope, width, height, pad=128):
    """The frame columns holding the reading scope, or None when one pass there would be coarser than a strip."""
    if not scope:
        return None
    left = max(0, min(area[0] for area in scope) - pad)
    right = min(width, max(area[0] + area[2] for area in scope) + pad)
    # A strip pass is at most 2048 + 2*pad wide; staying within max(height, that) keeps its detector scale.
    return (left, right) if 0 < right - left <= max(height, 2048 + 2 * pad) and right - left < width else None


def keep_strip_regions(regions, scope, known=(), bands=None, height=0):
    def clear(region):
        return not region.get('stripOnly', False) or outside_chrome(
            [region[key] for key in ('x', 'y', 'width', 'height')], bands, height)
    regions = [region for region in regions if clear(region)]
    known = [region for region in known if clear(region)]
    if scope is None:
        return regions
    def inside(region):
        return inside_scope([region[key] for key in ('x', 'y', 'width', 'height')], scope)
    passages = {region['passageId'] for region in (*regions, *known)
                if region.get('passageId') is not None and inside(region)}
    return [region for region in regions if not region.get('stripOnly', False) or inside(region)
            or region.get('passageId') in passages]


class Detector:
    network_seconds = network_runs = load_seconds = 0  # of the detection in hand
    check = staticmethod(lambda: None)  # the stop check of the request in hand, set by process_image

    def __init__(self, model):
        self.full_model_path = str(model)
        self.line_session = None
        model = resolve_detector_model(model)
        options = ort.SessionOptions()
        options.intra_op_num_threads = 4
        options.inter_op_num_threads = 1
        self.model_path, self.options = str(model), options
        # Auto uses CUDA when present: freeing the arena after each run holds ~0.1 GB between pages.
        self.device = "cpu" if os.environ.get("LOCAL_OCR_DETECTOR_DEVICE", "auto") == "cpu" else "cuda"
        self.session = create_session(ort, self.model_path, options, self.device)
        self.input_name = self.session.get_inputs()[0].name

    def _run(self, name, outputs, tensor):
        """Run the blocks or full detector graph; CUDA releases its arena and falls back to CPU on failure."""
        self.check()
        model = lambda: self.model_path if name == "session" else self.full_model_path
        if getattr(self, name, None) is None:
            started = time.perf_counter()
            setattr(self, name, create_session(ort, model(), self.options, getattr(self, "device", "cpu")))
            self.load_seconds += time.perf_counter() - started
        session = getattr(self, name)
        feed = {session.get_inputs()[0].name if name == "line_session" else self.input_name: tensor}
        started = time.perf_counter()
        try:
            if "CUDAExecutionProvider" not in getattr(session, "get_providers", list)():
                return session.run(outputs, feed)
            shrink = ort.RunOptions()
            shrink.add_run_config_entry("memory.enable_memory_arena_shrinkage", "gpu:0")
            try:
                return session.run(outputs, feed, shrink)
            except Exception as error:
                print(f"CUDA detector unavailable; continuing with local CPU inference: {error}", file=sys.stderr, flush=True)
                setattr(self, name, ort.InferenceSession(model(), self.options, providers=["CPUExecutionProvider"]))
                return getattr(self, name).run(outputs, feed)
        finally:
            self.network_seconds += time.perf_counter() - started
            self.network_runs += 1

    def detect(self, image, ownership=False, reading_scope=None, chrome_bands=None):
        height, width = image.shape[:2]
        if min(height, width) < 4 or max(height, width) > 20000 or height * width > 100_000_000:
            raise ValueError("Image dimensions must be 4..20000 pixels and at most 100 megapixels.")
        self.frame_segmentation = None
        self.segmentation_span = None  # None: the plane covers the whole frame
        self.last_blocks = scoped_blocks = None
        self.ownership_detection_seconds = 0
        self.network_seconds = self.network_runs = self.load_seconds = 0
        self.strip_scope = reading_scope
        span = scope_span(reading_scope, width, height) if width > 2048 else None
        if span is not None:
            # Only scoped text is kept, so one pass over the page at strip resolution replaces frame + strips.
            left, right = span
            regions = [dict(region, x=region['x'] + left)
                       for region in self._detect_regions(image[:, left:right], ownership)]
            if right - left <= height and self.last_blocks is not None:
                # Same height, same detector scale: refinement can reuse this page pass instead of rerunning it.
                scoped_blocks = (left, right, *self.last_blocks)
            if self.frame_segmentation is not None:
                self.segmentation_span = span
        else:
            regions = self._detect_regions(image, ownership)
        if width > 2048 and span is None:
            scope = reading_scope
            # Keep full-context paragraphs; overlapping strips recover lettering lost at desktop scale.
            count = (width + 2047) // 2048
            for index in range(count):
                left = max(0, width * index // count - 128)
                right = min(width, width * (index + 1) // count + 128)
                for region in self._detect_regions(image[:, left:right]):
                    if (left and region['x'] < 8
                            or right < width and region['x'] + region['width'] > right - left - 8):
                        continue  # A clipped strip-edge box must be supplied by the overlapping strip.
                    candidate = dict(region, x=region['x'] + left)
                    box = [candidate[key] for key in ('x', 'y', 'width', 'height')]
                    if (scope is None and outside_chrome(box, chrome_bands, height)
                            or scope is not None and inside_scope(box, scope)) and not any(same_strip_lettering(image, box,
                               [other[key] for key in ('x', 'y', 'width', 'height')]) for other in regions):
                        candidate['stripOnly'] = True
                        regions.append(candidate)
        try:
            recovered = self.refine_regions(image, regions, _blocks=scoped_blocks)
        except Exception as error:
            print(f"Text refinement unavailable; keeping block detections: {error}", file=sys.stderr, flush=True)
            recovered = regions
        self.check()
        try:
            recovered += outlined_regions(image, recovered)
        except Exception as error:
            print(f"Outline recovery unavailable; keeping detected text: {error}", file=sys.stderr, flush=True)
        self.check()
        try:
            return recovered + narrow_container_regions(image, recovered)
        except Exception as error:
            print(f"Narrow container recovery unavailable; keeping detected text: {error}", file=sys.stderr, flush=True)
            return recovered

    def _detect_regions(self, image, ownership=False):
        height, width = image.shape[:2]
        scale = 1024 / max(height, width)
        scaled_width, scaled_height = max(1, round(width * scale)), max(1, round(height * scale))
        resized = cv2.resize(image, (scaled_width, scaled_height), interpolation=cv2.INTER_LINEAR)
        canvas = np.zeros((1024, 1024, 3), dtype=np.uint8)
        canvas[:scaled_height, :scaled_width] = cv2.cvtColor(resized, cv2.COLOR_BGR2RGB)
        blob = np.ascontiguousarray(canvas.transpose(2, 0, 1)[None], dtype=np.float32) / 255
        predictions = None
        if ownership:
            started = time.perf_counter()
            try:
                blocks, seg = self._run("line_session", ["blk", "seg"], blob)
                predictions = blocks[0]
                # Keep only the detector-sized plane; resize each bounded crop, never the entire 4K frame.
                self.frame_segmentation = (seg[0, 0, :scaled_height, :scaled_width].copy(), width, height)
            except Exception as error:
                print(f"Ownership segmentation unavailable; keeping block detection: {error}", file=sys.stderr, flush=True)
            finally:
                self.ownership_detection_seconds = time.perf_counter() - started
        if predictions is None:
            predictions = self._run("session", ["blk"], blob)[0][0]
        self.last_blocks = (canvas, blob, predictions)
        accepted = select_text_boxes(predictions)
        normal_count = len(accepted)
        # Weak detector proposals need independent lettering evidence; do not lower the general cutoff.
        confidence = predictions[:, 4] * predictions[:, 5:].max(axis=1)
        weak = predictions[(confidence > .2) & (confidence <= .4), :4].copy()
        weak[:, :2] -= weak[:, 2:] / 2
        for candidate in weak:
            x, y, bw, bh = candidate
            if bw < 3 * bh or bh < 4 or any(overlap(candidate, other)
                    > .5 * min(bw * bh, other[2] * other[3]) for other in accepted):
                continue
            left, top = max(0, int(x * width / scaled_width)), max(0, int(y * height / scaled_height))
            right = min(width, int((x + bw) * width / scaled_width))
            bottom = min(height, int((y + bh) * height / scaled_height))
            if is_display_band(image[top:bottom, left:right]) or is_heading_row(image[top:bottom, left:right]):
                accepted.append(candidate)
        regions = []
        for index, (x, y, box_width, box_height) in enumerate(accepted):
            left = max(0, int(np.floor(x * width / scaled_width)))
            top = max(0, int(np.floor(y * height / scaled_height)))
            right = min(width, int(np.ceil((x + box_width) * width / scaled_width)))
            bottom = min(height, int(np.ceil((y + box_height) * height / scaled_height)))
            if right > left and bottom > top:
                if index >= normal_count and is_display_band(image[top:bottom, left:right]):
                    # Weak proposals can omit the white trailing characters of a bright heading.
                    pad = bottom - top
                    start, stop = max(0, left - pad * 2), min(width, right + pad * 2)
                    b, g, r = cv2.split(image[top:bottom, start:stop].astype(np.int16))
                    red = (r > 180) & (g < 205) & (b < 230) & (r > g + 35) & (r > b + 20)
                    columns = np.uint8(red.sum(axis=0) >= pad * .08)[None]
                    columns = cv2.morphologyEx(columns, cv2.MORPH_CLOSE,
                        np.ones((1, max(3, pad // 8)), np.uint8))[0]
                    mid = (left + right) // 2 - start
                    if columns[mid]:
                        first = last = mid
                        while first > 0 and columns[first - 1]: first -= 1
                        while last + 1 < len(columns) and columns[last + 1]: last += 1
                        left, right = min(left, start + first), max(right, start + last + 1)
                        right = min(width, right + max(2, pad // 8))
                        top, bottom = max(0, top - pad // 10), min(height, bottom + pad // 10)
                regions.append({"x": left, "y": top, "width": right - left, "height": bottom - top,
                                "vertical": bool(box_height > box_width * 0.8)})
        return regions

    def refine_regions(self, image, regions, focused=False, _blocks=None):
        # Narrow the existing text span rather than lowering the block cutoff
        # for a desktop whose wide margins shrink manga lettering.
        height, width = image.shape[:2]
        body = [r for r in regions if r["y"] >= height / 10]
        # Keep unrelated desktop lettering from widening the manga's inference span.
        groups = []
        for region in sorted(body, key=lambda r: r['x']):
            if not groups or region['x'] > max(r['x'] + r['width'] for r in groups[-1]) + height * .2:
                groups.append([])
            groups[-1].append(region)
        body = max(groups, key=len, default=[])
        if len(body) < 3:
            return regions
        left = max(0, min(r["x"] for r in body) - 8)
        right = min(width, max(r["x"] + r["width"] for r in body) + 8)
        if right - left >= width * .8:
            return regions
        view = image[:, left:right]
        scale = 1024 / max(view.shape[:2])
        sw, sh = max(1, round(view.shape[1] * scale)), max(1, round(height * scale))
        if _blocks is not None and _blocks[0] <= left and right <= _blocks[1]:
            # A focused retry, or the scoped page pass, already ran blocks over a crop holding this span.
            left, right = _blocks[:2]
            view = image[:, left:right]
            scale = 1024 / max(view.shape[:2])
            sw, sh = max(1, round(view.shape[1] * scale)), max(1, round(height * scale))
            _, _, canvas, tensor, raw = _blocks
        else:
            canvas = np.zeros((1024, 1024, 3), np.uint8)
            canvas[:sh, :sw] = cv2.cvtColor(cv2.resize(view, (sw, sh)), cv2.COLOR_BGR2RGB)
            tensor = np.ascontiguousarray(canvas.transpose(2, 0, 1)[None], dtype=np.float32) / 255
            raw = self._run("session", ["blk"], tensor)[0][0]
        scores = raw[:, 4] * raw[:, 5:].max(axis=1)
        if not focused:
            # A weak paragraph proposal needs confident columns on the same paper.
            regions = list(regions)
            proposals = select_text_boxes(raw)
            weak = raw[(scores > .15) & (scores <= .4), :4].copy()
            weak[:, :2] -= weak[:, 2:] / 2
            proposals.extend(weak)
            for x, y, w, h in proposals:
                x, y, w, h = x * view.shape[1] / sw + left, y * height / sh, w * view.shape[1] / sw, h * height / sh
                hits = [r for r in regions if r.get('vertical')
                        and .15*w*h <= r['width']*r['height'] <= .65*w*h
                        and overlap((x, y, w, h), (r['x'], r['y'], r['width'], r['height']))
                        >= .8 * r['width'] * r['height']]
                if len(hits) < 2:
                    continue
                if any(max(a['x']-b['x']-b['width'], b['x']-a['x']-a['width'], 0) >= .5*min(a['width'], b['width'])
                       or max(a['y']-b['y']-b['height'], b['y']-a['y']-a['height'], 0) >= .5*min(a['height'], b['height'])
                       for i, a in enumerate(hits) for b in hits[i+1:]):
                    continue
                x0, y0 = min(r['x'] for r in hits), min(r['y'] for r in hits)
                x1, y1 = max(r['x']+r['width'] for r in hits), max(r['y']+r['height'] for r in hits)
                # ponytail: neutral paper only; textured or dark paragraph grouping needs line support.
                crop = image[y0:y1, x0:x1]
                if not crop.size or np.median(crop.min(axis=2)) < 232:
                    continue
                _, paper = cv2.connectedComponents(np.uint8(crop.min(axis=2) >= 232))
                backgrounds = []
                for r in hits:
                    labels = paper[r['y']-y0:r['y']-y0+r['height'], r['x']-x0:r['x']-x0+r['width']]
                    counts = np.bincount(labels.ravel()); counts[0] = 0
                    label = int(counts.argmax())
                    backgrounds.append(label if counts[label] >= labels.size*.5 else 0)
                if not backgrounds[0] or len(set(backgrounds)) != 1:
                    continue
                regions = [r for r in regions if r not in hits] + [dict(
                    x=x0, y=y0, width=x1-x0, height=y1-y0, vertical=bool(h > w*.8),
                    **({'stripOnly': True} if all(r.get('stripOnly', False) for r in hits) else {}))]
        boxes = raw[scores > .2, :4].copy()
        boxes[:, :2] -= boxes[:, 2:] / 2
        boxes[:, [0, 2]] *= view.shape[1] / sw
        boxes[:, [1, 3]] *= height / sh
        boxes[:, 0] += left
        candidates = []
        for x, y, w, h in boxes:
            if min(w, h) < 24 or h < w * .8:
                continue
            box = (x, y, w, h)
            if any(overlap(box, (r["x"], r["y"], r["width"], r["height"]))
                    > .8 * w * h for r in regions):
                continue
            x0, y0 = max(0, int(x)), max(0, int(y))
            x1, y1 = min(width, int(x + w)), min(height, int(y + h))
            if x1 <= x0 or y1 <= y0:
                continue
            gray = cv2.cvtColor(image[y0:y1, x0:x1], cv2.COLOR_BGR2GRAY)
            if 80 <= np.median(gray) < 220 and .05 <= (gray >= 230).mean() < .45:
                candidates.append(box)
        if not candidates:
            return regions
        top, bottom = 0, height
        if focused:
            pad = max(max(w, h) for _, _, w, h in candidates) / 2
            top = max(0, int(min(y for _, y, _, _ in candidates) - pad))
            bottom = min(height, int(max(y + h for _, y, _, h in candidates) + pad))
            view = image[top:bottom, left:right]
            scale = 1024 / max(view.shape[:2])
            sw, sh = max(1, round(view.shape[1] * scale)), max(1, round(view.shape[0] * scale))
            canvas.fill(0)
            canvas[:sh, :sw] = cv2.cvtColor(cv2.resize(view, (sw, sh)), cv2.COLOR_BGR2RGB)
            tensor = np.ascontiguousarray(canvas.transpose(2, 0, 1)[None], dtype=np.float32) / 255
        # One local fallback for missed white angled narration.
        seg, det = self._run("line_session", ["seg", "det"], tensor)
        probability = det[0, 0]
        contours, _ = cv2.findContours(np.uint8(probability > .3), cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
        segmentation = np.zeros((height, width), np.float32)
        segmentation[top:bottom, left:right] = cv2.resize(seg[0, 0, :sh, :sw], (right - left, bottom - top))
        quads, angles = [], []
        for contour in contours[:1000]:
            rect = cv2.minAreaRect(contour)
            rw, rh = rect[1]
            if min(rw, rh) < 2:
                continue
            x, y, w, h = cv2.boundingRect(contour)
            mask = np.zeros((h, w), np.uint8)
            cv2.fillPoly(mask, [contour - [x, y]], 1)
            score = cv2.mean(probability[y:y+h, x:x+w], mask)[0]
            if score <= .6:
                continue
            q = vertical_quad(cv2.boxPoints(rect))
            line_width, line_height = np.linalg.norm(q[1] - q[0]), np.linalg.norm(q[3] - q[0])
            if line_height > line_width * 3 and q[3, 1] > q[0, 1]:
                slope = float((q[3, 0] - q[0, 0]) / (q[3, 1] - q[0, 1]))
                if .04 < abs(slope) < .3:
                    angles.append(slope * (right - left) / sw * sh / (bottom - top))
            if score <= .8:
                continue
            distance = rw * rh * 1.5 / (2 * (rw + rh))
            quad = np.round(vertical_quad(cv2.boxPoints(
                (rect[0], (rw + 2 * distance, rh + 2 * distance), rect[2]))))
            quad[:, 0] = np.clip(quad[:, 0] * (right - left) / sw + left, 0, width)
            quad[:, 1] = np.clip(quad[:, 1] * (bottom - top) / sh + top, 0, height)
            bounds = (*quad.min(axis=0), *np.ptp(quad, axis=0))
            if not any(overlap(bounds, box) > .5 * bounds[2] * bounds[3] for box in candidates):
                continue
            quads.append(quad)
        if focused and angles:
            quads.extend(angled_columns(image, segmentation, candidates, float(np.median(angles))))
        recovered = []
        for quad in quads:
            region = angled_region(image, segmentation, quad)
            if region is None:
                continue
            polygon = np.array(region["sourceQuad"], np.float32)
            for other in regions + recovered:
                x, y, w, h = (other[k] for k in ("x", "y", "width", "height"))
                other_polygon = np.array(other.get("sourceQuad", [[x, y], [x+w, y],
                                                                  [x+w, y+h], [x, y+h]]), np.float32)
                shared, _ = cv2.intersectConvexConvex(polygon, other_polygon)
                if shared > .2 * min(cv2.contourArea(polygon), cv2.contourArea(other_polygon)):
                    break
            else:
                recovered.append(region)
        if not recovered and not focused:
            return self.refine_regions(image, regions, focused=True, _blocks=(left, right, canvas, tensor, raw))
        return regions + recovered


def narrow_container_regions(image, regions):
    # ponytail: closed, upright skinny white boxes; unframed columns need trained line grouping.
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    # A box kept below has a closed ring of light pixels three pixels inside its outline, so a light piece as tall and
    # narrow. Without one, spare a page the search through tens of thousands of outlines.
    _, _, pieces, _ = cv2.connectedComponentsWithStats(np.uint8(gray >= 200), connectivity=4)
    wide, tall = pieces[:, 2], pieces[:, 3]
    if not np.any((wide >= 16-6) & (tall >= 300-6) & (wide * 12 <= tall)):
        return []
    contours, _ = cv2.findContours(np.uint8(gray < 200), cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
    recovered = []
    for contour in sorted(contours, key=cv2.contourArea, reverse=True):
        x, y, w, h = cv2.boundingRect(contour)
        if (w < 16 or h < 300 or h < w * 12 or cv2.contourArea(contour) < w * h * .94
                or x == 0 or y == 0 or x+w >= image.shape[1] or y+h >= image.shape[0]):
            continue
        pad = 3
        box = (x+pad, y+pad, w-2*pad, h-2*pad)
        if any(overlap(box, [r[k] for k in ('x', 'y', 'width', 'height')])
               > .5 * box[2] * box[3] for r in regions + recovered):
            continue
        inner = gray[y+pad:y+h-pad, x+pad:x+w-pad]
        ink = np.uint8(inner < 200)
        if ((inner >= 220).mean() < .7 or ink.mean() < .03
                or ink[0].any() or ink[-1].any() or ink[:, 0].any() or ink[:, -1].any()):
            continue
        _, _, stats, _ = cv2.connectedComponentsWithStats(ink)
        if sum(area >= 4 and ch <= w*3 for _, _, _, ch, area in stats[1:]) < 12:
            continue
        recovered.append(dict(zip(('x', 'y', 'width', 'height'), box), vertical=True, foldColumn=True))
    return recovered


def outlined_regions(image, regions):
    # ponytail: repeated, similarly sized slanted outline interiors; curved or mixed-size headings need trained segmentation.
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    contours, hierarchy = cv2.findContours(np.uint8(gray < 100), cv2.RETR_CCOMP, cv2.CHAIN_APPROX_SIMPLE)
    if hierarchy is None:
        return []
    letters = []
    for index, contour in enumerate(contours):
        if hierarchy[0, index, 3] < 0:
            continue
        rect = cv2.minAreaRect(contour)
        small, large = sorted(rect[1])
        if small >= 16 and large <= small * 1.8 and cv2.contourArea(contour) >= small * large * .6:
            letters.append((rect[0], small, large, contour))
    letters.sort(key=lambda item: item[0][0])
    recovered, used = [], set()
    for index, _ in enumerate(letters):
        if index in used:
            continue
        group, current, slope = [index], index, None
        while True:
            options = []
            previous = letters[current]
            for candidate, letter in enumerate(letters):
                if candidate in used or candidate in group:
                    continue
                dx, dy = np.subtract(letter[0], previous[0])
                angle = dy / dx if dx > 0 else 0
                if (not .55 * previous[2] < dx < 1.5 * previous[2]
                        or not .06 < abs(angle) < .4 or not .8 < previous[1] / letter[1] < 1.25
                        or slope is not None and abs(angle - slope) > .12):
                    continue
                options.append((dx, candidate, angle))
            if not options:
                break
            _, current, angle = min(options)
            group.append(current)
            slope = angle if slope is None else (slope + angle) / 2
        if len(group) < 3:
            continue
        # A window lattice or tiled wall repeats its holes in rows above or below; lettering is one row.
        stacked = sum(any(0 < abs(other[0][1] - letters[member][0][1]) < 1.6 * letters[member][2]
                          and abs(other[0][0] - letters[member][0][0]) < .3 * letters[member][2]
                          and .8 < letters[member][1] / other[1] < 1.25 for member in group)
                      for candidate, other in enumerate(letters) if candidate not in group)
        if stacked >= len(group) / 2:
            continue
        rect = cv2.minAreaRect(np.concatenate([letters[index][3] for index in group]))
        corners = sorted(cv2.boxPoints(rect), key=lambda point: point[0])
        left, right = sorted(corners[:2], key=lambda point: point[1]), sorted(corners[2:], key=lambda point: point[1])
        quad = np.array([left[0], right[0], right[1], left[1]], np.float32)
        width, height = np.linalg.norm(quad[1] - quad[0]), np.linalg.norm(quad[3] - quad[0])
        if width < height * 3:
            continue
        low = np.maximum(0, np.floor(quad.min(axis=0))).astype(int)
        high = np.minimum([image.shape[1], image.shape[0]], np.ceil(quad.max(axis=0))).astype(int)
        bounds = (*low, *(high - low))
        if any(overlap(bounds, [region[key] for key in ("x", "y", "width", "height")])
               > .2 * min(bounds[2] * bounds[3], region["width"] * region["height"])
               for region in regions + recovered):
            continue
        used.update(group)
        target = np.array([[8, 8], [width+8, 8], [width+8, height+8], [8, height+8]], np.float32)
        recovered.append(dict(x=int(low[0]), y=int(low[1]), width=int(high[0]-low[0]), height=int(high[1]-low[1]),
                              vertical=False, sourceQuad=quad.tolist(), recognitionSize=[round(width)+16, round(height)+16],
                              recognitionPerspective=cv2.getPerspectiveTransform(quad, target).tolist()))
    return recovered


def angled_columns(image, segmentation, candidates, slope):
    # ponytail: dense bright columns only; occluded and faint lettering needs stronger segmentation.
    x, y, width, height = max(candidates, key=lambda box: box[2] * box[3])
    pad = 32
    transform = np.array([[1, -slope, -x + slope * y + pad], [0, 1, -y + pad]], np.float32)
    size = (int(width) + 2 * pad, int(height) + 2 * pad)
    gray = cv2.cvtColor(cv2.warpAffine(image, transform, size), cv2.COLOR_BGR2GRAY)
    probability = cv2.warpAffine(segmentation, transform, size)
    ink = (gray >= 230) & (probability > .5)
    columns = np.flatnonzero(ink.sum(axis=0) >= 3)
    if not len(columns):
        return []
    cuts = np.r_[0, np.flatnonzero(np.diff(columns) > 1) + 1, len(columns)]
    inverse = cv2.invertAffineTransform(transform)
    quads = []
    for start, stop in zip(cuts, cuts[1:]):
        left, right = int(columns[start]), int(columns[stop - 1]) + 1
        rows, _ = np.nonzero(ink[:, left:right])
        top, bottom = int(rows.min()), int(rows.max()) + 1
        mask = ink[top:bottom, left:right]
        if (right - left < 10 or bottom - top < (right - left) * 3
                or mask.mean() < .20 or mask.mean() < .24 and bottom - top < (right - left) * 8
                or probability[top:bottom, left:right][mask].mean() < .8):
            continue
        quad = np.array([[[left-4, top], [right+4, top],
                          [right+4, bottom], [left-4, bottom]]], np.float32)
        quads.append(cv2.transform(quad, inverse)[0])
    return quads


def vertical_quad(points):
    # Top/bottom pairs remain separate when a long tilted column crosses itself in X.
    points = sorted(points, key=lambda p: float(p[1]))
    top, bottom = sorted(points[:2], key=lambda p: float(p[0])), sorted(points[2:], key=lambda p: float(p[0]))
    return np.array([top[0], top[1], bottom[1], bottom[0]], np.float32)


def angled_region(image, segmentation, quad):
    """Rectify a trained slanted line, retaining nearby unsupported end strokes."""
    width = np.linalg.norm(quad[1] - quad[0])
    height = np.linalg.norm(quad[3] - quad[0])
    if height < width * 3 or quad[3, 1] <= quad[0, 1]:
        return None
    slope = float((quad[3, 0] - quad[0, 0]) / (quad[3, 1] - quad[0, 1]))
    if not .04 < abs(slope) < .3:
        return None
    x, y = quad[0]
    transform = np.array([[1, -slope, -x + slope * y + 8], [0, 1, -y + width]], np.float32)
    size = (int(round(width)) + 16, int(round(height + 2 * width)))
    source = cv2.warpAffine(image, transform, size)
    gray = cv2.cvtColor(source, cv2.COLOR_BGR2GRAY)
    if not 80 <= np.median(gray) < 220:
        return None
    white = gray >= 230
    supported = white & (cv2.warpAffine(segmentation, transform, size) > .5)
    supported[:, :8] = False
    supported[:, -8:] = False
    ys, _ = np.nonzero(supported)
    if not len(ys):
        return None
    top, bottom = int(ys.min()), int(ys.max()) + 1
    _, labels, stats, _ = cv2.connectedComponentsWithStats(np.uint8(white))
    for side in ("above", "below"):
        options = []
        for label, (cx, cy, cw, ch, pixels) in enumerate(stats[1:], 1):
            if pixels < 3 or cx < 8 or cx + cw > size[0] - 8 or ch > width:
                continue
            if supported[labels == label].any():
                continue
            gap = int(top - cy - ch if side == "above" else cy - bottom)
            if 0 <= gap <= width:
                options.append((gap, int(cy), int(cy + ch)))
        if options:
            _, first, last = min(options)
            if side == "above": top = min(top, first)
            else: bottom = max(bottom, last)
    start, stop = max(0, top - 8), min(size[1], bottom + 8)
    context = gray[start:min(stop, start + 8)]
    rule = np.flatnonzero(context.max(axis=1) < 100)
    if len(rule) >= 2:
        start += int(rule[np.argmin(context[rule].mean(axis=1))]) + 1
    transform[1, 2] -= start
    size = (size[0], stop - start)
    inverse = cv2.invertAffineTransform(transform)
    corners = cv2.transform(np.array([[[8, 0], [size[0]-8, 0],
                                      [size[0]-8, size[1]], [8, size[1]]]], np.float32), inverse)[0]
    low = np.maximum(0, np.floor(corners.min(axis=0))).astype(int)
    high = np.minimum([image.shape[1], image.shape[0]], np.ceil(corners.max(axis=0))).astype(int)
    return dict(x=int(low[0]), y=int(low[1]), width=int(high[0]-low[0]), height=int(high[1]-low[1]),
                vertical=True, sourceQuad=corners.tolist(), recognitionAffine=transform.tolist(), recognitionSize=list(size))


def is_heading_row(crop):
    """Whether a weak detector proposal is a heading: three or more dark marks of one size in one straight, even row on plain
    light paper, and hardly anything else."""
    gray = crop.min(axis=2)
    # Not the small lines of a web page: a date, a browser tab.
    if min(gray.shape) < 48 or np.median(gray) < 232 or np.mean((gray > 128) & (gray < 232)) > .25:
        return False
    # The strokes of one glyph stand closer than the glyphs of a row.
    ink = np.uint8(gray <= 128)
    size = max(3, gray.shape[0]//8) | 1
    _, _, stats, centers = cv2.connectedComponentsWithStats(cv2.morphologyEx(
        cv2.copyMakeBorder(ink, size, size, size, size, cv2.BORDER_CONSTANT), cv2.MORPH_CLOSE, np.ones((size, size), np.uint8)))
    large = [index for index in range(1, len(stats)) if stats[index, 3] >= .4*gray.shape[0]]
    if len(large) < 3:
        return False
    boxes, middle = stats[large], centers[large]
    sizes = boxes[:, 2:4].max(axis=1)
    order = np.argsort(middle[:, 0])
    pitch = np.diff(middle[order, 0])
    slope, base = np.polyfit(middle[:, 0], middle[:, 1], 1)
    inked = sum(np.count_nonzero(ink[max(0, y-size):max(0, y-size+h), max(0, x-size):max(0, x-size+w)]) for x, y, w, h, _ in boxes)
    return bool(sizes.max() <= 1.6*sizes.min() and pitch.max() <= 1.4*pitch.min() and abs(slope) < .2
                and np.abs(middle[:, 1]-slope*middle[:, 0]-base).max() <= .15*sizes.max()
                and pitch.max() <= 2.5*sizes.max() and inked >= .85*np.count_nonzero(ink))


def is_display_band(crop):
    """Qualify bright display lettering on a continuous red band."""
    height, width = crop.shape[:2]
    if height < 16 or width < max(120, height * 3) or width * height > 250_000:
        return False
    b, g, r = cv2.split(crop.astype(np.int16))
    red = (r > 180) & (g < 130) & (b < 180) & (r > g + 90) & (r > b + 55)
    yellow = (r > 210) & (g > 175) & (b < 140)
    return (red.mean() >= .18 and (red.sum(axis=0) >= height * .08).mean() >= .7
            and yellow.mean() >= .025)


CUDA_DLLS = []


def load_cuda_dlls():
    """True when the CUDA libraries are loaded. Importing torch for them costs about 0.5 GB of RAM (measured)."""
    if sys.platform != "win32":
        import torch
        return torch.cuda.is_available()
    if not CUDA_DLLS:
        from onnx_recognizer import preload_cuda_dlls
        try:
            CUDA_DLLS.append(preload_cuda_dlls(Path(sys.prefix) / "Lib/site-packages/torch/lib"))
        except Exception:
            return False
    return True


def create_session(runtime, model, options, device):
    providers = ["CPUExecutionProvider"]
    if device == "cuda" and "CUDAExecutionProvider" in runtime.get_available_providers():
        if load_cuda_dlls():
            providers.insert(0, ("CUDAExecutionProvider", {"cudnn_conv_algo_search": "HEURISTIC",
                              "gpu_mem_limit": 2147483648, "arena_extend_strategy": "kSameAsRequested"}))
    try:
        return runtime.InferenceSession(model, options, providers=providers)
    except Exception:
        if providers == ["CPUExecutionProvider"]:
            raise
        print("CUDA detector unavailable; continuing with local CPU inference.", file=sys.stderr, flush=True)
        return runtime.InferenceSession(model, options, providers=["CPUExecutionProvider"])


def select_text_boxes(predictions):
    # Keep weak proposals only as evidence for splitting a confident union. A small
    # scroll can change a real bubble's score without changing its visible text.
    confidence = predictions[:, 4] * predictions[:, 5:].max(axis=1)
    candidates, confidence = predictions[confidence > 0.3], confidence[confidence > 0.3]
    boxes = candidates[:, :4].copy()
    boxes[:, :2] -= boxes[:, 2:] / 2
    selected = np.asarray(cv2.dnn.NMSBoxes(boxes.tolist(), confidence.tolist(), 0.3, 0.35)).flatten().tolist()
    recovered, unions = set(), set()

    def contents():
        """Row by proposal, column by selected box: the box has .15 to .65 of the proposal's area and lies in it."""
        x, y, width, height = boxes.T
        area, inner = width * height, np.array(selected, int)
        shared = (np.maximum(0, np.minimum.outer(x + width, (x + width)[inner]) - np.maximum.outer(x, x[inner]))
                  * np.maximum(0, np.minimum.outer(y + height, (y + height)[inner]) - np.maximum.outer(y, y[inner])))
        return ((0.15 * area[:, None] <= area[inner]) & (area[inner] <= 0.65 * area[:, None])
                & (shared >= 0.8 * width[inner] * height[inner]))

    held = contents()
    for parent in selected:
        if confidence[parent] <= 0.4:
            continue
        parent_area = boxes[parent, 2] * boxes[parent, 3]
        children = [selected[n] for n in np.flatnonzero(held[parent]) if selected[n] != parent]
        for offset, first in enumerate(children):
            for second in children[offset + 1:]:
                a, b = boxes[first], boxes[second]
                gap_x = max(a[0] - b[0] - b[2], b[0] - a[0] - a[2], 0)
                gap_y = max(a[1] - b[1] - b[3], b[1] - a[1] - a[3], 0)
                # Separate bubbles have clear space between their text blocks;
                # adjacent columns within one bubble must remain together.
                if ((gap_x >= 0.5 * min(a[2], b[2]) or gap_y >= 0.5 * min(a[3], b[3]))
                        and a[2] * a[3] + b[2] * b[3] >= 0.35 * parent_area):
                    unions.add(parent)
                    recovered.update((first, second))
    # NMS can suppress a trained paragraph in favor of its higher-scoring columns.
    for parent in np.argsort(confidence)[::-1]:
        if parent in selected or confidence[parent] <= .4:
            continue
        children = [i for i in (selected[n] for n in np.flatnonzero(held[parent])) if i not in unions and confidence[i] > .4]
        if len(children) < 2:
            continue
        adjacent = True
        for offset, first in enumerate(children):
            for second in children[offset+1:]:
                a, b = boxes[first], boxes[second]
                gap_x = max(a[0]-b[0]-b[2], b[0]-a[0]-a[2], 0)
                gap_y = max(a[1]-b[1]-b[3], b[1]-a[1]-a[3], 0)
                adjacent &= gap_x < .5 * min(a[2], b[2]) and gap_y < .5 * min(a[3], b[3])
        if adjacent:
            left, top = np.min(boxes[[parent, *children], :2], axis=0)
            right, bottom = np.max(boxes[[parent, *children], :2] + boxes[[parent, *children], 2:], axis=0)
            boxes[parent] = [left, top, right-left, bottom-top]
            unions.update(children)
            selected.append(int(parent))
            held = contents()
    accepted = []
    for index in selected:
        if index in unions or (confidence[index] <= 0.4 and index not in recovered):
            continue
        box = boxes[index]
        area = box[2] * box[3]
        if any(overlap(box, other) / min(area, other[2] * other[3]) > 0.8 for other in accepted):
            continue
        accepted.append(box)
    return accepted


def overlap(a, b):
    return max(0, min(a[0]+a[2], b[0]+b[2])-max(a[0], b[0])) * max(0, min(a[1]+a[3], b[1]+b[3])-max(a[1], b[1]))


def _chart_rules(ink, scale):
    horizontal = cv2.morphologyEx(
        ink, cv2.MORPH_OPEN,
        cv2.getStructuringElement(cv2.MORPH_RECT, (max(18, round(24 * scale)), 1)),
    )
    vertical = cv2.morphologyEx(
        ink, cv2.MORPH_OPEN,
        cv2.getStructuringElement(cv2.MORPH_RECT, (1, max(10, round(12 * scale)))),
    )
    return horizontal, vertical


def _chart_mask_boxes(mask, left=0, top=0):
    _, _, stats, _ = cv2.connectedComponentsWithStats(mask)
    return [(left + int(x), top + int(y), int(width), int(height), int(pixels))
            for x, y, width, height, pixels in stats[1:]]


def _chart_text_boxes(ink, rules, scale):
    text = ink & ~cv2.dilate(rules, cv2.getStructuringElement(cv2.MORPH_RECT, (3, 3)))
    joined = cv2.dilate(text, cv2.getStructuringElement(
        cv2.MORPH_RECT, (max(3, round(7 * scale)), max(5, round(11 * scale)))))
    _, _, stats, _ = cv2.connectedComponentsWithStats(joined)
    output = []
    for x, y, width, height, _ in stats[1:]:
        pixels = cv2.countNonZero(text[y:y + height, x:x + width])
        if (pixels >= max(60, round(300 * scale * scale)) and pixels >= .07 * width * height
                and max(12, round(25 * scale)) <= width <= max(50, round(110 * scale))
                and max(25, round(50 * scale)) <= height <= max(150, round(320 * scale))
                and height >= 1.15 * width):
            output.append((int(x), int(y), int(width), int(height), int(pixels)))
    return output


def _chart_connector_bars(box, verticals, horizontals, scale):
    x, y, width, _, _ = box
    near = max(5, round(12 * scale))
    output = []
    for vx, vy, vwidth, vheight, _ in verticals:
        bottom = vy + vheight
        # A stem between columns must not attach to both through the proximity tolerance.
        if (vheight < max(10, round(14 * scale)) or vheight > max(150, round(300 * scale))
                or vheight < 2 * vwidth or not x <= vx + vwidth / 2 <= x + width
                or not y - max(8, round(16 * scale)) <= bottom <= y + max(2, round(4 * scale))):
            continue
        for index, (hx, hy, hwidth, hheight, _) in enumerate(horizontals):
            if (hwidth >= max(30, round(40 * scale)) and vheight >= 4 * hheight and hwidth >= 5 * hheight
                    and hx - near <= vx + vwidth / 2 <= hx + hwidth + near
                    and hy + hheight <= y - max(2, round(4 * scale))
                    and abs(hy + hheight / 2 - vy) <= near):
                output.append(index)
    return output


def _chart_has_stem(box, verticals, scale):
    x, y, width, _, _ = box
    near = max(5, round(12 * scale))
    return any(
        max(10, round(14 * scale)) <= height <= max(150, round(300 * scale))
        and height >= 2 * vwidth and vx + vwidth >= x - near and vx <= x + width + near
        and y - max(8, round(16 * scale)) <= vy + height <= y + max(2, round(4 * scale))
        for vx, vy, vwidth, height, _ in verticals
    )


def _expand_chart_label(box, ink, verticals, horizontals, scale):
    """Recover glyph strokes removed by rule detection without swallowing the connector."""
    x, y, width, height, pixels = box
    original_top, original_bottom = y, y + height
    pad = max(2, round(4 * scale))
    horizontal_reach = max(12, round(20 * scale))
    window_left = max(0, x - horizontal_reach)
    window_right = min(ink.shape[1], x + width + horizontal_reach)
    window_top = max(0, y - 2 * width)
    window_bottom = min(ink.shape[0], y + height + max(width, round(40 * scale)))
    evidence = ink[window_top:window_bottom, window_left:window_right].copy()
    # Remove only connector segments ending at this label. Keeping all other ink
    # retains long Japanese strokes that the morphology rule masks also contain.
    for vx, vy, vwidth, vheight, _ in verticals:
        bottom = vy + vheight
        connector = (vheight >= max(30, round(40 * scale)) and vwidth <= max(3, round(6 * scale)))
        parent_stem = y - max(8, round(16 * scale)) <= bottom <= y + max(2, round(4 * scale))
        if (vheight >= 2 * vwidth and (connector or parent_stem)
                and vx + vwidth >= x - pad and vx <= x + width + pad):
            left = max(0, vx - window_left - 1)
            right = min(evidence.shape[1], vx + vwidth - window_left + 1)
            top = max(0, vy - window_top - 1)
            end = min(evidence.shape[0], bottom - window_top + 1)
            evidence[top:end, left:right] = 0
    for hx, hy, hwidth, hheight, _ in horizontals:
        if (hx + hwidth >= x - pad and hx <= x + width + pad
                and window_top <= hy and hy + hheight <= y):
            left = max(0, hx - window_left - 1)
            right = min(evidence.shape[1], hx + hwidth - window_left + 1)
            top = max(0, hy - window_top - 1)
            end = min(evidence.shape[0], hy + hheight - window_top + 1)
            evidence[top:end, left:right] = 0
    columns = np.flatnonzero(np.count_nonzero(evidence, axis=0) >= 2)
    label_left, label_right = x, x + width
    if len(columns):
        starts = np.r_[0, np.flatnonzero(np.diff(columns) > max(6, round(10 * scale))) + 1]
        ends = np.r_[starts[1:] - 1, len(columns) - 1]
        groups = [(window_left + int(columns[start]), window_left + int(columns[end]) + 1)
                  for start, end in zip(starts, ends)]
        gap = max(4, round(6 * scale))
        selected = [(left, right) for left, right in groups
                    if right >= x + width - gap and left <= x + width + gap]
        if selected:
            label_right = min(window_right, max(x + width, max(right for _, right in selected)))
    ordinal_left = max(x, x + width - max(12, round(20 * scale)))
    ordinal = evidence[:, ordinal_left - window_left:label_right - window_left]
    if ordinal.size:
        extra = ordinal
        rows = np.flatnonzero(np.count_nonzero(extra, axis=1) >= max(3, round(4 * scale)))
        if len(rows):
            starts = np.r_[0, np.flatnonzero(np.diff(rows) > max(6, round(10 * scale))) + 1]
            ends = np.r_[starts[1:] - 1, len(rows) - 1]
            groups = [(window_top + int(rows[start]), window_top + int(rows[end]) + 1)
                      for start, end in zip(starts, ends)]
            selected = [(top, bottom) for top, bottom in groups
                        if bottom >= original_top and top <= original_bottom]
            if selected:
                y = min(original_top, max(original_top - width, min(top for top, _ in selected)))
                height = max(original_bottom, min(original_bottom + width,
                                                   max(bottom for _, bottom in selected))) - y
    left, right = max(0, label_left - pad), min(ink.shape[1], label_right + pad)
    return (left, max(0, y - pad), right - left,
            min(ink.shape[0], y + height + pad) - max(0, y - pad), pixels)


def split_chart_regions(image, regions):
    """Replace a detector union only when its text hangs from a shared chart bar."""
    # ponytail: this deliberately recognizes only thin ruled, vertical-text family
    # charts. General diagrams belong in a detector model, not more page heuristics.
    if not regions:
        return regions
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    _, ink = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY_INV | cv2.THRESH_OTSU)
    frame_scale = min(image.shape[1] / 3840, image.shape[0] / 2088)
    seeds = []
    for index, region in enumerate(regions):
        x, y, width, height = (region[key] for key in ("x", "y", "width", "height"))
        local = ink[y:y + height, x:x + width]
        best = None
        try_larger_scale = False
        # The desktop frame can stay fixed while the reader enlarges page content.
        # A single bounded larger scale covers that case without fragmenting normal
        # text into extra labels at progressively smaller morphology kernels.
        for scale_index, scale in enumerate((frame_scale, frame_scale * 1.25)):
            if scale_index and not try_larger_scale:
                break
            local_h, local_v = _chart_rules(local, scale)
            boxes = _chart_text_boxes(local, local_h | local_v, scale)
            if len(boxes) < 3:
                continue
            pad_x, pad_y = max(width, round(250 * scale)), max(height * 2, round(350 * scale))
            left, top = max(0, x - pad_x), max(0, y - pad_y)
            right = min(image.shape[1], x + width + pad_x)
            bottom = min(image.shape[0], y + height + round(100 * scale))
            context = ink[top:bottom, left:right]
            context_h, context_v = _chart_rules(context, scale)
            horizontals = _chart_mask_boxes(context_h, left, top)
            verticals = _chart_mask_boxes(context_v, left, top)
            global_boxes = [(x + bx, y + by, bw, bh, count) for bx, by, bw, bh, count in boxes]
            connected = [(box, _chart_connector_bars(box, verticals, horizontals, scale))
                         for box in global_boxes]
            if scale_index == 0:
                try_larger_scale = any(bars for _, bars in connected)
            common = {bar for _, bars in connected for bar in bars
                      if sum(bar in other for _, other in connected) >= 2}
            attached = [box for box, bars in connected if common.intersection(bars)]
            if len(attached) >= 2 and (best is None or len(attached) > len(best[0])):
                context_boxes = [(left + bx, top + by, bw, bh, count)
                                 for bx, by, bw, bh, count in _chart_text_boxes(
                                     context, context_h | context_v, scale)]
                best = (attached, context_boxes, verticals, horizontals, scale, global_boxes)
        if best is not None:
            seeds.append((index, region, *best))
    if not seeds:
        return regions

    seed_indexes = {seed[0] for seed in seeds}
    replacements = {}
    for index, region, attached, context_boxes, verticals, horizontals, scale, seed_boxes in seeds:
        labels = list(attached)
        if len(attached) <= 3:
            labels.extend(box for box in context_boxes if _chart_has_stem(box, verticals, scale))
        else:
            # A label hanging straight from the one above it has no shared bar; keep the region's own stemmed text.
            labels.extend(box for box in seed_boxes if _chart_has_stem(box, verticals, scale))
        labels.sort(key=lambda item: (item[1], item[0]))
        unique = []
        for box in labels:
            if not any(abs(box[0] - other[0]) <= 3 and abs(box[1] - other[1]) <= 3 for other in unique):
                unique.append(box)
        merged = []
        for box in unique:
            bx, by, bw, bh, count = box
            for offset, other in enumerate(merged):
                ox, oy, ow, oh, old_count = other
                horizontal_overlap = max(0, min(bx + bw, ox + ow) - max(bx, ox))
                vertical_gap = max(by - (oy + oh), oy - (by + bh), 0)
                if horizontal_overlap >= .5 * min(bw, ow) and vertical_gap <= max(3, round(8 * scale)):
                    left, top = min(bx, ox), min(by, oy)
                    right, bottom = max(bx + bw, ox + ow), max(by + bh, oy + oh)
                    merged[offset] = (left, top, right - left, bottom - top, count + old_count)
                    break
            else:
                merged.append(box)
        accepted = []
        for box in merged:
            area = box[2] * box[3]
            hits = [other_index for other_index, other in enumerate(regions)
                    if overlap(box, (other["x"], other["y"], other["width"], other["height"])) > .2 * area]
            if not hits or all(hit in seed_indexes for hit in hits):
                accepted.append(_expand_chart_label(box, ink, verticals, horizontals, scale))
        recovered = [
            {"x": bx, "y": by, "width": bw, "height": bh, "vertical": True, **strip_origin(region)}
            for bx, by, bw, bh, _ in sorted(accepted, key=lambda item: (item[1], item[0]))
        ]
        # Stepped narration boxes can pass as chart bars and attach only some columns; a split that leaves a column of
        # the region's own text outside every label would erase that text unread, so keep the region instead.
        covered = all(sum(overlap(box, (label["x"], label["y"], label["width"], label["height"])) for label in recovered)
                      >= .5 * box[2] * box[3] for box in seed_boxes)
        if len(recovered) >= 2 and covered:
            replacements[index] = recovered

    output = []
    for index, region in enumerate(regions):
        output.extend(replacements.get(index, [region]))
    return output


def decode_request_image(request):
    """Accept the current named BGRA mapping and legacy PNG protocol."""
    if "mapping" not in request:
        if not isinstance(request.get("image"), str):
            raise ValueError("Expected an object containing a mapped BGRA frame or base64 PNG image.")
        image = cv2.imdecode(np.frombuffer(base64.b64decode(request["image"], validate=True), dtype=np.uint8),
                             cv2.IMREAD_COLOR)
        if image is None:
            raise ValueError("Could not decode image.")
        return image

    if "image" in request or not isinstance(request["mapping"], dict):
        raise ValueError("Expected exactly one mapped BGRA frame or base64 PNG image.")
    frame = request["mapping"]
    name = frame.get("name")
    width, height, stride, length = (frame.get(key) for key in ("width", "height", "stride", "length"))
    if (not isinstance(name, str) or MAPPING_NAME.fullmatch(name) is None
            or frame.get("pixelFormat") != "bgra32"
            or any(type(value) is not int for value in (width, height, stride, length))
            or width < 4 or height < 4 or width > 20000 or height > 20000
            or width * height > 100_000_000 or stride != width * 4 or length != stride * height):
        raise ValueError("Invalid mapped BGRA frame.")
    with mmap.mmap(-1, length, tagname=name, access=mmap.ACCESS_READ) as mapped:
        bgra = np.ndarray((height, width, 4), dtype=np.uint8, buffer=mapped, strides=(stride, 4, 1))
        return cv2.cvtColor(bgra, cv2.COLOR_BGRA2BGR)


def reconcile_known_regions(regions, known, width, height, strip_scope=None, chrome_bands=None, verified_titles=()):
    """Reuse only an unambiguous detector match inside its pixel-validated OCR footprint."""
    if known is None:
        known = []
    if not isinstance(known, list) or len(known) > 4096:
        raise ValueError("Known OCR regions must be an array with at most 4096 items.")
    validated = []
    for item in known:
        if not isinstance(item, dict) or any(type(item.get(key)) is not int for key in ("x", "y", "width", "height")):
            raise ValueError("Known OCR region coordinates must be integers.")
        x, y, box_width, box_height = (item[key] for key in ("x", "y", "width", "height"))
        text = item.get("text")
        if (box_width <= 0 or box_height <= 0 or x < 0 or y < 0
                or x + box_width > width or y + box_height > height):
            raise ValueError("Known OCR region is outside the image.")
        if not isinstance(text, str) or not text.strip() or len(text) > 4096:
            raise ValueError("Known OCR region text must be a nonempty string of at most 4096 characters.")
        passage_metadata(item)
        cleaning_reference(item)
        title_metadata(item)
        accent_lines(item)
        if type(item.get('stripOnly', False)) is not bool:
            raise ValueError('Invalid strip detection provenance.')
        # Re-read cached decisions made by the old score/overlap title heuristic.
        if item.get('titleSubstitution') is not None and id(item) not in verified_titles:
            continue
        core = (x, y, box_width, box_height)
        guard = (max(0, x - 8), max(0, y - 8),
                 min(width, x + box_width + 8) - max(0, x - 8),
                 min(height, y + box_height + 8) - max(0, y - 8))
        if (strip_scope is not None or not item.get('stripOnly', False)
                or outside_chrome(core, chrome_bands, height)):
            validated.append((core, guard, item))

    if strip_scope is not None:
        passages = {item.get('passageId') for core, _, item in validated
                    if item.get('passageId') is not None and inside_scope(core, strip_scope)}
        passages.update(region['passageId'] for region in regions
                        if region.get('passageId') is not None
                        and inside_scope([region[key] for key in ('x', 'y', 'width', 'height')], strip_scope))
        validated = [(core, guard, item) for core, guard, item in validated
                     if not item.get('stripOnly', False) or inside_scope(core, strip_scope)
                     or item.get('passageId') in passages]

    boxes = [(region["x"], region["y"], region["width"], region["height"]) for region in regions]
    known_hits = [[index for index, box in enumerate(boxes) if overlap(core, box) > 0]
                  for core, _, _ in validated]
    detector_hits = [[index for index, (core, _, _) in enumerate(validated) if overlap(core, box) > 0]
                     for box in boxes]
    claimed = {}
    missed = []
    for (_, guard, item), hits in zip(validated, known_hits):
        if not hits:
            missed.append(item)
            continue
        if len(hits) != 1:
            continue
        detector_index = hits[0]
        box = boxes[detector_index]
        if (not regions[detector_index].get('_ownershipReconciled')
                and len(detector_hits[detector_index]) == 1 and (guard[0] <= box[0] and guard[1] <= box[1]
                and box[0] + box[2] <= guard[0] + guard[2]
                and box[1] + box[3] <= guard[1] + guard[3])):
            claimed[detector_index] = item

    output = []
    for index, region in enumerate(regions):
        if index in claimed:
            item = claimed[index]
            output.append(contain_lettering({**region, "x": item["x"], "y": item["y"], "width": item["width"],
                           "height": item["height"], "text": item["text"],
                           **cleaning_reference(item), **title_metadata(item), **accent_lines(item),
                           **(passage_metadata(item) if all(region.get(key) == item.get(key) for key in
                               ("passageOrder", "passageCount", "membershipEvidence", "membershipConfidence", "sourceAssociationId"))
                              else passage_metadata(region)),
                           # Ids are frame coordinates: a scrolled cache id would orphan this frame's partners.
                           **({"passageId": region["passageId"]} if region.get("passageId") else {})}))
        else:
            output.append(region)
    output.extend({"x": item["x"], "y": item["y"], "width": item["width"],
                   "height": item["height"], "text": item["text"], **passage_metadata(item),
                   **cleaning_reference(item), **title_metadata(item), **accent_lines(item), **strip_origin(item)} for item in missed)
    return output, len(claimed) + len(missed)


def title_metadata(item):
    result = {}
    unreadable = item.get('titleUnreadable', False)
    if type(unreadable) is not bool:
        raise ValueError('Invalid unreadable title flag.')
    if unreadable:
        result['titleUnreadable'] = True
    score = item.get('recognitionScore')
    if score is not None:
        if type(score) not in (float, int) or not np.isfinite(score):
            raise ValueError('Invalid title recognition score.')
        result['recognitionScore'] = score
    sub = item.get('titleSubstitution')
    if sub is not None:
        if (not isinstance(sub, dict) or not isinstance(sub.get('from'), str)
                or not 2 <= len(sub['from']) <= 24 or sub.get('to') != item.get('text')
                or not isinstance(sub.get('source'), str) or not 1 <= len(sub['source']) <= 128
                or any(type(sub.get(key)) not in (int, float) or not np.isfinite(sub[key])
                       for key in ('score', 'beamScore')) or unreadable):
            raise ValueError('Invalid title substitution.')
        result['titleSubstitution'] = sub
    return result


def accent_lines(item):
    lines = item.get('accentLines')
    if lines is None:
        return {}
    if (not isinstance(lines, list) or not 1 <= len(lines) <= 16
            or any(not isinstance(line, dict) or not isinstance(line.get('text'), str)
                   or not line['text'] or not isinstance(line.get('vertical'), bool)
                   or not isinstance(line.get('bounds'), list) or len(line['bounds']) != 4
                   or any(type(value) is not int for value in line['bounds']) for line in lines)):
        raise ValueError('Invalid accent lines.')
    for line in lines:
        x, y, width, height = line['bounds']
        if min(x, y) < 0 or min(width, height) <= 0 or x + width > item['width'] or y + height > item['height']:
            raise ValueError('Accent line outside region.')
    if ''.join(line['text'] for line in lines) != item.get('text'):
        raise ValueError('Accent lines do not match recognized text.')
    return {'accentLines': lines}


def cleaning_reference(item):
    reference = item.get('cleaningMaskRef')
    if reference is None:
        return {}
    if not isinstance(reference, str) or re.fullmatch(r'[0-9a-f]{64}', reference) is None:
        raise ValueError('Invalid cleaning mask reference.')
    return {'cleaningMaskRef': reference}


def protected_regions(value, width, height):
    if value is None:
        return ()
    if not isinstance(value, list) or len(value) > 4096:
        raise ValueError('Protected regions must be an array with at most 4096 items.')
    output = []
    for box in value:
        if (not isinstance(box, list) or len(box) != 4 or any(type(n) is not int for n in box)
                or min(box[:2]) < 0 or min(box[2:]) <= 0
                or box[0] + box[2] > width or box[1] + box[3] > height):
            raise ValueError('Protected region is outside the image.')
        output.append(tuple(box))
    return tuple(output)


def passage_metadata(item):
    passage = item.get('passageId')
    order, count = item.get('passageOrder', 0), item.get('passageCount', 1)
    if (type(order) is not int or type(count) is not int or not 1 <= count <= 16
            or not 0 <= order < count or (passage is None and (order != 0 or count != 1))
            or (passage is not None and (not isinstance(passage, str) or not passage.strip() or len(passage) > 128))):
        raise ValueError('Invalid passage membership.')
    output = {} if passage is None else dict(passageId=passage, passageOrder=order, passageCount=count)
    for key, allowed in [('textCompleteness', ('Unknown', 'Complete', 'Incomplete')),
                         ('containerCompleteness', ('Unknown', 'Complete', 'Incomplete')),
                         ('membershipEvidence', ('Unknown', 'IndependentDetection', 'ObservedContainerConnection', 'SourceAnnotation', 'NativeParagraph', 'SharedLettering')),
                         ('membershipConfidence', ('Unknown', 'Confirmed'))]:
        value = item.get(key, 'Unknown')
        if value not in allowed:
            raise ValueError('Invalid passage source evidence.')
        if key in item:
            output[key] = value
    association = item.get('sourceAssociationId')
    if association is not None:
        if not isinstance(association, str) or not association.strip() or len(association) > 128:
            raise ValueError('Invalid source association.')
        output['sourceAssociationId'] = association
    bounds = item.get('sourceEvidenceBounds')
    if bounds is not None:
        if (not isinstance(bounds, list) or len(bounds) != 4 or any(type(v) is not int for v in bounds)
                or min(bounds[:2]) < 0 or min(bounds[2:]) <= 0 or bounds[2]*bounds[3] > 2_000_000):
            raise ValueError('Invalid source evidence bounds.')
        if all(key in item for key in ('x', 'y', 'width', 'height')):
            x, y, width, height = (item[key] for key in ('x', 'y', 'width', 'height'))
            if not (bounds[0] <= x and bounds[1] <= y and x+width <= bounds[0]+bounds[2] and y+height <= bounds[1]+bounds[3]):
                raise ValueError('Source evidence does not contain its lettering.')
        output['sourceEvidenceBounds'] = bounds
    return output


def validate_passages(regions):
    groups = {}
    for region in regions:
        passage_metadata(region)
        if region.get('passageId') is not None:
            groups.setdefault(region['passageId'], []).append(region)
    for members in groups.values():
        counts = {member.get('passageCount', 1) for member in members}
        orders = [member.get('passageOrder', 0) for member in members]
        if len(counts) != 1 or len(set(orders)) != len(orders) or len(members) > next(iter(counts)):
            raise ValueError('Inconsistent passage membership.')


def contain_lettering(region):
    """A known box may sit up to its guard outside the detector's evidence; the evidence must still contain it."""
    bounds = region.get('sourceEvidenceBounds')
    if bounds is None:
        return region
    x, y, w, h = (region[key] for key in ('x', 'y', 'width', 'height'))
    left, top = min(bounds[0], x), min(bounds[1], y)
    right, bottom = max(bounds[0] + bounds[2], x + w), max(bounds[1] + bounds[3], y + h)
    if (right - left) * (bottom - top) > 2_000_000:
        return {**region, 'sourceEvidenceBounds': [x, y, w, h]}
    return {**region, 'sourceEvidenceBounds': [left, top, right - left, bottom - top]}


def reconcile_lettering_owners(image, regions):
    """Resolve duplicate views of a closed passage before any region identity is published."""
    keys = ('x', 'y', 'width', 'height')
    groups = {}
    for index, region in enumerate(regions):
        bounds = region.get('sourceEvidenceBounds')
        if bounds is not None:
            groups.setdefault(tuple(bounds), []).append(index)
    output = list(regions)
    removed = set()
    for bounds, indices in groups.items():
        members = [i for i in indices if regions[i].get('passageId')
                   and regions[i].get('membershipConfidence') == 'Confirmed'
                   and regions[i].get('containerCompleteness') == 'Complete']
        if not members or len(indices) < 2:
            continue
        x, y, w, h = bounds
        left, top = max(0, x-4), max(0, y-4)
        right, bottom = min(image.shape[1], x+w+4), min(image.shape[0], y+h+4)
        if (right-left)*(bottom-top) > 2_000_000:
            continue
        gray = image[top:bottom, left:right].min(axis=2)
        paper = cv2.morphologyEx(np.uint8(gray >= 232), cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
        _, labels, stats, _ = cv2.connectedComponentsWithStats(paper)
        # Equal evidence bounds only nominate a candidate; re-observe the actual closed paper.
        matches = [label for label, (px, py, pw, ph, _) in enumerate(stats[1:], 1)
                   if (left+px, top+py, pw, ph) == bounds
                   and px > 0 and py > 0 and px+pw < right-left and py+ph < bottom-top]
        if len(matches) != 1:
            continue
        inside = np.uint8(labels == matches[0])
        contours, _ = cv2.findContours(inside, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        cv2.drawContours(inside, contours, -1, 1, cv2.FILLED)
        _, glyphs, components, _ = cv2.connectedComponentsWithStats(np.uint8(gray < 220))
        outside = np.bincount(glyphs[inside == 0], minlength=len(components))
        eligible = set(np.flatnonzero(outside == 0)) - {0}
        owned = {}
        for index in indices:
            bx, by, bw, bh = (regions[index][key] for key in keys)
            owned[index] = set(np.unique(glyphs[max(0, by-top):by+bh-top, max(0, bx-left):bx+bw-left])) - {0}
        if any(not ids <= eligible for ids in owned.values()):
            continue
        # A detector envelope can include the frame and therefore have different paper evidence.
        # Remove it only when its complete interior ink is already owned by one disjoint passage.
        if (len(members) >= 2 and len({regions[i]['passageId'] for i in members}) == 1
                and all(owned[a].isdisjoint(owned[b]) for n, a in enumerate(members) for b in members[n+1:])):
            lettering = set().union(*(owned[i] for i in members))
            frame = {i for i, (cx, cy, cw, ch, _) in enumerate(components)
                     if i and cx < x-left and cy < y-top
                     and cx+cw > x+w-left and cy+ch > y+h-top}
            for index, region in enumerate(regions):
                if index in indices or index in removed or region.get('passageId'):
                    continue
                bx, by, bw, bh = (region[key] for key in keys)
                if not (x <= bx and y <= by and bx+bw <= x+w and by+bh <= y+h):
                    continue
                if not all(bx <= regions[i]['x'] and by <= regions[i]['y']
                           and bx+bw >= regions[i]['x']+regions[i]['width']
                           and by+bh >= regions[i]['y']+regions[i]['height'] for i in members):
                    continue
                ids = set(np.unique(glyphs[by-top:by+bh-top, bx-left:bx+bw-left])) - {0}
                if len(lettering) >= 2 and ids & eligible == lettering and ids - eligible <= frame:
                    removed.add(index)
        survivors = []
        transfers = {}
        for index in members + [i for i in indices if i not in members]:
            shared = [i for i in survivors if len(owned[i] & owned[index]) >= 2
                      and (owned[i] <= owned[index] or owned[index] <= owned[i])
                      and (not regions[index].get('passageId')
                           or regions[index].get('passageOrder') == regions[i].get('passageOrder'))]
            if len(shared) == 1:
                transfers[index] = shared[0]
            else:
                survivors.append(index)
        if not transfers:
            continue
        # Do not partially remove another passage: every member must have a proven counterpart.
        donor_passages = {regions[i].get('passageId') for i in transfers} - {None}
        if any(any(i not in transfers for i in indices if regions[i].get('passageId') == passage)
               and any(regions[i].get('passageId') != passage for i in survivors)
               for passage in donor_passages):
            continue
        assignments = {i: set(owned[i]) for i in survivors}
        if any(assignments[a] & assignments[b] for n, a in enumerate(survivors) for b in survivors[n+1:]):
            continue
        for donor, target in transfers.items():
            assignments[target].update(owned[donor])
        if any(assignments[a] & assignments[b] for n, a in enumerate(survivors) for b in survivors[n+1:]):
            continue
        # Recover detached terminal strokes only along an already owned line, within half a glyph cell.
        claimed = set().union(*assignments.values())
        seeds_by_owner = {i: set(seeds) for i, seeds in assignments.items()}
        scale = float(np.median([max(components[c][2:4]) for c in claimed])) if claimed else 0
        for component in eligible:
            if component in claimed:
                continue
            cx, cy, cw, ch, area = components[component]
            if (area < 4 or max(cw, ch) > scale/2 or min(cw, ch) < .75*max(cw, ch)
                    or area < .65*cw*ch):
                continue
            neighbors = set()
            for owner, seeds in assignments.items():
                aligned_gaps = []
                for seed in seeds_by_owner[owner]:
                    sx, sy, sw, sh, _ = components[seed]
                    aligned = max(cx, sx) < min(cx+cw, sx+sw)
                    gap = max(cy-(sy+sh), sy-(cy+ch), 0)
                    if aligned:
                        aligned_gaps.append(gap)
                if (len(aligned_gaps) >= 2 and min(aligned_gaps) <= scale/2
                        and sorted(aligned_gaps)[1] <= 2*scale):
                    neighbors.add(owner)
            if len(neighbors) == 1:
                assignments[next(iter(neighbors))].add(component)
        changed = {target for target in transfers.values()}
        for index in changed:
            boxes = components[list(assignments[index]), :4]
            x0, y0 = boxes[:, :2].min(axis=0)
            x1, y1 = (boxes[:, :2]+boxes[:, 2:]).max(axis=0)
            region = {key: value for key, value in regions[index].items()
                      if key not in ('text', 'accentLines', 'ownership', 'cleaningMaskRef')}
            output[index] = contain_lettering(dict(region, x=int(left+x0), y=int(top+y0),
                width=int(x1-x0), height=int(y1-y0), _ownershipReconciled=True))
        removed.update(transfers)
    return [region for index, region in enumerate(output) if index not in removed]


def part_shared_bands(image, regions):
    """Two boxes never share a line. A box whose edge cuts lettering that another box holds ends where that box
    begins, when that box begins on a clear band of the first."""
    keys = ('x', 'y', 'width', 'height')
    output = [dict(region) for region in regions]

    def flat(pixels):
        # One colour within the eraser's 8-level paper tolerance, whatever the colour.
        return pixels.shape[0] == 0 or int((pixels.max(axis=0).astype(int) - pixels.min(axis=0)).max()) <= 16

    def end(a, b, axis, forward):
        """Where `a` ends along `axis` because `b` holds the lettering beyond (forward: past a's far edge), or None."""
        along, across = (1, 0) if axis == 0 else (0, 1)
        a0, a1, b0, b1 = a[along], a[along]+a[along+2], b[along], b[along]+b[along+2]
        c0, c1 = a[across], a[across]+a[across+2]
        s0, s1 = max(c0, b[across]), min(c1, b[across]+b[across+2])
        if s1 <= s0 or min(a1, b1) <= max(a0, b0) or not (b0 > a0 and b1 > a1 if forward else b0 < a0 and b1 < a1):
            return None
        plane = image if axis == 0 else image.transpose(1, 0, 2)
        start, edge, step = (b0, a1-1, 1) if forward else (b1-1, a0, -1)
        # A detector box may begin on the blended edge line of its glyphs: the clear line is there or two lines before.
        clear = next((t for t in (start, start-step, start-2*step) if a0 <= t < a1 and flat(plane[t, s0:s1])), None)
        if (clear is None or not 0 <= edge+step < plane.shape[0]
                or flat(plane[edge, s0:s1]) or flat(plane[edge+step, s0:s1])):
            return None
        # Beside the shared lines `a` may hold a frame that runs straight through, never lettering of its own.
        beside = np.r_[c0:s0, s1:c1]
        if beside.size and int(np.abs(plane[min(start, edge):max(start, edge)+1][:, beside].astype(int)
                                      - plane[clear, beside].astype(int)).max()) > 16:
            return None
        return b0 if forward else b1

    for a in output:
        for b in output:
            if a is b or a.get('passageId') is not None and a.get('passageId') == b.get('passageId'):
                continue
            for axis, low, size in ((0, 'y', 'height'), (1, 'x', 'width')):
                for forward in (True, False):
                    where = end([a[key] for key in keys], [b[key] for key in keys], axis, forward)
                    if where is None:
                        continue
                    if not forward:
                        a[size] += a[low]-where
                        a[low] = where
                    else:
                        a[size] = where-a[low]
    return output


def annotate_source_evidence(image, regions):
    height, width = image.shape[:2]
    output = []
    for region in regions:
        x, y, w, h = (region[key] for key in ('x', 'y', 'width', 'height'))
        # This is a bounded detection-footprint observation, not an OCR/meaning verdict.
        state = 'Incomplete' if x <= 0 or y <= 0 or x+w >= width or y+h >= height else 'Complete'
        proof = [int(value) for value in region.get('sourceEvidenceBounds', [x, y, w, h])]
        px, py, pw, ph = proof
        x0, y0 = max(0, px-8), max(0, py-8)
        x1, y1 = min(width, px+pw+8), min(height, py+ph+8)
        if x1 <= x0 or y1 <= y0 or (x1-x0)*(y1-y0) > 2_000_000:
            raise ValueError('Source association footprint exceeds its bound.')
        identity = hashlib.sha256(f'{x1-x0}:{y1-y0}:'.encode() + image[y0:y1, x0:x1].tobytes()).hexdigest()
        ambiguous = region.get('passageId') is None and separated_thoughts(image, region)
        annotated = {**region, 'textCompleteness': state,
                     'containerCompleteness': region.get('containerCompleteness', 'Unknown'),
                     'membershipEvidence': region.get('membershipEvidence', 'Unknown' if ambiguous else 'IndependentDetection'),
                     'membershipConfidence': region.get('membershipConfidence', 'Confirmed' if region.get('passageId') is None and not ambiguous else 'Unknown'),
                     'sourceAssociationId': identity, 'sourceEvidenceBounds': proof}
        passage_metadata(annotated)
        output.append(annotated)
    return output


def separated_thoughts(image, region):
    """A recognition cut is only membership evidence when paper wider than 1.5 character cells separates the parts.

    Ordinary character spacing, punctuation and ellipses inside one column also produce clear-row cuts.
    """
    parts = recognition_parts(image, region)
    if len(parts) < 2:
        return False
    if any(bounds is None for _, bounds in parts):
        return True
    x, width = region['x'], region['width']
    gray = cv2.cvtColor(image[:, x:x + width], cv2.COLOR_BGR2GRAY)
    clear = np.all(gray >= 220, axis=1)
    for _, (_, top, _, height) in parts[1:]:
        above, below = top, top
        while above > region['y'] and clear[above - 1]:
            above -= 1
        while below < region['y'] + region['height'] and clear[below]:
            below += 1
        if below - above >= width * 1.5:
            return True
    return False


def request_progress(request):
    progress = request.get("progress", False)
    if type(progress) is not bool:
        raise ValueError("OCR progress must be a boolean.")
    return progress


def request_inpainting(request):
    enabled, only = request.get("inpaint", False), request.get("inpaintOnly", False)
    if type(enabled) is not bool or type(only) is not bool:
        raise ValueError("Inpainting flags must be booleans.")
    if only and (not enabled or request.get("progress", False) is not False or request.get("warm", False) is not False):
        raise ValueError("Inpaint-only requests require inpaint:true without progress or warmup.")
    return enabled, only


def recognition_parts(image, region, all_separators=False):
    if np.prod(region.get("recognitionSize", 0)) > RECOGNITION_TRANSFORM_PIXELS:
        region = {key: value for key, value in region.items()
                  if key not in ("recognitionPerspective", "recognitionAffine")}
    if "recognitionPerspective" in region:
        return [(cv2.warpPerspective(image, np.array(region["recognitionPerspective"], np.float32),
                                    tuple(region["recognitionSize"]), borderValue=(255, 255, 255)), None)]
    if "recognitionAffine" in region:
        crop = cv2.warpAffine(image, np.array(region["recognitionAffine"], np.float32),
                             tuple(region["recognitionSize"]))
        # Recovery qualifies bright lettering; remove its textured background for recognition.
        ink = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) >= 230
        return [(cv2.cvtColor(np.where(ink, 0, 255).astype(np.uint8), cv2.COLOR_GRAY2BGR), None)]
    x, y, width, height = (region[key] for key in ("x", "y", "width", "height"))
    if region.get('foldColumn'):
        crop = image[y:y+height, x:x+width]
        clear = np.flatnonzero(np.all(cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) >= 200, axis=1))
        count = min(12, int(np.ceil(np.sqrt(height / width))))
        if len(clear) and count > 1:
            cuts = [0] + [int(clear[np.argmin(abs(clear - i*height/count))]) for i in range(1, count)] + [height]
            if all(0 < b-a <= height/2 for a, b in zip(cuts, cuts[1:])):
                columns = [crop[a:b] for a, b in zip(cuts, cuts[1:])]
                folded = np.full((max(map(len, columns))+16, (width+8)*count+16, 3), 255, np.uint8)
                for i, column in enumerate(columns):
                    left = 8+(count-i-1)*(width+8)
                    folded[8:8+len(column), left:left+width] = column
                return [(folded, None)]
    cuts = [0, height]
    if height >= width * (1.5 if all_separators else 2) and width >= 12:
        gray = cv2.cvtColor(image[y:y + height, x:x + width], cv2.COLOR_BGR2GRAY)
        clear = np.all(gray >= 220, axis=1)
        starts = np.flatnonzero(clear & ~np.r_[False, clear[:-1]])
        stops = np.flatnonzero(clear & ~np.r_[clear[1:], False]) + 1
        spans = list(zip(starts, stops))
        minimum = max(12, width / 4)

        def between_glyphs(start, stop):
            # Thin strokes around a gap that fit one character cell are one glyph (二, 三), not a seam.
            above = start - (np.flatnonzero(clear[:start])[-1] + 1 if clear[:start].any() else 0)
            below = (stop + np.flatnonzero(clear[stop:])[0] if clear[stop:].any() else height) - stop
            return max(above, below) >= width / 4 or above + (stop - start) + below > width

        gaps = [(stop - start, start, stop) for start, stop in spans
                if stop - start >= minimum and between_glyphs(start, stop)
                and start >= width / 2 and height - stop >= width / 2]
        if not gaps:
            for (start, first_stop), (second_start, stop) in zip(spans, spans[1:]):
                flank = min(first_stop - start, stop - second_start)
                bridge = second_start - first_stop
                short_border = flank >= minimum / 2 and bridge <= flank
                narrow_neck = (flank >= max(12, width / 12) and stop - start >= minimum
                               and bridge <= minimum)
                if (not (short_border or narrow_neck)
                        or start < width / 2 or height - stop < width / 2):
                    continue
                _, _, stats, _ = cv2.connectedComponentsWithStats(
                    np.uint8(gray[first_stop:second_start] < 220))
                # A taller neck needs a narrow edge strip: width/8 with a 6-pixel floor.
                edge_width = flank if short_border else minimum / 2
                if all((sx == 0 or sx + sw == width) and sw <= edge_width
                       for sx, _, sw, _, _ in stats[1:]):
                    gaps.append((stop - start, start, stop))
        if not gaps:
            # Keep established neck cuts; a narrower completely clear gap is a fallback.
            gaps = [(stop - start, start, stop) for start, stop in spans
                    if stop - start >= max(12, width / 5) and between_glyphs(start, stop)
                    and start >= width / 2 and height - stop >= width / 2]
        if gaps:
            for _, start, stop in (sorted(gaps, key=lambda gap: gap[1]) if all_separators else [max(gaps)]):
                cut = int((start + stop) // 2)
                if not clear[cut]:
                    rows = np.flatnonzero(clear[start:stop]) + start
                    cut = int(rows[np.argmin(np.abs(rows - cut))])
                if cut-cuts[-2] >= width/2 and height-cut >= width/2:
                    cuts.insert(-1, cut)
    elif width >= height * 3 and height >= 24:
        # A wide block of horizontal lines (a web title over its small date line): recognize each line on its own, so
        # the small line is not misread at the large line's scale. A cut needs a clear gap of half the shorter line.
        ink_rows = np.any(cv2.cvtColor(image[y:y + height, x:x + width], cv2.COLOR_BGR2GRAY) < 160, axis=1)
        edges = np.flatnonzero(np.diff(np.r_[0, ink_rows.astype(np.int8), 0]))
        lines = list(zip(edges[::2], edges[1::2]))
        for (top, bottom), (next_top, next_bottom) in zip(lines, lines[1:]):
            if next_top - bottom >= max(6, min(bottom - top, next_bottom - next_top) / 2) \
                    and min(bottom - top, next_bottom - next_top) >= 8:
                cuts.insert(-1, int((bottom + next_top) // 2))
    return [(image[max(0, y + start - (8 if start == 0 else 0)):
                  min(image.shape[0], y + stop + (8 if stop == height else 0)),
                  max(0, x - 8):min(image.shape[1], x + width + 8)],
             (x, y + start, width, stop - start))
            for start, stop in zip(cuts, cuts[1:])]


def recognition_crops(image, region):
    return [crop for crop, _ in recognition_parts(image, region)]


def horizontal_lines(image, region):
    """The lines of a horizontal paragraph, upright and in pieces of about ten characters, when its characters would reach
    the 224-pixel encoder below twelve pixels: the reader makes up text there. None to read the box whole."""
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    if width < height or width*height > RECOGNITION_TRANSFORM_PIXELS:
        return None
    crop = image[y:y+height, x:x+width]
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    threshold, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    if np.median(gray) <= threshold:
        return None
    _, marks, stats, _ = cv2.connectedComponentsWithStats(np.uint8(gray <= threshold))
    extents = np.maximum(stats[:, 2], stats[:, 3])
    glyphs = extents <= height/2
    glyphs[0] = False
    # Marks taller than half the box are its lettering, not a drawing, when they hold the ink: a title over its ruby.
    if np.count_nonzero(glyphs) < 8 or stats[glyphs, 4].sum() < .6*stats[1:, 4].sum():
        return None
    order = np.argsort(extents[glyphs])
    areas = stats[glyphs, 4][order]
    cell = float(extents[glyphs][order[np.searchsorted(np.cumsum(areas), areas.sum()/2)]])
    if cell < 8 or 224*cell/(width+16) >= 12:
        return None
    ys, xs = np.nonzero(glyphs[marks])
    # The slope that gathers the ink in the fewest rows; an upright reading wins a near tie.
    slopes = np.tan(np.radians(sorted(np.arange(-10, 10.5, .5), key=abs)))
    best = slope = 0
    for candidate in slopes:
        rows = ys-xs*candidate
        gathered = float(np.sum(np.bincount((rows-rows.min()).astype(int)).astype(float)**2))
        if gathered > best*1.02:
            best, slope = gathered, float(candidate)
    rows = ys-xs*slope
    low = float(rows.min())
    rows = (rows-low).astype(int)
    edges = np.flatnonzero(np.diff(np.r_[0, np.int8(np.bincount(rows) >= 2), 0]))
    bands = [[int(a), int(b)] for a, b in zip(edges[::2], edges[1::2])]
    lines = [band for band in bands if band[1]-band[0] >= .6*cell]
    if not lines or max(b-a for a, b in lines) > 2.2*cell:
        return None
    size = float(np.median([b-a for a, b in lines]))
    # Ruby, and the head of a line that is not quite parallel, belong to the line they touch; smaller lettering farther
    # off (the date under a title) is a line of its own, unless the box cuts it: then it is the neighbour's.
    for a, b in [band for band in bands if band not in lines]:
        line = min(lines, key=lambda line: max(line[0]-b, a-line[1]))
        if max(line[0]-b, a-line[1]) <= size/4:
            line[:] = min(a, line[0]), max(b, line[1])
        elif b-a >= size/4 and not any(
                0 <= y+outside < len(image) and np.any(cv2.cvtColor(image[y+outside:y+outside+1, x:x+width], cv2.COLOR_BGR2GRAY)[
                    0, xs[(rows >= a) & (rows < b) & (ys == edge)]] <= threshold)
                for edge, outside in ((0, -1), (height-1, height))):
            lines.append([a, b])
    if len(lines) < 2:
        return None  # A single line is read better whole, with its context.
    lines.sort()
    # From the page and not the box, which cuts the ends of slanted lines.
    lead = int(size)
    flat = cv2.warpAffine(image, np.float32([[1, 0, -x], [-slope, 1, slope*x-y-low+lead]]),
                          (width, int(rows.max())+1+2*lead), borderValue=(255, 255, 255))
    result = []
    for index, (a, b) in enumerate(lines):
        top = max(a-int(size/4), (lines[index-1][1]+a)//2 if index else a-8)
        bottom = min(b+int(size/4), (b+lines[index+1][0])//2 if index+1 < len(lines) else b+8)
        inked = np.bincount(xs[(rows >= a) & (rows < b)], minlength=width) > 0
        edges = np.flatnonzero(np.diff(np.r_[0, np.int8(inked), 0]))
        runs = list(zip(edges[::2], edges[1::2]))
        left, right = int(runs[0][0]), int(runs[-1][1])
        # A gap inside one glyph (い) is no cut: its two sides fit one character cell.
        gaps = [(int(q), int(r)) for (p, q), (r, s) in zip(runs, runs[1:]) if s-p > size*1.1]
        count = int(np.ceil((right-left)/(10*size)))
        cuts = [left]
        for part in range(1, count):
            wanted = left+(right-left)*part/count
            near = [gap for gap in gaps if abs(sum(gap)/2-wanted) <= (right-left)/count/4
                    and np.count_nonzero(inked[cuts[-1]:gap[0]]) >= 2*size and np.count_nonzero(inked[gap[1]:right]) >= 2*size]
            if near:
                cuts.append(int(sum(max(near, key=lambda gap: (min(gap[1]-gap[0], size/2), -abs(sum(gap)/2-wanted))))//2))
        for start, stop in zip(cuts, cuts[1:]+[right]):
            above = max(0, int(top+low+min(start*slope, stop*slope)))
            below = min(height, int(np.ceil(bottom+low+max(start*slope, stop*slope))))
            piece = flat[top+lead:bottom+lead, start:stop]
            result.append((cv2.copyMakeBorder(piece, 6, 6, 6, 6, cv2.BORDER_CONSTANT, value=(255, 255, 255)),
                           (x+start, y+above, stop-start, below-above)))
    return result


def reading_parts(image, region):
    """Bound recognition resolution without changing visual blocks or passage evidence."""
    parts = recognition_parts(image, region)
    if not region.get('vertical', False) and parts[0][1] is not None:
        return horizontal_lines(image, region) or parts
    if len(parts) != 1 or parts[0][1] is None:
        return parts
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    if width*height > RECOGNITION_TRANSFORM_PIXELS:
        return parts
    crop = image[y:y+height, x:x+width]
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    threshold, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    if np.median(gray) <= threshold:
        return parts
    _, _, stats, _ = cv2.connectedComponentsWithStats(np.uint8(gray <= threshold))
    stats = stats[1:]
    if not len(stats):
        return parts
    extents = np.maximum(stats[:, 2], stats[:, 3])
    order = np.argsort(extents)
    cell = float(extents[order[np.searchsorted(np.cumsum(stats[order, 4]), stats[:, 4].sum()/2)]])
    base = [s for s in stats if cell/2 <= s[2] <= cell*2 and cell/4 <= s[3] <= cell*2]
    # Keep about eight character cells along the 224-pixel input; shorter reads lose useful context.
    if cell < 8 or len(base) < 4 or height/cell < 8:
        return parts
    boxes = [(x, y, width, height)]

    def columns(top, bottom):
        """The column bands of the base glyphs between two rows of the box, and the strips that part them."""
        occupied = np.zeros(width, bool)
        for left, glyph_top, w, h, area in base:
            if top <= glyph_top and glyph_top+h <= bottom:
                occupied[left:left+w] = True
        edges = np.flatnonzero(np.diff(np.r_[0, occupied, 0]))
        bands = list(zip(edges[::2], edges[1::2]))
        # Include narrow paragraphs whose character cells shrink below 12 pixels in the 224px encoder.
        if len(bands) > 1 and (width/cell >= 8 or 224*cell/max(width+16, bottom-top+16) < 12):
            cuts = [0] + [int((b+c)//2) for (a, b), (c, d) in zip(bands, bands[1:])] + [width]
            if (all(b-a >= cell/2 for a, b in bands)
                    and not any(left < cut < left+w for left, mark_top, w, h, area in stats
                                if mark_top < bottom and mark_top+h > top for cut in cuts[1:-1])):
                return bands, [(x+a, y+top, b-a, bottom-top) for a, b in reversed(list(zip(cuts, cuts[1:])))]
        return bands, [(x, y+top, width, bottom-top)]

    bands, strips = columns(0, height)
    if len(strips) > 1:
        # Paragraphs stacked in one box are read one after the other: a strip must not run through both. A paragraph
        # gap is a clear band across the whole box, one character cell high, with two cells of rows on each side.
        # shortcut: a vertical table whose cells align across such a band reads tier by tier; upgrade when one is measured.
        clear = np.all(gray > threshold, axis=1)
        edges = np.flatnonzero(np.diff(np.r_[0, clear, 0]))
        tops = [0]
        for a, b in zip(edges[::2], edges[1::2]):
            if b-a >= cell and a-tops[-1] >= cell*2 and height-b >= cell*2:
                tops.append(int((a+b)//2))
        boxes = strips if len(tops) == 1 else [
            box for a, b in zip(tops, tops[1:]+[height]) for box in columns(a, b)[1]]
    elif len(bands) == 1 and width < cell*2:
        occupied = np.zeros(height, bool)
        for left, top, w, h, area in base:
            occupied[top:top+h] = True
        # Ruby and disconnected strokes also own pixels; a base-only valley is not a safe cut.
        clear = ~occupied & np.all(gray > threshold, axis=1)
        edges = np.flatnonzero(np.diff(np.r_[0, clear, 0]))
        gaps = [(a, b) for a, b in zip(edges[::2], edges[1::2])
                if b-a >= 2 and a >= cell*2 and height-b >= cell*2]
        def between_glyphs(gap):
            a, b = gap
            above = a - (np.flatnonzero(~occupied[:a])[-1]+1 if (~occupied[:a]).any() else 0)
            below = (np.flatnonzero(~occupied[b:])[0] if (~occupied[b:]).any() else height-b)
            return max(above, below) >= cell/2 or above+b-a+below > cell
        gaps = [gap for gap in gaps if between_glyphs(gap)]
        if gaps:
            a, b = min(gaps, key=lambda gap: abs(sum(gap)/2-height/2))
            cut = int((a+b)//2)
            boxes = [(x, y, width, cut), (x, y+cut, width, height-cut)]
    # Below one 16-pixel encoder patch per cell, margin changes cannot recover an unresolved mixed unit.
    if len(boxes) == 1 and height/cell > 14:
        return parts
    padded = cv2.cvtColor(parts[0][0], cv2.COLOR_BGR2GRAY)
    border = np.r_[padded[:8].ravel(), padded[-8:].ravel(), padded[8:-8, :8].ravel(), padded[8:-8, -8:].ravel()]
    # Clean paper is useful context; a substantial non-paper margin admits neighboring ink/texture.
    margin = 2 if np.percentile(border, 25) < 232 else 8
    return [(image[max(0, top-(margin if top == y else 0)):
                   min(image.shape[0], top+h+(margin if top+h == y+height else 0)),
                   max(0, left-(margin if left == x else 0)):
                   min(image.shape[1], left+w+(margin if left+w == x+width else 0))],
             (left, top, w, h)) for left, top, w, h in boxes]


def title_letters(text):
    return ''.join(ch for ch in unicodedata.normalize('NFKC', text) if ch.isalnum())


def title_edit_distance(left, right):
    row = list(range(len(right) + 1))
    for i, a in enumerate(left, 1):
        next_row = [i]
        for j, b in enumerate(right, 1):
            next_row.append(min(next_row[-1] + 1, row[j] + 1, row[j-1] + (a != b)))
        row = next_row
    return row[-1]


def title_aligned_length(read, candidate):
    row = [0] * (len(candidate) + 1)
    for a in read:
        next_row = [0]
        for j, b in enumerate(candidate, 1):
            next_row.append(row[j-1] + 1 if a == b else max(next_row[-1], row[j]))
        row = next_row
    return row[-1]


def title_order_margin(read, candidate):
    """Ordered character support must beat all 31 deterministic shuffled controls."""
    read, candidate = title_letters(read), title_letters(candidate)
    if min(len(read), len(candidate)) < 4:
        return 0
    ordered = title_aligned_length(read, candidate)
    rng = random.Random(0)
    controls = []
    for _ in range(31):
        shuffled = list(candidate)
        rng.shuffle(shuffled)
        controls.append(title_aligned_length(read, ''.join(shuffled)))
    # One character is the smallest possible margin; 31 controls bound empirical null rank to 1/32.
    return ordered - max(controls)


def title_read_distance(read, candidate):
    read, candidate = title_letters(read), title_letters(candidate)
    return title_edit_distance(read, candidate) / max(1, len(read), len(candidate))


def title_read_support(read, candidate):
    read, candidate = title_letters(read), title_letters(candidate)
    # Near-equal lengths use the existing split-read allowance: one character in eight.
    # A strict majority of both strings must align in order; edits also count unaligned positions.
    return (min(len(read), len(candidate)) >= 4
            and abs(len(read)-len(candidate)) / max(len(read), len(candidate)) <= 1/8
            and title_aligned_length(read, candidate) > max(len(read), len(candidate)) / 2
            and title_order_margin(read, candidate) > 0)


def title_line_parts(image, region, whole_envelopes=False):
    """Find separated lettering rows/columns with data-derived luminance and projection thresholds."""
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    if 'recognitionPerspective' in region or 'recognitionAffine' in region:
        return []
    crop = image[y:y+height, x:x+width]
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    if not gray.size or np.ptp(gray) == 0:
        return []
    threshold, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    border = np.r_[gray[0], gray[-1], gray[:, 0], gray[:, -1]]
    ink = gray <= threshold if np.median(border) > threshold else gray > threshold
    vertical = region.get('vertical', False)
    _, _, components, _ = cv2.connectedComponentsWithStats(np.uint8(ink), 8)
    components = components[1:]
    if not len(components):
        return []
    extent = components[:, 2 if vertical else 3]
    order = np.argsort(extent)
    typical = extent[order[np.searchsorted(np.cumsum(components[order, 4]), components[:, 4].sum() / 2)]]
    # Whole-component envelopes preserve thin glyph bridges; smaller caption lettering is a separate scale.
    projection = np.zeros(width if vertical else height, dtype=np.float64)
    for left, top, w, h, area in components:
        start, length = (left, w) if vertical else (top, h)
        if length >= typical / 2:
            projection[start:start+length] += area
    if not projection.max():
        return []
    projection8 = np.uint8(np.rint(projection * 255 / projection.max()))
    _, active = cv2.threshold(projection8, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    if whole_envelopes:
        active=np.uint8(projection>0)*255
    edges = np.flatnonzero(np.diff(np.r_[0, active.ravel() > 0, 0]))
    merged = list(zip(edges[::2], edges[1::2]))
    if not 1 <= len(merged) <= 16:
        return []
    if vertical:
        merged.reverse()
    parts = []
    for start, stop in merged:
        start, stop = max(0, int(start)-1), min(len(projection), int(stop)+1)
        box = [start, 0, stop-start, height] if vertical else [0, start, width, stop-start]
        if whole_envelopes:
            selected=[p for p in components if (start<=p[0]+p[2]/2<stop if vertical else start<=p[1]+p[3]/2<stop)]
            if not selected:continue
            first=min(p[1 if vertical else 0] for p in selected)
            last=max(p[1]+p[3] if vertical else p[0]+p[2] for p in selected)
            if vertical:box[1],box[3]=max(0,int(first)-1),min(height,int(last)+1)-max(0,int(first)-1)
            else:box[0],box[2]=max(0,int(first)-1),min(width,int(last)+1)-max(0,int(first)-1)
        left, top, w, h = box
        parts.append((crop[top:top+h, left:left+w], box))
    return parts


def title_accent_lines(image, region, title, recognizer, max_length=24, max_distance=None, parts=None):
    """Align any number of independently read rows/columns to the verified title."""
    if not 4 <= len(title) <= max_length:
        return None
    parts = title_line_parts(image, region) if parts is None else parts
    if not parts or len(parts) > len(title):
        return None
    crops = prepare_recognition_images([crop for crop, _ in parts])
    reads = recognizer.recognize(crops)
    if (not isinstance(reads, (list, tuple)) or len(reads) != len(parts)
            or any(not isinstance(read, str) or not read.strip() for read in reads)
            or title_order_margin(''.join(reads), title) <= 0):
        return None
    # Retain a third path to detect ambiguity beyond a single uncertain boundary.
    paths = {0: [(0, [])]}
    for row, read in enumerate(reads):
        next_paths = {}
        for start, choices in paths.items():
            for stop in range(start+1, len(title)-(len(reads)-row-1)+1):
                cost = title_edit_distance(title_letters(read), title_letters(title[start:stop]))
                entries = next_paths.setdefault(stop, [])
                entries.extend((score+cost, cuts+[stop]) for score, cuts in choices)
                entries.sort(key=lambda entry: entry[0])
                del entries[3:]
        paths = next_paths
    ranked = paths.get(len(title), [])
    if not ranked:
        return None
    if max_distance is not None and ranked[0][0] > max_distance * len(title_letters(title)):
        return None
    if len(ranked) > 1 and ranked[0][0] == ranked[1][0]:
        if not hasattr(recognizer, 'score_candidates') or len(ranked) > 2 and ranked[0][0] == ranked[2][0]:
            return None
        # Only a two-way boundary ambiguity is scored; independent read/order evidence is already required.
        alternatives = [[0] + entry[1] for entry in ranked[:2]]
        totals = [0., 0.]
        for row, crop in enumerate(crops):
            options = [title[cuts[row]:cuts[row+1]] for cuts in alternatives]
            values = recognizer.score_candidates(crop, options)
            if (not isinstance(values, (list, tuple, np.ndarray)) or len(values) != 2
                    or any(not isinstance(value, (int, float, np.floating)) or not np.isfinite(value)
                           for value in values)):
                return None
            totals = [total + float(value) for total, value in zip(totals, values)]
        if totals[0] == totals[1]:
            return None
        if totals[1] > totals[0]:
            ranked[0] = ranked[1]
    cuts = [0] + ranked[0][1]
    return [{'text': title[start:stop], 'bounds': box, 'vertical': region.get('vertical', False)}
            for start, stop, (_, box) in zip(cuts, cuts[1:], parts)]


def colour_accent_lines(image, region, recognizer):
    x,y,w,h=(region[key] for key in ('x','y','width','height'))
    pixels=image[y:y+h,x:x+w]
    # Existing core-support and chroma tolerances; only coloured multiline text needs the extra reads.
    if np.count_nonzero(np.ptp(pixels,axis=2)>=64)<48:
        return None
    # A light column cannot lose its envelope to a neighbouring heavy accent's projection vote.
    parts=title_line_parts(image,region,whole_envelopes=True)
    if len(parts)<2:return None
    return title_accent_lines(image,region,region['text'],recognizer,max_length=128,max_distance=1/8,parts=parts)


def split_title_reads(image, region, recognizer):
    """Read two spatially different crops; enumerate only compatible overlap seams."""
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    vertical = region.get('vertical', False)
    length = height if vertical else width
    if length < 2:
        return []
    midpoint, margin = length // 2, max(1, length // 10)
    crop = image[y:y+height, x:x+width]
    parts = ([crop[:midpoint+margin, :], crop[midpoint-margin:, :]] if vertical else
             [crop[:, :midpoint+margin], crop[:, midpoint-margin:]])
    try:
        texts = recognizer.recognize(prepare_recognition_images(parts))
    except Exception as error:
        print(f'Split title recognition unavailable: {error}', file=sys.stderr, flush=True)
        return []
    if (not isinstance(texts, (list, tuple)) or len(texts) != 2
            or any(not isinstance(text, str) or not text.strip() for text in texts)):
        return []
    first, second = title_letters(texts[0]), title_letters(texts[1])
    if not first or not second:
        return []
    return [first + second[n:] for n in range(min(len(first), len(second)) + 1)
            if n == 0 or title_edit_distance(first[-n:], second[:n]) <= 1]


def unstable_recovered_title(image, region, beam, recognizer):
    """Confirm a single line against overlapping reads, tolerating one seam edit."""
    # Existing split-read contract: one seam edit and no more than one edit per eight characters.
    return not any(title_read_distance(read, beam) <= 1/8
                   for read in split_title_reads(image, region, recognizer))


def column_gaps(ink, axis=0):
    """Blank runs between lettering columns (axis 0) or rows (axis 1); a line needs 3 ink pixels, not a stray dot."""
    solid = np.count_nonzero(ink, axis=axis) >= 3
    filled = np.flatnonzero(solid)
    return [(int(start), int(stop)) for start, stop in zip(filled, filled[1:]) if stop - start > 1]


def wide_gap(gaps):
    """A gap between groups of columns: at least 12 pixels and 2.5 times the usual spacing between columns."""
    sizes = sorted(stop - start for start, stop in gaps)
    return len(sizes) >= 2 and sizes[-1] >= max(12, 2.5 * sizes[len(sizes) // 2 - (len(sizes) % 2 == 0)])


assert wide_gap([(0, 8), (20, 27), (40, 72), (90, 97)]) and not wide_gap([(0, 8), (20, 28), (40, 47)])


def column_sides(ink, distance, total, offset=False):
    """The lettering split by whole columns at a cut: each column goes to the side most of its ink lies on. None unless the
    columns form two runs (one lobe's columns, then the other's), each of two full columns at least (a sentence's short
    first or last line in one balloon is a single column) and a real share of the lettering. With corroborating contour
    notches, an offset single column may qualify when both ends step by at least a glyph and a half."""
    edges = np.flatnonzero(np.diff(np.r_[False, ink.any(axis=0), False]))
    columns = list(zip(edges[::2], edges[1::2]))
    signs = [np.mean(distance[:, a:b][ink[:, a:b]]) > 0 for a, b in columns]
    if len(columns) < (3 if offset else 4) or sum(first != second for first, second in zip(signs, signs[1:])) != 1:
        return None
    glyph = float(np.median([b - a for a, b in columns]))
    # The cut may clip a glyph at a column's end; a stroke longer than a glyph across it is lettering bridging the neck.
    count, labels, stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
    crossing = np.unique(labels[ink & (np.abs(distance) <= 2)])
    if any(max(stats[label, 2], stats[label, 3]) > 1.5 * glyph for label in crossing if label):
        return None
    counts = [sum(b - a >= .65 * glyph for (a, b), sign in zip(columns, signs) if sign == side) for side in (True, False)]
    if min(counts) < (1 if offset else 2):
        return None
    positive = np.zeros_like(ink)
    for (a, b), sign in zip(columns, signs):
        positive[:, a:b] = sign
    sides = (ink & positive, ink & ~positive)
    if offset:
        bounds = [cv2.boundingRect(np.uint8(side)) for side in sides]
        if (min(counts) != 1 or max(counts) < 2
                or (bounds[0][1]-bounds[1][1]) * (bounds[0][1]+bounds[0][3]-bounds[1][1]-bounds[1][3]) <= 0
                or min(abs(bounds[0][1]-bounds[1][1]),
                       abs(bounds[0][1]+bounds[0][3]-bounds[1][1]-bounds[1][3])) < 1.5*glyph):
            return None
    return sides if all(np.count_nonzero(side) >= total * (.1 if offset else .15) for side in sides) else None


def stepped_columns(ink):
    """Two lobes of one balloon: neighbouring lettering columns whose tops or bottoms jump by a glyph and a half, where
    one lobe's columns end and the other's begin (a plain oval's columns shorten a little at a time). Only a cue: the
    outline's waist still decides the cut."""
    edges = np.flatnonzero(np.diff(np.r_[False, ink.any(axis=0), False]))
    columns = [(start, stop) for start, stop in zip(edges[::2], edges[1::2])]
    if len(columns) < 4:
        return False
    glyph = float(np.median([stop - start for start, stop in columns]))
    spans = [(rows[0], rows[-1]) for start, stop in columns if stop - start >= .65 * glyph
             for rows in [np.flatnonzero(ink[:, start:stop].any(axis=1))]]
    return glyph >= 8 and any(abs(a[0] - b[0]) >= 1.5 * glyph or abs(a[1] - b[1]) >= 1.5 * glyph
                              for a, b in zip(spans, spans[1:]))


_lobe = lambda top: np.pad(np.ones((60, 10), bool), ((top, 40 - top), (2, 2)))
assert stepped_columns(np.hstack([_lobe(0), _lobe(0), _lobe(40), _lobe(40)])), "Two lobes' columns step"
assert not stepped_columns(np.hstack([np.pad(np.ones((60 - 4 * abs(i - 2), 10), bool), ((2 * abs(i - 2), 2 * abs(i - 2) + 40), (2, 2)))
                                      for i in range(5)]))


def _paragraph_bounds(ink):
    def runs(mask):
        edges = np.flatnonzero(np.diff(np.r_[False, mask, False]))
        return list(zip(edges[::2], edges[1::2]))

    columns = runs(ink.any(axis=0))
    if len(columns) < 2:
        return None
    glyph = float(np.median([stop-start for start, stop in columns]))
    if glyph < 8:
        return None
    body = [(start, stop) for start, stop in columns if stop-start >= .65*glyph]
    if len(body) < 2:
        return None
    candidates = []
    for axis in (0, 1):
        bands = body if axis == 0 else runs(ink.any(axis=1))
        gaps = [(stop, start) for (_, stop), (start, _) in zip(bands, bands[1:])]
        if len(gaps) < 2:
            continue
        usual = float(np.median([stop-start for start, stop in gaps]))
        for start, stop in gaps:
            if stop-start < max(1.5*glyph, 2.5*usual):
                continue
            clear = np.flatnonzero(~ink.any(axis=axis)[start:stop])+start
            if not len(clear):
                continue
            cut = int(clear[np.argmin(abs(clear-(start+stop)/2))])
            pieces = (ink[:, cut:], ink[:, :cut]) if axis == 0 else (ink[:cut], ink[cut:])
            bounds = []
            for index, piece in enumerate(pieces):
                if np.count_nonzero(piece) < max(16, np.count_nonzero(ink)*.1):
                    break
                left, top, width, height = cv2.boundingRect(np.uint8(piece))
                substantial = [(a, b) for a, b in runs(piece.any(axis=0))
                               if b-a >= .65*glyph and np.count_nonzero(piece[:, a:b].any(axis=1)) >= 2*glyph]
                if len(substantial) < 2 or min(width, height) < 1.5*glyph:
                    break
                bounds.append((left+(cut if axis == 0 and index == 0 else 0),
                               top+(cut if axis == 1 and index == 1 else 0), width, height))
            if len(bounds) == 2:
                first, second = bounds
                cross = 1-axis
                overlap = min(first[cross]+first[cross+2], second[cross]+second[cross+2])-max(first[cross], second[cross])
                if overlap > 0 and (axis == 1 or overlap >= .5*min(first[3], second[3])):
                    candidates.append(bounds)
    return candidates[0] if len(candidates) == 1 else None


def lettering_paper(gray, labels, left, top):
    """The closed paper that carries the lettering of a box it does not fill: of two boxes joined at a corner, or lobes set
    diagonally, half of their common bounds lies outside. 0 when no one paper carries it, or when the paper leaves the
    lettering no margin: the white rim of display lettering and a patch of light art are closed white too.
    `left`, `top`: where the box stands in `labels`."""
    height, width = gray.shape
    carried = np.zeros(int(labels.max())+1)
    _, marks, stats, _ = cv2.connectedComponentsWithStats(np.uint8(gray < 220))
    for bx, by, bw, bh, area in stats[1:]:
        if max(bw, bh) > .6*min(width, height) or area < 4:
            continue  # balloon outlines and art lines, not glyphs
        around = labels[max(0, top+by-3):top+by+bh+3, max(0, left+bx-3):left+bx+bw+3]
        shares = np.bincount(around[around > 0], minlength=1)
        if shares.sum() >= .3*around.size and shares.max() >= .9*shares.sum():
            carried[shares.argmax()] += area
    label = int(carried.argmax())
    if (carried[label] < max(16, .8*carried.sum())
            or any((side == label).any() for side in (labels[0], labels[-1], labels[:, 0], labels[:, -1]))):
        return 0
    contours, _ = cv2.findContours(np.uint8(labels == label), cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    inside = cv2.drawContours(np.zeros(labels.shape, np.uint8), contours, -1, 1, cv2.FILLED)
    # Every mark the outline holds counts, a glyph as wide as its column too; a dash says nothing about the glyph size.
    held = np.bincount(marks[inside[top:top+height, left:left+width] > 0], minlength=len(stats))
    held = [mark for mark in range(1, len(stats)) if stats[mark, 4] >= 4 and held[mark] >= .9*stats[mark, 4]]
    glyphs = [max(stats[mark, 2:4]) for mark in held if max(stats[mark, 2:4]) <= 3*min(stats[mark, 2:4])]
    if not glyphs:
        return 0
    # The lettering of the whole box: a white badge in a button carries only its own.
    reach = (stats[held, :2]+stats[held, 2:4]).max(axis=0)-stats[held, :2].min(axis=0)
    if reach[0] < .8*width or reach[1] < .8*height:
        return 0
    margin = 2*max(3, round(.25*np.percentile(glyphs, 90)))+1
    inside = cv2.erode(inside, np.ones((margin, margin), np.uint8))[top:top+height, left:left+width]
    ink = np.isin(marks, held)
    return label if np.count_nonzero(ink & (inside > 0)) >= .98*np.count_nonzero(ink) else 0


def lobed_lettering(ink):
    """Whether the lettering of a box can be that of two lobes: its columns step, a gap as wide as a glyph runs through it, or
    an outline cuts into it as a notch does. Only a cue, so that not every text on an open page is searched for a break."""
    if stepped_columns(ink):
        return True
    height, width = ink.shape
    _, _, stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
    sizes = [max(w, h) for _, _, w, h, area in stats[1:] if area >= 4 and max(w, h) <= .6*min(ink.shape)]
    glyph = np.percentile(sizes, 90) if sizes else 0
    return glyph >= 8 and (any(np.diff(np.flatnonzero(ink.any(axis=axis))).max(initial=0) > glyph for axis in (0, 1))
                           or any((x == 0 or x+w == width) and w > glyph and h < height and area < .3*w*h
                                  for x, y, w, h, area in stats[1:]))


def sealed_papers(gray, paper, box):
    """The paper of a balloon whose outline has a small break, through which its white runs on into the page: what is left round
    the lettering of `box` once the break is bridged, for breaks up to 8, 16 and 32 pixels. Only a proposal: the caller takes
    it when notches of that paper part the lettering."""
    x, y, width, height = box
    solid = paper.astype(np.uint8)
    # Lettering is no outline: what lies wholly round the box is white too, unlike an outline that crosses it.
    around = solid[max(0, y-4):y+height+4, max(0, x-4):x+width+4]
    _, marks, stats, _ = cv2.connectedComponentsWithStats(1-around)
    inner = ((stats[:, 0] > 0) & (stats[:, 1] > 0) & (stats[:, 0]+stats[:, 2] < around.shape[1]) & (stats[:, 1]+stats[:, 3] < around.shape[0]))
    inner[0] = False
    around[inner[marks]] = 1
    depth = cv2.distanceTransform(solid, cv2.DIST_L2, 3)
    for reach in (4, 8, 16):
        _, labels = cv2.connectedComponents(np.uint8(depth > reach))
        counts = np.bincount(labels[y:y+height, x:x+width].ravel(), minlength=2)
        counts[0] = 0
        label = int(counts.argmax())
        if (counts[label] < .5*width*height
                or any((edge == label).any() for edge in (labels[0], labels[-1], labels[:, 0], labels[:, -1]))):
            continue
        near = cv2.distanceTransform(np.uint8(labels != label), cv2.DIST_L2, 3) <= reach
        yield np.uint8(near & paper)


def sealed_lobes(image, gray, region, papers, x0, y0, regions, depth):
    """The lobes of a balloon with a break in its outline, or None when no proposed paper parts its lettering."""
    for sealed in papers:
        for whole in (recover_lobe_lettering(gray, region, sealed, x0, y0, regions), region):
            if whole is None:
                continue
            children = visual_regions(image, [whole], depth, (x0, y0, sealed, True), _corners=True, _gray=gray)
            # Every lobe holds a word: a lone mark, or a stroke of art set apart, is none.
            marks = [[area for *_, area in cv2.connectedComponentsWithStats(np.uint8(
                gray[child['y']:child['y']+child['height'], child['x']:child['x']+child['width']] < 220))[2][1:] if area >= 4]
                for child in children]
            if len(children) > 1 and min(map(len, marks)) >= 2 and min(map(sum, marks)) >= .1*sum(map(sum, marks)) and all(
                    child.get('membershipConfidence') == 'Confirmed' and child.get('containerCompleteness') == 'Complete'
                    for child in children):
                return children
    return None


def edge_glyphs(gray, box, inside):
    """Glyphs of a box whose blur touches the outline or a neighbour that does, so that the paper seems to end at them: whole
    marks of glyph size with light page around them, next to lettering that stands on the paper. `inside` is that paper in the
    box with its holes filled."""
    x, y, width, height = box
    _, marks, stats, _ = cv2.connectedComponentsWithStats(np.uint8(gray[y:y+height, x:x+width] < 220))
    # The browser's bar across the box: the glyphs it cuts leave notches of their own, which are no outline.
    if any(np.any(np.all(gray[max(0, row-4):row+4, x:x+width] < 160, axis=1)) for row in (y, y+height)):
        return np.zeros(marks.shape, bool)
    held = np.bincount(marks[inside], minlength=len(stats)) >= .9*stats[:, 4]
    held[0] = False
    sizes = np.where(stats[:, 4] >= 4, stats[:, 2:4].max(axis=1), 0)
    known = sizes[1:][(sizes[1:] > 0) & (sizes[1:] <= .6*min(width, height))]
    if not len(known):
        return np.zeros(marks.shape, bool)
    glyph = float(np.percentile(known, 90))
    left, top, wide, tall = stats[:, :4].T
    right, bottom = left+wide, top+tall
    # A mark on the edge of the box is outline or art that the box cuts.
    lone = (~held & (sizes >= .6*glyph) & (sizes <= 4*glyph) & (np.minimum(wide, tall) <= 1.6*glyph)
            & (left > 0) & (top > 0) & (right < width) & (bottom < height))
    lone[0] = False
    for mark in np.flatnonzero(lone):
        around = gray[max(0, y+top[mark]-3):y+bottom[mark]+3, max(0, x+left[mark]-3):x+right[mark]+3]
        lone[mark] = np.mean(around[around >= 160] > 225) >= .6
    regained = np.zeros_like(held)
    grown = True
    while grown:
        grown = False
        for mark in np.flatnonzero(lone & ~regained):
            apart = np.maximum(np.maximum(left-right[mark], left[mark]-right), np.maximum(top-bottom[mark], top[mark]-bottom))
            if np.any((held | regained) & (sizes >= .6*glyph) & (apart <= .6*glyph)):
                regained[mark] = grown = True
    return regained[marks]


def stacked_lobes(gray, region):
    """Two lobes one above the other whose outline is missing over too wide a stretch to bridge (a page seam, a missing panel
    edge): a clear lane of 1.2 glyphs, near level, parts all columns, and a notch of the paper stands in line with it. Poems
    and captions with a pause of that width show no notch. Returns the region alone when it is no such pair."""
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    if height < 1.5*width or width < 24 or any(key in region for key in ('foldColumn', 'recognitionPerspective', 'recognitionAffine')):
        return [region]
    crop = gray[y:y+height, x:x+width]
    if np.median(crop) < 220:
        return [region]
    ink = crop < 160
    _, marks, stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
    sizes = np.where(stats[:, 4] >= 4, stats[:, 2:4].max(axis=1), 0)
    sizes[0] = 0
    if np.count_nonzero(sizes) < 4 or (glyph := float(np.percentile(sizes[sizes > 0], 90))) < 8 \
            or width < 2*glyph:  # one column with a pause is a line of verse
        return [region]
    pad = int(max(60, 6*glyph))
    left, top = max(0, x-pad), max(0, y-pad)
    paper = cv2.morphologyEx(np.uint8(gray[top:y+height+pad, left:x+width+pad] > 231), cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
    _, labels = cv2.connectedComponents(paper)
    counts = np.bincount(labels[y-top:y-top+height, x-left:x-left+width].ravel(), minlength=2)
    counts[0] = 0
    own = labels == counts.argmax()
    contours, _ = cv2.findContours(np.uint8(own), cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    if not contours:
        return [region]
    contour = max(contours, key=cv2.contourArea)
    # The lettering stands on that paper; an outline or art that reaches into the box does not.
    balloon = cv2.drawContours(np.zeros(labels.shape, np.uint8), [contour], -1, 1, cv2.FILLED)
    inside = balloon[y-top:y-top+height, x-left:x-left+width]
    held = np.bincount(marks[inside > 0], minlength=len(stats)) >= .9*stats[:, 4]
    whole = (stats[:, 0] > 0) & (stats[:, 1] > 0) & (stats[:, 0]+stats[:, 2] < width) & (stats[:, 1]+stats[:, 3] < height) \
        & (sizes >= .6*glyph) & (sizes <= 1.6*glyph)
    for mark in np.flatnonzero(~held & whole):  # or a glyph whose blur touches the outline
        bx, by, bw, bh = stats[mark, :4]+(x-left, y-top, 0, 0)
        held[mark] = own[max(0, by-3):by+bh+3, max(0, bx-3):bx+bw+3].mean() >= .3
    ink &= held[marks]
    # Whole glyphs off the paper: lettering over tone or art, of which the lobes would lose a part.
    if np.count_nonzero(ink) < 16 or np.any(~held & whole):
        return [region]
    rows, columns = np.nonzero(ink)
    owner, lane = marks[rows, columns], None
    for angle in np.deg2rad(np.arange(-15, 16, 3)):
        level = rows*np.cos(angle)-columns*np.sin(angle)
        order = np.sort(level)
        share = np.arange(1, len(order))/len(order)
        gaps = np.where((share >= .1) & (share <= .9), np.diff(order), 0)
        at = int(gaps.argmax())
        if gaps[at] >= max(12, 1.2*glyph) and (lane is None or gaps[at] > lane[0]):
            upper = level <= order[at]
            # Every lobe holds a word.
            if all(np.count_nonzero(sizes[np.unique(owner[side])] >= .6*glyph) >= 2 for side in (upper, ~upper)):
                lane = gaps[at], angle, (order[at]+order[at+1])/2, upper
    if lane is None:
        return [region]
    gap, angle, middle, upper = lane
    outline = cv2.approxPolyDP(contour, max(3, .2*glyph), True)[:, 0].astype(float)
    edges = np.roll(outline, -1, axis=0)-outline
    after = np.roll(edges, -1, axis=0)
    lengths = np.hypot(*edges.T)
    turns = edges[:, 0]*after[:, 1]-edges[:, 1]*after[:, 0]
    area = np.sum(outline[:, 0]*np.roll(outline[:, 1], -1)-outline[:, 1]*np.roll(outline[:, 0], -1))
    notches = np.roll(outline, -1, axis=0)[
        (turns*area < 0) & (np.abs(turns)/np.maximum(1, np.hypot(*(edges+after).T)) >= max(4, .4*glyph))
        & (lengths >= .5*glyph) & (np.roll(lengths, -1) >= .5*glyph)]+(left-x, top-y)
    if not np.any(np.abs(notches[:, 1]*np.cos(angle)-notches[:, 0]*np.sin(angle)-middle) <= gap/2+1.5*glyph):
        return [region]
    lobes = [cv2.boundingRect(np.uint8(ink & np.isin(marks, np.unique(owner[side])))) for side in (upper, ~upper)]

    def cut_off(paper, dark, lettering, box):
        """The paper of a lobe ends level across it, a glyph or less from its lettering or with half glyphs hanging there."""
        columns = slice(x-left+box[0], x-left+box[0]+box[2])
        ends = paper[:, columns].argmax(axis=0)
        level = np.flatnonzero(ends <= ends.min()+1)
        # Only what stands on the paper counts: the box may reach over its end, into the browser's bar.
        near, own = (marks[ends.min():, columns][:, level[0]:level[-1]+1].any(axis=1) for marks in (dark, lettering))
        return np.ptp(level) >= .5*box[2] and (near[:3].any() or own[:int(glyph)+1].any())

    # shortcut: a light browser bar runs on as paper and is not seen; hand the page's bounds down when one matters.
    dark, lettering = np.zeros((2, *balloon.shape), bool)
    dark[y-top:y-top+height, x-left:x-left+width], lettering[y-top:y-top+height, x-left:x-left+width] = crop < 220, ink
    if cut_off(balloon, dark, lettering, lobes[0]) or cut_off(balloon[::-1], dark[::-1], lettering[::-1], lobes[1]):
        # The view or the browser's bar cuts one of them: its half sentence has no room for Thai and must not take the whole one's caption along.
        return [dict(region, x=int(x+bx), y=int(y+by), width=int(bw), height=int(bh), vertical=True) for bx, by, bw, bh in lobes]
    return [dict(strip_origin(region), x=int(x+bx), y=int(y+by), width=int(bw), height=int(bh), vertical=True,
                 passageId=f'joined:{x}:{y}', passageOrder=order, passageCount=2, membershipEvidence='ObservedContainerConnection',
                 membershipConfidence='Confirmed', containerCompleteness='Unknown') for order, (bx, by, bw, bh) in enumerate(lobes)]


def one_owner(regions):
    """A detector box over one balloon and part of its neighbour: the piece on the neighbour, which has a box of its own, is
    not read twice, and what is left alone is a passage of its own."""
    def inside(part, other):
        return (max(0, min(part['x']+part['width'], other['x']+other['width'])-max(part['x'], other['x']))
                * max(0, min(part['y']+part['height'], other['y']+other['height'])-max(part['y'], other['y']))
                >= .8*part['width']*part['height'])

    passages = {}
    for region in regions:
        if region.get('passageId') is not None:
            passages.setdefault(region['passageId'], []).append(region)
    for parts in passages.values():
        # A box over several parts is the balloon itself, not a neighbour.
        others = [other for other in regions if not any(other is part for part in parts)
                  and sum(inside(part, other) for part in parts) == 1]
        kept = [part for part in parts if not any(inside(part, other) for other in others)]
        if len(kept) == len(parts):
            continue
        regions = [region for region in regions if not any(region is part for part in parts) or any(region is part for part in kept)]
        for order, part in enumerate(kept):
            if len(kept) > 1:
                part.update(passageOrder=order, passageCount=len(kept))
            else:
                for key in ('passageId', 'passageOrder', 'passageCount', 'membershipEvidence', 'membershipConfidence',
                            'containerCompleteness'):
                    part.pop(key, None)
    return regions


def paper_pieces(image, gray, region, labels, x0, y0, regions=()):
    """One column box over two balloons (a short reply below a line, in its own balloon): each glyph belongs to the paper
    around it, so lettering split between separate balloons is separate regions. None when it is one balloon, or when the
    "paper" is not balloons at all (white inside glyphs on screentone, logos, buttons)."""
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    _, blob_labels, blob_stats, _ = cv2.connectedComponentsWithStats(np.uint8(gray[y:y+height, x:x+width] < 220))
    owners, glyph_ink, components = {}, 0, {}
    for component, (bx, by, bw, bh, area) in enumerate(blob_stats[1:], 1):
        if max(bw, bh) > .6*min(width, height) or area < 4:
            continue  # balloon outlines and art lines, not glyphs
        around = labels[max(0, y-y0+by-3):y-y0+by+bh+3, max(0, x-x0+bx-3):x-x0+bx+bw+3].ravel()
        papered = around[around > 0]
        # A glyph sits in one piece of paper all round; an outline or art stroke has ink, tone or another piece of
        # paper (inside and outside a balloon) on one side.
        if len(papered) >= .3*len(around):
            glyph_ink += area  # lettering on paper; tone dots and art have none around them
            shares = np.bincount(papered)
            if shares.max() >= .9*len(papered):
                owners.setdefault(int(shares.argmax()), []).append((x+bx, y+by, x+bx+bw, y+by+bh, area))
                components.setdefault((x+bx, y+by, x+bx+bw, y+by+bh, area), []).append(component)
    total = sum(blob[4] for group in owners.values() for blob in group)
    groups = {label: group for label, group in owners.items() if sum(blob[4] for blob in group) >= max(16, total*.1)}
    if len(groups) < 2:
        return None
    # A small mark beside a balloon (an SFX on the clothes by it) is set apart from the lettering by more than a glyph's
    # spacing: keep the clusters of glyphs that hold a real share of the balloon's ink.
    glyph = max(max(blob[2]-blob[0], blob[3]-blob[1]) for group in groups.values() for blob in group)
    reach = max(12, int(.6*glyph))
    for label, group in groups.items():
        clusters = []
        for blob in sorted(group, key=lambda blob: (blob[1], blob[0])):
            near = [c for c in clusters if any(blob[0] <= o[2]+reach and o[0] <= blob[2]+reach
                                               and blob[1] <= o[3]+reach and o[1] <= blob[3]+reach for o in c)]
            clusters = [c for c in clusters if c not in near] + [[blob] + [o for c in near for o in c]]
        largest = max(sum(blob[4] for blob in c) for c in clusters)
        groups[label] = [blob for c in clusters if sum(blob[4] for blob in c) >= .25*largest for blob in c]
    # Only balloons count: each piece of paper is closed (it does not run off the searched area) and far larger than its
    # lettering, each piece holds at least a glyph's extent, and together they hold most of the lettering.
    border = set(np.unique(np.concatenate([labels[0], labels[-1], labels[:, 0], labels[:, -1]])).tolist())
    # Mixed detector boxes retain open-paper lettering separately; a rejected neighbour cannot veto a closed balloon.
    # A balloon holds at least a glyph's extent of lettering. The white counter inside an outlined display glyph is
    # closed paper too, but it holds only scraps of that glyph: it is not a balloon and must not split the lettering.
    def glyph_extent(group):
        return min(max(b[2] for b in group)-min(b[0] for b in group), max(b[3] for b in group)-min(b[1] for b in group))
    # Paper around a glyph's bounding box is not proof the glyph is inside that paper. A balloon contains every pixel of
    # the glyphs assigned to it within its own outline; a white pocket in the art behind display lettering, or the halo
    # round part of an outlined column, does not, and must not divide that lettering.
    def contains_its_lettering(label, group):
        support = np.uint8(labels == label)
        contours, _ = cv2.findContours(support, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        cv2.drawContours(support, contours, -1, 1, cv2.FILLED)
        inside = support[y-y0:y-y0+height, x-x0:x-x0+width]
        ids = [component for blob in group for component in components.get(blob, ())]
        return not np.any(np.isin(blob_labels, ids) & (inside == 0))
    closed = [label for label, group in groups.items() if label not in border
              and np.count_nonzero(labels == label) >= 3*sum(blob[4] for blob in group)
              and glyph_extent(group) >= .6*glyph
              and contains_its_lettering(label, group)]
    if closed and any(label in border for label in groups):
        pieces = []
        for label, group in owners.items():
            if label in closed:
                support = np.uint8(labels == label)
                contours, _ = cv2.findContours(support, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
                cv2.drawContours(support, contours, -1, 1, cv2.FILLED)
                inside = support[y-y0:y-y0+height, x-x0:x-x0+width]
                lettering = (gray[y:y+height, x:x+width] < 220) & (inside != 0)
                bx, by, bw, bh = cv2.boundingRect(np.uint8(lettering))
                # Adjacent enclosed paper can own a glyph without containing any of its ink.
                if bw <= 0 or bh <= 0:
                    return None
                child = dict(region, x=x+bx, y=y+by, width=bw, height=bh)
                # Stanza spacing is not another balloon: mixed recovery requires an outline-supported neck.
                pieces.extend(visual_regions(image, [child], _paper_clip=(x0, y0, support, True),
                                             _recover=False, _corners=True, _gray=gray, _paragraphs=False))
            else:
                unclaimed = [blob for blob in group if not any(
                    (other['x'], other['y'], other['width'], other['height']) != (x, y, width, height)
                    and blob[0] < other['x']+other['width'] and blob[2] > other['x']
                    and blob[1] < other['y']+other['height'] and blob[3] > other['y'] for other in regions)]
                if len(unclaimed) != len(group):
                    # After assigning known lettering, scattered artwork cannot create a residual caption.
                    group = unclaimed
                    glyph_size = float(np.median([max(b[2]-b[0], b[3]-b[1]) for owner in closed for b in groups[owner]]))
                    body = [b for b in group if .6*glyph_size <= max(b[2]-b[0], b[3]-b[1]) <= 1.5*glyph_size]
                    if not any(sum(abs((b[axis]+b[axis+2]-a[axis]-a[axis+2])/2) <= .5*glyph_size
                                   and abs((b[1-axis]+b[3-axis]-a[1-axis]-a[3-axis])/2) <= 3*glyph_size
                                   for b in body) >= 3 for a in body for axis in (0, 1)):
                        continue
                left, top = min(b[0] for b in group), min(b[1] for b in group)
                right, bottom = max(b[2] for b in group), max(b[3] for b in group)
                pieces.append(dict(region, x=int(left), y=int(top), width=int(right-left), height=int(bottom-top)))
        # Each piece holds at least a glyph's extent. A smaller leftover (a stroke or counter of a neighbouring glyph, a
        # ruby dot) is not a caption of its own: it joins the nearest piece, so its ink is still owned and cleaned once.
        whole = [piece for piece in pieces if max(piece['width'], piece['height']) >= .6*glyph]
        if not whole:
            return None
        for scrap in pieces:
            if scrap in whole:
                continue
            def gap(piece):
                dx = max(piece['x']-scrap['x']-scrap['width'], scrap['x']-piece['x']-piece['width'], 0)
                dy = max(piece['y']-scrap['y']-scrap['height'], scrap['y']-piece['y']-piece['height'], 0)
                return dx*dx+dy*dy
            home = min(whole, key=gap)
            right, bottom = max(home['x']+home['width'], scrap['x']+scrap['width']), max(home['y']+home['height'], scrap['y']+scrap['height'])
            left, top = min(home['x'], scrap['x']), min(home['y'], scrap['y'])
            # A scrap that would stretch its piece over another piece (two lobes of one balloon) is art at the edge of
            # the detector box, not that lobe's punctuation: it stays unowned.
            if any(other is not home and left < other['x']+other['width'] and right > other['x']
                   and top < other['y']+other['height'] and bottom > other['y']
                   and not (home['x'] < other['x']+other['width'] and home['x']+home['width'] > other['x']
                            and home['y'] < other['y']+other['height'] and home['y']+home['height'] > other['y'])
                   for other in whole):
                continue
            home['x'], home['y'] = left, top
            home['width'], home['height'] = right-home['x'], bottom-home['y']
        pieces = whole
        if len(pieces) < 2:
            return None
        return sorted(pieces, key=lambda piece: (-piece['x']-piece['width'], piece['y'])) if len(pieces) <= 16 else None
    boxes = []
    for label, group in groups.items():
        left, top = min(b[0] for b in group), min(b[1] for b in group)
        right, bottom = max(b[2] for b in group), max(b[3] for b in group)
        if (min(right-left, bottom-top) < .6*glyph or label in border
                or np.count_nonzero(labels == label) < 3*(right-left)*(bottom-top)):
            return None
        boxes.append((left, top, right, bottom))
    if sum(blob[4] for group in groups.values() for blob in group) < .7*glyph_ink:
        return None
    # Reading order: right to left, then top to bottom.
    return [dict(region, x=int(left), y=int(top), width=int(right-left), height=int(bottom-top))
            for left, top, right, bottom in sorted(boxes, key=lambda box: (-box[2], box[1]))]


def recover_lobe_lettering(gray, region, silhouette, x0, y0, regions):
    x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
    ink = np.uint8((gray[y0:y0+silhouette.shape[0], x0:x0+silhouette.shape[1]] < 220)
                   & (silhouette != 0))
    _, _, stats, _ = cv2.connectedComponentsWithStats(ink)
    candidates = []
    for bx, by, bw, bh, area in stats[1:]:
        left, top, right, bottom = x0+bx, y0+by, x0+bx+bw, y0+by+bh
        if (area < 4 or max(bw, bh) > max(12, .6*min(width, height))
                or left < x+width and right > x and top < y+height and bottom > y):
            continue
        if any(left < other['x']+other['width'] and right > other['x']
               and top < other['y']+other['height'] and bottom > other['y'] for other in regions):
            continue
        # Without OCR proof, only symmetric compact punctuation dots qualify; hearts and drops are artwork.
        blob = ink[by:by+bh, bx:bx+bw]
        if (max(bw, bh) > max(4, min(width, height)/4) or area < .65*bw*bh
                or min(bw, bh) < .75*max(bw, bh)
                or np.count_nonzero(blob != blob[::-1]) > .2*area
                or np.count_nonzero(blob != blob[:, ::-1]) > .2*area):
            continue
        if bx < 2 or by < 2 or bx+bw+2 > ink.shape[1] or by+bh+2 > ink.shape[0]:
            continue
        if not np.all(silhouette[by-2:by+bh+2, bx-2:bx+bw+2]):
            continue
        candidates.append((left, top, right, bottom))
    groups = []
    for blob in sorted(candidates, key=lambda box: (box[1], box[0])):
        def nearby(other):
            reach = max(12, 2*max(blob[2]-blob[0], blob[3]-blob[1], other[2]-other[0], other[3]-other[1]))
            return ((blob[0] < other[2] and other[0] < blob[2] and blob[1] <= other[3]+reach and other[1] <= blob[3]+reach)
                    or (blob[1] < other[3] and other[1] < blob[3] and blob[0] <= other[2]+reach and other[0] <= blob[2]+reach))
        near = [group for group in groups if any(nearby(other) for other in group)]
        groups = [group for group in groups if group not in near] + [[blob] + [other for group in near for other in group]]
    recovered = []
    for group in groups:
        if not 3 <= len(group) <= 12:
            continue
        sizes = np.asarray([(right-left, bottom-top) for left, top, right, bottom in group])
        centers = np.asarray([((left+right)/2, (top+bottom)/2) for left, top, right, bottom in group])
        along = int(np.argmax(np.ptp(centers, axis=0)))
        gaps = np.diff(np.sort(centers[:, along]))
        if (np.any(sizes.max(axis=0) > 1.5*sizes.min(axis=0))
                or np.ptp(centers[:, 1-along]) > .5*np.median(sizes[:, 1-along])
                or gaps.min() < 1.4*sizes[:, along].max() or gaps.max() > 1.5*gaps.min()):
            continue
        recovered.extend(group)
    if not recovered:
        return None
    left, top = min(x, min(box[0] for box in recovered)), min(y, min(box[1] for box in recovered))
    right, bottom = max(x+width, max(box[2] for box in recovered)), max(y+height, max(box[3] for box in recovered))
    # Expanding around a missed lobe must not import an already detected independent passage.
    if any((other['x'], other['y'], other['width'], other['height']) != (x, y, width, height)
           and left < other['x']+other['width'] and right > other['x']
           and top < other['y']+other['height'] and bottom > other['y'] for other in regions):
        return None
    return dict(region, x=int(left), y=int(top), width=int(right-left), height=int(bottom-top))


def finite_neck_components(silhouette, a, b, sides, offset, whole_columns=False):
    """A finite contour cut must separate the paper supporting both lettering groups."""
    import cv2
    import numpy as np
    cut = np.uint8(silhouette).copy()
    cv2.line(cut, tuple(map(int, a)), tuple(map(int, b)), 0, 3)
    _, labels = cv2.connectedComponents(cut, connectivity=8)
    x, y = offset
    owners = []
    for side in sides:
        yy, xx = np.nonzero(side)
        support = labels[yy+y, xx+x]
        counts = np.bincount(support)
        counts[0] = 0
        owner = int(counts.argmax())
        # The corroborated stepped-column path may retain a glyph clipped by the neck.
        if not owner or (counts[owner] < len(support) * .85 if whole_columns else np.count_nonzero(counts) != 1):
            return None
        owners.append(owner)
    return (labels == owners[0], labels == owners[1]) if owners[0] != owners[1] else None


def ink_crosses_segment(ink, across, along, length, tolerance):
    """A tail's extended line cannot veto a separate, valid neck."""
    import numpy as np
    return np.any(ink & (abs(across) <= tolerance) & (along >= -tolerance) & (along <= length+tolerance))


def lobe_pair(ink, dark, glyph, sides, cut, length, components):
    """Two lobes of one balloon as (lettering boxes in reading order, cut): the right lobe first when they sit side by
    side, else the upper one. None when the paper does not hold the lettering among them: a balloon holds all of its
    lettering, so a glyph-sized mark among the lobes that this paper does not hold is lettering on art or on another
    surface (handwriting across a window), whose notches are no junction. `ink` is the lettering the paper holds,
    `dark` every dark pixel of the detector box and `glyph` the body glyph; a mark on the edge of the detector box is
    neighbouring art or outline that the box cuts.
    The two boxes never overlap: the reader parts a balloon between its lobes by their boxes (cover, placement and
    recognition crop), as every other cut of this file guarantees. Where a loose stroke of one lobe reaches over the
    other's box, the upright or level line that leaves the least lettering on the wrong side parts them: each box
    holds its lobe's lettering on its own side of that line, and any whole mark of the other lobe found there."""
    import cv2
    import numpy as np
    (ax, ay, aw, ah), (bx, by, bw, bh) = boxes = [cv2.boundingRect(np.uint8(side)) for side in sides]
    if ax < bx + bw and bx < ax + aw and ay < by + bh and by < ay + ah:
        # shortcut: one upright or level line; lobes whose lettering interlocks so that every such line cuts a glyph get
        # the line that cuts least. Give each lobe a pixel mask through to the reader when that matters.
        def parting(axis):
            low, high = (np.count_nonzero(side, axis=axis) for side in sides)
            swapped = np.average(np.arange(len(low)), weights=low) > np.average(np.arange(len(high)), weights=high)
            if swapped:
                low, high = high, low
            # Lettering on the wrong side of a line at each position: the low lobe's beyond it, the high lobe's before it.
            wrong = np.r_[0, np.cumsum(high)] + np.r_[np.cumsum(low[::-1])[::-1], 0]
            return int(wrong.min()), axis, int(wrong.argmin()), swapped
        _, axis, at, swapped = min(parting(0), parting(1))
        position = np.indices(ink.shape)[1 - axis]  # x for an upright line, y for a level one
        pieces = []
        for own, other, low_side in ((sides[0], sides[1], not swapped), (sides[1], sides[0], swapped)):
            here = (position < at) == low_side
            _, marks = cv2.connectedComponents(np.uint8(other))
            whole = np.setdiff1d(marks[other & here], marks[other & ~here])
            pieces.append(own & here | other & np.isin(marks, whole))
        if not all(piece.any() for piece in pieces):
            return None
        (ax, ay, aw, ah), (bx, by, bw, bh) = boxes = [cv2.boundingRect(np.uint8(piece)) for piece in pieces]
    left, top, right, bottom = min(ax, bx), min(ay, by), max(ax + aw, bx + bw), max(ay + ah, by + bh)
    _, marks, mark_stats, _ = cv2.connectedComponentsWithStats(np.uint8(dark))
    if any(area >= 4 and .5 * glyph <= max(mw, mh) <= 1.5 * glyph
           and 0 < mx and 0 < my and mx + mw < dark.shape[1] and my + mh < dark.shape[0]
           and mx < right and mx + mw > left and my < bottom and my + mh > top
           and np.count_nonzero(ink[marks == mark]) < .9 * area
           for mark, (mx, my, mw, mh, area) in enumerate(mark_stats[1:], 1)):
        return None
    if bx + bw <= ax or ax + aw <= bx:
        positive_first = bx + bw <= ax
    else:
        positive_first = ay + ah <= by
    return boxes if positive_first else boxes[::-1], (*cut, positive_first, float(length), components)


def notch_neck(silhouette, ink, dark, offset, corners, longest):
    """Two lobes joined at a neck between two notch points, for a neck whose straight cut touches lettering: in
    handwriting a loose stroke of a glyph lies on the line, or the line runs on into the other lobe's lettering. Each
    mark belongs to the paper it lies on. The cut runs on paper from notch to notch; the marks on it add up to less
    than a glyph (this file's convention: .6 of the body glyph and up is a glyph, smaller a dot, a ruby or a loose
    stroke), so a glyph or a run of ruby on the cut is lettering through the neck; every lobe holds a word; and the
    neck pinches as a clean one does, each lobe's paper spanning 1.33 times the cut. `longest` is the narrowest neck
    that lettering runs through: a wider cut cannot bypass it. Returns the two lettering boxes (ink coordinates,
    reading order) and the cut, or None."""
    import cv2
    import numpy as np
    count, marks, stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
    sizes = np.where(stats[:, 4] >= 4, stats[:, 2:4].max(axis=1), 0)
    sizes[0] = 0
    if np.count_nonzero(sizes) < 4:
        return None
    # Ruby, dots and stroke fragments are smaller than the body glyphs; the 90th percentile is a body glyph.
    glyph = float(np.percentile(sizes[sizes > 0], 90))
    rows, columns = np.nonzero(ink)
    mark = marks[rows, columns]
    paper_y, paper_x = np.nonzero(silhouette)
    for length, a, b in sorted(((float(np.hypot(*(b - a))), a, b) for index, a in enumerate(corners) for b in corners[index + 1:]),
                               key=lambda pair: pair[0]):
        if not 0 < length <= longest:
            continue
        dx, dy = (b - a) / length
        margin = max(2, length * .04)
        # On paper from notch to notch: a line that leaves the paper joins the notches of two different necks.
        points = np.rint(a + np.outer(np.arange(margin, length - margin), (dx, dy))).astype(int)
        if not len(points) or not np.all(silhouette[points[:, 1], points[:, 0]]):
            continue
        across = (columns + offset[0] - a[0]) * dy - (rows + offset[1] - a[1]) * dx
        along = (columns + offset[0] - a[0]) * dx + (rows + offset[1] - a[1]) * dy
        if sizes[np.unique(mark[(abs(across) <= margin) & (along >= -margin) & (along <= length + margin)])].sum() >= .6 * glyph:
            continue
        cut = np.uint8(silhouette).copy()
        cv2.line(cut, tuple(map(int, a)), tuple(map(int, b)), 0, 3)
        _, paper = cv2.connectedComponents(cut, connectivity=8)
        shares = np.zeros((count, paper.max() + 1), int)
        np.add.at(shares, (mark, paper[rows + offset[1], columns + offset[0]]), 1)
        shares[:, 0] = 0
        owners = shares.argmax(axis=1)
        lobes = [lobe for lobe in np.unique(owners[sizes > 0]) if lobe]
        # Every lobe holds a word: a lone mark, a column of dots or a ruby is punctuation or a gloss inside one balloon.
        if len(lobes) != 2 or any(np.count_nonzero((owners == lobe) & (sizes > 0)) < 2 or sizes[owners == lobe].max() < .6 * glyph
                                  for lobe in lobes):
            continue
        piece = paper[paper_y, paper_x]
        span = paper_x * dx + paper_y * dy
        if any(np.ptp(span[piece == lobe]) * .75 < length for lobe in lobes):
            continue
        pair = lobe_pair(ink, dark, glyph, [ink & (owners[marks] == lobe) for lobe in lobes], (a, b), length,
                         [paper == lobe for lobe in lobes])
        if pair is not None:
            return pair
    return None


def notch_corridor(silhouette, ink, dark, offset, corners, reach):
    """Two lobes found from a notch point of the balloon outline, for a junction no straight cut between two notches
    passes: the widest clear corridor through the lettering that starts at a notch. Each lobe keeps its own margin, so
    the lettering of two lobes stands more than a full glyph apart: 1.2 glyphs, where the widest gap between the
    columns of one block measures 0.36 glyph at the median and under one glyph in 99 blocks of 100 (1,345 blocks of
    303 saved pages). The cut along the corridor must part the paper under the two groups. `ink` is the lettering this
    paper holds and `dark` every dark pixel of the detector box. Returns the two lettering boxes (ink coordinates,
    reading order) and the cut, or None."""
    import cv2
    import numpy as np
    # shortcut: straight cuts on closed paper (this corridor, then `notch_neck`). A neck with no straight cut on paper
    # between its notch points and a balloon whose broken outline lets its paper run into the page stay whole; search a
    # path between the notch points when those matter.
    # A speech tail leaves two corners close together at its base; the notches where lobes join stand apart.
    notches = [corner for corner in corners
               if all(np.hypot(*(corner - other)) >= .15 * reach for other in corners if other is not corner)]
    _, labels, stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
    sizes = np.where(stats[:, 4] >= 4, stats[:, 2:4].max(axis=1), 0)
    sizes[0] = 0
    if not 1 <= len(notches) <= 6 or np.count_nonzero(sizes) < 4:
        return None
    # Ruby, dots and stroke fragments are smaller than the body glyphs; the 90th percentile is a body glyph.
    glyph = float(np.percentile(sizes[sizes > 0], 90))
    if glyph < 8:
        return None
    rows, columns = np.nonzero(ink)
    px, py = columns + offset[0], rows + offset[1]
    owner = labels[rows, columns]
    angles = np.deg2rad(np.arange(0, 180, 3))
    corridors = []
    for notch in notches:
        distance = np.outer(np.sin(angles), px - notch[0]) - np.outer(np.cos(angles), py - notch[1])
        positive = distance >= 0
        share = positive.mean(axis=1)
        for index in np.flatnonzero((share >= .1) & (share <= .9)):
            gap = distance[index][positive[index]].min() - distance[index][~positive[index]].max()
            if gap >= max(12, 1.2 * glyph):
                corridors.append((gap, index, notch, positive[index]))
    for gap, index, notch, positive in sorted(corridors, key=lambda corridor: -corridor[0]):
        # Every lobe holds a word: a lone mark, a column of dots or a ruby is punctuation or a gloss inside one balloon.
        if any(len(marks) < 2 or sizes[marks].max() < .6 * glyph
               for marks in (np.unique(owner[positive]), np.unique(owner[~positive]))):
            continue
        direction = np.array([np.cos(angles[index]), np.sin(angles[index])])
        if np.mean((px - notch[0]) * direction[0] + (py - notch[1]) * direction[1]) < 0:
            direction = -direction
        # The cut runs from the notch across the paper, toward the lettering, to the far side of the outline.
        points = np.rint(notch + np.outer(np.arange(1, int(np.hypot(*silhouette.shape))), direction)).astype(int)
        inside = ((points[:, 0] >= 0) & (points[:, 0] < silhouette.shape[1])
                  & (points[:, 1] >= 0) & (points[:, 1] < silhouette.shape[0]))
        inside[inside] = silhouette[points[inside, 1], points[inside, 0]] != 0
        entered = np.flatnonzero(inside)
        if not len(entered) or entered[0] > 3 or inside[entered[0]:].all():
            continue
        length = int(entered[0] + np.argmin(inside[entered[0]:]))
        mask = np.zeros_like(ink)
        mask[rows, columns] = positive
        sides = (ink & mask, ink & ~mask)
        cut = (notch - 3 * direction, notch + (length + 3) * direction)
        components = finite_neck_components(silhouette, *cut, sides, offset)
        if components is None:
            continue
        pair = lobe_pair(ink, dark, glyph, sides, cut, length, components)
        if pair is not None:
            return pair
    return None


def visual_regions(image, regions, _depth=0, _paper_clip=None, _corners=False, _recover=True, _gray=None, _paragraphs=True,
                   check=lambda: None, _paper=None):
    # Crop reductions revisit the same page pixels; one scalar plane preserves every contour decision.
    if not regions:
        return []
    if _gray is None:
        _gray = darkest(image)
    result, inverse = [], None
    for region in regions:
        check()
        x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
        pad = max(32, min(width, height)*2)
        # Keep detector bounds intact and budget the context with its eight-pixel OCR proof border.
        while True:
            x0, y0 = max(0, x-pad), max(0, y-pad)
            x1, y1 = min(image.shape[1], x+width+pad), min(image.shape[0], y+height+pad)
            if (x1-x0+16)*(y1-y0+16) <= 2_000_000 or pad == 32:
                break
            pad = max(32, pad//2)
        # Restore must prove the context used to judge an independent region, including any clipped continuation.
        if (x1-x0+16)*(y1-y0+16) <= 2_000_000:
            region = dict(region, sourceEvidenceBounds=[x0, y0, x1-x0, y1-y0])
        if _paper is None and _paper_clip is None and width >= height*1.5 and not any(key in region for key in
                ('foldColumn', 'recognitionPerspective', 'recognitionAffine')):
            # Reuse the same contour test for horizontal chains; rotate only a bounded geometry crop.
            if (x1-x0+16)*(y1-y0+16) <= 2_000_000:
                rotated = cv2.rotate(image[y0:y1, x0:x1], cv2.ROTATE_90_CLOCKWISE)
                # Recovery needs all independently detected regions, which this grouping-only crop does not carry.
                children = visual_regions(rotated, [dict(x=y1-y-height, y=x-x0, width=height, height=width)], _recover=False,
                                          _gray=cv2.rotate(_gray[y0:y1, x0:x1], cv2.ROTATE_90_CLOCKWISE))
                if len(children) > 1 and 'passageId' not in children[0]:
                    # Separate balloons along a horizontal box: independent regions, in reading order.
                    for child in children:
                        result.append(dict(region, x=x0+child['y'], y=y1-child['x']-child['width'],
                                           width=child['height'], height=child['width']))
                    continue
                if len(children) > 1:
                    cx, cy, cw, ch = children[0]['sourceEvidenceBounds']
                    evidence = list(map(int, [x0+cy, y1-cx-cw, ch, cw]))
                    proof = ('membershipEvidence', 'membershipConfidence', 'containerCompleteness')
                    lobes = []
                    for child in reversed(children):
                        lobe = dict(x=x0+child['y'], y=y1-child['x']-child['width'], width=child['height'], height=child['width'],
                                    **{key: child[key] for key in proof})
                        # The rotated pass cuts one neck per clear lettering gap and a deeper neighbouring neck can take
                        # that cut, so a chain of three lobes comes back as two. Each lobe is examined once more upright.
                        nested = visual_regions(image, [lobe], _depth+1, _recover=False, _gray=_gray) if _depth < 4 else []
                        lobes.extend(nested if len(nested) > 1 and all('passageId' in part for part in nested) else [lobe])
                    for order, lobe in enumerate(lobes):
                        result.append(dict(**strip_origin(region), vertical=True, passageId=f'joined:{x}:{y}', passageOrder=order,
                                           passageCount=len(lobes), sourceEvidenceBounds=evidence,
                                           **{key: lobe[key] for key in ('x', 'y', 'width', 'height', *proof)}))
                    continue
        parts = recognition_parts(image, region, all_separators=True)
        boxes = [bounds for _, bounds in parts]
        diagonal = len(boxes) < 2
        if any(box is None for box in boxes) or region.get('foldColumn'):
            result.append(region)
            continue
        # ponytail: bounded, neutral-paper contours; dark and open chains remain unsplit.
        if (x1-x0+16)*(y1-y0+16) > 2_000_000:
            result.append(region)
            continue
        if _paper is not None:
            x0, y0, x1, y1, labels, selected, open_support = _paper
            label = selected[0]
        while _paper is None:
            # Light screentone leaves white gaps between its dots that chain a balloon to the whole panel; an opening
            # keeps solid paper only.
            _, paper = cv2.threshold(_gray[y0:y1, x0:x1], 231, 1, cv2.THRESH_BINARY)
            paper = cv2.morphologyEx(paper, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
            if _paper_clip is not None:
                cx, cy, clipped, _ = _paper_clip
                support = np.zeros_like(paper)
                left, top = max(x0, cx), max(y0, cy)
                right, bottom = min(x1, cx+clipped.shape[1]), min(y1, cy+clipped.shape[0])
                if right > left and bottom > top:
                    support[top-y0:bottom-y0, left-x0:right-x0] = clipped[top-cy:bottom-cy, left-cx:right-cx]
                paper &= support
            _, labels = cv2.connectedComponents(paper)
            selected = []
            for bx, by, bw, bh in boxes:
                counts = np.bincount(labels[by-y0:by-y0+bh, bx-x0:bx-x0+bw].ravel(), minlength=1)
                counts[0] = 0
                selected.append(int(counts.argmax()) if counts.max() > bw*bh*.5
                                else lettering_paper(_gray[by:by+bh, bx:bx+bw], labels, bx-x0, by-y0))
            label = selected[0]
            if not label or len(set(selected)) != 1:
                break
            open_support = any((edge == label).any() for edge in (labels[0], labels[-1], labels[:, 0], labels[:, -1]))
            # A balloon larger than the first context window only looks open; observe more paper before
            # treating it as an open container, within the same pixel budget.
            grown = (max(0, x-pad*2), max(0, y-pad*2), min(image.shape[1], x+width+pad*2), min(image.shape[0], y+height+pad*2))
            if (not open_support or _paper_clip is not None or grown == (x0, y0, x1, y1)
                    or (grown[2]-grown[0]+16)*(grown[3]-grown[1]+16) > 2_000_000):
                break
            pad *= 2
            x0, y0, x1, y1 = grown
        region = dict(region, sourceEvidenceBounds=[x0, y0, x1-x0, y1-y0])
        if label and len(set(selected)) == 1 and open_support and _paper_clip is None and not _corners and _recover \
                and lobed_lettering(_gray[y:y+height, x:x+width] < 220):
            children = sealed_lobes(image, _gray, region, sealed_papers(_gray[y0:y1, x0:x1], labels == label, (x-x0, y-y0, width, height)),
                                    x0, y0, regions, _depth)
            # A paper that parts its lettering without the bridge keeps what is known of it.
            if children is not None and len(visual_regions(image, [region], _depth, _recover=False, _gray=_gray, check=check)) > 1:
                children = None
            if children is not None:
                result.extend(children)
                continue
        if not label or len(set(selected)) != 1:
            # One detector box over lettering in separate balloons (no paper joins them): one region per balloon.
            if _paper_clip is None and (pieces := paper_pieces(image, _gray, region, labels, x0, y0, regions)):
                result.extend(pieces)
                continue
            # A dark balloon with light lettering: the same look on the negative, taken only for lobes of one closed balloon.
            if not label and _depth == 0 and _paper_clip is None and _recover and np.median(_gray[y:y+height, x:x+width]) < 64 \
                    and lobed_lettering(_gray[y:y+height, x:x+width] > 128):
                if inverse is None:
                    inverse = 255-image
                    inverse_gray = darkest(inverse)
                children = visual_regions(inverse, [region], _recover=False, _gray=inverse_gray)
                if len(children) > 1 and all(child.get('membershipConfidence') == 'Confirmed'
                                             and child.get('containerCompleteness') == 'Complete' for child in children):
                    result.extend(children)
                    continue
            result.append(region)
            continue
        if diagonal and _paper_clip is None and (pieces := paper_pieces(image, _gray, region, labels, x0, y0, regions)):
            result.extend(pieces)
            continue
        silhouette = (labels == label).view(np.uint8)
        sx, sy, sw, sh = cv2.boundingRect(silhouette)
        clipped_view = x0+sx == 0 or y0+sy == 0 or x0+sx+sw == image.shape[1] or y0+sy+sh == image.shape[0]
        contours, _ = cv2.findContours(silhouette, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        cv2.drawContours(silhouette, contours, -1, 1, cv2.FILLED)
        on_paper = silhouette[y-y0:y-y0+height, x-x0:x-x0+width]
        regained = edge_glyphs(_gray, (x, y, width, height), on_paper != 0)
        if regained.any():
            # They are paper too: a glyph left out of it bites a false notch into the outline.
            on_paper |= cv2.dilate(np.uint8(regained), np.ones((5, 5), np.uint8))
            contours, _ = cv2.findContours(silhouette, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
            cv2.drawContours(silhouette, contours, -1, 1, cv2.FILLED)
        ink = (_gray[y:y+height, x:x+width] < 220) & (on_paper != 0)
        source_closed = not open_support and (_paper_clip is None or _paper_clip[3])
        region = contain_lettering(dict(region, sourceEvidenceBounds=list(map(int, [x0+sx, y0+sy, sw, sh]))))
        if source_closed and _paper_clip is None and not _corners and _recover:
            expanded = recover_lobe_lettering(_gray, region, silhouette, x0, y0, regions)
            if expanded is not None:
                children = visual_regions(image, [expanded], _depth, (x0, y0, silhouette, True), _corners=True, _gray=_gray)
                if len(children) > 1 and all(child.get('membershipConfidence') == 'Confirmed'
                                            and child.get('containerCompleteness') == 'Complete' for child in children):
                    result.extend(children)
                    continue
        paragraphs = _paragraph_bounds(ink) if source_closed and _paragraphs else None
        stepped = source_closed and not paragraphs and stepped_columns(ink)
        if not diagonal:
            # Recognition separators can hide an offset neck inside one former child.
            # Use only actual lettering inside this observed connected contour.
            ink_boxes = []
            for bx, by, bw, bh in boxes:
                part_ink = ((_gray[by:by+bh, bx:bx+bw] < 220)
                            & (silhouette[by-y0:by-y0+bh, bx-x0:bx-x0+bw] != 0))
                if np.count_nonzero(part_ink) >= 16:
                    tx, ty, tw, th = cv2.boundingRect(np.uint8(part_ink))
                    ink_boxes.append((bx+tx, by+ty, tw, th))
            diagonal = any(b[0]+b[2] <= a[0] for a, b in zip(ink_boxes, ink_boxes[1:]))
        if diagonal or _corners or paragraphs or stepped:
            contour = max(contours, key=cv2.contourArea)
            hull = cv2.convexHull(contour, returnPoints=False)
            try:
                defects = cv2.convexityDefects(contour, hull) if len(hull) >= 3 else None
            except cv2.error:
                # Self-touching paper contours can have non-monotonic hull indices.
                if diagonal or _corners:
                    result.append(region)
                    continue
                paragraphs = None
                defects = None
            corners = [] if defects is None else [contour[far, 0] for _, _, far, depth in defects[:, 0]
                                                  if depth/256 >= min(sw, sh)*.08]
            poly = cv2.approxPolyDP(contour, 3, True)[:, 0]
            edges = np.roll(poly, -1, axis=0) - poly
            lengths = np.hypot(*edges.T)
            # Local notches can disappear behind a hull spanning paper connected to artwork.
            runs = np.flatnonzero(np.diff(np.r_[False, ink.any(axis=0), False]))
            glyph = float(np.median(runs[1::2]-runs[::2])) if len(runs) else 0
            _, _, glyph_stats, _ = cv2.connectedComponentsWithStats(np.uint8(ink))
            sizes = [max(bw, bh) for _, _, bw, bh, size in glyph_stats[1:]
                     if size >= 4 and max(bw, bh) <= .6*min(width, height)]
            if sizes:
                glyph = min(glyph, float(np.median(sizes)))
            notch_poly = cv2.approxPolyDP(contour, max(3, .2*glyph), True)[:, 0]
            notch_edges = np.roll(notch_poly, -1, axis=0)-notch_poly
            notch_lengths = np.hypot(*notch_edges.T)
            after = np.roll(notch_edges, -1, axis=0)
            turns = notch_edges[:, 0]*after[:, 1] - notch_edges[:, 1]*after[:, 0]
            area = np.sum(poly[:, 0]*np.roll(poly[:, 1], -1) - poly[:, 1]*np.roll(poly[:, 0], -1))
            chord = np.hypot(*(notch_edges+after).T)
            depths = np.abs(turns)/np.maximum(1, chord)
            local = np.roll(notch_poly, -1, axis=0)[(turns*area < 0)
                & (depths >= max(4, (.25 if source_closed and wide_gap(column_gaps(ink)) else .5)*glyph))
                & (notch_lengths >= .5*glyph) & (np.roll(notch_lengths, -1) >= .5*glyph)]
            local = [corner for corner in local if y-y0-2*glyph <= corner[1] <= y-y0+height+2*glyph
                     and x-x0 <= corner[0] <= x-x0+width]
            # Preserve proven separators; a recursive child with only one hull corner still needs its missing notch.
            if source_closed and not paragraphs and (_depth == 0 or _corners or len(corners) < 2) and 0 < len(local) <= 6:
                for corner in local:
                    if all(np.hypot(*(corner-other)) > max(4, .5*glyph) for other in corners):
                        corners.append(corner)
            if lengths[np.abs(edges).min(axis=1) <= 2].sum() >= .9*lengths.sum() or len(corners) > 6:
                paragraphs = None
        if diagonal or _corners or paragraphs or stepped:
            yy, xx = np.indices(ink.shape)
            total_ink = np.count_nonzero(ink)
            candidates = []
            candidate_lines = []
            candidate_pinch = []
            shortest_neck = shortest_clear = float("inf")
            steps, overlaps = [], []
            # Only a closed outline: web cards and page chrome are rectilinear paper that runs on into the page.
            if not open_support and lengths[np.abs(edges).min(axis=1) <= 2].sum() >= .9*lengths.sum():
                # Stepped narration boxes (a rectilinear outline): a box ends where its edge steps at a gap between
                # lettering columns or rows; a gap with no step beside it is spacing inside one box.
                # Every inward corner of the outline: hull defects report only the deepest one of a staircase.
                after = np.roll(edges, -1, axis=0)
                turns = edges[:, 0]*after[:, 1] - edges[:, 1]*after[:, 0]
                area = np.sum(poly[:, 0]*np.roll(poly[:, 1], -1) - poly[:, 1]*np.roll(poly[:, 0], -1))
                inward = np.roll(poly, -1, axis=0)[(turns*area < 0) & (lengths >= 8) & (np.roll(lengths, -1) >= 8)]
                # Two boxes that overlap at a corner step at both ends of the overlap, and their lettering parts anywhere in
                # it: each side of the gap then lies in a box of its own.
                junctions = [(inward[k], min(np.delete(inward, k, axis=0), key=lambda other: np.hypot(*(inward[k]-other))))
                             for k in range(len(inward))] if len(inward) > 1 else []
                spots = np.argwhere(ink)[:, ::-1] + (x-x0, y-y0)
                def parted(axis, start, stop):
                    before = spots[:, axis] <= start
                    for a, b in junctions:
                        (ax, ay), (bx, by) = sorted((a, b), key=lambda corner: corner[1])
                        if not min(a[axis], b[axis]) <= start < stop <= max(a[axis], b[axis]):
                            continue
                        right = 1 if ax < bx else -1  # the upper box lies to the right of the lower one, or to its left
                        upper = ((spots[:, 0]-ax)*right >= -2) & (spots[:, 1] <= by+2)
                        lower = ((spots[:, 0]-bx)*right <= 2) & (spots[:, 1] >= ay-2)
                        if upper[before].all() and lower[~before].all() or lower[before].all() and upper[~before].all():
                            return True
                    return False
                def line(lines, at, step):
                    # The lettering line (column or row) next to a gap, and where its glyphs start and end.
                    end = at
                    while 0 <= end+step < lines.shape[1] and solid[end+step]:
                        end += step
                    lo, hi = sorted((at, end))
                    along = np.flatnonzero(lines[:, lo:hi+1].any(axis=1))
                    return hi-lo+1, along[0], along[-1]
                for axis in (0, 1):
                    offset = (x-x0, y-y0)[axis]
                    lines = ink if axis == 0 else ink.T
                    solid = np.count_nonzero(lines, axis=0) >= 3  # a stray ink pixel is no lettering line
                    filled = np.flatnonzero(solid)
                    for start, stop in zip(filled, filled[1:]):
                        at_corner = any(start-4 <= corner[axis]-offset <= stop+4 for corner in inward)
                        # Between corners only a gap that clears the cut's own margin: a narrower one would keep the cut from
                        # corner to corner from its turn and then fail.
                        if stop-start < 4 or not (at_corner or stop-start >= 6 and parted(axis, start+offset, stop+offset)):
                            continue
                        # Lines of one box start and end together; the next box's lettering is offset at both ends.
                        (thick_a, first_a, last_a), (thick_b, first_b, last_b) = line(lines, start, -1), line(lines, stop, 1)
                        if min(abs(first_a-first_b), abs(last_a-last_b)) >= .5*min(thick_a, thick_b) >= 4:
                            cut = (start+stop)//2+offset
                            (steps if at_corner else overlaps).append((np.array([cut, 0]), np.array([cut, 1])) if axis == 0
                                         else (np.array([0, cut]), np.array([1, cut])))
            steps = steps or overlaps  # A gap at a corner is the better proof.
            # ponytail: at most 16 concavities; use a contour graph if complex outlines need splitting. A staircase piece
            # can keep one step but only one hull concavity.
            if not paragraphs and not steps and not 1 <= len(corners) <= 16:
                result.append(region)
                continue
            # Whole columns per side only when no clean cut stands: a waist whose straight cut clips the lower lobe's
            # first glyphs (stepped lobes).
            for columnwise_pass in (False, True):
                if columnwise_pass and (candidates or not stepped or steps):
                    break
                for a, b in steps or [(a, b) for index, a in enumerate(corners) for b in corners[index+1:]]:
                    offset_column = False
                    dx, dy = b-a
                    length = float(np.hypot(dx, dy))
                    if not steps and not 0 < length <= max(sw, sh)*.7:
                        continue
                    distance = ((xx+x-x0-a[0])*dy - (yy+y-y0-a[1])*dx)/length
                    sides = (ink & (distance > 0), ink & (distance < 0))
                    if any(np.count_nonzero(side) < 16 for side in sides):
                        continue
                    if np.any(ink & (abs(distance) <= (2 if steps else max(2, length*.04)))):
                        # Two lobes whose columns step at the waist: the straight cut clips the lower lobe's first glyphs,
                        # but each whole column lies on one side; the pinch test below still decides.
                        columnwise = column_sides(ink, distance, total_ink) if columnwise_pass else None
                        if columnwise_pass and columnwise is None and source_closed and 2 <= len(corners) <= 6:
                            columnwise = column_sides(ink, distance, total_ink, offset=True)
                            offset_column = columnwise is not None
                        if columnwise is not None:
                            sides = columnwise
                        else:
                            # A line through lettering is a narrower neck that vetoes a wider clear cut only when it
                            # divides the lettering; one that clips a column's last glyph runs from a corner to a tail.
                            along_ink = ((xx+x-x0-a[0])*dx + (yy+y-y0-a[1])*dy)/length
                            tolerance = 2 if steps else max(2, length*.04)
                            if (ink_crosses_segment(ink, distance, along_ink, length, tolerance)
                                    and all(np.count_nonzero(side) >= total_ink*.15 for side in sides)
                                    and (steps or finite_neck_components(silhouette, a, b, sides, (x-x0, y-y0)) is not None)):
                                shortest_neck = min(shortest_neck, length)
                            continue
                    components = None if steps else finite_neck_components(
                        silhouette, a, b, sides, (x-x0, y-y0), whole_columns=columnwise_pass)
                    if not steps and components is None:
                        continue
                    shortest_neck = min(shortest_neck, length)
                    # A neck pinches: each lobe is wider along the cut than the cut itself. Two columns of one
                    # balloon (a thought cloud's scallops give it concave corners) only have a full-height gap.
                    # Lobes joined along a wide, shallow notch pinch less: 1.33x the cut suffices (a scalloped cloud reaches 1.30).
                    paper_y, paper_x = np.nonzero(silhouette)
                    across = ((paper_x-a[0])*dy - (paper_y-a[1])*dx)/length
                    along = ((paper_x-a[0])*dx + (paper_y-a[1])*dy)/length
                    spans = [np.ptp(along[side]) for side in (across > 0, across < 0) if np.any(side)]
                    # Two speakers' sentences in one balloon of two shallow lobes: the cut also runs through a lettering
                    # gap far wider than the spacing between columns, so 1.1x the cut suffices. A thought cloud's even
                    # scallops (more than six notches) never count.
                    vertical_cut = abs(dx) < abs(dy)
                    clear_gap = np.min(distance[sides[0]]) - np.max(distance[sides[1]])
                    gaps = column_gaps(ink, 0 if vertical_cut else 1)
                    spacing = sorted(stop - start for start, stop in gaps)
                    grouped = (len(corners) <= 6 and wide_gap(gaps)
                               and clear_gap >= max(12, 2.5 * spacing[len(spacing) // 2 - (len(spacing) % 2 == 0)]))
                    if not steps and any(span * (.9 if grouped or offset_column else .75) < length for span in spans):
                        continue
                    lettering = []
                    for side in sides:
                        tx, ty, tw, th = cv2.boundingRect(np.uint8(side))
                        lettering.append((x+tx, y+ty, tw, th))
                    positive, negative = lettering
                    # Reading order: the right lobe first when the lobes sit side by side; the upper box first when
                    # stepped narration boxes stack.
                    if negative[0]+negative[2] <= positive[0]:
                        positive_first = True
                    elif positive[0]+positive[2] <= negative[0]:
                        positive_first = False
                    elif positive[1]+positive[3] <= negative[1]:
                        positive_first = True
                    elif negative[1]+negative[3] <= positive[1]:
                        positive_first = False
                    else:
                        continue
                    lettering = [positive, negative] if positive_first else [negative, positive]
                    shortest_clear = min(shortest_clear, length)
                    if lettering not in candidates:
                        candidates.append(lettering)
                        candidate_lines.append((a, b, positive_first, length, components))
                        # A step cut that leaves box-shaped pieces beats one that leaves an L.
                        candidate_pinch.append(sum(np.count_nonzero(side) / (np.ptp(paper_x[side])+1) / (np.ptp(paper_y[side])+1)
                                                   for side in (across > 0, across < 0)) if steps else min(spans) / length)
            # Neutral paper touching the viewport proves no continuation. Only an
            # observed lettering-partition neck makes an open association unresolved.
            if open_support and shortest_clear < float('inf'):
                region = dict(region, containerCompleteness='Incomplete' if clipped_view else 'Unknown',
                              membershipEvidence='Unknown', membershipConfidence='Unknown')
            # When no clean neck cut stands: a closed cloud or bumpy balloon (not a rectangular box) has no straight neck
            # between notches, but each of its sentences is a column group set apart by a gap 2.4 times the usual
            # spacing, with a notch of the outline in line with it (a cloud of lobes has three to six, tails aside;
            # a thought cloud's even scallops are more).
            rectilinear = lengths[np.abs(edges).min(axis=1) <= 2].sum() >= .9*lengths.sum()
            if not steps and not open_support and not rectilinear and (not candidates or shortest_clear != shortest_neck):
                gaps = column_gaps(ink)
                spacing = sorted(stop - start for start, stop in gaps)
                usual = spacing[len(spacing) // 2 - (len(spacing) % 2 == 0)] if len(spacing) >= 3 else 0
                # A speech tail leaves two corners close together at its base; a cloud's notches stand apart.
                notches = [corner for corner in corners if all(np.hypot(*(corner - other)) >= .15 * min(sw, sh)
                                                               for other in corners if other is not corner)]
                def aligned(start, stop):
                    return [corner for corner in notches if abs(corner[0] + x0 - x - (start + stop) / 2) <= (stop - start) / 2 + 12]

                def waist(start, stop):
                    # A notch above the lettering and one below it, in line with the gap: two lobes pinched together.
                    ys = [corner[1] + y0 for corner in aligned(start, stop)]
                    return any(cy < y + .25 * height for cy in ys) and any(cy > y + .75 * height for cy in ys)
                cuts = [x + (start + stop) // 2 for start, stop in gaps if usual and stop - start >= max(12, 2.4 * usual)
                        and aligned(start, stop) and (3 <= len(notches) <= 6 or waist(start, stop))]
                groups = []
                for left, right in zip([x, *cuts], [*cuts, x + width]):
                    part = ink[:, left - x:right - x]
                    # Each group is a sentence, not a stray mark or a ruby glyph: a tenth of the lettering at least.
                    if np.count_nonzero(part) >= max(16, total_ink * .1):
                        tx, ty, tw, th = cv2.boundingRect(np.uint8(part))
                        groups.append((left + tx, y + ty, tw, th))
                # Each group is a sentence; the reader wants two sentences of one oval as two captions too. A lone cut
                # (two groups, no cloud of lobes) needs a gap of one and a half columns: the line breaks of one sentence
                # (もしかして… / 生徒の…) are closer.
                runs = [stop - start for start, stop in zip([0, *(stop for _, stop in gaps)], [start for start, _ in gaps] + [width])]
                lone = len(cuts) == 1 and not any(stop - start >= 1.5 * max(runs) or waist(start, stop) for start, stop in gaps
                                                  if x + (start + stop) // 2 == cuts[0])
                if cuts and not lone and len(groups) == len(cuts) + 1:
                    for order, box in enumerate(reversed(groups)):
                        result.append(dict(zip(('x', 'y', 'width', 'height'), map(int, box)), vertical=True, **strip_origin(region),
                                           passageId=f'joined:{x}:{y}', passageOrder=order, passageCount=len(groups),
                                           membershipEvidence='Unknown' if open_support and clipped_view else 'ObservedContainerConnection', membershipConfidence='Unknown' if open_support and clipped_view else 'Confirmed',
                                           containerCompleteness=('Incomplete' if clipped_view else 'Unknown') if open_support else 'Complete', sourceEvidenceBounds=list(map(int, [x0+sx, y0+sy, sw, sh]))))
                    continue
            # The notch points still mark the junction where no straight notch-to-notch cut stands: lobes that sit
            # diagonally clip each other's lettering on that line, and a balloon cut by the panel frame or with a tail on
            # its junction shows one notch only. Failing a corridor, a neck between two notch points whose cut only
            # touches a loose stroke still parts the paper under two words.
            if (not candidates or shortest_clear != shortest_neck) and not paragraphs and not steps and source_closed and not rectilinear:
                dark = _gray[y:y+height, x:x+width] < 220
                lobes = (notch_corridor(silhouette, ink, dark, (x-x0, y-y0), corners, min(sw, sh))
                         or notch_neck(silhouette, ink, dark, (x-x0, y-y0), corners, min(shortest_neck, max(sw, sh)*.7)))
                if lobes is not None:
                    candidates = [[(x+bx, y+by, bw, bh) for bx, by, bw, bh in lobes[0]]]
                    candidate_lines, candidate_pinch = [lobes[1]], [1.]
                    shortest_clear = shortest_neck = lobes[1][3]
            # A wider tail cut cannot bypass lettering across the actual narrower neck; qualified paragraphs prove their own clear separator.
            if not candidates or shortest_clear != shortest_neck:
                if not paragraphs:
                    result.append(region)
                    continue
                # Each group is a lobe of one passage: a sentence running on across the gap is still translated whole
                # and its Thai distributed over the lobes (the reader wants the lobes split).
                lettering = [(x+bx, y+by, bw, bh) for bx, by, bw, bh in paragraphs]
            # Several clear cuts (a three-lobe balloon, or a neck plus a tail): take the deepest pinch; the recursion
            # below finds any further neck inside each lobe.
            else:
                best = max(range(len(candidates)), key=lambda index: candidate_pinch[index])
                lettering = candidates[best]
            # Revisit only source-verified children, bounded by the passage budget.
            # A nested neck may expose a third lobe; recognition cuts alone cannot.
            if candidates and shortest_clear == shortest_neck and _depth < 4:
                children = []
                a, b, positive_first, cut_length, components = candidate_lines[best]
                yy_support, xx_support = np.indices(silhouette.shape)
                distance_support = (xx_support-a[0])*(b[1]-a[1]) - (yy_support-a[1])*(b[0]-a[0])
                for child_index, box in enumerate(lettering):
                    child = dict(zip(('x', 'y', 'width', 'height'), map(int, box)))
                    positive = positive_first if child_index == 0 else not positive_first
                    partition = silhouette & np.uint8(components[0 if positive else 1] if components is not None
                                                      else distance_support > 0 if positive else distance_support < 0)
                    # A whole-column cut owns the clipped glyph too, including its punctuation and ruby.
                    bx, by, bw, bh = box
                    partition[by-y0:by-y0+bh, bx-x0:bx-x0+bw] = silhouette[by-y0:by-y0+bh, bx-x0:bx-x0+bw]
                    parts = visual_regions(image, [child], _depth+1, (x0, y0, partition, source_closed),
                                           _gray=_gray, _corners=not _paragraphs, _paragraphs=_paragraphs)
                    children.extend((part['x'], part['y'], part['width'], part['height']) for part in parts)
                if len(children) > 16:
                    result.append(region)
                    continue
                lettering = children
            # Paper that runs on into the art (a balloon touching white areas) is still a whole, visible balloon; only a
            # balloon cut by the view edge may continue out of sight and stays unresolved.
            for order, box in enumerate(lettering):
                result.append(dict(zip(('x', 'y', 'width', 'height'), map(int, box)), vertical=True, **strip_origin(region),
                                   passageId=f'joined:{x}:{y}', passageOrder=order, passageCount=len(lettering),
                                   membershipEvidence='Unknown' if open_support and clipped_view else 'ObservedContainerConnection', membershipConfidence='Unknown' if open_support and clipped_view else 'Confirmed',
                                   containerCompleteness=('Incomplete' if clipped_view else 'Unknown') if open_support else 'Complete', sourceEvidenceBounds=list(map(int, [x0+sx, y0+sy, sw, sh]))))
            continue
        widths = silhouette.sum(axis=1)
        gap_rows = np.all(_gray[y:y+height, x:x+width] >= 220, axis=1)
        cuts = set()
        pinches = []
        for box in boxes[:-1]:
            center = box[1]+box[3]-y0
            lo, hi = max(y-y0+width//2, center-width), min(y+height-y0-width//2, center+width+1)
            band = widths[lo:hi]
            # The neck lies beside this lettering gap. Elsewhere in the band a dent of the outline or the neck of another
            # lobe can be as narrow or narrower, and would take the cut.
            first = last = box[1]+box[3]-y
            while first > 0 and gap_rows[first-1]:
                first -= 1
            while last < height-1 and gap_rows[last+1]:
                last += 1
            start = max(lo, first+y-y0-max(12, width//4))
            beside = widths[start:min(hi, last+y-y0+max(12, width//4)+1)]
            if not len(beside) or band.min() <= 0 or beside.min() >= .85*band.max():
                continue
            neck = beside.min()
            cut = int(np.median(np.flatnonzero(beside == neck)))+start+y0
            # A neck is narrower than the paper on both sides, or the paper steps abruptly there (stacked narration
            # boxes of different widths); a balloon that only tapers toward one end is neither.
            above, below = widths[y-y0:cut-y0], widths[cut-y0+1:y+height-y0]
            near = widths[max(0, cut-y0-width):cut-y0+width+1].astype(int)
            # A box edge: a jump between two runs of near-constant width (a tail or a slanted outline is not flat).
            step = any(abs(near[j+3]-near[j]) >= .12*band.max() and len(near[max(0, j-8):j+1]) >= 6
                       and len(near[j+4:j+10]) >= 6 and np.ptp(near[max(0, j-8):j+1]) <= 4 and np.ptp(near[j+4:j+10]) <= 4
                       for j in range(len(near)-3))
            if not step and (not len(above) or not len(below) or neck >= .93*min(above.max(), below.max())):
                continue
            # A lobe neck may have border ink at its sides, never lettering across its center. The narrowest row can
            # graze the last glyph of a lobe; any clear row within the narrow part of the neck marks the same cut.
            def clear(row):
                # Only the balloon interior counts: an offset neck curves its outline through the middle columns.
                inside = np.flatnonzero(silhouette[row-y0])
                if len(inside) < 8:
                    return False
                left, right = inside[0]+x0+4, inside[-1]+x0-3
                return right > left and not np.any(_gray[row, left:right] < 220)
            if not clear(cut):
                narrow = [int(r)+lo+y0 for r in np.flatnonzero(band <= neck*1.15)]
                narrow = [r for r in narrow if abs(r-cut) <= max(12, width//4) and clear(r)]
                if not narrow:
                    continue
                cut = min(narrow, key=lambda r: abs(r-cut))
            cuts.add(cut)
            pinches.append(neck / band.max())
        necks = []
        for cut in sorted(cuts):
            if necks and cut-necks[-1] < max(12, width/4):
                necks[-1] = (necks[-1]+cut)//2
            else:
                necks.append(cut)
        # Open paper has ragged edges; only a real pinch, not a slight narrowing, suggests another lobe.
        if open_support and necks and min(pinches) <= .6:
            region = dict(region, containerCompleteness='Incomplete' if clipped_view else 'Unknown',
                          membershipEvidence='Unknown', membershipConfidence='Unknown')
        elif open_support:
            necks = []
        edges = [y, *necks, y+height]
        boxes = [(x, start, width, stop-start) for start, stop in zip(edges, edges[1:])]
        lettering = []
        for bx, by, bw, bh in boxes:
            ink = ((_gray[by:by+bh, bx:bx+bw] < 220)
                   & (silhouette[by-y0:by-y0+bh, bx-x0:bx-x0+bw] != 0))
            if np.count_nonzero(ink) < 16:
                break
            tx, ty, tw, th = cv2.boundingRect(np.uint8(ink))
            lettering.append((bx+tx, by+ty, tw, th))
        # Every lobe holds at least one full glyph; a piece holding only a dot (・) is punctuation inside one balloon.
        if lettering and any(box[3] < .6*max(other[2] for other in lettering) for box in lettering):
            lettering = []
        if len(boxes) < 2 or len(boxes) > 16 or len(lettering) != len(boxes):
            # Column groups set apart by a wide gap may be lobes whose notches no row pinch can see.
            if not diagonal and not _corners and (len(parts) >= 2 or wide_gap(column_gaps(
                    _gray[y:y+height, x:x+width] < 220))):
                # Stepped narration boxes overlap into one paper shape that widens where they meet, so no row pinches;
                # their concave corners can still show the neck. The paper found here is the same for that look.
                result.extend(visual_regions(image, [region], _depth, _paper_clip, _corners=True, _gray=_gray,
                                             _paper=(x0, y0, x1, y1, labels, selected, open_support)))
                continue
            result.append(region)
            continue
        passage = f'joined:{x}:{y}'
        for order, box in enumerate(lettering):
            result.append(dict(zip(('x', 'y', 'width', 'height'), map(int, box)), vertical=True, **strip_origin(region),
                               passageId=passage, passageOrder=order, passageCount=len(boxes),
                               membershipEvidence='Unknown' if open_support and clipped_view else 'ObservedContainerConnection', membershipConfidence='Unknown' if open_support and clipped_view else 'Confirmed',
                               containerCompleteness=('Incomplete' if clipped_view else 'Unknown') if open_support else 'Complete', sourceEvidenceBounds=list(map(int, [x0+sx, y0+sy, sw, sh]))))
    if _depth == 0 and _recover and not _corners and _paper is None and _paper_clip is None:
        result = [part for region in result for part in ([region] if 'passageId' in region else stacked_lobes(_gray, region))]
    return result


def prepare_recognition_images(crops):
    from PIL import Image
    group = []
    for crop in crops:
        paper = np.median(crop, axis=(0, 1))
        grayscale = darkest(crop)
        # ponytail: crop median approximates neutral near-white paper;
        # textured-background failures would need segmentation instead.
        if np.median(grayscale) >= 232 and paper.max() - paper.min() <= 8:
            # Normalize enclosed colored lettering, whose darkest-channel input
            # is sensitive to tiny detector-margin changes. Color in the context
            # border may be neighboring artwork; retain that crop unchanged.
            colored = (255 - darkest(255 - crop) - grayscale > 32) & (grayscale < 220)
            x, y, width, height = cv2.boundingRect(np.uint8(colored))
            if (width and height and x >= 8 and y >= 8
                    and x + width <= crop.shape[1] - 8 and y + height <= crop.shape[0] - 8):
                # ponytail: the existing paper cutoff cannot locate isolated faint
                # lettering; a stronger text mask is needed for those crops.
                x, y, width, height = cv2.boundingRect(np.uint8(grayscale < 220))
                grayscale = grayscale[max(0, y - 8):min(grayscale.shape[0], y + height + 8),
                                      max(0, x - 8):min(grayscale.shape[1], x + width + 8)]
            group.append(Image.fromarray(grayscale))
        else:
            group.append(Image.fromarray(cv2.cvtColor(crop, cv2.COLOR_BGR2RGB)))
    return group


def recognition_images(image, region):
    return prepare_recognition_images([crop for crop, _ in reading_parts(image, region)])


def page_candidate_texts(image, regions, recognizer, check=lambda: None):
    """Read separate page lines without changing the regions' canonical recognition."""
    candidates, pending = {}, []
    median_height = float(np.median([min(r['width'], r['height']) for r in regions])) if regions else 0
    for index, region in enumerate(regions):
        x, y, width, height = (region[key] for key in ('x', 'y', 'width', 'height'))
        parts = recognition_parts(image, region, all_separators=True)
        if len(parts) == 1 and width >= height >= 24 and not region.get('vertical', False):
            rows = np.any(cv2.cvtColor(image[y:y+height, x:x+width], cv2.COLOR_BGR2GRAY) < 160, axis=1)
            edges = np.flatnonzero(np.diff(np.r_[0, rows.astype(np.int8), 0]))
            lines = list(zip(edges[::2], edges[1::2]))
            cuts = [0]
            for (top, bottom), (next_top, next_bottom) in zip(lines, lines[1:]):
                if (next_top - bottom >= max(6, min(bottom - top, next_bottom - next_top) / 2)
                        and min(bottom - top, next_bottom - next_top) >= 8):
                    cuts.append(int((bottom + next_top) // 2))
            cuts.append(height)
            if 2 < len(cuts) <= 17:
                parts = [(image[max(0, y+a-(8 if a == 0 else 0)):
                                min(image.shape[0], y+b+(8 if b == height else 0)),
                                max(0, x-8):min(image.shape[1], x+width+8)], None)
                         for a, b in zip(cuts, cuts[1:])]
        if len(parts) == 1:
            text = region.get('text', '').strip()
            if 2 <= len(text) <= 24 and min(width, height) >= 1.2 * median_height:
                candidates[index] = [text]
        else:
            # A heading can start a larger block; do not promote its author or synopsis lines.
            heights = []
            for crop, _ in parts:
                ink = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) < 160
                rows = np.flatnonzero(np.any(ink, axis=1))
                heights.append(int(rows[-1] - rows[0] + 1) if len(rows) else 0)
            if len(pending) < 128 and heights[0] >= 1.2 * max(heights[1:]) and heights[0] >= 8:
                pending.append((index, prepare_recognition_images([parts[0][0]])[0]))
    for offset in range(0, len(pending), 32):
        check()
        batch = pending[offset:offset+32]
        texts = recognizer.recognize([crop for _, crop in batch])
        if len(texts) != len(batch) or any(not isinstance(text, str) for text in texts):
            raise ValueError('Local manga recognizer returned invalid page candidate text.')
        for (index, _), text in zip(batch, texts):
            text = text.strip()
            if 2 <= len(text) <= 24:
                candidates.setdefault(index, []).append(text)
    return candidates


def verify_page_title(image, index, regions, candidates, crops, recognizer, title_candidates=()):
    """A page/context read and an independent logo read must agree beyond shuffled order."""
    region = regions[index]
    beam = region.get('text', '')
    if len(crops) != 1 or not 4 <= len(title_letters(beam)) <= 24:
        return None, None
    options, sources = [], {}
    def add(text, source):
        japanese = sum('\u3040' <= ch <= '\u30ff' or '\u3400' <= ch <= '\u9fff'
                       or '\uff66' <= ch <= '\uff9d' for ch in text)
        if (4 <= len(text) <= 24 and japanese > len(text) / 2
                and sum(ch.isdigit() for ch in text) < len(text) / 4
                and re.fullmatch(r'[\d０-９一二三四五六七八九十年月日月火水木金土曜週時分・/\-\s]+', text) is None
                and text != beam and text not in options):
            options.append(text)
            sources[text] = source
    def distance(source):
        other = regions[source]
        dx = max(region['x'] - other['x'] - other['width'], other['x'] - region['x'] - region['width'], 0)
        dy = max(region['y'] - other['y'] - other['height'], other['y'] - region['y'] - region['height'], 0)
        return dx * dx + dy * dy, source
    for source in sorted(candidates, key=distance):
        if source == index or distance(source)[0] > (2 * max(region['width'], region['height'])) ** 2:
            continue
        for text in candidates[source]:
            add(text, f'page:{source}')
    for text in title_candidates:
        add(text, 'context')
    if not options:
        return None, None
    parts = title_line_parts(image, region)
    if not parts:
        return None, None
    if len(parts) > 1:
        reads = recognizer.recognize(prepare_recognition_images([crop for crop, _ in parts]))
        if (not isinstance(reads, (list, tuple)) or len(reads) != len(parts)
                or any(not isinstance(read, str) or not read.strip() for read in reads)):
            return None, None
        independent = [''.join(reads)]
    else:
        independent = split_title_reads(image, region, recognizer)
    # Agreement across genuinely different crops protects a confident beam, regardless of its model score.
    if not independent or any(title_read_distance(read, beam) <= 1/8 for read in independent):
        return None, None
    ranking = sorted((min(title_read_distance(read, text) for read in independent
                          if title_read_support(read, text)
                          and title_read_distance(read, text) < title_read_distance(read, beam)), text)
                     for text in options if any(title_read_support(read, text)
                         and title_read_distance(read, text) < title_read_distance(read, beam) for read in independent))
    if not ranking or len(ranking) > 1 and ranking[0][0] == ranking[1][0]:
        return None, None
    _, text = ranking[0]
    scores = recognizer.score_candidates(crops[0], [text, beam])
    if (not isinstance(scores, (list, tuple, np.ndarray)) or len(scores) != 2
            or any(not isinstance(score, (int, float, np.floating)) or not np.isfinite(score) for score in scores)):
        return None, None
    score, beam_score = map(float, scores)
    return {'from': beam, 'to': text, 'score': score, 'beamScore': beam_score,
            'source': sources[text]}, beam_score


def surroundings(image, x, y, width, height, core=None):
    """The median colour of the ring around the lettering, and how much of the ring has it. (None, 1) without a ring."""
    full_height, full_width = image.shape[:2]
    left, top = max(0, x - 3), max(0, y - 3)
    right, bottom = min(full_width, x + width + 3), min(full_height, y + height + 3)
    window = image[top:bottom, left:right].astype(np.int16)
    ring = np.ones(window.shape[:2], bool)
    cx, cy, cw, ch = core or (x, y, width, height)
    ring[max(0, cy - top):max(0, cy - top + ch), max(0, cx - left):max(0, cx - left + cw)] = False
    pixels = window[ring]
    if len(pixels) == 0:
        return None, 1
    paper = np.median(pixels, axis=0)
    return paper, (np.abs(pixels - paper).max(axis=1) <= 8).mean()


def over_art(image, x, y, width, height, core=None):
    """Only flat paper around the lettering can be rebuilt by the eraser."""
    paper, share = surroundings(image, x, y, width, height, core)
    return paper is not None and not (share >= 0.9 and paper.mean() >= 200)


def in_picture(image, region):
    """No one colour holds most of the ground. A balloon whose outline or neighbour runs into the ring is no picture, nor is a dark plate."""
    core = tuple(region[key] for key in ("x", "y", "width", "height"))
    return surroundings(image, *patch_box(region), core)[1] < .5


# Lettering over art keeps its original when the mean log probability of its letters is this or lower: the reading is a guess.
# From 950 judged captions on 84 pages (2026-12-23): 16 were down here inside a picture, 14 wrong and 2 slightly wrong. On plainer ground (one
# colour held 52% of the ring or more there, 24% or less in the pictures) a guess is still shown: a readable balloon is not left out. TitleLettering.UnsureReading (C#) is the same limit for the parts of a title, which only
# the app joins: change both together.
UNSURE_READING = -.55


def letters_mean(reads):
    """How sure the recogniser was of the letters in all crops of a region. None without a letter."""
    letters = [step for read in reads for step in getattr(read, 'letters', ())]
    return round(sum(letters) / len(letters), 4) if letters else None


def unsure(image, parts):
    """One unsure part in a picture puts the whole region or balloon to the test, by the mean over all its letters."""
    parts = [part for part in parts if part.get('recognitionScore') is not None]
    letters = [sum(map(str.isalnum, part['text'])) for part in parts]
    return (any(part['recognitionScore'] <= UNSURE_READING and not part.get('titleSubstitution') and in_picture(image, part)
                for part in parts)
            and sum(part['recognitionScore'] * count for part, count in zip(parts, letters)) <= UNSURE_READING * sum(letters))


class Cancelled(BaseException):
    """The app gave the request up. Not an Exception, so that no fallback takes it for a failure and goes on."""


def stop_check(stop):
    def check():
        if stop is not None and stop.is_set():
            raise Cancelled()
    return check


def patch_box(region):
    # SpatialOcr.InpaintFrameAsync (C#) adopts a returned lettering box only inside this margin: change both together.
    x, y, width, height = (region[key] for key in ("x", "y", "width", "height"))
    margin = max(4, min(width, height) // 8)
    return x - margin, y - margin, width + 2 * margin, height + 2 * margin


def classify_patch_need(image, regions):
    height, width = image.shape[:2]
    for region in regions:
        x, y, w, h = patch_box(region)
        left, top = max(0, x), max(0, y)
        core = tuple(region[key] for key in ("x", "y", "width", "height"))
        region["needsPatch"] = over_art(image, x, y, w, h, core)
        region["letteringBounds"] = [left, top, min(width, x + w) - left, min(height, y + h) - top]


def ownership_crop_key(crop, geometry):
    # Native crops may exceed the decoded mask cap; hash row views without copying the full crop.
    digest = hashlib.sha256()
    for row in crop:
        digest.update(memoryview(row))
    digest.update(repr(geometry).encode())
    return digest.digest()


def attach_ownership(image, regions, candidates, detector, used=0, stop=None, cleaning_masks=False, style_support=False):
    from ownership import FRAME_PIXELS, REGION_PIXELS, ownership_mask, ink_plane, touches_edge, hysteresis
    height, width = image.shape[:2]
    cache = getattr(detector, "ownership_cache", None)
    if cache is None:
        detector.ownership_cache = cache = {}
    for region in candidates:
        if stop is not None and stop.is_set():
            raise Cancelled()
        region.pop("ownership", None)
        region.pop("ownershipReason", None)
        region.pop("styleSupport", None)
        region.pop('_cleaningMask', None)
        region["maskKind"] = "rect"
        if not str(region.get("text", "")).strip():
            region["ownershipReason"] = "empty-text"
            continue
        x, y, w, h = region["letteringBounds"]
        ex, ey, ew, eh = region.get("sourceEvidenceBounds", [region[key] for key in ("x", "y", "width", "height")])
        pad = max(6, int(np.ceil(eh * .15)))
        crop_left, crop_top = max(0, min(ex - pad, x)), max(0, min(ey - pad, y))
        right, bottom = min(width, max(ex + ew + pad, x + w)), min(height, max(ey + eh + pad, y + h))
        if min(w, h, right - crop_left, bottom - crop_top) < 3:
            region["ownershipReason"] = "crop-too-small"
            continue
        scale = 1
        while True:
            # Align the crop grid to the mask without discarding any evidence pixels.
            left = crop_left - (crop_left - x) % scale
            top = crop_top - (crop_top - y) % scale
            if max(((w - 1) // scale + 1) * ((h - 1) // scale + 1),
                   ((right - left - 1) // scale + 1) * ((bottom - top - 1) // scale + 1)) <= REGION_PIXELS:
                break
            scale += 1
        virtual_padding = (left < 0 or top < 0) and (right - left) * (bottom - top) > 8 * 1024 * 1024
        mask_width, mask_height = (w - 1) // scale + 1, (h - 1) // scale + 1
        mask_pixels = mask_width * mask_height
        if used + mask_pixels > FRAME_PIXELS:
            region["ownershipReason"] = "frame-budget"
            continue
        used += mask_pixels
        rotation = None
        key = None
        try:
            quad = region.get("sourceQuad")
            if quad is not None:
                dx, dy = np.asarray(quad[1]) - np.asarray(quad[0])
                rotation = float(np.degrees(np.arctan2(dy, dx)))
            crop = image[max(0, top):bottom, max(0, left):right]
            if (left < 0 or top < 0) and not virtual_padding:
                crop = cv2.copyMakeBorder(crop, max(0, -top), 0, max(0, -left), 0, cv2.BORDER_REPLICATE)
            protected = []
            for other in regions:
                if other is region:
                    continue
                ox, oy, ow, oh = (other[key] for key in ("x", "y", "width", "height"))
                if overlap((min(x, left), min(y, top), max(x + w, right) - min(x, left),
                            max(y + h, bottom) - min(y, top)), (ox, oy, ow, oh)) > 0:
                    protected.append((ox, oy, ow, oh))
            geometry = ((bottom - top, right - left, image.shape[2]), x - left, y - top, w, h, scale,
                        sorted((ox - left, oy - top, ow, oh) for ox, oy, ow, oh in protected))
            if cleaning_masks:
                geometry += ('seg-cleaning',)
            if style_support:
                geometry += ('style-support',)
            if virtual_padding:
                geometry += (crop.shape,)
            frame = getattr(detector, "frame_segmentation", None)
            if frame is None:
                region["ownershipReason"] = "segmentation-missing"
                continue
            probability, frame_width, frame_height = frame
            seg_left, seg_right = getattr(detector, "segmentation_span", None) or (0, width)
            if (frame_width, frame_height) != (seg_right - seg_left, height) or seg_right > width:
                region["ownershipReason"] = "segmentation-size"
                continue
            if x + w <= seg_left or x >= seg_left + frame_width:
                region["ownershipReason"] = "segmentation-outside"
                continue
            scale_x, scale_y = frame_width / probability.shape[1], height / probability.shape[0]
            transform = np.float32([[scale_x / scale, 0, ((scale_x - 1) / 2 - (left - seg_left)) / scale],
                                    [0, scale_y / scale, ((scale_y - 1) / 2 - top) / scale]])
            probability = cv2.warpAffine(probability, transform,
                                         ((right - left - 1) // scale + 1, (bottom - top - 1) // scale + 1),
                                         flags=cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
            key = ownership_crop_key(crop, (geometry, ownership_crop_key(probability, ())))
            if key in cache:
                detector.ownership_cache_hits = getattr(detector, "ownership_cache_hits", 0) + 1
                png = cache[key][1]
                kind = cache[key][3]
                region["ownershipReason"] = cache[key][4]
                if png is not None:
                    region["ownership"] = {"png": png, "scale": scale, "kind": kind}
                    region["maskKind"] = kind
                if cleaning_masks and len(cache[key])>2 and cache[key][2] is not None:
                    region['_cleaningMask'] = {'png': cache[key][2], 'scale': scale}
                    region['maskKind'] = 'seg'
                if style_support and len(cache[key]) > 5 and cache[key][5] is not None:
                    region['styleSupport'] = {'png': cache[key][5], 'scale': scale}
                continue
            if virtual_padding:
                xs = np.clip(np.arange(left, right, scale), 0, width - 1)
                ys = np.clip(np.arange(top, bottom, scale), 0, height - 1)
                crop = image[ys[:, None], xs[None, :]]
            else:
                crop = crop[::scale, ::scale]
            protected_plane = np.zeros(probability.shape, np.uint8)
            for ox, oy, ow, oh in protected:
                sy=slice(max(0, (oy - top) // scale),max(0, (oy + oh - top + scale - 1) // scale))
                sx=slice(max(0, (ox - left) // scale),max(0, (ox + ow - left + scale - 1) // scale))
                probability[sy,sx] = 0
                protected_plane[sy,sx] = 1
            if len(cache) >= 128 or sum(entry[0] for entry in cache.values()) + mask_pixels > FRAME_PIXELS:
                cache.clear()
            seg_png = None
            support_png = None
            if style_support:
                mx, my = (x - left) // scale, (y - top) // scale
                support = hysteresis(probability[my:my + mask_height, mx:mx + mask_width])
                if support is not None and support.any():
                    support[protected_plane[my:my + mask_height, mx:mx + mask_width] != 0] = 5
                    encoded, png = cv2.imencode('.png', support)
                    if encoded:
                        support_png = base64.b64encode(png).decode('ascii')
                        region['styleSupport'] = {'png': support_png, 'scale': scale}
            if cleaning_masks:
                from cleaning import segmentation_mask
                mx, my = (x - left) // scale, (y - top) // scale
                mx1, my1 = mx + mask_width, my + mask_height
                seg = segmentation_mask(crop[my:my1,mx:mx1], probability[my:my1,mx:mx1],
                                        protected_plane[my:my1,mx:mx1], scale)
                if seg is not None:
                    encoded, png = cv2.imencode('.png', seg)
                    if encoded:
                        seg_png = base64.b64encode(png).decode('ascii')
                        region['_cleaningMask'] = {'png': seg_png, 'scale': scale}
                        region['maskKind'] = 'seg'
            layers = ownership_mask(crop, probability)
            reason = 'ownership:layers' if layers is None else None
            kind = 'glyph'
            mx, my = (x - left) // scale, (y - top) // scale
            mx1, my1 = mx + mask_width, my + mask_height
            def bounded(layers):
                mask = layers[my:my1, mx:mx1].copy()
                x0, x1 = max(0, mx - 1), min(layers.shape[1], mx1 + 1)
                y0, y1 = max(0, my - 1), min(layers.shape[0], my1 + 1)
                if (mask.shape != (mask_height, mask_width) or not mask.any() or touches_edge(mask)
                        or layers[y0:my, x0:x1].any() or layers[my1:y1, x0:x1].any()
                        or layers[y0:y1, x0:mx].any() or layers[y0:y1, mx1:x1].any()):
                    return None
                return mask
            mask = bounded(layers) if layers is not None else None
            if layers is not None and mask is None:
                reason = 'ownership:clipped'
            if mask is None:
                layers, ink_reason = ink_plane(crop, probability, eh / scale, protected_plane)
                kind = 'ink'
                if layers is not None:
                    layers[protected_plane != 0] = 0
                    mask = bounded(layers)
                    if mask is None:
                        ink_reason = 'ink:clipped'
                reason = reason + (';' + ink_reason if ink_reason else ';ink:accepted')
            png_text = None
            if mask is not None:
                for ox, oy, ow, oh in protected:
                    mask[max(0, (oy-y) // scale):max(0, (oy+oh-y+scale-1) // scale),
                         max(0, (ox-x) // scale):max(0, (ox+ow-x+scale-1) // scale)] = 5
                encoded, png = cv2.imencode(".png", mask)
                if encoded:
                    png_text = base64.b64encode(png).decode("ascii")
                    region["ownership"] = {"png": png_text, "scale": scale, "kind": kind}
                    region["maskKind"] = "seg" if seg_png is not None else kind
                else:
                    reason = 'encoding-failed'
            region['ownershipReason'] = reason
            cache[key] = (mask_pixels, png_text, seg_png, kind, reason, support_png)
        except Exception as error:
            cache.pop(key, None)
            region["ownershipReason"] = "exception:" + type(error).__name__
            print(f"Ownership unavailable; keeping recognized text: {error}", file=sys.stderr, flush=True)
        finally:
            if ("ownership" in region or "styleSupport" in region) and rotation is not None:
                region["rotationDeg"] = rotation
    return used


def attach_inpainting(image, regions, inpainter, cache, stop=None, mask_cache=None, protected=(), diagnostics=False,
                      spent=None):
    """Rebuilds the art under recognized lettering that sits over art and attaches it to the region as a PNG patch
    covering the box and a margin for the lettering's outline. Repeated pixels (a scrolled page) reuse earlier patches."""
    if inpainter is None:
        return
    from cleaning import plan, AllocationLimit
    check = stop_check(stop)
    spent = Counter() if spent is None else spent
    for region in regions:
        check()
        if not str(region.get("text", "")).strip():
            continue
        box = patch_box(region)
        if not (region['needsPatch'] if 'needsPatch' in region else over_art(image, *box)):
            continue
        planning, patching = time.perf_counter(), None
        try:
            resolved = mask_cache.resolve(image, region, check) if mask_cache is not None else None
            core = tuple(region[key] for key in ('x', 'y', 'width', 'height'))
            own_text = ''.join(char for char in str(region.get('text', '')) if char.isalnum())
            others = list(protected)
            for other in regions:
                if other is region:
                    continue
                other_box = tuple(other[key] for key in ('x', 'y', 'width', 'height'))
                other_text = ''.join(char for char in str(other.get('text', '')) if char.isalnum())
                if (region.get('passageId') is None and other.get('passageId') is None
                        and len(other_text) >= 2 and other_text in own_text
                        and core[2] * core[3] > other_box[2] * other_box[3]
                        and overlap(core, other_box) >= other_box[2] * other_box[3] * .8):
                    continue
                others.append(other_box)
            # Segmentation misses whole columns at times, so it does not bound the hole. It tells the letters from the
            # drawing around them, and only the drawing is left out of the rectangle.
            unverified_seg = resolved is not None and resolved[2] == 'seg'
            if resolved is not None and resolved[2]=='glyph' and (region.get('titleSubstitution') or {}).get('source')=='glyph-components':
                from cleaning import glyph_plan
                from lettering import stroke_interval
                labels,scale,_=resolved
                bounds=region['letteringBounds']
                if scale!=1:raise AllocationLimit('glyph-native-mask-required')
                width=float(np.median(stroke_interval(labels==2,1))) if np.any(labels==2) else 0.
                proposal=glyph_plan(image,bounds,labels,width,protected=others,check=check)
            elif (region.get('titleSubstitution') or {}).get('source')=='glyph-components':
                region['patchMissing']='not-produced'
                continue
            else:
                letters = None
                if unverified_seg:
                    labels, scale, _ = resolved
                    letters = np.repeat(np.repeat((labels > 0) & (labels < 5), scale, 0), scale, 1)
                    # Display lettering on art can go nearly unmarked; its own letters would then pass for the drawing.
                    if letters.sum() < .1 * region['width'] * region['height']:
                        letters = None
                proposal = plan(image, box, protected=others, check=check, letters=letters,
                                glyph=(region['width'] * region['height'] / max(1, len(own_text))) ** .5,
                                vertical=region.get('vertical', region['height'] > region['width'] * .8))
            if proposal is None:
                continue
            if unverified_seg:
                proposal.fallback = 'seg-unverified'
            key = proposal.key(image, check)
            hit = key in cache
            if key not in cache:
                patching = time.perf_counter()
                patches = [inpainter.clean_patch(image, proposal, check)]
                check()
                cached = None if not patches else (patches[0][0] - proposal.box[0], patches[0][1] - proposal.box[1],
                                                   base64.b64encode(cv2.imencode(".png", patches[0][2])[1]).decode("ascii"))
                # Keep the existing entry cap and additionally bound encoded patch memory.
                if len(cache) >= 512 or sum(len(item[2]) for item in cache.values() if item is not None) + (0 if cached is None else len(cached[2])) > 67_108_864:
                    cache.clear()
                cache[key] = cached
            if cache[key] is not None:
                dx, dy, png = cache[key]
                quality=None
                if proposal.kind=='glyph':
                    from lettering import erase_quality
                    patch=cv2.imdecode(np.frombuffer(base64.b64decode(png),np.uint8),cv2.IMREAD_COLOR)
                    quality=erase_quality(image,proposal,patch)
                    if not quality['accepted']:
                        region['patchMissing']='not-produced'
                        region['cleaning']=proposal.diagnostics(image,diagnostics)
                        region['cleaning']['quality']=quality
                        continue
                region["inpaint"] = {"x": proposal.box[0] + dx, "y": proposal.box[1] + dy, "png": png}
                region['cleaning'] = proposal.diagnostics(image, diagnostics)
                if quality is not None:region['cleaning']['quality']=quality
                if diagnostics:
                    region['cleaning']['cacheHit'] = hit
                region['maskKind'] = proposal.kind
        except AllocationLimit as error:
            region["patchMissing"] = "inference-failed"
            if diagnostics:
                region['cleaningFailure'] = str(error)
        except Exception:
            region["patchMissing"] = "inference-failed"
        finally:
            ended = time.perf_counter()
            spent.update(plan=(patching or ended) - planning, plans=1)
            if patching is not None:
                spent.update(patch=ended - patching, patches=1)


class Inpainting:
    def __init__(self, model_path, device):
        self.model_path, self.device = Path(model_path), device
        self.model, self.failure, self.cache = None, None, {}

    def finish(self, image, regions, enabled, mask_cache=None, protected=(), diagnostics=False, stop=None):
        for region in regions:
            region.pop("inpaint", None)
            region.pop("patchMissing", None)
            region.pop('cleaning', None)
            region.pop('cleaningFailure', None)
        reason = "disabled"
        if enabled:
            stop_check(stop)()
            reason = self.failure
            if self.model is None and reason is None:
                if not self.model_path.is_file():
                    reason = "weights-missing"
                else:
                    try:
                        from inpainter import Inpainter
                        self.model = Inpainter(self.model_path, device=self.device)
                    except Exception:
                        self.failure = reason = "load-failed"
            if self.model is not None:
                spent = Counter()
                self.model.model_seconds = self.model.model_runs = 0
                try:
                    attach_inpainting(image, regions, self.model, self.cache, stop,
                                      mask_cache, protected, diagnostics, spent)
                finally:
                    # Also after a cancel: the app gives up on slow cleaning, and that is the case to explain.
                    telemetry('clean-plan', spent['plan'], count=spent['plans'])
                    telemetry('clean-model', self.model.model_seconds, count=self.model.model_runs)
                    # LaMa's own time is part of making a patch: the rest is cutting, resizing, pasting and the PNG.
                    telemetry('clean-encode', spent['patch'] - self.model.model_seconds, count=spent['patches'])
                    torch = sys.modules.get("torch")
                    if torch is not None and torch.cuda.is_initialized():
                        torch.cuda.empty_cache()
        for region in regions:
            if region["needsPatch"] and "inpaint" not in region:
                region.setdefault("patchMissing", reason or "not-produced")

    def unload(self):
        torch = sys.modules.get("torch")
        cuda = torch.cuda if torch is not None and torch.cuda.is_initialized() else None
        before = cuda.memory_reserved() if cuda is not None else None
        released = self.model is not None
        self.model = self.failure = None
        self.cache.clear()
        gc.collect()
        if cuda is not None:
            cuda.empty_cache()
        return {"modelReleased": released, "reservedBytesBefore": before,
                "reservedBytesAfter": cuda.memory_reserved() if cuda is not None else None}


def serve(stream, emit, handle):
    """Answer worker protocol 2 (README.md): one request at a time, in the order they came.

    A thread of its own reads the lines, so that a cancel is seen while a page is in hand.
    """
    arrived, waiting = queue.Queue(), {}
    stops = {}  # the stop flag of each open request, by its id

    def cancel(numbers):
        for number in numbers:
            stop = stops.get(number)
            if stop is None:
                continue
            stop.set()
            # Taken here, a waiting request never runs: at this line the app frees the frame it would read.
            if waiting.pop(number, None) is not None:
                del stops[number]
                emit({"id": number, "ev": "canceled"})

    def accept(line):
        number = 0
        try:
            if len(line) > 150_000_000:
                raise ValueError("A request line exceeds 150 MB.")
            request = json.loads(line)
            if not isinstance(request, dict):
                raise ValueError("Expected a JSON object.")
            if type(request.get("id")) is int and request["id"] > 0:
                number = request["id"]
            if request.get("v") != 2:
                raise ValueError("Expected worker protocol 2.")
            if request.get("op") == "cancel":
                numbers = request.get("ids")
                if not isinstance(numbers, list) or any(type(item) is not int for item in numbers):
                    raise ValueError("Expected a list of request ids.")
                cancel(numbers)
                return
            if number == 0 or number in stops:
                raise ValueError("Expected a positive request id that is not open.")
            if request.get("op") not in ("read", "unload"):
                raise ValueError("Unknown operation.")
        except Exception as error:
            emit({"id": number, "ev": "error", "code": "protocol", "message": str(error)})
            return
        if request["op"] == "unload":
            cancel(list(stops))
        stops[number], waiting[number] = threading.Event(), request
        arrived.put(number)

    def read():
        try:
            for line in stream:
                accept(line)
        finally:
            try:
                cancel(list(stops))
            finally:
                arrived.put(None)

    threading.Thread(target=read, daemon=True).start()
    while (number := arrived.get()) is not None:
        request = waiting.pop(number, None)
        if request is None:
            continue
        try:
            reply = {"ev": "result", **handle(request, stops[number])}
        except Cancelled:
            reply = {"ev": "canceled"}
        except Exception as error:
            # What a request asks wrongly is raised as a ValueError everywhere. Like a missing file it would fail again; the rest may pass.
            code = ("missing" if isinstance(error, (FileNotFoundError, ModuleNotFoundError))
                    else "invalid" if isinstance(error, ValueError) else "failed")
            reply = {"ev": "error", "code": code, "message": str(error)}
        del stops[number]  # before the reply: the app may send the same request again
        emit({"id": number, **reply})


def slow_parts(detector, recognizer, inpainting):
    """What runs on the CPU, or the cleaner not at all, because the better way failed. A new process may have it again."""
    torch = sys.modules.get("torch")
    gpu = torch is not None and torch.cuda.is_available()  # without one there is no better way than the CPU
    sessions = [getattr(detector, name, None) for name in ("session", "line_session")]
    failed = {
        "detection": gpu and getattr(detector, "device", "cpu") == "cuda" and any(
            session is not None and "CUDAExecutionProvider" not in session.get_providers() for session in sessions),
        "recognition": gpu and getattr(recognizer, "allow_cpu_fallback", False) and not recognizer.using_cuda,
        "cleaning": getattr(inpainting, "failure", None) is not None,
    }
    return [name for name in failed if failed[name]]


def recover_lettering(image, known, hints, detector, get_recognizer, stop=None):
    from lettering import recover, read_recovered, covers_source_span
    from cleaning import MaskCache
    regions,_ = reconcile_known_regions([],known,image.shape[1],image.shape[0],
        verified_titles={id(item) for item in known or ()})
    if not isinstance(hints,list) or not 1<=len(hints)<=16 or len(regions)!=len(hints):
        raise ValueError('Invalid lettering recovery batch.')
    if not hasattr(detector,'cleaning_cache'):detector.cleaning_cache=MaskCache()
    check=stop_check(stop)
    for region,hint in zip(regions,hints):
        check()
        if (not isinstance(hint,dict) or hint.get('role') not in ('Title','Heading','Display','Banner')
            or not isinstance(hint.get('height'),(int,float)) or not 1<=hint['height']<=20000
            or not isinstance(hint.get('colour'),list) or len(hint['colour'])!=3
            or any(type(c) is not int or not 0<=c<=255 for c in hint['colour'])
            or hint.get('stroke') is not None and (not isinstance(hint['stroke'],list) or len(hint['stroke'])!=2
                or any(type(v) not in (int,float) or not np.isfinite(v) or not 0<v<1 for v in hint['stroke']))):
            raise ValueError('Invalid lettering recovery evidence.')
        extents=protected_regions([hint.get('extent')],image.shape[1],image.shape[0])
        box=[region[k] for k in ('x','y','width','height')]
        recovered=recover(image,box,extents[0],hint['height'],hint['colour'],hint['stroke'],check)
        reading=read_recovered(recovered,get_recognizer(),prepare_recognition_images,title_read_distance,
                              title_letters,title_edit_distance) if recovered is not None and covers_source_span(recovered,box) else None
        if reading is None:
            region['titleUnreadable']=True
            continue
        text,score=reading;old=region['text']
        region.update(zip(('x','y','width','height'),map(int,recovered['bounds'])))
        region.update(text=text,titleSubstitution=dict(source='glyph-components',score=score,beamScore=score,**{'from':old,'to':text}),
                      recognitionScore=letters_mean([text]),titleUnreadable=False,vertical=recovered['vertical'])
        classify_patch_need(image,[region]);region['needsPatch']=True
        region['patchMissing']='disabled'
        x,y,w,h=region['letteringBounds'];cx,cy,cw,ch=recovered['bounds']
        labels=np.zeros((h,w),np.uint8)
        owned=recovered['labels'].copy();owned[owned==3]=1
        labels[cy-y:cy-y+ch,cx-x:cx-x+cw]=owned
        png=base64.b64encode(cv2.imencode('.png',labels)[1]).decode('ascii')
        reference=detector.cleaning_cache.remember(image,region,dict(png=png,scale=1),kind='glyph')
        if reference is None:
            region['titleUnreadable']=True
            continue
        region['cleaningMaskRef']=reference
        region['sourceEvidenceBounds']=region['letteringBounds']
        pad=max(6,int(np.ceil(h*.15)));scale=1
        while ((w+2*pad+scale-1)//scale)*((h+2*pad+scale-1)//scale)>262144:scale+=1
        sampled=labels[::scale,::scale]
        region['ownership']=dict(png=base64.b64encode(cv2.imencode('.png',sampled)[1]).decode('ascii'),scale=scale,kind='glyph')
        region['ownershipReason']=None
        region['accentLines']=[dict(text=text,bounds=[0,0,cw,ch],vertical=recovered['vertical'])]
    failed={r.get('passageId') for r in regions if r.get('titleUnreadable') and r.get('passageId')}
    for region in regions:
        if region.get('passageId') in failed:region['titleUnreadable']=True
    return dict(regions=regions,reused=0)


def process_image(image, language, known, detector, get_recognizer, progress=False, emit=None, finish=None, stop=None,
                  inpaint_only=False, ownership=False, cleaning_masks=False, reading_scope=None, chrome_bands=None,
                  title_candidates=None, lettering=None):
    if type(inpaint_only) is not bool:
        raise ValueError("Inpaint-only must be a boolean.")
    if type(ownership) is not bool:
        raise ValueError("Ownership must be a boolean.")
    if type(cleaning_masks) is not bool:
        raise ValueError('Cleaning masks must be a boolean.')
    if lettering is not None:
        return recover_lettering(image,known,lettering,detector,get_recognizer,stop)
    if title_candidates is None:
        title_candidates = []
    if (not isinstance(title_candidates, list) or len(title_candidates) > 8
            or any(not isinstance(text, str) or not 2 <= len(text) <= 24 for text in title_candidates)):
        raise ValueError('Invalid title candidates.')
    detector.check = check = stop_check(stop)
    detector.ownership_cache_hits = 0
    if not hasattr(detector, 'verified_title_cache'):
        detector.verified_title_cache = {}
    title_cache = detector.verified_title_cache
    # The whole-frame digest also invalidates page candidate evidence when neighbouring text changes. Most pages have no
    # such evidence to look up or keep, and then nobody waits for it.
    title_context = cache(lambda: (hashlib.sha256(str(image.shape).encode() + image.tobytes()).digest(),
                                   tuple(sorted(set(title_candidates)))))
    ownership_seconds = 0
    ownership_used = 0

    def attach(candidates):
        nonlocal ownership_seconds, ownership_used
        started = time.perf_counter()
        ownership_used = attach_ownership(image, regions, candidates, detector, ownership_used, stop, cleaning_masks,
                                          style_support=ownership)
        if cleaning_masks:
            from cleaning import MaskCache
            if not hasattr(detector, 'cleaning_cache'):
                detector.cleaning_cache = MaskCache()
            for region in candidates:
                if '_cleaningMask' in region:
                    reference = detector.cleaning_cache.remember(image, region, region['_cleaningMask'], kind='seg')
                    if reference is not None:
                        region['cleaningMaskRef'] = reference
                region.pop('_cleaningMask', None)
                if not ownership:
                    region.pop('ownership', None)
        ownership_seconds += time.perf_counter() - started

    def complete():
        if finish is not None:
            finish(image, regions)
        if ownership:
            shared = getattr(detector, "ownership_detection_seconds", 0) if not inpaint_only else 0
            print(f"Ownership timing: {(ownership_seconds + shared) * 1000:.1f} ms "
                  f"(shared detection {shared * 1000:.1f} ms, {len(regions)} regions, "
                  f"{detector.ownership_cache_hits} cache hits)", file=sys.stderr, flush=True)
        return {"regions": regions, "reused": reused}

    regions = []
    if not inpaint_only:
        options = {'reading_scope': reading_scope} if reading_scope is not None else {}
        if reading_scope is None and chrome_bands is not None:
            options['chrome_bands'] = chrome_bands
        if ownership or cleaning_masks:
            options['ownership'] = True
        detection = time.perf_counter()
        regions = detector.detect(image, **options)
        if language == "ja":
            if ownership:
                from lettering import sibling_boxes
                regions += sibling_boxes(image, regions, check)
            regions = split_chart_regions(image, regions)
            regions = one_owner(visual_regions(image, regions, check=check))
            check()
            regions = reconcile_lettering_owners(image, regions)
            regions = part_shared_bands(image, regions)
        strip_scope = getattr(detector, 'strip_scope', reading_scope)
        validated_known, _ = reconcile_known_regions([], known, image.shape[1], image.shape[0]) if known else ((), 0)
        regions = keep_strip_regions(regions, strip_scope, validated_known,
                                     chrome_bands if reading_scope is None else None, image.shape[0])
        regions = annotate_source_evidence(image, regions)
    height, width = image.shape[:2]
    strip_scope = None if inpaint_only else getattr(detector, 'strip_scope', reading_scope)
    # Inpaint-only requests erase already-read text; OCR cache admission must not drop them.
    verified_titles = {id(item) for item in known or ()} if inpaint_only else set()
    if language == 'ja' and not inpaint_only:
        cached = [deepcopy(value) for key, value in title_cache.items() if key[:2] == title_context()]
        if cached:
            boxes = {tuple(item[key] for key in ('x', 'y', 'width', 'height')) for item in cached}
            known = [item for item in known or ()
                     if tuple(item[key] for key in ('x', 'y', 'width', 'height')) not in boxes] + cached
            verified_titles = {id(item) for item in cached}
    regions, reused = reconcile_known_regions(regions, known, width, height, strip_scope,
                                               chrome_bands if not inpaint_only and reading_scope is None else None,
                                               verified_titles)
    for region in regions:
        region.pop('_ownershipReconciled', None)
    validate_passages(regions)
    classify_patch_need(image, regions)
    if inpaint_only:
        # The renderer asks only for regions it could not cover itself; bright paper around them is no reason to refuse.
        for region in regions:
            region["needsPatch"] = True
    else:
        network, loading = getattr(detector, 'network_seconds', 0), getattr(detector, 'load_seconds', 0)
        if loading:
            telemetry('detect-load', loading)
        telemetry('detect-model', network, runs=getattr(detector, 'network_runs', 0))
        telemetry('detect-post', time.perf_counter() - detection - network - loading)
    if ownership or cleaning_masks:
        attach([region for region in regions if "text" in region])
    if progress and not inpaint_only:
        detected = [{**region, "vertical": region.get(
            "vertical", bool(region["height"] > region["width"] * 0.8),
        )} for region in regions]
        emit({"detected": detected})
        for region in regions:
            region.pop("ownership", None)
    if language == "ja" and regions and not inpaint_only:
        pending = [(index, region) for index, region in enumerate(regions) if "text" not in region]
        if not pending:
            return complete()
        recognizer = get_recognizer()
        verify_titles = hasattr(recognizer, 'score_candidates') and len(regions) <= 128
        heights = [min(region['width'], region['height']) for region in regions]
        median_height = float(np.median(heights)) if heights else 0
        # A title keeps the name it was given on the page before: what proved it may have left the page.
        named = [item for item in known or ()
                 if (item.get('titleSubstitution') or {}).get('source', '').startswith(('page:', 'context'))]
        names = [region.get('titleSubstitution') for region in reconcile_known_regions(
            regions, named, width, height, verified_titles={id(item) for item in named})[0]]
        held, waiting = [], []
        batch_size = 8 if progress else 32

        def report(items):
            """A balloon is held back whole or not at all. Known parts may change with it: a progressive read, which reported them, has none."""
            for item in items:
                region = regions[item['index']]
                parts = [region] if region.get('passageId') is None else [
                    part for part in regions if part.get('passageId') == region['passageId'] and 'text' in part]
                hold = unsure(image, parts)
                for part in (*parts, item):
                    part.pop('titleUnreadable', None)
                    if hold:
                        part['titleUnreadable'] = True
            if progress:
                for start in range(0, len(items), 8):
                    emit({"recognized": items[start:start + 8]})

        for offset in range(0, len(pending), batch_size):
            check()
            batch = pending[offset:offset + batch_size]
            started = time.perf_counter()
            # Later crops cannot help this batch; keep its pixels and ordering unchanged while starting it sooner.
            line_parts = [reading_parts(image, region) for _, region in batch]
            groups = [prepare_recognition_images([crop for crop, _ in group]) for group in line_parts]
            crops = [crop for group in groups for crop in group]
            telemetry('read-crop', time.perf_counter() - started, batch=offset // batch_size, count=len(crops))
            texts = []
            started = time.perf_counter()
            for crop_offset in range(0, len(crops), 64):
                check()
                chunk = crops[crop_offset:crop_offset+64]
                reads = recognizer.recognize(chunk)
                if (not isinstance(reads, (list, tuple)) or len(reads) != len(chunk)
                        or any(not isinstance(text, str) for text in reads)):
                    raise ValueError("Local manga recognizer returned invalid text.")
                texts.extend(reads)
            # The recogniser's whole call: scaling the crops and choosing the characters run on the CPU between its runs.
            telemetry('read-model', time.perf_counter() - started, batch=offset // batch_size, count=len(crops))
            recognized = []
            earlier_ownership = ownership_seconds
            cursor = 0
            for ((index, region), group, boxes) in zip(batch, groups, line_parts):
                parts = texts[cursor:cursor + len(group)]
                cursor += len(group)
                text = "".join(parts) if all(part.strip() for part in parts) else ""
                if text.strip():
                    region["text"] = text
                    vertical = region.get('vertical', False)
                    lines = []
                    for part, (_, box) in zip(parts, boxes):
                        if box is None:
                            break
                        x, y, w, h = box
                        if (vertical and h < 2*w) or (not vertical and w < 2*h):
                            break
                        lines.append({'text': part, 'bounds': [x-region['x'], y-region['y'], w, h], 'vertical': vertical})
                    if len(lines) == len(parts) <= 16:  # The most the app takes.
                        region['accentLines'] = lines
                    elif ownership:
                        check()
                        aligned=colour_accent_lines(image,region,recognizer)
                        if aligned is not None:region['accentLines']=aligned
                    if ownership or cleaning_masks:
                        attach([region])
                    item = {"index": index, "text": text}
                    score = letters_mean(parts)
                    if score is not None:
                        region['recognitionScore'] = item['recognitionScore'] = score
                    if 'accentLines' in region:
                        item['accentLines'] = region['accentLines']
                    if region.get("ownershipReason") is not None:
                        item["ownershipReason"] = region["ownershipReason"]
                    if 'cleaningMaskRef' in region:
                        item['cleaningMaskRef'] = region['cleaningMaskRef']
                    if 'styleSupport' in region:
                        item['styleSupport'] = region['styleSupport']
                        item['letteringBounds'] = region['letteringBounds']
                    if "ownership" in region:
                        item.update(ownership=region["ownership"], letteringBounds=region["letteringBounds"])
                    if "ownership" in region or "styleSupport" in region:
                        item["vertical"] = region.get("vertical", bool(region["height"] > region["width"] * .8))
                        if "rotationDeg" in region:
                            item["rotationDeg"] = region["rotationDeg"]
                    if not region.get('passageId') and (names[index] or verify_titles
                            and len(group) == 1 and 4 <= len(title_letters(text)) <= 24
                            and min(region['width'], region['height']) >= 1.5 * median_height
                            and region.get('membershipEvidence') == 'IndependentDetection'
                            and region.get('containerCompleteness') != 'Complete'):
                        held.append((index, region, group, item))
                    else:
                        recognized.append(item)
                    if progress:
                        region.pop("ownership", None)
            if ownership or cleaning_masks:
                telemetry('read-ownership', ownership_seconds - earlier_ownership, batch=offset // batch_size,
                          count=sum('text' in region for _, region in batch))
            # The parts of one balloon are decided and reported together, with the batch that reads its last part.
            later = {region.get('passageId') for _, region in pending[offset + batch_size:]} - {None}
            recognized = waiting + recognized
            waiting = [item for item in recognized if regions[item['index']].get('passageId') in later]
            report([item for item in recognized if regions[item['index']].get('passageId') not in later])
        if held:
            candidates = page_candidate_texts(image, regions, recognizer, check)
            for index, region, group, item in held:
                check()
                substitution = names[index] or verify_page_title(image, index, regions, candidates, group, recognizer,
                                                                 title_candidates)[0]
                if substitution is not None:
                    region['text'] = item['text'] = substitution['to']
                    region['titleSubstitution'] = item['titleSubstitution'] = substitution
                    lines = region.get('accentLines')
                    if lines is not None and len(lines) == 1:
                        lines[0]['text'] = substitution['to']
                    else:
                        region.pop('accentLines', None)
                        item.pop('accentLines', None)
                        lines = title_accent_lines(image, region, substitution['to'], recognizer)
                        if lines is not None:
                            region['accentLines'] = item['accentLines'] = lines
                    x, y, w, h = (region[key] for key in ('x', 'y', 'width', 'height'))
                    crop_hash = hashlib.sha256(image[y:y+h, x:x+w].tobytes()).digest()
                    candidate_set = tuple(sorted({text for values in candidates.values() for text in values}
                                                 | set(title_candidates)))
                    key = (*title_context(), (x, y, w, h), crop_hash, candidate_set)
                    # Same bounded lifetime as the existing ownership cache; retain no source pixels.
                    if len(title_cache) >= 128:
                        title_cache.pop(next(iter(title_cache)))
                    title_cache[key] = deepcopy({key: value for key, value in region.items()
                        if key in ('x', 'y', 'width', 'height', 'text', 'titleSubstitution', 'recognitionScore',
                                   'accentLines', 'stripOnly')})
                report([item])
    return complete()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", required=True)
    parser.add_argument("--image", help="Optional diagnostic image instead of JSON-lines protocol")
    parser.add_argument("--language", default="", help="Diagnostic OCR language; ja enables local manga recognition")
    parser.add_argument("--recognizer-model", type=Path, help="Local manga-ocr model folder; defaults to sibling models/manga-ocr")
    parser.add_argument("--inpainter-model", type=Path,
                        help="Manga inpainting weights; defaults to sibling models/inpainting. Absent weights disable inpainting.")
    args = parser.parse_args()
    fault = os.environ.get('TSUZUKI_OCR_FAULT', '')
    fault_kind, _, fault_read = fault.partition('@')
    if fault and not (fault_kind in ('failed', 'exit', 'hang') and re.fullmatch('[1-9][0-9]*', fault_read)):
        parser.error('TSUZUKI_OCR_FAULT must be failed, exit or hang, and @<n> for the read that ends so.')
    reads = 0
    telemetry('start', pid=os.getpid())
    sys.stdout.reconfigure(encoding="utf-8")
    detector = Detector(args.model)
    recognizer = None
    path = args.inpainter_model or Path(args.model).resolve().parent.parent / "inpainting" / "lama_large_512px.ckpt"
    # The cleaner can run on the CPU by itself, leaving its VRAM to a larger translator.
    inpainting = Inpainting(path, os.environ.get("LOCAL_OCR_CLEANER_DEVICE") or os.environ.get("LOCAL_OCR_DEVICE", "auto"))

    def get_recognizer():
        nonlocal recognizer
        if recognizer is None:
            from manga_recognizer import MangaRecognizer
            recognizer = MangaRecognizer(
                args.recognizer_model or Path(args.model).resolve().parent.parent / "manga-ocr",
                device=os.environ.get("LOCAL_OCR_DEVICE", "auto"),
            )
        return recognizer

    # Loading the CUDA libraries points sys.stdout at stderr for a moment, and the reader thread may answer just then.
    stdout, writing = sys.stdout, threading.Lock()

    def emit(reply):
        line = json.dumps(reply, ensure_ascii=False)
        with writing:
            print(line, file=stdout, flush=True)

    if args.image:
        image = cv2.imread(args.image)
        if image is None:
            raise ValueError("Could not read diagnostic image.")
        print(json.dumps(process_image(image, args.language, None, detector, get_recognizer), ensure_ascii=False))
        return

    def break_down():
        if fault_kind == 'exit':
            os._exit(3)
        if fault_kind == 'hang':
            threading.Event().wait()
        raise RuntimeError('This failure was asked for.')

    def handle(request, stop):
        nonlocal reads
        if request["op"] == "unload":
            return {"unloaded": inpainting.unload()}
        reads += 1
        spoiled = str(reads) == fault_read
        started, outcome = time.perf_counter(), {'ok': True}
        try:
            request_owner.update((key, request[key]) for key in ('id', 'gen', 'pass') if type(request.get(key)) is int)
            telemetry('request-start')
            image = decode_request_image(request)
            language = request.get("language", "")
            if language not in ("", "ja", "ko", "en", "th"):
                raise ValueError("Unsupported comic language.")
            progress = request_progress(request)
            inpaint, inpaint_only = request_inpainting(request)
            protection = protected_regions(request.get('protectedRegions'), image.shape[1], image.shape[0])
            scope = request.get('readingScope')
            if scope is not None:
                scope = protected_regions(scope, image.shape[1], image.shape[0])
            bands = request.get('chromeBands')
            if bands is not None and (not isinstance(bands, list) or len(bands) != 2
                    or any(type(value) is not int for value in bands)
                    or not 0 <= bands[0] < bands[1] <= image.shape[0]):
                raise ValueError('Invalid fixed chrome bands.')
            diagnostics = request.get('cleaningDiagnostics', False)
            if type(diagnostics) is not bool:
                raise ValueError('Cleaning diagnostics must be a boolean.')
            def finish(page, items):
                inpainting.finish(page, items, inpaint, getattr(detector, 'cleaning_cache', None), protection, diagnostics, stop)
            def report(event):
                emit({"id": request["id"], "ev": "progress", **event})
                if spoiled and 'recognized' in event:
                    break_down()
            reply = process_image(image, language, request.get("known"), detector, get_recognizer,
                                  progress, report, finish, stop, inpaint_only,
                                  request.get("ownership", False), request.get('cleaningMasks', False), scope, bands,
                                  request.get('titleCandidates'),request.get('lettering'))
            if request.get("warm") is True and language == "ja":
                # Session start: load the recognizer and run it once so the first page skips model and kernel setup.
                from PIL import Image
                stop_check(stop)()
                get_recognizer().recognize([Image.new("RGB", (64, 64), "white")])
            if spoiled:
                break_down()
            slow = slow_parts(detector, recognizer, inpainting)
            return {**reply, "slow": slow} if slow else reply
        except BaseException as error:
            outcome = {'ok': False, **({'canceled': True} if isinstance(error, Cancelled)
                                       else {'error': type(error).__name__})}
            raise
        finally:
            telemetry('request-end', time.perf_counter() - started, **outcome)
            request_owner.clear()

    # shortcut: lines wait until the detector has loaded (about 3 s), read them first if a cancel must not wait for a process to start.
    serve(sys.stdin.buffer, emit, handle)


if __name__ == "__main__":
    try:
        main()
    except Exception:
        sys.excepthook(*sys.exc_info())
        sys.stderr.flush()
        os._exit(1)  # A thread may still wait in stdin, and an interpreter that ends beside it crashes.
