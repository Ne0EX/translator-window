# T01 negative session baseline: final OCR and incomplete passages

Status: isolated red regression, not integrated. T03 production implementation has not begun and no T03 acceptance is claimed. Production source stays at baseline f7eff21.

The existing layout-hold fake OCR/translator seam drives the real LiveTranslationSession and SubtitleOverlay. Each case declares a two-block passage with recognized order 0, either missing order 1 or blank order 1, and a separate recognized independent passage 3. The required behavior is to request and caption only passage 3 while leaving the unresolved group's source visible, including after final OCR. This records the T03 requirement that a final OCR notification cannot bypass passage completeness as T01 negative session evidence.

Both cases fail on unchanged production: translator requests are [3,7-0], captions are [Read 0,Recovered caption], and the rendered caption layer intersects the unresolved source bounds. The observation comes from public live canvas visuals at effective DPI, not helper-only readiness assertions or exact alpha/glyph-pixel comparison. The session harness exits 1 after recording both cases.

Only tests/layout-hold/Program.cs changes: the two fake source cases, the session assertions, and --incomplete-passage-only selection. The normal full harness also includes the regression at its end. The fake capture marker color is bounded for the two new markers; existing marker colors are unchanged. No production source, OCR worker, translator worker, private reader input, model, or root binary changes.

From the isolated feature worktree:

```powershell
D:/Codingspace/translater-window/.tools/dotnet/dotnet.exe build tests/layout-hold/LayoutHoldCheck.csproj -c Release --nologo
D:/Codingspace/translater-window/.tools/dotnet/dotnet.exe tests/layout-hold/bin/Release/net8.0-windows10.0.19041.0/LayoutHoldCheck.dll --incomplete-passage-only
```

Build passed with zero warnings/errors. The selected execution failed as intended with exit 1. Full legacy session suite was not rerun for this bounded negative-baseline task.

Exact failed output stays under ignored .cache/implement-spec/baseline/passage-completeness-red-v1/baseline-failed-output-v1.txt; raw SHA256 80a230a7182d30ae100d4e58aefd284ff696b73e95274ad00e383011da86f54c. The binary/source identity and observations are bound in baseline-negative-session-v1.json; raw SHA256 8a33a374546428a3a57b3fe1d5519920fd3e52b7a23ae46518ddda3384d842f3. Do not cherry-pick these red tests into integration. Production repair and broader passage membership/reuse checks remain subsequent work after baseline prerequisites.
