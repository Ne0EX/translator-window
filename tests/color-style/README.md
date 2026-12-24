# Color cover and caption style check

Run the deterministic plain/gradient/fallback and preset checks:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\color-style\ColorStyleCheck.csproj -c Release
```

`--check-measure` runs the T19 ownership-based measurement gates, scalar-cache and
source-role checks, and the existing `CheckSourceStyleEvidence` controls. It uses
handmade masks and WPF Japanese glyphs with known paint, including two outlines,
glow plus shadow, and all four terminal shapes. Yu Gothic, Yu Mincho and Meiryo
also cover two/three-stop gradients, two outlines, WPF blur, gradient ground and
textured-ground abstention, with system-family substitution rejected. These checks run by default
under `check-all`. Builds on the 14 GB host use `-p:UseSharedCompilation=false`;
run one heavy process at a time and finish with `dotnet build-server shutdown`.

`--saved-covers <manifest.json>` runs the same cover, eraser and source-style code
against private saved PNG crops without models. Each manifest entry supplies
`id`, `image` (relative to the manifest), `region: [x,y,w,h]`, and `kind`
(`container`, `eraser`, or `polarity`). Optional `samples: [[x,y,r,g,b], ...]`
checks reconstructed pixels within 8 levels, `preserve: [[x,y], ...]` requires
exact source pixels, and `darkFill` checks glyph-fill polarity. Container cases
must cover their lettering; eraser cases must qualify as flat. Outputs are
`<id>.after.png` beside the manifest; keep private crops and annotations outside
the repository. Default synthetic checks cover edge-attached letters, concave
outline tips, flood-budget exhaustion, colored strokes beside lettering, and art
intruding into a flat text band.

The optional SRC01 probe uses a local BMP decoded from the ignored reader-supplied
original. It does not copy the source into the repository:

```powershell
dwebp.exe .cache\planning\0.2.0\color-original.webp -bmp -o .cache\planning\0.2.0\color-original.bmp
.\.tools\dotnet\dotnet.exe run --project tests\color-style\ColorStyleCheck.csproj -c Release -- --src01 .cache\planning\0.2.0\color-original.bmp
```

## Support matrix

| Source background | Decision |
| --- | --- |
| Plain fill with bounded contrasting lettering | Qualified |
| Smooth linear color gradient with bounded contrasting lettering | Qualified |
| Smooth light shading inside a closed white bubble, without a flank footprint | Qualified after contour and artwork checks |
| Smooth light shading inside a closed white bubble, without a flank footprint | Qualified after contour and artwork checks |
| Decorated gradient, glow over artwork, faces, hair, or textured background | Source-visible readable caption fallback |

Qualification is CPU only and cancellable. A cover changes only the inferred
source-text footprint inside the caller's permitted area. T19 bundles six Thai
font families; `--check-fonts` verifies their files, coverage and bundle resolution.

`--check-descriptors` checks contour taper and interior stroke pressure/roughness
on fixed Latin and Japanese controls before Thai vector export. Positive controls,
serif/cut negatives, insufficient-support cases and timing/allocation guards are
independent of the bundled-family rankings. `--write-face-vectors <manifest.json>`
first runs those descriptor controls, then regenerates the twelve vectors from
the six fixed probes at 48/96px; rebuild after export so `--check-match` reads the
new manifest. Matching retains contrast/rounded priors and reports every bundled
pointed/brush value without ranking. Yu Mincho must match Trirong; Yu Gothic Bold
must abstain to the Kanit Bold role default while its margin is below .08; a freshly
rendered, measured Kanit Bold exemplar must match without abstention. Confidence
floors, noise abstention, overrides and real top-two fit checks remain binding.

Outlined white narration on a neutral dark gradient can qualify after paired
background samples agree across at least 75% of its height, using the available
padding (at least two pixels). The fallback checks
the remaining background, retains bright artwork connected to the permitted
area's edge with a six-pixel fringe, and clears both glyphs and their dark
stroke. The check includes an exact neighboring shoulder/border and rejects an
unexplained dark artwork stroke. It uses the native five-pixel padding and a
shoulder occupying nearly a quarter of the text height. It does not prove native
caption placement.

The shaded-paper regression independently checks every drawn source stroke and
every outline/exterior pixel. A separate pale colored artwork component must
remain visible. This guards against treating all light colors as bubble paper.
Failed assertions return a nonzero exit code without opening Windows error reporting.

The shaded-paper regression independently checks every drawn source stroke and
every outline/exterior pixel. A separate pale colored artwork component must
remain visible. This guards against treating all light colors as bubble paper.
Failed assertions return a nonzero exit code without opening Windows error reporting.


T10 candidate controls also exercise actual WPF dark/light glyph cores, opposing
centered/outside halos, dark counters, uniform tinted paper, conflicting inks,
gradient/artwork rejection, per-property explicit choices, legacy migration and
source-proof reuse/cancellation. Foreground matching paper (including white cores
on white paper) remains explicitly unknown: its enclosed paper cannot be proved
to be glyph ink rather than a counter. Typeface and weight categories also remain
unknown; a stroke observation does not establish font identity.

Saved caption style version 1 stores Auto separately for family, weight, foreground
and effect. Version 0 Auto interprets Normal/black/Outline as the prior unspecified
values, while retaining custom values and family; other presets keep their saved
choices. Changing presets no longer overwrites explicit controls.

The evidence cache admits at most 65,536 pixels per crop, every crop of a page
that can be drawn, and 256 complete crop hash/evidence proofs. Hash-identical scroll crops
reuse evidence; different bytes or dimensions invalidate it. Analysis masks/pixels
are transient. Reported proof payload bytes are an estimate, excluding managed
collection, string-dimension and object overhead, not a measured retained heap.
The existing conservative source-size/cover qualification is preserved.

The replay `--source-style-only` control checks ordinary and specialized fallback
publication with explicit Normal/black/None, pending source pixels and final/fresh
render identity. Public colored-ink replay now uses actual glyph contours; its
old long 3px bars cannot justify relaxing generic glyph qualification.
Full source-style acceptance, heap/resource bounds and live source/scroll gates
remain open, subject to T01 prerequisites. No private pages or models are used.
