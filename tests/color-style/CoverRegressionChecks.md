Run the model-free cover regressions through their separate entry point (the shared runner is unchanged):

```powershell
$env:DOTNET_TieredCompilation = '0'
$dotnet = 'D:/Codingspace/translater-window/.tools/dotnet/dotnet.exe'
& $dotnet build tests/color-style/ColorStyleCheck.csproj -c Release -p:UseSharedCompilation=false -p:DefineConstants=COVER_REGRESSIONS -p:StartupObject=CoverRegressionChecks -o .cache/cover-regressions
& $dotnet .cache/cover-regressions/ColorStyleCheck.dll
& $dotnet .cache/cover-regressions/ColorStyleCheck.dll --saved PRIVATE_MANIFEST
```

The synthetic pairs cover late flood-budget recovery, interrupted versus continuous connectors, terminal punctuation versus unrelated marks, transparent paper versus protected contours, frame-adjacent lettering, and clipped versus complete glyphs. Existing rejection/contour controls remain in the normal runner and must also pass.

The optional private manifest is an array of cases with `id`, absolute `image`, `region: [x,y,w,h]`, `owners`, `lettering` boxes and `maxRemaining`. Optional fields are `mask`, frozen `before` cover, expected `kind`, exact `preserve` boxes, and `paperSamples: [[x,y,expectedBlue], ...]`. Dark lettering means source blue below 192. Pale counts describe unchanged source pixels; they also include paper noise and are diagnostic, not a completeness assertion. Paper samples and lettering/art annotations supply the assertions.

The saved probe runs all cases, reports every failure, and writes local `<id>.png` outputs beside the manifest. Keep private manifests and outputs outside tracked files. Rebuild normally before running the shared ColorStyleCheck executable again.
