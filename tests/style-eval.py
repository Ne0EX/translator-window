"""Prepare the private T19 development scenes and a four-mode replay sequence."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import tempfile

from PIL import Image


SCENES = (
    ("sen-v29", "live24d-sen/v29"), ("sen-v30", "live24d-sen/v30"),
    ("s1", None), ("cd-v00", "live24-cd/v00"), ("cd-v01", "live24-cd/v01"),
    ("ty-v00", "live24-ty/v00"), ("ty-v01", "live24-ty/v01"), ("ty-v03", "live24-ty/v03"),
    ("sen-v00", "live24d-sen/v00"), ("sen-v12", "live24d-sen/v12"),
    ("cd-v02", "live24-cd/v02"), ("ty-v05", "live24-ty/v05"), ("wistoria", None),
)
S1 = "live-t18-best-d2/run/20261025-215536953-3bb1b43f.source.png"
S1_SHA256 = "EED8D49322F4C58AB26719A58258EE5C6A39E43A8797F07C7847E8CB272D58F5"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def save(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def prepare(qa, references, output):
    qa, output = qa.resolve(), output.resolve()
    if output.parent != qa or not output.name.startswith("t19-"):
        raise ValueError("Private evaluation output must be a qa/t19-* directory")
    if digest(qa / S1) != S1_SHA256:
        raise ValueError("S1 source hash differs from the frozen spec")
    scenes = output / "scenes"
    scenes.mkdir(parents=True, exist_ok=False)
    inventory, trials = [], []
    for name, origin in SCENES:
        destination = scenes / name
        destination.mkdir()
        if origin:
            source_scene = qa / origin / "scene.json"
            scene = json.loads(source_scene.read_text(encoding="utf-8"))
            source = source_scene.parent / scene["capturedView"]
            shutil.copyfile(source_scene, destination / "scene.json")
            shutil.copyfile(source, destination / scene["capturedView"])
        else:
            source = qa / S1 if name == "s1" else references / "wistoria-4-ja.jpg"
            with Image.open(source) as image:
                if name == "wistoria" and image.size != (421, 640):
                    raise ValueError("Wistoria JA must be the 421 x 640 reference")
                scene = dict(schemaVersion=1, id=name, capturedView="view" + source.suffix,
                             width=image.width, height=image.height, dpi=144 if name == "s1" else 96,
                             zoom=1, sourceLanguage="ja-comic", targetLanguage="th", autoStyle=True,
                             intendedPassages=[], protectedArtwork=[])
            shutil.copyfile(source, destination / scene["capturedView"])
            save(destination / "scene.json", scene)
        inventory.append(dict(id=name, originalSource=str(source), sourceSha256=digest(source),
                              scenePath=str(destination / "scene.json"), sceneSha256=digest(destination / "scene.json"),
                              width=scene["width"], height=scene["height"], dpi=scene["dpi"], zoom=scene["zoom"]))
        trials.append(dict(fixturePath=str(destination / "scene.json"),
                           trialClass="warmup" if not trials else "warm-uncached"))
    save(output / "inventory.json", dict(schemaVersion=1, dataset="style-eval-v1", views=inventory))
    save(output / "sequence.json", dict(schemaVersion=1, trials=trials))
    print(f"Prepared {len(trials)} scenes in {output}")


def self_check():
    global S1_SHA256
    frozen_hash = S1_SHA256
    try:
        with tempfile.TemporaryDirectory() as temporary:
            qa = Path(temporary)
            references = qa / "references"
            references.mkdir()
            Image.new("RGB", (421, 640), "white").save(references / "wistoria-4-ja.jpg")
            source = qa / S1
            source.parent.mkdir(parents=True)
            Image.new("RGB", (20, 30), "white").save(source)
            S1_SHA256 = digest(source)
            for name, origin in SCENES:
                if origin:
                    folder = qa / origin
                    folder.mkdir(parents=True)
                    shutil.copyfile(source, folder / "view.png")
                    save(folder / "scene.json", dict(schemaVersion=1, id=name, capturedView="view.png",
                         width=20, height=30, dpi=96, zoom=1, intendedPassages=[], protectedArtwork=[]))
            output = qa / "t19-check"
            prepare(qa, references, output)
            sequence = json.loads((output / "sequence.json").read_text())
            assert len(sequence["trials"]) == 13
            assert sequence["trials"][0]["trialClass"] == "warmup"
            assert all(t["trialClass"] == "warm-uncached" for t in sequence["trials"][1:])
            assert (output / "scenes/sen-v29/scene.json").read_bytes() == (qa / "live24d-sen/v29/scene.json").read_bytes()
            assert digest(output / "scenes/s1/view.png") == S1_SHA256
            assert json.loads((output / "scenes/s1/scene.json").read_text())["dpi"] == 144
            assert digest(output / "scenes/wistoria/view.jpg") == digest(references / "wistoria-4-ja.jpg")
            for destination in (qa / "wrong", qa / "nested/t19-wrong"):
                try:
                    prepare(qa, references, destination)
                except ValueError:
                    pass
                else:
                    raise AssertionError("Private output accepted outside qa/t19-*")
            S1_SHA256 = "0" * 64
            try:
                prepare(qa, references, qa / "t19-changed")
            except ValueError:
                pass
            else:
                raise AssertionError("Changed S1 source accepted")
    finally:
        S1_SHA256 = frozen_hash
    print("style-eval self-check passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("qa", type=Path, nargs="?")
    parser.add_argument("references", type=Path, nargs="?")
    parser.add_argument("output", type=Path, nargs="?")
    parser.add_argument("--self-check", action="store_true")
    args = parser.parse_args()
    if args.self_check:
        self_check()
    elif all((args.qa, args.references, args.output)):
        prepare(args.qa, args.references, args.output)
    else:
        parser.error("qa, references and output are required")
