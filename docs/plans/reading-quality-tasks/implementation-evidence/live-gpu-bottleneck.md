# Live reading bottleneck: OCR worker and translator share one small GPU (2026-10-23)

Brief for the optimization consult. Measured on the user's machine: RTX 3060 Laptop, 6 GB VRAM, Comet showing
古事記（下） on tameshiyo, Release app at `ed91c03`/`1a53224`, Hy-MT2 through `local-model/native_server.py`
(llama-server, `--n-gpu-layers 99 --parallel 4`, cont-batching, q8 KV), OCR worker `local-ocr/worker.py`
(comic-text-detector ONNX, manga-ocr torch, LaMa big-lama inpainter torch, all CUDA).

## Caveat: every page measured was the dimmed worst case

Comet's end-of-book share dialog (SNSでシェア / 閉じる) stayed open; page turns work beneath it, so all captures
(pages 25–27 and the spreads before them) have mean luminance about 40. Consequences: `over_art` marks almost every
region as over art (17 of 20 per page get a LaMa patch), and the dialog's own buttons are translated. Closing the
dialog was blocked by the auto-mode classifier; the user must close it before representative white-page timings.

## Measurements

Evidence: `../qa/live-20261023{b..h}/` (driver.log, metrics.csv, flicker trace, exports). Latency is
inference-start → first progressive caption / render-complete, per page.

| Run | Inpainting | Pages | First caption | Whole page | Peak GPU memory |
|---|---|---|---|---|---|
| b | on | 6 | 3.5–4.5 s | 11–27.6 s | 5.85 GB |
| c | off (weights hidden) | 4 | 1.9–2.4 s (6.1 cold) | 5.3–6.5 s (11.5 cold) | 4.5 GB |
| e, f, h | on | 5 each | 2.2–6.2 s | 8.4–23.8 s | 5.8–5.9 GB |

Same page A298…: 14.5 s with inpainting, 6.4 s without. Settling after a page turn adds about 1 s
(quiet 450 ms + motion-frame + restore-proof).

Translator trace (`live-20261023h/llama-timings.jsonl`, 87 completions, temporary instrumentation since removed):
all finished `stop`, none ran away. Hy-MT2 alone decodes 60–100 tokens/s with ~100 ms prompt processing; while the
OCR worker is busy it drops to 4–35 tokens/s and 30–50-token prompts take 0.6–1.5 s (worst: 37 tokens in 7.8 s).

LaMa standalone (`live-20261023h/time_inpaint.py`, `prof_inpaint.py`): OCR 1.1–1.5 s, inpainting 1.5–2.5 s per
dimmed page; about 80 ms per crop regardless of size (120×165 costs the same as 450×561).

## Tried and rejected

- fp16 autocast for LaMa (FFT kept fp32): barely faster; one dark screentone patch became flat black (mean diff 28).
- Batching a page's crops in one call (fp32): matches per-crop output (p99 diff ≤ 15) but only ~15% faster.
- `torch.cuda.empty_cache()` after each page: peak GPU memory unchanged.

## Fixed

A live session ended when one passage hit the output cap ("Translation reached its output limit"); the canonical
contract makes that fatal for the session. `1a53224` retries a capped native decode once at repeat penalty 1.3;
a second cap still fails. Not reproduced under the trace, so the trigger stays unconfirmed.

## Where the time goes (current pipeline)

1. `SpatialOcr` requests `"inpaint": true`; the worker emits `detected`, then `recognized` chunks, then runs
   `attach_inpainting` (one LaMa call per over-art region) before the final reply (`worker.py` `process_image`).
2. `LiveTranslationSession` translates from the recognized progress, so Hy-MT2 decoding overlaps manga-ocr and LaMa
   on the same GPU. The two processes time-slice; neither has priority.
3. `LocalTranslator.TranslatePassagesAsync` sends passages in chunks of `Parallelism` (4) and awaits each whole
   chunk before the next, so one slow passage holds back the following three slots (visible as gaps in the trace).

## Options for the consult

- Run inpainting after the page's translations finish (or when the translator is idle), delivering patches as a
  follow-up; captions first, art second. Needs a protocol addition (inpaint-only request or post-reply message).
- Narrow what gets inpainted: only regions whose cover will actually draw bare text over art (the overlay already
  decides balloon vs free text); skip regions the overlay fills with a balloon colour anyway.
- LaMa on CPU, off the GPU entirely, if its latency is acceptable once deferred.
- Keep 4 translator slots busy: refill slots as passages finish instead of awaiting whole chunks.
- Remeasure on undimmed pages first; the dimmed spread exaggerates the inpainting load.

## Undimmed remeasure and the fix (2026-10-23, later)

The user closed the share dialog; runs `live-20261023i` (old code), `k` (per-passage publishing, LaMa 1024),
`l` (LaMa weights hidden), `m` (LaMa GPU 512) and `n` (LaMa CPU 512) read the same 古事記 pages 1–27 (brightness
153–188). `k` stalled on two pages (> 40 s) and was cut short.

| Run | Median first caption | Median whole page | Worst page | Peak GPU | OCR worker RAM |
|---|---|---|---|---|---|
| i: LaMa 1024 | 6.3 s | 12.2 s | 34.6 s | not sampled | — |
| k: LaMa 1024, `59f4a8e` | — | — | > 40 s | 5.90 GB | 4.1–4.5 GB |
| l: no LaMa | 3.6 s | 9.0 s | 15.2 s | 4.46 GB | 2.5 GB |
| m: LaMa GPU 512 | 4.1 s | 9.1 s | 16.3 s | 5.74 GB | 3.1 GB |
| n: LaMa CPU 512 | 4.3 s | 9.7 s | 20.3 s | 4.49 GB | 3.6 GB |
| o: LaMa GPU 512 + cache release (`322e843`) | 4.0 s | 8.8 s | 15.5 s | 5.46 GB (mean 4.55) | 3.1 GB |

Offline, OCR + LaMa on these white pages take 0.4–6 s per page; LaMa inpaints 0–10 regions per page (not 17/20 as on
dimmed pages). The live slowdown at 1024 was memory, not compute: GPU at 100% with memory pinned at the 6 GB limit
while Hy-MT2 produced one passage every 1–5 s. `59f4a8e` (per-passage publishing) works but cannot help while
memory spills. `9ecb68b` makes 512 the default.

## Inpainting candidate bench (`../qa/inpaint-bench/`)

`collect.py` takes the boxes the worker inpaints today (58 on 13 white pages, page area only) and the same box sizes
moved onto text-free art (57, true pixels known). `bench.py <backend>` runs one candidate per process through the
product's crop/context code; `score.py` writes `report.json` and `sheet.html` (all crops side by side).

| Backend | Crop median | Page median / worst | Extra GPU | PSNR | Screentone ratio |
|---|---|---|---|---|---|
| torch LaMa GPU 1024 | 0.12 s | 0.5 / 1.7 s | +2.9 GB | 22.8 | 0.92 |
| torch LaMa GPU 512 | 0.10 s | 0.4 / 1.0 s | +1.3 GB | 22.3 | 0.88 |
| torch LaMa CPU 1024 | 1.8 s | 7.3 / 28 s | 0 | 22.9 | 0.92 |
| torch LaMa CPU 512 | 1.2 s | 4.3 / 10 s | 0 | 22.3 | 0.88 |
| LaMa ONNX int8 / fp16 CPU (fixed 512) | 2.1 s | 7.2 / 21 s | 0 | 21.9 / 22.3 | 0.80 / 0.81 |
| LaMa ONNX dynamic CPU / GPU | 1.8 / 0.37 s | 7.8 / 1.3 s | 0 / +2.2 GB | 19.3 | 0.82 |
| MI-GAN CPU / GPU | 0.92 / 0.06 s | 3.2 / 0.2 s | 0 / +1.1 GB | 18.8 | 0.82 |
| LaMa-Dilated (Qualcomm, CelebA-HQ) CPU / GPU | 1.07 / 0.19 s | 3.9 / 0.7 s | 0 / +1.5 GB | 16.4 | 0.34 |
| Moebius GPU (15 crops) | 11.6 s | — | +5.2 GB | 25.8 (LaMa 29.5 on the same 15) | 0.84 |

By eye: MI-GAN and Moebius invent figures in empty balloons; Moebius leaves glyph-like strokes. Not run: ASUKA
(FLUX.1-Fill-dev 12B, non-commercial weights). Read, not implemented: WACV 2024 layout-guided inpainting (needs a
trained refinement network, no released weights). Downloads are in `models/inpainting-bench/` (not shipped).
