"""Check frozen annotations against existing replay reports, without models or rendering."""

import argparse
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[2]
DEFAULT = ROOT / "tests/replay/fixtures/evaluation-v1.json"


def digest(path, canonical_json=False):
    data = (json.dumps(read_json(path), ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
            if canonical_json else path.read_bytes())
    return hashlib.sha256(data).hexdigest()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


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
        source = read_json(root / scene["fixturePath"])
        fixture = next(c for c in source.get("cases", [source]) if c["id"] == scene["id"])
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
    for passage in scene["passages"]:
        pid = passage["id"]
        if pid in declared and declared[pid]["sourceText"] != passage["sourceText"]:
            fail("annotation", pid, "report source annotation disagrees with frozen annotation")
        matches = [r for r in regions if r["id"] == passage["regionId"]] if passage["regionId"] is not None else []
        if not matches:
            stage = "unresolved-before-recognized-text"
            if valid_box(passage.get("bounds")) and report.get("detectedRegions") is not None:
                detected = [b for b in report["detectedRegions"] if valid_box(b) and intersects(b, passage["bounds"])]
                stage = "detection" if not detected else "recognition"
            fail(stage, pid, "source passage absent from recognized regions")
            continue
        if len(matches) != 1:
            fail("grouping", pid, "multiple recognized regions claim one visual block")
            continue
        region = matches[0]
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
            if container["regionId"] == region["id"] and container.get("requireCaptionInside"):
                if caption["fallbackReason"] is not None or not contains(container["bounds"], box):
                    fail("placement", pid, "required local caption escaped its text container")
    for passage in scene.get("canonicalPassages", []) if fixed_control else []:
        ordered = [i for rid in passage["regionIds"] for i in items
                   if i["kind"] == "caption" and i["regionId"] == rid]
        if (len(ordered) != len(passage["regionIds"])
                or "".join(caption_text(i, badges) for i in ordered) != passage["canonicalThai"]):
            fail("distribution", passage["id"], "ordered visual-block spans do not retain canonical Thai exactly")
    for item in items:
        if not valid_box(item["bounds"]):
            fail("placement", item.get("regionId"), "invalid caption-layer bounds")
            continue
        for protected in scene["protectedArtwork"]:
            if intersects(item["bounds"], protected["bounds"]):
                fail("placement", item.get("regionId"), "caption layer intrudes on protected artwork")
        for container in scene["textContainers"]:
            if container["regionId"] == item.get("regionId") and container.get("requireCaptionInside"):
                if not contains(container["bounds"], item["bounds"]):
                    fail("placement", item.get("regionId"), "caption layer escaped required local container")
    captions = [i for i in items if i["kind"] == "caption" and valid_box(i["bounds"])]
    if any(intersects(a["bounds"], b["bounds"]) for n, a in enumerate(captions) for b in captions[n + 1:]):
        fail("placement", scene["id"], "captions collide")
    return failures


def self_check(manifest, root):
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
    missing = deepcopy(manifest)
    missing["scenes"][0]["passages"].pop()
    assert any(f.startswith("annotation/") for f in annotation_failures(missing, root))
    scene = deepcopy(next(s for s in manifest["scenes"] if s["id"] == "contained-dialogue"))
    scene["passages"][0].update(sourceText="太郎は花子を助けた。", expectedTranslation="ทาโร่ช่วยฮานาโกะ")
    passage = scene["passages"][0]
    report = {"id": scene["id"], "mode": "fixed-text", "dpi": scene["dpi"], "zoom": scene["zoom"],
              "sourceLanguage": scene["sourceLanguage"], "targetLanguage": scene["targetLanguage"],
              "captureBounds": [0, 0, scene["width"], scene["height"]], "intendedPassages": [deepcopy(passage)],
              "regions": [{"id": "dialogue", "recognizedText": passage["sourceText"], "translation": passage["expectedTranslation"]}],
              "captions": [{"kind": "caption", "regionId": "dialogue", "text": passage["expectedTranslation"],
                            "bounds": [250, 150, 95, 50], "fontSize": 16, "fallbackReason": None}]}
    scene["passages"].append({"id": "detail", "regionId": "detail", "sourceText": "金を受け取らなかった。",
                              "expectedTranslation": "โดยไม่รับเงิน", "bounds": [260, 215, 72, 40]})
    report["intendedPassages"].append(deepcopy(scene["passages"][-1]))
    report["regions"].append({"id": "detail", "recognizedText": "金を受け取らなかった。", "translation": "โดยไม่รับเงิน"})
    report["captions"].append({"kind": "caption", "regionId": "detail", "text": "โดยไม่รับเงิน",
                               "bounds": [250, 215, 95, 50], "fontSize": 16, "fallbackReason": None})
    scene["canonicalPassages"] = [{"id": "role-and-detail", "regionIds": ["dialogue", "detail"],
                                  "canonicalThai": "ทาโร่ช่วยฮานาโกะโดยไม่รับเงิน"}]
    assert not report_failures(scene, report), report_failures(scene, report)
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
        failures.extend(report_failures(scene, read_json(args.report)))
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
