# LATTE Thai word segmentation attribution

Model: [iapp/OpenThai2.0-LATTE-WordSeg-Lite](https://huggingface.co/iapp/OpenThai2.0-LATTE-WordSeg-Lite) by iApp Technology,
wheel `openthai2_0_latte_wordseg_lite-0.1.2`.

- `model.int8.onnx` (SHA256 `2f8d3495...` per `manifest.json`), `lexicon.txt.gz` and `manifest.json` are unmodified
  upstream files, licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).
- `charclass-runs.txt` is upstream `charclass.npz` (CC BY-SA 4.0) rewritten as hexadecimal code-point runs with their class;
  the values are unchanged. It is shared under the same CC BY-SA 4.0 licence.
- `src/Translumo/Local/ThaiWordSegmenter.cs` ports the upstream Python runtime (Apache-2.0) to C#.

Runtime: [ONNX Runtime](https://github.com/microsoft/onnxruntime) 1.20.1 (`Microsoft.ML.OnnxRuntime`), MIT.
