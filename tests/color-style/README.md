# Color cover and caption style check

Run the deterministic plain/gradient/fallback and preset checks:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\color-style\ColorStyleCheck.csproj -c Release
```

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
source-text footprint inside the caller's permitted area. Typeface choices use
installed Windows Thai fonts; the application bundles no font.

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
