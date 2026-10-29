"""Check frozen annotations against existing replay reports, without models or rendering."""

import argparse
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
import sys
import tempfile

from PIL import Image


ROOT = Path(__file__).resolve().parents[2]
DEFAULT = ROOT / "tests/replay/fixtures/evaluation-v1.json"
MAX_CAPTURE_PIXELS = 16_000_000


def digest(path, canonical_json=False):
    data = (json.dumps(read_json(path), ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
            if canonical_json else path.read_bytes())
    return hashlib.sha256(data).hexdigest()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def scene_fixture(scene, root):
    path = (root / scene["fixturePath"]).resolve()
    source = read_json(path)
    return path, next(c for c in source.get("cases", [source]) if c["id"] == scene["id"])


def source_image_failures(manifest, scene, root, report=None, report_path=None):
    fixture_path, fixture = scene_fixture(scene, root)
    captured = fixture.get("capturedView")
    if captured is None and "regions" in fixture and (report is None or report.get("mode") != "complete-processing"):
        return []
    if not isinstance(captured, str) or not captured:
        return [f"source/{scene['id']}: processing evidence requires a frozen capturedView image"]
    source = (fixture_path.parent / captured).resolve()
    entries = [item for item in manifest["inputs"] if (root / item["path"]).resolve() == source]
    if (len(entries) != 1 or entries[0]["privacy"] != "local-private"
            or entries[0].get("hashMode") not in (None, "raw")
            or not source.is_file() or digest(source) != entries[0]["sha256"].lower()):
        return [f"source/{scene['id']}: capturedView needs one unchanged raw-hashed local-private input"]
    if report is None:
        return []
    if report_path is None or not report.get("capturedViewEvidence"):
        return [f"source/{scene['id']}: report captured-view evidence is absent"]
    observed = report_path.parent / report["capturedViewEvidence"]
    if not observed.is_file():
        return [f"source/{scene['id']}: report captured-view evidence is missing"]
    try:
        with Image.open(source) as expected, Image.open(observed) as actual:
            if expected.width * expected.height > MAX_CAPTURE_PIXELS or actual.width * actual.height > MAX_CAPTURE_PIXELS:
                return [f"source/{scene['id']}: captured-view evidence exceeds the 16-million-pixel limit"]
            if (actual.format != "PNG" or actual.size != expected.size
                    or list(actual.size) != report["captureBounds"][2:]):
                return [f"source/{scene['id']}: report source dimensions/format differ from frozen capturedView"]
            expected.load()
            actual.load()
            if expected.convert("RGBA").tobytes() != actual.convert("RGBA").tobytes():
                return [f"source/{scene['id']}: report source pixels differ from frozen capturedView"]
    except (OSError, ValueError, Image.DecompressionBombError) as error:
        return [f"source/{scene['id']}: invalid captured-view image: {error}"]
    return []


def annotation_failures(manifest, root):
    failures = []
    scenes = manifest["scenes"]
    if len({s["id"] for s in scenes}) != len(scenes):
        failures.append("annotation: duplicate scene IDs")
    for scene in scenes:
        passages = scene["passages"]
        if len({p["id"] for p in passages}) != len(passages):
            failures.append(f"annotation/{scene['id']}: duplicate passage IDs")
        for passage in passages:
            if not passage["sourceText"]:
                failures.append(f"annotation/{scene['id']}: source literal absent")
        _, fixture = scene_fixture(scene, root)
        required = {r["id"] for r in fixture.get("regions", [])}
        required.update(p["id"] for p in fixture["intendedPassages"])
        if required != {p["id"] for p in passages}:
            failures.append(f"annotation/{scene['id']}: missing or extra visible-source annotations")
        for key in ("width", "height", "dpi", "zoom", "sourceLanguage", "targetLanguage",
                    "textContainers", "protectedArtwork"):
            if key in fixture and scene[key] != fixture[key]:
                failures.append(f"annotation/{scene['id']}: {key} differs from frozen source fixture")
    return failures


def manifest_failures(manifest, path, root, qualify=False):
    failures = []
    if manifest["schemaVersion"] != 1:
        failures.append("manifest: unsupported schema")
    lock = path.with_suffix(".sha256")
    if not lock.exists() or lock.read_text().strip().lower() != digest(path, canonical_json=True):
        failures.append("manifest: frozen SHA256 lock missing or changed; create a new version before tuning")
    for item in manifest["inputs"]:
        source = root / item["path"]
        if item["privacy"] not in ("public-synthetic", "local-private"):
            failures.append("manifest: input privacy classification absent")
        if item["privacy"] == "public-synthetic" and (source.is_absolute() and not source.resolve().is_relative_to(root.resolve())
                or ".cache" in Path(item["path"]).parts):
            failures.append("manifest: private/local paths cannot be classified as public synthetic inputs")
        if not source.is_file() or digest(source, item.get("hashMode") == "canonical-json") != item["sha256"].lower():
            failures.append(f"manifest: input hash missing or changed: {item['path']}")
    frozen_inputs = {item["path"] for item in manifest["inputs"]}
    if any(scene["fixturePath"] not in frozen_inputs for scene in manifest["scenes"]):
        failures.append("manifest: scene fixture lacks a frozen input hash")
    failures.extend(annotation_failures(manifest, root))
    for scene in manifest["scenes"]:
        failures.extend(source_image_failures(manifest, scene, root))
    if qualify:
        baseline_keys = ("binarySha256", "assemblyVersion", "moduleVersionId", "modelSha256",
                         "promptSha256", "runtime", "settingsSha256", "font", "captureSize", "dpi", "zoom")
        if any(manifest["baseline"].get(key) in (None, "", []) for key in baseline_keys):
            failures.append("baseline: exact executable/configuration identity is incomplete")
        reviewed = manifest["corpus"]["reviewedPassages"]
        qualified = set()
        for passage in reviewed:
            review = passage.get("independentReviewEvidence", {})
            evidence = root / review.get("path", "")
            if (review.get("reviewer") and all(review.get(k) is True for k in ("source", "meaning", "visual"))
                    and "ambiguity" in passage and evidence.is_file()
                    and digest(evidence) == review.get("sha256")):
                qualified.add(passage["id"])
        if len(qualified) < max(100, manifest["requirements"]["minimumReviewedPassages"]):
            failures.append("corpus: fewer than 100 independently reviewed source/meaning/visual passages")
        untouched = {p["id"] for p in manifest["corpus"]["holdouts"]
                     if p["id"] in qualified and p.get("frozenBeforeTuning") is True
                     and p.get("tuningExposure") == [] and p.get("partition") == "unseen"}
        if len(untouched) < max(30, manifest["requirements"]["minimumUntouchedHoldouts"]):
            failures.append("corpus: fewer than 30 frozen untouched unseen passages")
        for kind in ("latency", "resources", "liveObservation", "budgets"):
            evidence = manifest.get("qualificationEvidence", {}).get(kind, {})
            artifact = root / evidence.get("path", "")
            if not artifact.is_file() or digest(artifact) != evidence.get("sha256"):
                failures.append(f"qualification: hashed {kind} evidence artifact is absent")
        if manifest["pendingEvidence"]:
            failures.append("qualification: declared timing/resource/live-observation gates remain open")
    return failures


def valid_box(box):
    return (isinstance(box, list) and len(box) == 4
            and all(isinstance(v, (int, float)) and math.isfinite(v) for v in box)
            and box[2] > 0 and box[3] > 0)


def intersects(a, b):
    return a[0] < b[0] + b[2] and b[0] < a[0] + a[2] and a[1] < b[1] + b[3] and b[1] < a[1] + a[3]


def contains(a, b):
    return a[0] <= b[0] and a[1] <= b[1] and a[0] + a[2] >= b[0] + b[2] and a[1] + a[3] >= b[1] + b[3]


def caption_text(item, badges):
    text = item["text"].replace("\r", "").replace("\n", "")
    prefix = str(badges.get(item["regionId"])) + ". "
    return text[len(prefix):] if item["regionId"] in badges and text.startswith(prefix) else text


def report_failures(scene, report):
    failures = []
    def fail(stage, passage, message):
        failures.append(f"{stage}/{passage}: {message}")

    if report["id"] != scene["id"] or report["mode"] not in ("fixed-text", "complete-processing"):
        return ["manifest: report identity or replay mode mismatch"]
    for key in ("dpi", "zoom", "sourceLanguage", "targetLanguage"):
        if report[key] != scene[key]:
            fail("manifest", scene["id"], f"{key} differs")
    if report["captureBounds"][2:] != [scene["width"], scene["height"]]:
        fail("manifest", scene["id"], "capture size differs")
    fixed_control = (report["mode"] == "fixed-text"
                     and scene.get("annotationOrigin", "").startswith("authored-synthetic-source;"))
    declared = {p["id"]: p for p in report["intendedPassages"]}
    regions = report["regions"] or []
    items = report.get("captions", [])
    badges = {i["regionId"]: i["text"] for i in items if i["kind"] == "association-badge"}
    associations = {}
    for passage in scene["passages"]:
        pid = passage["id"]
        if pid in declared and declared[pid]["sourceText"] != passage["sourceText"]:
            fail("annotation", pid, "report source annotation disagrees with frozen annotation")
        bounds = passage.get("bounds")
        if passage["regionId"] is not None:
            matches = [r for r in regions if r["id"] == passage["regionId"]]
        else:
            matches = [r for r in regions if valid_box(bounds) and valid_box(r.get("bounds"))
                       and intersects(bounds, r["bounds"])]
        if not matches:
            stage = "unresolved-before-recognized-text"
            if valid_box(bounds) and report.get("detectedRegions") is not None:
                detected = [b for b in report["detectedRegions"] if valid_box(b) and intersects(b, bounds)]
                stage = "detection" if not detected else "unreadable-region"
            fail(stage, pid, "source passage absent from recognized regions")
            continue
        if (len(matches) != 1 or passage["regionId"] is None and sum(
                valid_box(p.get("bounds")) and intersects(p["bounds"], matches[0]["bounds"])
                for p in scene["passages"]) > 1):
            fail("grouping", pid, "recognized regions do not uniquely correspond to one annotated visual block")
            continue
        region = matches[0]
        associations[pid] = region["id"]
        if passage["regionId"] is not None:
            associations[passage["regionId"]] = region["id"]
        if region["recognizedText"] != passage["sourceText"]:
            fail("recognition", pid, "recognized characters differ from annotated source")
        expected = passage.get("expectedTranslation")
        if fixed_control and expected is not None and region["translation"] != expected:
            fail("translation", pid, "translation differs from frozen synthetic meaning control")
        captions = [i for i in items if i["kind"] == "caption" and i["regionId"] == region["id"]]
        if len(captions) != 1:
            fail("placement", pid, "complete translation needs one associated caption")
            continue
        caption = captions[0]
        if not region["translation"] or caption_text(caption, badges) != region["translation"]:
            fail("distribution", pid, "displayed spans drop, duplicate, or change the complete translation")
        box = caption["bounds"]
        if (not valid_box(box) or not contains([0, 0, scene["width"], scene["height"]], box)
                or not isinstance(caption["fontSize"], (int, float))
                or not math.isfinite(caption["fontSize"]) or caption["fontSize"] < 12):
            fail("placement", pid, "invalid geometry or caption below 12 DIP")
            continue
        for container in scene["textContainers"]:
            if associations.get(container["regionId"], container["regionId"]) == region["id"] and container.get("requireCaptionInside"):
                if caption["fallbackReason"] is not None or not contains(container["bounds"], box):
                    fail("placement", pid, "required local caption escaped its text container")
    for passage in scene.get("canonicalPassages", []) if fixed_control else []:
        ordered = [i for rid in passage["regionIds"] for i in items
                   if i["kind"] == "caption" and i["regionId"] == associations.get(rid, rid)]
        if (len(ordered) != len(passage["regionIds"])
                or "".join(caption_text(i, badges) for i in ordered) != passage["canonicalThai"]):
            fail("distribution", passage["id"], "ordered visual-block spans do not retain canonical Thai exactly")
    for item in items:
        if item.get("drawnBounds") is not None and item["drawnBounds"] != item["bounds"]:
            fail("placement", item.get("regionId"), "drawn caption bounds differ from recorded bounds")
        if not valid_box(item["bounds"]):
            fail("placement", item.get("regionId"), "invalid caption-layer bounds")
            continue
        for protected in scene["protectedArtwork"]:
            if intersects(item["bounds"], protected["bounds"]):
                fail("placement", item.get("regionId"), "caption layer intrudes on protected artwork")
        for container in scene["textContainers"]:
            if associations.get(container["regionId"], container["regionId"]) == item.get("regionId") and container.get("requireCaptionInside"):
                if not contains(container["bounds"], item["bounds"]):
                    fail("placement", item.get("regionId"), "caption layer escaped required local container")
    captions = [i for i in items if i["kind"] == "caption" and valid_box(i["bounds"])]
    if any(intersects(a["bounds"], b["bounds"]) for n, a in enumerate(captions) for b in captions[n + 1:]):
        fail("placement", scene["id"], "captions collide")
    return failures


def self_check(manifest, root):
    import runpy
    from unittest.mock import patch
    runpy.run_path(str(Path(__file__).resolve().parents[1] / "composite-video.py"))["self_check"]()
    runpy.run_path(str(Path(__file__).with_name("check-live-evidence.py")))["self_check"]()
    cache = root / ".cache"
    cache.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=cache) as folder:
        path = Path(folder) / "evaluation.json"
        path.write_text(json.dumps(manifest), encoding="utf-8")
        path.with_suffix(".sha256").write_text(digest(path, True), encoding="utf-8")
        assert not manifest_failures(manifest, path, root)
        path.write_text(json.dumps(manifest, indent=2).replace("\n", "\r\n"), encoding="utf-8")
        assert not manifest_failures(manifest, path, root), "Formatting and CRLF must not alter frozen JSON values"
        changed = deepcopy(manifest)
        changed["checkpoint"] = "changed"
        changed["pendingEvidence"] = []
        path.write_text(json.dumps(changed), encoding="utf-8")
        failures = manifest_failures(changed, path, root, qualify=True)
        assert any("frozen SHA256" in f for f in failures), "Changed manifest values must fail the frozen lock"
        assert all(any(kind in f for f in failures) for kind in ("latency", "resources", "liveObservation", "budgets"))
    with tempfile.TemporaryDirectory(dir=cache) as folder:
        folder = Path(folder)
        source = folder / "source.png"
        observed = folder / "report.captured-view.png"
        Image.new("RGBA", (600, 420), (240, 230, 220, 255)).save(source, compress_level=0)
        with Image.open(source) as image:
            image.save(observed, compress_level=9)
        assert digest(source) != digest(observed), "PNG encoding may change without changing source pixels"
        scene = deepcopy(next(s for s in manifest["scenes"] if s["id"] == "contained-dialogue"))
        fixture = folder / "processing.json"
        fixture.write_text(json.dumps({"id": scene["id"], "capturedView": "source.png",
                                       "intendedPassages": scene["passages"], "protectedArtwork": scene["protectedArtwork"]}), encoding="utf-8")
        scene["fixturePath"] = str(fixture)
        private = deepcopy(manifest)
        private["scenes"] = [scene]
        private["inputs"] = [{"path": str(fixture), "sha256": digest(fixture, True),
                              "privacy": "local-private", "hashMode": "canonical-json"},
                             {"path": str(source), "sha256": digest(source), "privacy": "local-private"}]
        frozen = folder / "evaluation.json"
        frozen.write_text(json.dumps(private), encoding="utf-8")
        frozen.with_suffix(".sha256").write_text(digest(frozen, True), encoding="utf-8")
        report = {"capturedViewEvidence": observed.name, "captureBounds": [0, 0, 600, 420]}
        report_path = folder / "report.json"
        assert not manifest_failures(private, frozen, root)
        assert not source_image_failures(private, scene, root, report, report_path), "Reencoded source needs exact decoded-pixel equality"
        with patch.dict(globals(), {"MAX_CAPTURE_PIXELS": 1}), patch.object(Image.Image, "load", side_effect=AssertionError("Oversized pixels must not load")):
            assert any("pixel limit" in f for f in source_image_failures(private, scene, root, report, report_path))
        with patch.object(Image, "MAX_IMAGE_PIXELS", 1):
            assert any("invalid captured-view image" in f for f in source_image_failures(private, scene, root, report, report_path))
        observed.write_bytes(b"not a PNG")
        assert any("invalid captured-view image" in f for f in source_image_failures(private, scene, root, report, report_path))
        observed.unlink()
        assert source_image_failures(private, scene, root, report, report_path), "Missing report image must fail"
        unbound = deepcopy(private)
        unbound["inputs"].pop()
        assert source_image_failures(unbound, scene, root), "Every referenced image must be frozen"
        public = deepcopy(private)
        public["inputs"][-1]["privacy"] = "public-synthetic"
        assert source_image_failures(public, scene, root), "Captured inputs remain local-private"
        with Image.open(source) as image:
            changed = image.copy()
        changed.putpixel((0, 0), (0, 0, 0, 255))
        changed.save(observed)
        assert source_image_failures(private, scene, root, report, report_path), "One mismatched report pixel must fail"
        changed.save(source)
        assert manifest_failures(private, frozen, root), "Changed source image must fail with unchanged JSON/lock"
    missing = deepcopy(manifest)
    missing["scenes"][0]["passages"].pop()
    assert any(f.startswith("annotation/") for f in annotation_failures(missing, root))
    scene = deepcopy(next(s for s in manifest["scenes"] if s["id"] == "contained-dialogue"))
    scene["passages"][0].update(sourceText="太郎は花子を助けた。", expectedTranslation="ทาโร่ช่วยฮานาโกะ", bounds=[260, 155, 72, 40])
    passage = scene["passages"][0]
    report = {"id": scene["id"], "mode": "fixed-text", "dpi": scene["dpi"], "zoom": scene["zoom"],
              "sourceLanguage": scene["sourceLanguage"], "targetLanguage": scene["targetLanguage"],
              "captureBounds": [0, 0, scene["width"], scene["height"]], "intendedPassages": [deepcopy(passage)],
              "regions": [{"id": "dialogue", "bounds": passage["bounds"], "recognizedText": passage["sourceText"], "translation": passage["expectedTranslation"]}],
              "captions": [{"kind": "caption", "regionId": "dialogue", "text": passage["expectedTranslation"],
                            "bounds": [250, 150, 95, 50], "fontSize": 16, "fallbackReason": None}]}
    scene["passages"].append({"id": "detail", "regionId": "detail", "sourceText": "金を受け取らなかった。",
                              "expectedTranslation": "โดยไม่รับเงิน", "bounds": [260, 215, 72, 40]})
    report["intendedPassages"].append(deepcopy(scene["passages"][-1]))
    report["regions"].append({"id": "detail", "bounds": [260, 215, 72, 40], "recognizedText": "金を受け取らなかった。", "translation": "โดยไม่รับเงิน"})
    report["captions"].append({"kind": "caption", "regionId": "detail", "text": "โดยไม่รับเงิน",
                               "bounds": [250, 215, 95, 50], "fontSize": 16, "fallbackReason": None})
    scene["canonicalPassages"] = [{"id": "role-and-detail", "regionIds": ["dialogue", "detail"],
                                  "canonicalThai": "ทาโร่ช่วยฮานาโกะโดยไม่รับเงิน"}]
    assert not report_failures(scene, report), report_failures(scene, report)
    drawn = deepcopy(report)
    for item in drawn["captions"]:
        item["drawnBounds"] = list(item["bounds"])
    assert not report_failures(scene, drawn), "Matching drawn and recorded bounds must pass"
    drawn["captions"][0]["drawnBounds"][:2] = [0, 0]
    assert any("drawn caption bounds differ" in failure for failure in report_failures(scene, drawn)), \
        "A caption arranged at the origin must fail even when recorded placement is valid"
    scaled_scene, scaled_report = deepcopy(scene), deepcopy(report)
    scaled_scene.update(dpi=144, zoom=1.25)
    scaled_report.update(dpi=144, zoom=1.25)
    assert not report_failures(scaled_scene, scaled_report), "Replay bounds already use physical capture-relative pixels"
    paraphrase = deepcopy(report)
    paraphrase["regions"][0]["translation"] = "ทาโร่ได้ช่วยฮานาโกะ"
    paraphrase["captions"][0]["text"] = "ทาโร่ได้ช่วยฮานาโกะ"
    paraphrase["mode"] = "complete-processing"
    assert not report_failures(scene, paraphrase), "Processing paraphrases require meaning review, not frozen Thai equality"
    private_scene = deepcopy(scene)
    private_scene["annotationOrigin"] = "independently-reviewed-source"
    paraphrase["mode"] = "fixed-text"
    assert not report_failures(private_scene, paraphrase), "Private fixed-text results are not authored synthetic meaning controls"
    independent_scene, independent_report = deepcopy(private_scene), deepcopy(paraphrase)
    independent_report["mode"] = "complete-processing"
    independent_report["detectedRegions"] = [r["bounds"] for r in independent_report["regions"]]
    for n, p in enumerate(independent_scene["passages"]):
        p["regionId"] = None
        independent_report["regions"][n]["id"] = str(n)
        independent_report["captions"][n]["regionId"] = str(n)
        independent_report["intendedPassages"][n]["regionId"] = "untrusted-dynamic-assignment"
    assert not report_failures(independent_scene, independent_report), report_failures(independent_scene, independent_report)
    corrupt = deepcopy(independent_report)
    corrupt["regions"][0]["recognizedText"] = "大郎は花子を助けた。"
    errors = report_failures(independent_scene, corrupt)
    assert any(f.startswith("recognition/dialogue:") for f in errors)
    assert not any(f.startswith("detection/dialogue:") for f in errors)
    ambiguous = deepcopy(independent_report)
    ambiguous["regions"].append(dict(ambiguous["regions"][0], id="extra"))
    assert any(f.startswith("grouping/dialogue:") for f in report_failures(independent_scene, ambiguous))
    combined = deepcopy(independent_report)
    combined["regions"][0]["bounds"] = [260, 155, 72, 100]
    assert any(f.startswith("grouping/dialogue:") for f in report_failures(independent_scene, combined))
    missing = deepcopy(independent_report)
    missing["regions"].pop(0)
    missing["detectedRegions"].pop(0)
    assert any(f.startswith("detection/dialogue:") for f in report_failures(independent_scene, missing))
    unreadable = deepcopy(missing)
    unreadable["detectedRegions"].append(independent_scene["passages"][0]["bounds"])
    assert any(f.startswith("unreadable-region/dialogue:") for f in report_failures(independent_scene, unreadable))
    misplaced = deepcopy(independent_report)
    misplaced["captions"][0]["bounds"] = [390, 150, 95, 50]
    assert any(f.startswith("placement/dialogue:") for f in report_failures(independent_scene, misplaced))
    checks = [
        ("recognition", lambda r: r["regions"][0].update(recognizedText="大郎は花子を助けた。")),
        ("translation", lambda r: (r["regions"][0].update(translation="ฮานาโกะช่วยทาโร่"),
                                    r["captions"][0].update(text="ฮานาโกะช่วยทาโร่"))),
        ("distribution", lambda r: r["captions"][1].update(text="")),
        ("placement", lambda r: r["captions"][0].update(bounds=[45, 70, 105, 135])),
    ]
    for stage, mutate in checks:
        corrupted = deepcopy(report)
        mutate(corrupted)
        assert any(f.startswith(stage + "/") for f in report_failures(scene, corrupted)), stage
    print("PASS independent null-ID/corrupt/ambiguous/missing/unreadable associations and frozen-source/report pixel checks")
    print("PASS five negative controls: annotation, recognition, translation roles, distribution, placement; no renderer/model/human-review claim")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=DEFAULT)
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--report", type=Path)
    parser.add_argument("--scene")
    parser.add_argument("--qualify", action="store_true", help="Fail all outstanding executable/review/unseen/evidence gates")
    parser.add_argument("--self-check", action="store_true")
    args = parser.parse_args()
    manifest = read_json(args.manifest)
    failures = manifest_failures(manifest, args.manifest, args.root, args.qualify)
    if args.self_check:
        self_check(manifest, args.root)
    if args.report:
        if not args.scene:
            parser.error("--report requires an explicit frozen --scene")
        scene = next(s for s in manifest["scenes"] if s["id"] == args.scene)
        report = read_json(args.report)
        failures.extend(source_image_failures(manifest, scene, args.root, report, args.report))
        failures.extend(report_failures(scene, report))
    print(json.dumps({"evaluationId": manifest["evaluationId"], "manifestSha256": digest(args.manifest, canonical_json=True),
                      "scenes": len(manifest["scenes"]), "failures": failures,
                      "pendingEvidence": manifest["pendingEvidence"],
                      "scope": "Replay annotation/literal/geometry gates; not independent semantic review, visible compositor behavior, or performance"}, indent=2))
    return 1 if failures else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, TypeError, StopIteration, AssertionError) as error:
        print(f"FAIL: incomplete or invalid evaluation evidence: {error}", file=sys.stderr)
        sys.exit(1)
