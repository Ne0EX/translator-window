using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Tsuzuki.Local;

internal static partial class Program
{
    private static void CheckStylingRegressions()
    {
        CheckResolvedWeight();
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var title = new SourceStyleEvidence(Role: LetteringRole.Title, LetterHeight: 64, Footprint: new Rect(0, 0, 640, 160));
        Require(ThaiFaceMatcher.Match(selected, title, "test").Weight == FontWeights.Normal,
            "Unknown display weight must retain the body weight, never invent Bold.");
        var boldSerif = ThaiFonts.Faces.Single(face => face.Family == "Trirong" && face.Weight == 700);
        var tall = title with { Footprint = new Rect(0, 0, 180, 600), Contrast = 5,
            StrokeEm = boldSerif.StrokeEm / ThaiFonts.CrossScriptFactor };
        var wrapped = ThaiFaceMatcher.Match(selected, tall, "\u0e40\u0e23\u0e37\u0e48\u0e2d\u0e07\u0e23\u0e32\u0e27\u0e43\u0e19\u0e04\u0e31\u0e21\u0e20\u0e35\u0e23\u0e4c\u0e42\u0e04\u0e42\u0e0a\u0e01\u0e34 \u0e40\u0e23\u0e37\u0e48\u0e2d\u0e07\u0e23\u0e32\u0e27\u0e43\u0e19\u0e04\u0e31\u0e21\u0e20\u0e35\u0e23\u0e4c\u0e42\u0e04\u0e42\u0e0a\u0e01\u0e34");
        Require(wrapped.Typeface == "Trirong" && wrapped.Weight == FontWeights.Bold,
            "A wrapped translation must not replace a measured heavy serif with a lighter fallback face.");
        var page = new[] { title, new SourceStyleEvidence(Role: LetteringRole.Body, WeightClass: WeightClass.Bold),
            new SourceStyleEvidence(Role: LetteringRole.Body, WeightClass: WeightClass.Bold),
            new SourceStyleEvidence(Role: LetteringRole.Body, WeightClass: WeightClass.Regular) };
        var profiles = CaptionStyles.ForPassages(selected, page, new string?[4], new[] { "title", "body", "body", "body" },
            new[] { "Leelawadee UI" }, out _, matchFaces: true);
        Require(profiles[0].Weight == FontWeights.Bold && profiles[1].Weight == selected.Weight,
            "Three measured body samples supply the display fallback without restyling body captions.");
        var credit = CaptionStyles.ForHierarchy(selected, CaptionHierarchy.Body, title with { Role = LetteringRole.Credit },
            new[] { "Leelawadee UI" }, "test", matchFaces: true);
        Require(credit.Match?.Role == LetteringRole.Credit && credit.Typeface == "Kanit",
            "Credit receives display face matching even without a page scale hierarchy.");
        var credits = SourceStyleCache.ForPage(new[] { title },
            new[] { new TextRegion("原作：山田太郎", new System.Drawing.Rectangle(10, 10, 300, 80)) },
            new[] { false }, new[] { false }, 500);
        Require(credits[0]?.Role == LetteringRole.Credit, "A credit cue and name establish the role without three page samples.");
        LetteringRole? Read(string text) => SourceStyleCache.ForPage(new[] { title },
            new[] { new TextRegion(text, new System.Drawing.Rectangle(10, 10, 300, 80)) }, new[] { false }, new[] { false }, 500)[0]?.Role;
        Require(Read("漫画は約束だよ") != LetteringRole.Credit && new[] { "漫画 さくら花子", "原作山田太郎" }.All(text => Read(text) == LetteringRole.Credit),
            "Speech that opens with a credit word is no credit; a label before a name is one.");
        var plain = title with { Foreground = Colors.White, Fill = new Paint(new[] { Colors.White }, 0), Outlines = Array.Empty<Stroke>() };
        Require(CaptionStyles.FromSource(selected, plain).Effect == CaptionEffect.None,
            "Measured absent outline must stay absent before the existing background contrast check.");
        Require(CaptionStyles.FromSource(selected, plain with { Outlines = null }).Effect == selected.Effect,
            "Unknown outline evidence retains the automatic readability edge.");
        var unoutlined = CaptionStyles.FromSource(selected, plain);
        Require(CaptionStyles.OnCover(unoutlined, Colors.Black).Effect == CaptionEffect.None
            && CaptionStyles.OnCover(unoutlined, Colors.White).Effect == CaptionEffect.Outline,
            "An absent source outline stays absent only when the actual caption ground has sufficient contrast.");
        var darkPlain = CaptionStyles.FromSource(selected, plain with { Foreground = Colors.Black, Fill = new Paint(new[] { Colors.Black }, 0) });
        Require(CaptionStyles.OnCover(darkPlain, Colors.Gray, backgroundUnevenness: 60).Effect == CaptionEffect.Outline,
            "A plain-paper source must regain a readable edge when its placed caption crosses textured art.");
        Require(CaptionStyles.OnCover(darkPlain, Colors.White, minimumContrast: 0).Effect == CaptionEffect.Outline
            && CaptionStyles.OnCover(darkPlain, Colors.White, minimumContrast: 255).Effect == CaptionEffect.None,
            "Sparse dark art cannot be averaged away when qualifying an unoutlined caption's actual background.");
        Require(CaptionStyles.OnCover(unoutlined, Colors.Gray, backgroundUnevenness: 100, minimumContrast: 100).Effect == CaptionEffect.None,
            "Proven minimum pixel contrast takes precedence over a textured-ground estimate.");
        var glyph = new RectangleGeometry(new Rect(10, 10, 30, 60));
        foreach (string pattern in new[] { "plain", "stripes", "sparse", "outside", "smooth" })
        {
            var groundPixels = new byte[80 * 80 * 4];
            for (int y = 0; y < 80; y++) for (int x = 0; x < 80; x++)
            {
                bool mark = pattern == "stripes" && x % 6 < 3 || pattern == "sparse" && y == 40
                    || pattern == "outside" && x == 65;
                byte shade = pattern == "smooth" ? (byte)(150 + x) : mark ? (byte)128 : (byte)255;
                SetMeasuredPixel(groundPixels, y * 80 + x, Color.FromRgb(shade, shade, shade));
            }
            bool interference = CaptionStyles.StructuralInterference(groundPixels, 80, 80, glyph, 1, 1, Colors.Black);
            bool expected = pattern is "stripes" or "sparse";
            Require(interference == expected, pattern + ": only structural edges near glyphs qualify as interference on high-contrast ground.");
            Require(CaptionStyles.OnCover(darkPlain, Colors.White, minimumContrast: 100, structuralInterference: interference).Effect
                == (expected ? CaptionEffect.Outline : CaptionEffect.None), "Structural interference is independent of minimum luminance contrast.");
        }
        var random = new Random(619);
        for (int i = 0; i < 10000; i++)
        {
            Color a = Color.FromRgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            Color b = i % 5 == 0 ? a : Color.FromRgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            double limit = i % 4 * 10;
            Require(SourceStyleMeasurements.Within(a, b, limit) == (SourceStyleMeasurements.DeltaE(a, b) <= limit),
                "The lightness bound must preserve the exact colour classification through cache collisions.");
            Require(SourceStyleMeasurements.Separated(a, b, limit) == (SourceStyleMeasurements.DeltaE(a, b) >= limit),
                "The lightness bound must preserve the exact difference classification through cache collisions.");
        }
        var raster = MeasurementRaster(stroke: 8);
        var clean = new byte[raster.Pixels.Length];
        for (int i = 0; i < raster.Labels.Length; i++) SetMeasuredPixel(clean, i, Colors.White);
        for (int i = 0; i < raster.Labels.Length; i++) SetMeasuredPixel(raster.Pixels, i, raster.Labels[i] == 1 ? Colors.Black : Colors.White);
        var traits = SourceStyleMeasurements.MeasureLineTraits(raster.Pixels, clean, raster.Width, raster.Height,
            new System.Drawing.Rectangle(4, 4, raster.Width - 8, raster.Height - 8), false, out _,
            characterCount: 4, referenceCellPixels: 54);
        Require(traits is { StrokeEm: > 0, Contrast: not null, Outlines.Length: 0 },
            "Source-minus-cleaned lettering provides weight, contrast and absent-outline evidence without accent lines or ownership.");
        Require(traits!.Contrast <= 1.25, "Equal horizontal and vertical strokes must not acquire false serif contrast from intersections.");
        foreach (int thickness in new[] { 1, 2 })
        {
            var thinHalo = MeasurementRaster(outline: thickness);
            var grayClean = new byte[thinHalo.Pixels.Length];
            for (int i = 0; i < thinHalo.Labels.Length; i++)
            {
                SetMeasuredPixel(grayClean, i, Colors.Gray);
                SetMeasuredPixel(thinHalo.Pixels, i, thinHalo.Labels[i] == 1 ? Colors.Black : thinHalo.Labels[i] == 2 ? Colors.White : Colors.Gray);
            }
            var thinTraits = SourceStyleMeasurements.MeasureLineTraits(thinHalo.Pixels, grayClean, thinHalo.Width, thinHalo.Height,
                new System.Drawing.Rectangle(4, 4, thinHalo.Width - 8, thinHalo.Height - 8), false, out _,
                characterCount: 4, referenceCellPixels: 54);
            Require(thinTraits?.Foreground is not null && thinTraits.Outlines is not { Length: 0 },
                $"A thin near-contour halo must not be declared absent by unchanged farther ground: width={thickness}, {thinTraits}.");
        }
        var softWhite = MeasurementRaster();
        var magentaClean = new byte[softWhite.Pixels.Length];
        var outside = SourceStyleMeasurements.Distance(softWhite.Labels.Select(label => label != 1).ToArray(),
            softWhite.Width, softWhite.Height, default);
        for (int i = 0; i < softWhite.Labels.Length; i++)
        {
            var ground = Color.FromRgb(170, 30, 80);
            SetMeasuredPixel(magentaClean, i, ground);
            SetMeasuredPixel(softWhite.Pixels, i, softWhite.Labels[i] == 1 ? Colors.White
                : BlendMeasured(ground, Colors.White, outside[i] < 1 ? .5 : outside[i] < 2 ? .1 : 0));
        }
        var softTraits = SourceStyleMeasurements.MeasureLineTraits(softWhite.Pixels, magentaClean, softWhite.Width, softWhite.Height,
            new System.Drawing.Rectangle(4, 4, softWhite.Width - 8, softWhite.Height - 8), false, out _,
            characterCount: 4, referenceCellPixels: 54);
        Require(softTraits is { Outlines.Length: 0, Foreground: { R: 255, G: 255, B: 255 } },
            "A resolved antialiased white-to-coloured-ground transition stays unoutlined.");
        var joinedHalo = MeasurementRaster(outline: 3);
        var haloClean = new byte[joinedHalo.Pixels.Length];
        for (int i = 0; i < joinedHalo.Labels.Length; i++)
        {
            var ground = i / joinedHalo.Width < joinedHalo.Height / 2 ? Colors.White : Colors.Gray;
            SetMeasuredPixel(haloClean, i, ground);
            SetMeasuredPixel(joinedHalo.Pixels, i, joinedHalo.Labels[i] == 1 ? Colors.Black : joinedHalo.Labels[i] == 2 ? Colors.White : ground);
        }
        var haloTraits = SourceStyleMeasurements.MeasureLineTraits(joinedHalo.Pixels, haloClean, joinedHalo.Width, joinedHalo.Height,
            new System.Drawing.Rectangle(4, 4, joinedHalo.Width - 8, joinedHalo.Height - 8), false, out _,
            characterCount: 4, referenceCellPixels: 54);
        Require(haloTraits?.Foreground is not null && haloTraits.Outlines is not { Length: 0 },
            "A white outline joined to white paper is not absent where it crosses darker art.");
        for (int y = 54; y < 58; y++) for (int x = 0; x < raster.Width; x++)
        {
            SetMeasuredPixel(raster.Pixels, y * raster.Width + x, Colors.Black);
            SetMeasuredPixel(clean, y * raster.Width + x, Colors.Black);
        }
        Require(SourceStyleMeasurements.MeasurePatch(raster.Pixels, clean, raster.Width, raster.Height) is null,
            "Changed shapes connected to unchanged exterior art must not establish lettering colour.");
        var regions = new[] { new TextRegion("君", new System.Drawing.Rectangle(1, 2, 300, 80)) };
        var span = new EmphasisSpan("君", "คุณ", 0, Colors.HotPink);
        var fit = new DisplayFit("คุณ", 32, 1, 0, 0, "stored", new Rect(1, 2, 300, 80), new Rect(5, 6, 90, 40),
            50, 100, 60, 1, 2, 3, 4, 24, true) { PaintedExtent = new Rect(-50, -30, 100, 60), BodyFallback = true, PixelsPerDip = 1.5 };
        var prepared = new PreparedCaptionStyles(new[] { plain with { LineRidgeRatios = new double?[] { .06, null } } },
            new[] { CaptionStyles.FromSource(selected, plain) with { DisplayFit = fit } }, new[] { "title" }, new[] { CaptionHierarchy.Title }, new[] { "คุณ" }) {
            Emphasis = new IReadOnlyList<EmphasisSpan>?[] { new[] { span } },
            AccentMappings = new[] { new[] { new AccentMappingResult("君", "คุณ", span, "span-translation") } } };
        var saved = prepared.Export(regions);
        var restored = PreparedCaptionStyles.Restore(saved, regions, prepared.Targets);
        Require(saved.GetRawText() == restored.Export(regions).GetRawText()
            && restored.Emphasis![0]!.Single() == span && restored.Profiles[0].Paint == prepared.Profiles[0].Paint,
            "Saved styling round trips exact paint, prepared weight and mapped accent evidence without translation.");
        Require(restored.Profiles[0].DisplayFit == fit,
            "Saved display fit retains painted collision bounds, body fallback and DPI, not only its public dimensions.");
        bool rejected = false;
        try { PreparedCaptionStyles.Restore(saved, regions, new[] { "changed" }); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "A stale styling snapshot must fail loudly instead of drawing unverified accents.");
        foreach (bool vertical in new[] { true, false })
        {
            const int across = 120, along = 280;
            int w = vertical ? across : along, h = vertical ? along : across;
            var fragmented = Enumerable.Repeat((byte)255, w * h * 4).ToArray();
            var blank = fragmented.ToArray();
            void Bar(int x, int y, int width, int height)
            {
                for (int row = y; row < y + height; row++) for (int column = x; column < x + width; column++)
                    SetMeasuredPixel(fragmented, vertical ? row * w + column : column * w + row, Colors.Black);
            }
            foreach (int top in new[] { 16, 96 })
            {
                Bar(20, top, 12, 74); Bar(78, top, 12, 74);
                Bar(20, top + 35, 70, 3);
            }
            Bar(78, 175, 12, 73);
            foreach (int top in new[] { 172, 184, 196, 208 }) Bar(20, top, 35, 3);
            Bar(20, 223, 12, 25); Bar(43, 223, 12, 25); Bar(20, 245, 35, 3);
            var box = vertical ? new System.Drawing.Rectangle(15, 10, 80, 250)
                : new System.Drawing.Rectangle(10, 15, 250, 80);
            Require(SourceStyleMeasurements.MeasureLineTraits(fragmented, blank, w, h, box, vertical,
                out _, characterCount: 3, referenceCellPixels: 75)?.UnknownReasons?.Contains("patch-line:cells") == true,
                "An ordinary line retains its existing grouping; recovery requires a separately qualified dominant footprint.");
            var measured = SourceStyleMeasurements.MeasureLineTraits(fragmented, blank, w, h, box, vertical,
                out _, characterCount: 3, referenceCellPixels: 75, recoverFragmentedCells: true);
            int sw = vertical ? w * 3 / 2 : w, sh = vertical ? h : h * 3 / 2;
            var stretched = new byte[sw * sh * 4];
            for (int y = 0; y < sh; y++) for (int x = 0; x < sw; x++)
                Array.Copy(fragmented, ((vertical ? y : y * 2 / 3) * w + (vertical ? x * 2 / 3 : x)) * 4,
                    stretched, (y * sw + x) * 4, 4);
            var wideBox = vertical ? new System.Drawing.Rectangle(box.X * 3 / 2, box.Y, box.Width * 3 / 2, box.Height)
                : new System.Drawing.Rectangle(box.X, box.Y * 3 / 2, box.Width, box.Height * 3 / 2);
            var display = SourceStyleMeasurements.MeasureDisplayTraits(stretched,
                Enumerable.Repeat((byte)255, stretched.Length).ToArray(), sw, sh, wideBox, vertical,
                default, new bool[sw * sh], 3, null, 75, true, true);
            Require(display is { StrokeEm: null, Contrast: >= 2, Outlines.Length: 0 },
                $"Qualified serif paint keeps contrast and absent outline when column weight abstains: {display}.");
            var serif = display! with { Role = LetteringRole.Title, Footprint = new Rect(0, 0, 640, 160) };
            Require(ThaiFaceMatcher.Match(selected, serif, "test").Typeface == "Trirong",
                "Independent contrast must select the serif family with unknown weight.");
            Require(CaptionStyles.OnCover(CaptionStyles.FromSource(selected, serif), Colors.White).Effect == CaptionEffect.None,
                "Validated unoutlined serif paint must not acquire a default edge on contrasting paper.");
            Require(measured is { StrokeEm: > 0, Contrast: >= 2 },
                "Detached hairlines must not pull a neighboring complete glyph into the same character cell: "
                    + string.Join(',', measured?.UnknownReasons ?? Array.Empty<string>()));
        }
        Console.WriteLine("PASS: body-weight fallback, Credit cues, diff weight/contrast, absent outline, exact styling/accent snapshot and stale-target rejection.");
    }

    private static void CheckResolvedWeight()
    {
        const int width = 180, height = 48;
        var source = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var clean = source.ToArray();
        void Bar(int x, int y, int w, int h, byte color)
        {
            for (int row = y; row < y + h; row++) for (int column = x; column < x + w; column++)
                SetMeasuredPixel(source, row * width + column, Color.FromRgb(color, color, color));
        }
        for (int n = 0; n < 4; n++)
        {
            int x = 10 + n * 40;
            Bar(x, 8, 5, 32, 90); Bar(x + 24, 8, 5, 32, 90); Bar(x, 22, 29, 5, 90);
            Bar(x + 2, 8, 2, 32, 0); Bar(x + 26, 8, 2, 32, 0); Bar(x, 24, 29, 2, 0);
        }
        var box = new System.Drawing.Rectangle(4, 4, width - 8, height - 8);
        var measured = SourceStyleMeasurements.MeasureLineTraits(source, clean, width, height, box, false,
            out _, characterCount: 4, referenceCellPixels: 40);
        Require(measured?.StrokeEm is { } stroke && ThaiFonts.ClassifyWeight(stroke) is WeightClass.Bold or WeightClass.Black,
            "Antialiased heavy stems must not be reduced to their two-pixel opaque cores.");
        Require(SourceStyleMeasurements.MeasureLineTraits(source, source, width, height, box, false,
            out _, characterCount: 4, referenceCellPixels: 40)?.StrokeEm is null,
            "Unchanged art cannot establish a source lettering weight.");
        foreach (bool vertical in new[] { false, true })
        {
            int w = vertical ? height * 2 : width, h = vertical ? width : height * 2;
            var columns = Enumerable.Repeat((byte)255, w * h * 4).ToArray();
            for (int y = 0; y < height * 2; y++) for (int x = 0; x < width; x++)
            {
                int target = vertical ? x * w + y : y * w + x;
                byte ink = source[((y % height) * width + x) * 4] < 128 ? (byte)0 : (byte)255;
                SetMeasuredPixel(columns, target, Color.FromRgb(ink, ink, ink));
            }
            var traits = SourceStyleMeasurements.MeasureBodyTraits(columns, Enumerable.Repeat((byte)255, columns.Length).ToArray(),
                w, h, new System.Drawing.Rectangle(4, 4, w - 8, h - 8), vertical, default, new bool[w * h]);
            Require(traits?.StrokeEm is { } multi && ThaiFonts.ClassifyWeight(multi) is WeightClass.Bold or WeightClass.Black,
                "Two text lines must not be merged into one oversized character pitch.");
            for (int stride = 1; stride <= 2; stride++)
            foreach (bool ruby in new[] { false, true })
            foreach (bool texture in new[] { false, true })
            {
                int sw = w / stride, sh = h / stride;
                var sampled = Enumerable.Repeat((byte)255, sw * sh * 4).ToArray();
                for (int y = 0; y < sh; y++) for (int x = 0; x < sw; x++)
                {
                    int sx = x * stride, sy = y * stride;
                    int across = vertical ? sx : sy, along = vertical ? sy : sx;
                    bool small = ruby && across >= 42 && across < 46 && along % 12 < 5;
                    bool dot = texture && sx % 6 == 0 && sy % 6 == 0;
                    byte ink = columns[(sy * w + sx) * 4];
                    SetMeasuredPixel(sampled, y * sw + x, small || dot ? Colors.Black : Color.FromRgb(ink, ink, ink));
                }
                var display = SourceStyleMeasurements.MeasureDisplayTraits(sampled,
                    Enumerable.Repeat((byte)255, sampled.Length).ToArray(), sw, sh,
                    new System.Drawing.Rectangle(2, 2, sw - 4, sh - 4), vertical, default,
                    new bool[sw * sh], 8, null, null, true, false);
                Require(display?.StrokeEm is not { } displayStroke || ThaiFonts.ClassifyWeight(displayStroke) is WeightClass.Bold or WeightClass.Black,
                    $"Columns/ruby/screentone must not fabricate light weight (vertical={vertical}, stride={stride}, ruby={ruby}, texture={texture}): {display?.StrokeEm}.");
                if (stride == 1 && !texture)
                    Require(display?.StrokeEm is { } resolved && Math.Abs(resolved - traits!.StrokeEm!.Value) < .001,
                        "Separated ruby must preserve the agreeing main-column weight.");
            }
        }
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var body = measured! with { Role = LetteringRole.Body, WeightSource = "patch-body", WeightClass = WeightClass.Bold };
        Require(CaptionStyles.ForHierarchy(selected, CaptionHierarchy.Body, body, new[] { "Leelawadee UI" }, "test", true,
            fallbackBounds: new Rect(0, 0, 300, 80)).Weight.ToOpenTypeWeight() >= 700,
            "Qualified heavy body lettering must not be discarded by the role gate or cross-script nearest-face rounding.");
        Require(CaptionStyles.ForHierarchy(selected, CaptionHierarchy.Body, body with { StrokeEm = .05, WeightClass = WeightClass.Regular },
            new[] { "Leelawadee UI" }, "test", true).Weight == FontWeights.Normal,
            "Regular dialogue keeps the body treatment.");
        foreach (string family in new[] { "Yu Gothic UI", "Yu Mincho" })
        foreach (int size in new[] { 32, 48, 64 })
        {
            var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            Require(typeface.TryGetGlyphTypeface(out var glyph) && glyph.Weight == FontWeights.Normal,
                "The Regular-dialogue regression needs the actual Regular source face.");
            var text = new FormattedText("春夏秋冬山川", System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                FlowDirection.LeftToRight, typeface, size, Brushes.Black, 1);
            int w = (int)Math.Ceiling(text.WidthIncludingTrailingWhitespace) + 12, h = (int)Math.Ceiling(text.Height) + 12;
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            { context.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h)); context.DrawText(text, new Point(6, 6)); }
            var raster = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            raster.Render(visual); var pixels = new byte[w * h * 4]; raster.CopyPixels(pixels, w * 4, 0);
            var traits = SourceStyleMeasurements.MeasureBodyTraits(pixels, Enumerable.Repeat((byte)255, pixels.Length).ToArray(),
                w, h, new System.Drawing.Rectangle(2, 2, w - 4, h - 4), false, default, new bool[w * h]);
            Require(traits?.StrokeEm is not { } em || ThaiFonts.ClassifyWeight(em) is not (WeightClass.Bold or WeightClass.Black),
                $"Regular {family}/{size} must not acquire heavy emphasis from antialias recovery: {traits?.StrokeEm}.");
            var display = SourceStyleMeasurements.MeasureDisplayTraits(pixels, Enumerable.Repeat((byte)255, pixels.Length).ToArray(),
                w, h, new System.Drawing.Rectangle(2, 2, w - 4, h - 4), false, default, new bool[w * h], 6, null, null, true, false);
            Require(display?.StrokeEm is not { } displayEm || ThaiFonts.ClassifyWeight(displayEm) is not (WeightClass.Bold or WeightClass.Black),
                $"Light/Mincho display lettering must keep its measured weight or abstain: {family}/{size}.");
        }
    }
}
