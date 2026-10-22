"""Provision the pinned manga inpainting weights. Runtime loaders never download files."""
import hashlib
import json
import os
import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
os.environ["HF_HOME"] = str(ROOT / ".cache" / "huggingface")
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
os.environ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1"
from huggingface_hub import hf_hub_download

from inpainter import MODEL_FILE, MODEL_SHA256

MODEL = "dreMaz/AnimeMangaInpainting"

if __name__ == "__main__":
    destination = ROOT / "models" / "inpainting"
    target = destination / MODEL_FILE
    if not target.is_file():
        destination.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(hf_hub_download(MODEL, MODEL_FILE), target)
    digest = hashlib.sha256()
    with target.open("rb") as weights:
        for chunk in iter(lambda: weights.read(1 << 20), b""):
            digest.update(chunk)
    if digest.hexdigest() != MODEL_SHA256:
        target.unlink()
        raise SystemExit(f"{MODEL_FILE} does not match the pinned SHA-256; removed.")
    (destination / "provisioned.json").write_text(json.dumps(
        {"model": MODEL, "file": MODEL_FILE, "sha256": MODEL_SHA256, "license": "MIT",
         "architecture": "LaMa big-lama layout (Suvorov et al., 2021)"}, indent=2), encoding="utf-8")
    print(f"Manga inpainter ready: {target}")
