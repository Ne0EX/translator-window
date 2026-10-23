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
