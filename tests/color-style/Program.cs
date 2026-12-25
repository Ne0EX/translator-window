using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Tsuzuki.Local;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;

internal static partial class Program
{
    private const int Width = 80;
    private const int Height = 48;
    private const int Stride = Width * 4;
    private static readonly Rectangle Permitted = new(8, 7, 64, 34);
    private static readonly Rectangle TextRegion = new(23, 16, 34, 16);

    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            if (CheckContours(args)) return;
            if (CheckHalos(args)) return;
            CheckRecoveredLettering();
            if (args.Contains("--styling-regressions")) { CheckStylingRegressions(); return; }
            CheckStylingRegressions();
            if (args.Contains("--check-region-geometry")) { CheckRegionGeometry(); return; }
            if (args.Length == 2 && args[0] == "--probe-source-box") { SourceBoxProbe.Run(args[1]); return; }
            if (args.Length == 2 && args[0] == "--write-face-vectors") { FaceVectorChecks.Write(args[1]); return; }
            if (args.Contains("--calibrate-line-weight")) { LineWeightCalibration.Run(); return; }
            ThaiFontChecks.Run();
            if (args.Contains("--check-fonts")) return;
            CheckDisplayFit();
            if (args.Contains("--check-fit")) return;
            if (args.Contains("--check-descriptors")) { FaceVectorChecks.CheckGeometryDescriptors(); return; }
            if (args.Contains("--check-match")) { CheckMatching(); return; }
            CheckMeasurements();
            CheckAccentMeasurements();
            CheckMeasurementTerminalsAndEffects();
            CheckJapaneseMeasurementMatrix();
            JapaneseLineChecks.Run();
            LineWeightGeometryChecks.Run();
            CheckMeasureCacheAndRoles();
            CheckDisplayGround();
            if (args.Contains("--check-measure")) { CheckSourceStyleEvidence(); return; }
            if (args.Length == 2 && args[0] == "--saved-covers") { CheckSavedCovers(args[1]); return; }
            CheckPlainCover();
            CheckPaperColumns();
            CheckResidueRepair();
            CheckWhitePaperShading();
            CheckSealedGapBubble();
            CheckEdgeLetteringAndArt();
            CheckUnclaimedContainerInk();
            CheckBodyLetteringScale();
            CheckGradientCover();
            CheckOutlinedDarkCover();
            CheckStripedArtworkFallback();
            CheckInteriorArtworkFallback();
            CheckCompactArtworkFallback();
            CheckThinConnectorFallback();
            CheckArtworkFallback();
            CheckBoundedCover();
            CheckCancellation();
            CheckCaptionStyles();
            CheckReadingSettings();
            CheckThaiCharacterAndHierarchy();
            CheckGradientAndHaloEvidence();
            CheckInlineEmphasisContract();
            CheckSourceStyleEvidence();
            CheckMatching();
            Console.WriteLine("PASS: qualified source covers and accessible caption styles.");
            if (args.Length == 2 && args[0] == "--src01") CheckSrc01(args[1]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
    }

    private static void CheckMatching()
    {
        var failures = new System.Collections.Generic.List<Exception>();
        try { FaceVectorChecks.Run(); } catch (Exception error) { failures.Add(error); }
        try { CheckFaceMatches(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("check-match failed its binding gates", failures);
    }

    private static void CheckBodyLetteringScale()
    {
        foreach (int zoom in new[] { 1, 2 })
        {
            int width = 240 * zoom, height = 200 * zoom;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            for (int glyph = 0; glyph < 4; glyph++)
            for (int y = 50 * zoom; y < 74 * zoom; y++)
            for (int x = (40 + glyph * 30) * zoom; x < (58 + glyph * 30) * zoom; x++)
            {
                int pixel = (y * width + x) * 4;
                pixels[pixel] = pixels[pixel + 1] = pixels[pixel + 2] = 0;
            }
            Require(SourceCover.EstimateLetterHeight(pixels, width, height,
                new Rectangle(30 * zoom, 30 * zoom, 150 * zoom, 140 * zoom), CancellationToken.None) == 24 * zoom,
                "Body lettering scale must follow source zoom in pixels before conversion to display DIP.");
        }

        // A short cry: one glyph as wide as its column, with the three dots of a leader under it.
        var column = Enumerable.Repeat((byte)255, 60 * 100 * 4).ToArray();
        foreach (var (top, left, side) in new[] { (10, 21, 22), (40, 29, 6), (50, 29, 6), (60, 29, 6) })
        for (int y = top; y < top + side; y++)
        for (int x = left; x < left + side; x++)
            column[(y * 60 + x) * 4] = column[(y * 60 + x) * 4 + 1] = column[(y * 60 + x) * 4 + 2] = 0;
        Require(SourceCover.EstimateLetterHeight(column, 60, 100, new Rectangle(20, 8, 24, 60), CancellationToken.None) == 22,
            "The dots of a leader must not measure the lettering of a column whose glyph is as wide as the column.");
    }

    private static void CheckPlainCover()
    {
        byte[] clean = Frame((_, _) => DrawingColor.FromArgb(255, 239, 205, 91));
        byte[] source = (byte[])clean.Clone();
        DrawLettering(source, DrawingColor.FromArgb(255, 38, 31, 24));

        var plan = SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted);
        Require(plan is { Classification: SourceCoverClass.Plain }, "A plain color balloon must qualify.");
        Require(plan!.ContainsFootprint(plan, _ => { }, CancellationToken.None),
            "An intact cover must contain its identified lettering footprint.");
        var lobe = new Rectangle(plan.FootprintBounds.Left, plan.FootprintBounds.Top,
            Math.Max(1, plan.FootprintBounds.Width / 2), plan.FootprintBounds.Height);
        var restricted = plan.Within(lobe, _ => { }, CancellationToken.None);
        Require(restricted is not null && lobe.Contains(restricted.FootprintBounds)
            && !restricted.ContainsFootprint(plan, _ => { }, CancellationToken.None),
            "A lobe restriction must bound both the patch and its cover proof.");
        var clipped = plan.Excluding(new[] { (TextRegion, (SourceCoverPlan?)null) }, _ => { }, CancellationToken.None);
        Require(clipped is null || !clipped.ContainsFootprint(plan, _ => { }, CancellationToken.None),
            "Clipping identified lettering must report an incomplete cover independently of caption fit.");
        foreach (var cover in new[] { plan, restricted, clipped }.Where(cover => cover is not null))
        foreach (int y in new[] { Permitted.Top - 1, TextRegion.Top, TextRegion.Bottom, Permitted.Bottom })
        foreach (int x in new[] { Permitted.Left - 1, TextRegion.Left, TextRegion.Right - 3 })
        foreach (int count in new[] { 1, 7, 8, 9, Permitted.Width })
            Require(cover!.CoversRow(x, y, count) == Enumerable.Range(x, count).All(at => cover.Covers(at, y)),
                "A cover row must match individual pixels at boundaries and clipped holes.");
        Require(Permitted.Contains(plan!.FootprintBounds) && TextRegion.Contains(plan.FootprintBounds),
            "The automatic footprint must stay inside the permitted lettering area.");
        byte[] result = plan!.Apply(source, Width, Height, Stride);
        Require(UnchangedOutside(result, source, plan.FootprintBounds),
            "A source cover must preserve every pixel outside its source-text footprint.");
        Require(MeanError(result, clean, plan.FootprintBounds) <= 2,
            "A qualified plain cover must restore the known plain background.");
        byte[] patch = plan.CreatePatch();
        Require(patch.Length == plan.FootprintBounds.Width * plan.FootprintBounds.Height * 4
            && patch.Where((_, index) => index % 4 == 3).Any(alpha => alpha == 0)
            && patch.Where((_, index) => index % 4 == 3).Any(alpha => alpha == 255),
            "The live overlay patch must paint only the inferred lettering footprint.");
    }

    private static void CheckWhitePaperShading()
    {
        byte[] source = Frame((x, y) => {
            double radius = Math.Pow((x-40d)/35, 2) + Math.Pow((y-24d)/21, 2);
            if (radius >= .85) return radius <= 1 ? DrawingColor.Black : DrawingColor.Gray;
            double shade = Math.Exp(-((x-61)*(x-61)+(y-22)*(y-22))/128d);
            return DrawingColor.FromArgb(255, 255-(int)(40*shade), 255-(int)(24*shade), 255);
        });
        DrawLettering(source, DrawingColor.Black);
        var search = new Rectangle(0, 0, Width, Height);
        var plan = SourceCover.TryCreateBubble(source, Width, Height, TextRegion, search, null,
            new[] { TextRegion }, _ => true, CancellationToken.None);
        Require(plan is not null && plan.ContainsLettering(source, Width, TextRegion, _ => { }, CancellationToken.None),
            "Smooth light shading inside a closed white bubble must conceal all lettering without a flank footprint.");
        Require(plan!.ContainsLettering(source, Width, TextRegion, _ => { }, CancellationToken.None, contour: true),
            "Smooth tinted shading must remain qualified by the contour proof, unlike narrow artwork strokes.");
        byte[] covered = plan!.Apply(source, Width, Height, Stride);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int offset = (y*Width+x)*4;
            if (TextRegion.Contains(x, y) && source[offset] == 0 && source[offset+1] == 0 && source[offset+2] == 0)
                Require(covered[offset] == 255 && covered[offset+1] == 255 && covered[offset+2] == 255,
                    "Every independently drawn source stroke must be replaced by white paper.");
            if (Math.Pow((x-40d)/35, 2) + Math.Pow((y-24d)/21, 2) >= .85)
                Require(source.AsSpan(offset, 4).SequenceEqual(covered.AsSpan(offset, 4)),
                    "The cover must preserve pixels outside its accepted contour.");
        }
        byte[] artwork = Frame((x, y) => Math.Pow((x-40d)/35, 2) + Math.Pow((y-24d)/21, 2) < .85
            ? DrawingColor.White : DrawingColor.Black);
        DrawLettering(artwork, DrawingColor.Black);
        for (int y = 30; y < 35; y++) for (int x = 58; x < 63; x++)
            Set(artwork, x, y, DrawingColor.FromArgb(255, 220, 225, 255));
        var footprint = SourceCover.TryCreate(artwork, Width, Height, Stride, TextRegion, Permitted);
        var guarded = SourceCover.TryCreateBubble(artwork, Width, Height, TextRegion, search, footprint,
            new[] { TextRegion }, _ => true, CancellationToken.None);
        Require(guarded is null || !guarded.Covers(60, 32),
            "Admitting smooth paper shading must not erase a pale colored artwork component.");
    }

    private static void CheckSealedGapBubble()
    {
        // A box outline with a one-pixel opening onto white paper outside, like a balloon stopping short of an effect.
        byte[] source = Frame((x, y) => x >= 12 && x < 68 && y >= 6 && y < 42 && (x < 14 || x >= 66 || y < 8 || y >= 40)
            && !(x == 40 && y >= 40) ? DrawingColor.Black : DrawingColor.White);
        DrawLettering(source, DrawingColor.Black);
        var footprint = SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Rectangle.Inflate(TextRegion, 3, 3));
        var plan = SourceCover.TryCreateBubble(source, Width, Height, TextRegion, new Rectangle(0, 0, Width, Height), footprint,
            new[] { TextRegion }, _ => true, CancellationToken.None);
        Require(plan is not null && plan.Covers(18, 10) && plan.Covers(62, 36) && !plan.Covers(2, 2) && !plan.Covers(40, 45),
            "A balloon whose outline leaves a one-pixel gap must still measure its interior, not the paper outside.");
    }

    private static void CheckGradientCover()
    {
        byte[] clean = Frame((x, y) => DrawingColor.FromArgb(255,
            188 + y * 42 / (Height - 1), 54 + y * 72 / (Height - 1), 92 + y * 30 / (Height - 1)));
        byte[] source = (byte[])clean.Clone();
        DrawLettering(source, DrawingColor.FromArgb(255, 250, 242, 214));

        var plan = SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted);
        Require(plan is { Classification: SourceCoverClass.Gradient }, "A smooth color banner gradient must qualify.");
        byte[] result = plan!.Apply(source, Width, Height, Stride);
        Require(UnchangedOutside(result, source, plan.FootprintBounds),
            "Gradient reconstruction must not alter protected pixels.");
        Require(MeanError(result, clean, plan.FootprintBounds) <= 12,
            "A qualified gradient cover must closely reconstruct the known background.");
    }

    private static void CheckArtworkFallback()
    {
        byte[] source = Frame((x, y) => (x / 3 + y / 3) % 2 == 0
            ? DrawingColor.FromArgb(255, 25, 42, 100) : DrawingColor.FromArgb(255, 238, 171, 44));
        DrawLettering(source, DrawingColor.White);
        Require(SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted) is null,
            "Detailed artwork must keep its source visible and use the readable caption fallback.");
    }

    private static void CheckStripedArtworkFallback()
    {
        byte[] source = Frame((_, y) => y / 2 % 2 == 0
            ? DrawingColor.FromArgb(255, 188, 54, 92) : DrawingColor.FromArgb(255, 88, 118, 188));
        DrawLettering(source, DrawingColor.White);
        Require(SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted) is null,
            "Striped artwork must not qualify as a smooth linear gradient.");
    }

    private static void CheckInteriorArtworkFallback()
    {
        byte[] source = Frame((_, _) => DrawingColor.FromArgb(255, 239, 205, 91));
        for (int y = 19; y < 28; y++)
            for (int x = 32; x < 46; x++) Set(source, x, y, DrawingColor.FromArgb(255, 38, 31, 24));
        Require(SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted) is null,
            "A large interior logo must not be mistaken for source lettering.");
    }

    private static void CheckCompactArtworkFallback()
    {
        byte[] source = Frame((_, _) => DrawingColor.FromArgb(255, 239, 205, 91));
        for (int y = 18; y < 24; y++)
            for (int x = 27; x < 33; x++) Set(source, x, y, DrawingColor.FromArgb(255, 38, 31, 24));
        for (int y = 24; y < 30; y++)
            for (int x = 45; x < 51; x++) Set(source, x, y, DrawingColor.FromArgb(255, 38, 31, 24));
        Require(SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted) is null,
            "Small disconnected artwork must not be mistaken for source lettering.");
    }

    private static void CheckThinConnectorFallback()
    {
        byte[] source = Frame((_, _) => DrawingColor.FromArgb(255, 239, 205, 91));
        DrawLettering(source, DrawingColor.FromArgb(255, 38, 31, 24));
        for (int x = TextRegion.Left + 1; x < TextRegion.Right - 1; x++)
            Set(source, x, TextRegion.Top, DrawingColor.FromArgb(255, 38, 31, 24));
        Require(SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted) is null,
            "A chart connector spanning a text region must remain visible.");
    }

    private static void CheckBoundedCover()
    {
        const int width = 1002, height = 1000, stride = width * 4;
        var source = new byte[stride * height];
        Require(SourceCover.TryCreate(source, width, height, stride,
                new Rectangle(2, 2, width - 4, height - 4), new Rectangle(0, 0, width, height)) is null,
            "Oversized reconstruction must use the source-visible fallback instead of blocking the UI thread.");
    }

    private static void CheckCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool observed = false;
        try
        {
            SourceCover.TryCreate(Frame((_, _) => DrawingColor.White), Width, Height, Stride,
                TextRegion, Permitted, cancelled.Token);
        }
        catch (OperationCanceledException) { observed = true; }
        Require(observed, "Source cover qualification must observe cancellation.");

        byte[] source = Frame((_, _) => DrawingColor.FromArgb(255, 239, 205, 91));
        DrawLettering(source, DrawingColor.FromArgb(255, 38, 31, 24));
        var plan = SourceCover.TryCreate(source, Width, Height, Stride, TextRegion, Permitted)!;
        observed = false;
        try { plan.CreatePatch(cancelled.Token); }
        catch (OperationCanceledException) { observed = true; }
        Require(observed, "Source cover patch creation must observe cancellation.");
    }

    private static void CheckOutlinedDarkCover()
    {
        const int width = 220, height = 280;
        var source = new byte[width * height * 4];
        var text = new Rectangle(40, 30, 130, 220);
        var area = Rectangle.Inflate(text, 5, 5);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) Paint(x, y, (byte)(20 + y / 8));
        for (int y = 45; y < 225; y += 30)
            for (int x = 52; x < 145; x += 25)
                for (int dy = -3; dy < 21; dy++)
                    for (int dx = -3; dx < 13; dx++)
                        Paint(x + dx, y + dy, (byte)(dx >= 0 && dx < 10 && dy >= 0 && dy < 18
                            && (dx < 3 || dy < 3 || dy >= 15) ? 255 : 0));
        // A neighboring white shoulder and its black border continue beyond the source region.
        for (int y = 200; y < height; y++)
            for (int x = 167 - (y - 200) / 4; x < width; x++) Paint(x, y, (byte)(x < 170 - (y - 200) / 4 ? 0 : 255));
        var plan = SourceCover.TryCreate(source, width, height, width * 4, text, area);
        Require(plan is not null, "Outlined lettering over a qualified dark gradient must have a local cover.");
        var result = plan!.Apply(source, width, height, width * 4);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                if (!area.Contains(x, y) || y >= 200 && x >= 167 - (y - 200) / 4)
                    Require(result.AsSpan(at, 4).SequenceEqual(source.AsSpan(at, 4)), "The shoulder and exterior must stay exact.");
                if (x >= 49 && x < 140 && y >= 42 && y < 198)
                    Require(Math.Abs(result[at] - (20 + y / 8)) <= 2, "The white lettering and black stroke must both disappear.");
            }
        // A dark artwork stroke outside the lettering defeats background qualification.
        for (int y = 80; y < 180; y++) Paint(173, y, 0);
        Require(SourceCover.TryCreate(source, width, height, width * 4, text, area) is null,
            "Unexplained artwork must retain the conservative fallback.");

        void Paint(int x, int y, byte value)
        {
            int at = (y * width + x) * 4;
            source[at] = source[at + 1] = source[at + 2] = value; source[at + 3] = 255;
        }
    }

    private static void CheckTranslatorModels()
    {
        // The two files measured on a 6 GB card on 2026-12-06: 10.5 s and 26.0 s a screen.
        var small = TranslatorModels.Estimate(1908528192, 32, 6144);
        var large = TranslatorModels.Estimate(4624648896, 32, 6144);
        Require(small is { Fit: TranslatorFit.Fits, Recommended: true, GpuLayers: 99, SecondsPerPage: >= 9 and <= 12 }, $"The 1.8B model must fit a 6 GB card at about 10 s a page: {small}");
        Require(large is { Fit: TranslatorFit.Slower, Recommended: false, GpuLayers: 99, SecondsPerPage: >= 21 and <= 29 }, $"The 7B model must run slower on a 6 GB card at about 26 s a page: {large}");
        Require(TranslatorModels.Estimate(4624648896, 32, 12288) is { Fit: TranslatorFit.Fits, Recommended: true }, "The 7B model must fit a 12 GB card.");
        var split = TranslatorModels.Estimate(4624648896, 32, 4096);
        Require(split is { Fit: TranslatorFit.MostlyCpu, Recommended: false, GpuLayers: > 0 and < 32 } && split.SecondsPerPage > large.SecondsPerPage, $"A model larger than the card must keep only the layers that fit: {split}");
        Require(TranslatorModels.Estimate(1908528192, 32, null) is { Fit: TranslatorFit.CpuOnly, Recommended: false, GpuLayers: 0 }, "No readable graphics card means processor only.");

        Require(TranslatorModels.ParseSource("https://huggingface.co/tencent/Hy-MT2-7B-GGUF") == ("tencent/Hy-MT2-7B-GGUF", null)
            && TranslatorModels.ParseSource(" tencent/Hy-MT2-7B-GGUF ") == ("tencent/Hy-MT2-7B-GGUF", null)
            && TranslatorModels.ParseSource("https://huggingface.co/tencent/Hy-MT2-7B-GGUF/tree/main") == ("tencent/Hy-MT2-7B-GGUF", null)
            && TranslatorModels.ParseSource("https://huggingface.co/tencent/Hy-MT2-7B-GGUF/blob/main/Hy-MT2-7B-Q4_K_M.gguf?download=true") == ("tencent/Hy-MT2-7B-GGUF", "Hy-MT2-7B-Q4_K_M.gguf")
            && TranslatorModels.ParseSource("https://huggingface.co/tencent/Hy-MT2-7B-GGUF/resolve/main/sub/a.gguf") == ("tencent/Hy-MT2-7B-GGUF", "sub/a.gguf"),
            "Hugging Face links and owner/name must parse to a repository and an optional file.");
        foreach (string invalid in new[] { "", "hello", "https://example.com/a/b", "https://huggingface.co/onlyowner", "C:/models/a.gguf" })
            Require(TranslatorModels.ParseSource(invalid) is null, $"Not a model link: {invalid}");

        string folder = Directory.CreateTempSubdirectory("gguf-check").FullName;
        try
        {
            string path = Path.Combine(folder, "model.gguf");
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                void Key(string key, uint type) { var bytes = System.Text.Encoding.UTF8.GetBytes(key); writer.Write((ulong)bytes.Length); writer.Write(bytes); writer.Write(type); }
                void Text(string text) { var bytes = System.Text.Encoding.UTF8.GetBytes(text); writer.Write((ulong)bytes.Length); writer.Write(bytes); }
                writer.Write(0x46554747u); writer.Write(3u); writer.Write(0ul); writer.Write(5ul);
                Key("general.name", 8); Text("ตัวอย่าง");
                Key("tokenizer.tokens", 9); writer.Write(8u); writer.Write(2ul); Text("a"); Text("bc");
                Key("tokenizer.scores", 9); writer.Write(6u); writer.Write(3ul); writer.Write(1f); writer.Write(2f); writer.Write(3f);
                Key("general.alignment", 4); writer.Write(32u);
                Key("llama.block_count", 4); writer.Write(28u);
            }
            Require(TranslatorModels.ReadLayers(path) == 28, "The layer count must be read past strings and arrays in a GGUF header.");
            File.WriteAllText(path, "not a model");
            Require(TranslatorModels.ReadLayers(path) == 0 && TranslatorModels.ReadLayers(Path.Combine(folder, "missing.gguf")) == 0, "An unreadable file has no layer count.");
            string root = Path.Combine(folder, "root");
            Directory.CreateDirectory(Path.Combine(root, "models", "one")); Directory.CreateDirectory(Path.Combine(root, "models", "two")); Directory.CreateDirectory(Path.Combine(root, "models", "none"));
            File.WriteAllText(Path.Combine(root, "models", "one", "a.gguf"), "x");
            File.WriteAllText(Path.Combine(root, "models", "two", "a.gguf"), "x"); File.WriteAllText(Path.Combine(root, "models", "two", "b.gguf"), "x");
            var installed = TranslatorModels.Installed(root);
            Require(installed.Count == 1 && installed[0].Name == "a" && installed[0].Bytes == 1, "Only a folder with exactly one GGUF is an installed model.");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void CheckReadingSettings()
    {
        CheckTranslatorModels();
        var defaults = new LocalWindowSettings("ja", "th", "python", "model", true, 6);
        Require(LocalWindowSettings.FirstRunMode(null) == ReadingMode.Fast
            && LocalWindowSettings.FirstRunMode(4096) == ReadingMode.Fast
            && LocalWindowSettings.FirstRunMode(5999) == ReadingMode.Fast
            && LocalWindowSettings.FirstRunMode(6144) == ReadingMode.BestQuality
            && LocalWindowSettings.FirstRunMode(8188) == ReadingMode.BestQuality,
            "First-run recommendations must put 6 GB cards on Best quality and keep the unreadable fallback.");
        Require(LocalWindowSettings.ParseNvidiaSmi("8188\r\n") == 8188, "Parse a single GPU memory value.");
        foreach (string invalid in new[] { "", "N/A", "0", "8188\n8188\n", "-1", "8188 MiB" })
            Require(LocalWindowSettings.ParseNvidiaSmi(invalid) is null, "Unreadable or multiple GPUs must default to Fast.");
        int probes = 0;
        var first = LocalWindowSettings.FirstRun(defaults, () => { probes++; return 8188; });
        Require(probes == 1 && first is { Mode: "BestQuality", CustomInpainting: true, CustomAutoStyling: true,
            SettingsVersion: 1, ModeNoticeShown: false }, "First run seeds Custom without a migration notice.");
        var unknown = LocalWindowSettings.FirstRun(defaults, () => null);
        Require(unknown is { Mode: "Fast", CustomInpainting: false, CustomAutoStyling: false }, "An unreadable first run uses Fast.");
        Require((defaults with { Mode = "Fast" }).Session() == new ReadingSessionOptions(false, false)
            && (defaults with { Mode = "BestQuality" }).Session() == new ReadingSessionOptions(true, true)
            && (defaults with { Mode = "unknown" }).Session() == new ReadingSessionOptions(false, false),
            "Modes own the effective session switches.");
        foreach (var pair in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            var custom = defaults with { Mode = "Custom", CustomInpainting = pair.Item1, CustomAutoStyling = pair.Item2 };
            Require(custom.Session() == new ReadingSessionOptions(pair.Item1, pair.Item2), "Custom passes each switch independently.");
            var fast = custom with { Mode = "Fast" };
            var best = fast with { Mode = "BestQuality" };
            Require(fast.Session() == new ReadingSessionOptions(false, false) && best.Session() == new ReadingSessionOptions(true, true)
                && (best with { Mode = "Custom" }) == custom, "Returning to Custom preserves both remembered switches.");
            Require(custom.SessionCaptionStyle() == custom.CaptionChoices()
                && fast.SessionCaptionStyle() == new CaptionStyleOptions(CaptionRole.Auto)
                && best.SessionCaptionStyle() == new CaptionStyleOptions(CaptionRole.Auto), "Only Custom applies saved caption overrides.");
        }

        (LocalWindowSettings Settings, bool ShowNotice) Migrate(string json, long? memory)
        {
            using var document = JsonDocument.Parse(json);
            probes = 0;
            var result = document.RootElement.Deserialize<LocalWindowSettings>()!.Migrate(
                document.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
                () => { probes++; return memory; });
            Require(probes == 1, "Legacy settings probe once.");
            return result;
        }
        var absent = Migrate("""{"Source":"ja","Target":"th","Python":"python","Model":"model","Overwrite":true,"Padding":6}""", 4096);
        Require(absent.ShowNotice && absent.Settings is { Mode: "Fast", CustomInpainting: false, CustomAutoStyling: false,
            SettingsVersion: 1, CaptionStyleVersion: 1, ModeNoticeShown: true }, "Absent caption fields are not explicit defaults.");
        var legacyAuto = Migrate("""{"CaptionRole":"Auto","CaptionWeight":"Normal","CaptionForeground":"#FF000000","CaptionEffect":"Outline"}""", 12288);
        Require(legacyAuto.ShowNotice && legacyAuto.Settings is { Mode: "BestQuality", CustomInpainting: true, CustomAutoStyling: true,
            CaptionWeight: "Auto", CaptionForeground: "Auto", CaptionEffect: "Auto" }, "v0 Auto keeps compatibility interpretation and uses the probe.");
        var allAuto = Migrate("""{"CaptionStyleVersion":1,"CaptionRole":"Auto","CaptionTypeface":"Auto","CaptionWeight":"Auto","CaptionForeground":"Auto","CaptionEffect":"Auto"}""", 8188);
        Require(allAuto.ShowNotice && allAuto.Settings.Mode == "BestQuality", "All-Auto legacy settings use the GPU mode with notice.");
        var explicitStyle = Migrate("""{"CaptionStyleVersion":1,"CaptionRole":"Auto","CaptionTypeface":"Tahoma","CaptionWeight":"Normal","CaptionForeground":"#FF000000","CaptionEffect":"None"}""", 4096);
        Require(explicitStyle.ShowNotice && explicitStyle.Settings is { Mode: "Custom", CustomInpainting: false, CustomAutoStyling: true,
            CaptionStyleVersion: 1, SettingsVersion: 1, CaptionTypeface: "Tahoma", CaptionWeight: "Normal", CaptionForeground: "#FF000000", CaptionEffect: "None" }
            && explicitStyle.Settings.CaptionChoices() == new CaptionStyleOptions(CaptionRole.Auto, "Tahoma", CaptionWeight.Normal, "#FF000000", CaptionEffect.None),
            "Explicit black/Normal/no-effect survive migration unchanged.");
        foreach (string field in new[] { "\"CaptionWeight\":\"Normal\"", "\"CaptionForeground\":\"#FF000000\"", "\"CaptionEffect\":\"None\"" })
            Require(Migrate("{\"CaptionStyleVersion\":1,\"CaptionRole\":\"Auto\"," + field + "}", null).Settings.Mode == "Custom",
                "Each present explicit field independently selects Custom.");
        var dialogue = Migrate("""{"CaptionStyleVersion":1,"CaptionRole":"Dialogue","CaptionTypeface":"Auto","CaptionWeight":"Auto","CaptionForeground":"Auto","CaptionEffect":"Auto"}""", 12288);
        Require(dialogue.Settings is { Mode: "Custom", CustomInpainting: true, CustomAutoStyling: false, CaptionRole: "Dialogue" },
            "An explicit role keeps its previous automatic-styling behavior.");
        var roundTrip = JsonSerializer.Deserialize<LocalWindowSettings>(JsonSerializer.Serialize(explicitStyle.Settings))!;
        Require(roundTrip == explicitStyle.Settings && roundTrip.CaptionStyleVersion == 1 && roundTrip.SettingsVersion == 1,
            "The new settings shape round-trips both independent versions and all choices.");
        var again = roundTrip.Migrate(new System.Collections.Generic.HashSet<string>(), () => throw new Exception("Must not probe migrated settings."));
        Require(again.Settings == roundTrip && !again.ShowNotice, "Persisted migration notice is shown only once.");
        var v2 = explicitStyle.Settings with { SettingsVersion = 2 };
        var v2RoundTrip = JsonSerializer.Deserialize<LocalWindowSettings>(JsonSerializer.Serialize(v2))!;
        Require(v2RoundTrip == v2 && v2RoundTrip.CaptionStyleVersion == 1
            && v2RoundTrip.Migrate(new System.Collections.Generic.HashSet<string>(),
                () => throw new Exception("Must not probe v2 settings.")) == (v2, false),
            "v2 settings round-trip without another migration or notice.");
        var alreadyShown = Migrate("""{"ModeNoticeShown":true}""", null);
        Require(!alreadyShown.ShowNotice && alreadyShown.Settings.ModeNoticeShown, "A previously shown notice is not repeated during migration.");
        var tuned = Migrate("""{"BacklightPercent":35,"LiftHoldMs":400,"LiftMs":150,"BacklightFrostPercent":30}""", null);
        Require(absent.Settings is { BacklightPercent: 20, LiftHoldMs: 250, LiftMs: 280, BacklightFrostPercent: 10 }
            && tuned.Settings is { BacklightPercent: 35, LiftHoldMs: 400, LiftMs: 150, BacklightFrostPercent: 30 }
            && JsonSerializer.Deserialize<LocalWindowSettings>(JsonSerializer.Serialize(tuned.Settings)) == tuned.Settings,
            "A settings file from before the Lift and Backlight sliders gets their defaults; tuned values survive.");
        Console.WriteLine("PASS reading settings: migration/presence/versions/notice/session combinations/Custom memory/GPU recommendation.");
    }

    private static void CheckCaptionStyles()
    {
        var dialogue = CaptionStyles.Resolve(new CaptionStyleOptions(), new[] { "Leelawadee UI", "Segoe UI" });
        var narration = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Narration), new[] { "Leelawadee UI" });
        var emphasis = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Emphasis), new[] { "Leelawadee UI" });
        Require(dialogue.Role == CaptionRole.Dialogue && dialogue.Weight == FontWeights.Normal,
            "Existing settings must default to the readable dialogue preset.");
        Require(narration.Weight == FontWeights.SemiBold && emphasis.Weight == FontWeights.Bold,
            "Narration and emphasis presets must preserve body/headline hierarchy.");
        Require(emphasis.Effect == CaptionEffect.Shadow && emphasis.Foreground == Colors.White,
            "The emphasis preset must remain legible on color backgrounds.");

        var automatic = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" });
        var headline = CaptionStyles.ForRegion(automatic,
            new TextRegion("wide heading", new Rectangle(10, 10, 360, 48)));
        var body = CaptionStyles.ForRegion(automatic,
            new TextRegion("dialogue", new Rectangle(10, 80, 160, 54)));
        Require(headline.Role == CaptionRole.Auto && headline.Weight == FontWeights.Normal
            && body.Role == CaptionRole.Auto && body.Weight == FontWeights.Normal,
            "Source geometry alone must not infer role or weight.");
        Require(CaptionStyles.ForRegion(dialogue,
                new TextRegion("explicit override", new Rectangle(10, 10, 360, 48))).Role == CaptionRole.Dialogue,
            "An explicit caption role must override automatic source cues.");
        var darkNarration = CaptionStyles.ForRegion(automatic,
            new TextRegion("narration", new Rectangle(10, 10, 120, 220)), narration: true);
        Require(darkNarration.Role == CaptionRole.Auto && darkNarration.Weight == FontWeights.Normal
            && darkNarration.Foreground == Colors.Black && darkNarration.Effect == CaptionEffect.Outline,
            "A gradient alone must not infer narration or stronger weight.");
        Require(CaptionStyles.ForRegion(dialogue,
            new TextRegion("explicit", new Rectangle(10, 10, 120, 220)), narration: true) == dialogue,
            "Automatic narration cues must preserve an explicit caption preset.");

        var custom = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Dialogue, "Missing Thai Font",
            CaptionWeight.Bold, "#FF0066CC", CaptionEffect.Shadow), new[] { "Leelawadee UI" });
        Require(custom.Typeface == "Leelawadee UI" && custom.Weight == FontWeights.Bold
            && custom.Foreground == MediaColor.FromRgb(0, 102, 204),
            "Overrides must retain weight/color while a missing typeface falls back to a Thai-capable font.");

        string oldSettings = "{\"Source\":\"ja\",\"Target\":\"th\",\"Overwrite\":true}";
        var compatible = JsonSerializer.Deserialize<LocalWindowSettings>(oldSettings)!;
        Require(compatible.CaptionRole == "Dialogue" && compatible.CaptionTypeface == "Leelawadee UI"
            && compatible.CaptionWeight == "Normal" && compatible.CaptionForeground == "#FF000000"
            && compatible.CaptionEffect == "Outline" && compatible.Overwrite,
            "A missing caption-style setting must retain the dialogue default for existing installations.");
    }

    private static void CheckSourceStyleEvidence()
    {
        const int width = 160, height = 80;
        byte[] Make(byte core, byte halo, byte paper = 100, int outlineWidth = 1)
        {
            var pixels = new byte[width * height * 4];
            void Paint(Rectangle area, byte color)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
                {
                    int i = (y * width + x) * 4;
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = color; pixels[i + 3] = 255;
                }
            }
            Paint(new Rectangle(0, 0, width, height), paper);
            for (int glyph = 0; glyph < 3; glyph++)
            {
                int x = 20 + glyph * 42;
                var strokes = new[] { new Rectangle(x, 20, 8, 32), new Rectangle(x + 16, 20, 8, 32), new Rectangle(x + 8, 32, 8, 8) };
                foreach (var stroke in strokes) Paint(Rectangle.Inflate(stroke, outlineWidth, outlineWidth), halo);
                foreach (var stroke in strokes) Paint(stroke, core);
            }
            return pixels;
        }
        var light = SourceStyleCache.Analyze(Make(255, 0), width, height);
        var ruby = Make(0, 255, paper: 255);
        for (int y = 60; y < 65; y++) for (int x = 16; x < 144; x++)
            if (x % 8 < 3) { int at = (y * width + x) * 4; ruby[at] = ruby[at + 1] = ruby[at + 2] = 0; }
        Require(SourceStyleCache.MeasureLetterHeight(ruby, width, height) == 32,
            "Repeated body glyphs retain their measured scale beside many small ruby components.");
        var scales = new SourceStyleEvidence?[] { new(LetterHeight: 24), new(LetterHeight: 25), new(LetterHeight: 26),
            new(LetterHeight: 43), new(LetterHeight: 25) };
        Require(CaptionStyles.Hierarchies(scales).SequenceEqual(new[] { CaptionHierarchy.Body, CaptionHierarchy.Body,
            CaptionHierarchy.Body, CaptionHierarchy.Title, CaptionHierarchy.Body }),
            "Only independently measured display glyphs qualify; ordinary short dialogue remains body-sized.");
        var dark = SourceStyleCache.Analyze(Make(0, 255), width, height);
        Require(light.Foreground == Colors.White && light.Outline == Colors.Black
            && dark.Foreground == Colors.Black && dark.Outline == Colors.White,
            "Glyph cores must establish both ink polarities independently of halo area and paper.");
        var paperMatchedCore = SourceStyleCache.Analyze(Make(255, 0, paper: 255), width, height);
        Require(paperMatchedCore.ForegroundConfidence == SourceStyleConfidence.Unknown,
            "White cores matching white paper remain explicitly unknown; paper counters cannot establish ink.");
        var uncertain = SourceStyleCache.Analyze(Make(255, 0, outlineWidth: 5), width, height);
        Require((uncertain.Foreground is null || uncertain.Foreground == Colors.White) && uncertain.ScaleConfidence == SourceStyleConfidence.Qualified,
            "Thick halos must retain independent scale and qualify white or remain unknown, never establish black ink.");
        var mixedPixels = Make(255, 0);
        for (int y = 18; y < 54; y++) for (int x = 60; x < 88; x++)
        { int at = (y * width + x) * 4; if (mixedPixels[at] != 100)
            mixedPixels[at] = mixedPixels[at + 1] = mixedPixels[at + 2] = (byte)(255 - mixedPixels[at]); }
        var mixed = SourceStyleCache.Analyze(mixedPixels, width, height);
        Require(mixed.Foreground is null && mixed.ScaleConfidence == SourceStyleConfidence.Qualified,
            "Conflicting glyph inks retain qualified scale but never borrow its confidence for foreground.");
        Require(light.TypefaceConfidence == SourceStyleConfidence.Unknown && light.WeightConfidence == SourceStyleConfidence.Unknown,
            "Color confidence cannot identify a font or weight category.");
        byte[] RenderGlyphs(string value, Brush core, Brush halo, double outlineWidth = 2, bool outsideOutline = false)
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(new SolidColorBrush(MediaColor.FromRgb(100, 100, 100)), null, new Rect(0, 0, width, height));
                var text = new FormattedText(value, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Tahoma"), 36, core, 1);
                var geometry = text.BuildGeometry(new System.Windows.Point(12, 12));
                if (outsideOutline)
                { drawing.DrawGeometry(null, new Pen(halo, outlineWidth), geometry); drawing.DrawGeometry(core, null, geometry); }
                else drawing.DrawGeometry(core, new Pen(halo, outlineWidth), geometry);
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0); return pixels;
        }
        foreach (bool white in new[] { true, false })
        {
            var rendered = SourceStyleCache.Analyze(RenderGlyphs("H H H", white ? Brushes.White : Brushes.Black,
                white ? Brushes.Black : Brushes.White), width, height);
            Console.WriteLine($"WPF glyph control white={white}: ink={rendered.Foreground}, outline={rendered.Outline}, scale={rendered.LetterHeight}");
            Require(rendered.Foreground is { } sampled && (white ? sampled.R >= 230 && sampled.G >= 230 && sampled.B >= 230
                : sampled.R <= 24 && sampled.G <= 24 && sampled.B <= 24),
                "Actual WPF glyph contours must preserve dark-core/light-halo and light-core/dark-halo ink.");
        }
        var counters = SourceStyleCache.Analyze(RenderGlyphs("O O O", Brushes.White, Brushes.Black), width, height);
        Require(counters.Foreground is null || counters.Foreground is { R: >= 230, G: >= 230, B: >= 230 },
            "Dark counters in white glyphs must qualify white or remain explicitly ambiguous, never establish black ink.");
        var thick = SourceStyleCache.Analyze(RenderGlyphs("H H H", Brushes.White, Brushes.Black, 8, outsideOutline: true), width, height);
        Require(thick.Foreground is null || thick.Foreground is { R: >= 230, G: >= 230, B: >= 230 },
            "A thick dark outline cannot establish black glyph cores.");
        var tinted = Make(0, 255);
        for (int i = 0; i < tinted.Length; i += 4)
            if (tinted[i] == 100) { tinted[i] = 210; tinted[i + 1] = 220; tinted[i + 2] = 230; }
        Require(SourceStyleCache.Analyze(tinted, width, height).Foreground == Colors.Black,
            "Uniform tinted paper is separated from glyph cores.");
        var gradient = Make(255, 0);
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int at = (y * width + x) * 4;
            if (gradient[at] == 100) gradient[at] = gradient[at + 1] = gradient[at + 2] = (byte)(70 + x / 2);
        }
        Require(SourceStyleCache.Analyze(gradient, width, height).Foreground is null,
            "Unqualified gradient/noise paper must not supply dominant ink.");
        foreach (bool white in new[] { true, false })
        {
            var overArt = Make(white ? (byte)255 : (byte)0, white ? (byte)0 : (byte)255);
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                if (overArt[at] == 100) overArt[at] = overArt[at + 1] = overArt[at + 2] = (byte)(140 + x / 4 + y % 2 * 18);
            }
            var isolated = SourceStyleCache.MeasureGlyphs(overArt, width, height);
            Require(isolated.Foreground is { } ink && (white ? ink.R >= 224 : ink.R < 128),
                "Repeated isolated glyph cores on textured art must supply their own polarity.");
        }
        Require(SourceStyleCache.MeasureGlyphs(mixedPixels, width, height).Foreground is null,
            "Conflicting isolated glyph polarities must stay unknown.");
        var artwork = Make(255, 0); for (int y = 0; y < height; y++)
        { int at = (y * width + 10) * 4; artwork[at] = artwork[at + 1] = artwork[at + 2] = 0; }
        Require(SourceStyleCache.Analyze(artwork, width, height).Foreground is null,
            "Artwork crossing the crop border cannot become glyph evidence.");
        var locked = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, "Tahoma", CaptionWeight.Normal,
            "#FF000000", CaptionEffect.None), new[] { "Tahoma" }) with { AutoStyling = true };
        Require(CaptionStyles.FromSource(locked, light) == locked && locked.ForegroundExplicit && locked.WeightExplicit
            && locked.TypefaceExplicit && locked.EffectExplicit, "Normal/black/None/font remain explicit in Auto.");
        var auto = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Tahoma" }) with { AutoStyling = true };
        var off = auto with { AutoStyling = false };
        Require(CaptionStyles.FromSource(off, light) == off,
            "Auto role must not copy source colours when the session disables auto-styling.");
        Require(CaptionStyles.FromSource(auto with { Role = CaptionRole.Dialogue }, light).Foreground == Colors.White,
            "The session styling switch, not the layout role, controls source colours.");
        Require(CaptionStyles.ForHierarchy(off, CaptionHierarchy.Shout, new SourceStyleEvidence(FontCategory: ThaiTypefaceCategory.Heavy),
            new[] { "Tahoma" }) == off, "Disabled auto-styling must not copy source hierarchy.");
        Require(auto != locked && CaptionStyles.FromSource(auto, light).Foreground == Colors.White,
            "Equal-looking treatment and explicit intent must have distinct cache identities.");
        var saved = new LocalWindowSettings("ja", "th", "", "", true, 6, CaptionRole: "Auto",
            CaptionTypeface: "Tahoma", CaptionWeight: "Normal", CaptionForeground: "#FF000000", CaptionEffect: "None", CaptionStyleVersion: 1);
        var roundTrip = JsonSerializer.Deserialize<LocalWindowSettings>(JsonSerializer.Serialize(saved))!.CaptionChoices();
        Require(roundTrip == locked.Choices, "Save/load must preserve each explicit property.");
        var oldAuto = saved with { CaptionStyleVersion = 0, CaptionEffect = "Outline" };
        Require(oldAuto.CaptionChoices() is { Weight: null, Foreground: null, Effect: null, Typeface: "Tahoma" },
            "Legacy Auto uses compatibility interpretation, without recovering unrecorded intent.");
        var pixels = Make(255, 0); var cache = new SourceStyleCache(); var bounds = new Rectangle(14, 14, 128, 44);
        object frame = new(); cache.BeginFrame(frame);
        var analysisTimer = Stopwatch.StartNew();
        var first = cache.Get(pixels, width, height, bounds, default);
        analysisTimer.Stop();
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) Require(ReferenceEquals(first, cache.Get(pixels, width, height, bounds, default)),
            "Readiness callbacks must reuse immutable evidence.");
        timer.Stop();
        Require(cache.AnalysisCount == 1, "Callbacks must not reanalyze a fixed source revision.");
        cache.BeginFrame(new object()); cache.Get(pixels, width, height, bounds, default);
        Require(cache.AnalysisCount == 1, "Pixel-identical source revisions reuse complete crop proof.");
        pixels[(20 * width + 20) * 4] = 20;
        cache.BeginFrame(new object()); cache.Get(pixels, width, height, bounds, default);
        Require(cache.AnalysisCount == 2 && cache.EstimatedProofPayloadBytes <= SourceStyleCache.MaxEntries * 192,
            "Changed source bytes invalidate proof and proof payload count is bounded; this is not a managed-heap measurement.");
        using var cancellation = new System.Threading.CancellationTokenSource(); cancellation.Cancel();
        bool canceled = false; try { cache.Get(pixels, width, height, bounds, cancellation.Token); }
        catch (OperationCanceledException) { canceled = true; }
        Require(canceled, "Cancellation must precede cached evidence publication.");
        Console.WriteLine($"PASS source-style evidence: polarity/halo/ambiguity/override/migration/cache controls; first analysis={analysisTimer.Elapsed.TotalMilliseconds:F3}ms; callbacks100={timer.Elapsed.TotalMilliseconds:F3}ms; analyzedPixels={cache.AnalyzedPixels}; estimated proof payload={cache.EstimatedProofPayloadBytes} bytes (managed overhead excluded).");
    }

    private static void CheckSrc01(string path)
    {
        using var bitmap = new Bitmap(Path.GetFullPath(path));
        int stride = bitmap.Width * 4;
        var pixels = new byte[stride * bitmap.Height];
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * stride, stride);
        }
        finally { bitmap.UnlockBits(data); }
        var watch = Stopwatch.StartNew();
        var plain = SourceCover.TryCreate(pixels, bitmap.Width, bitmap.Height, stride,
            new Rectangle(427, 181, 124, 175), new Rectangle(399, 153, 180, 226));
        long plainMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var gradient = SourceCover.TryCreate(pixels, bitmap.Width, bitmap.Height, stride,
            new Rectangle(414, 1247, 148, 67), new Rectangle(383, 1228, 207, 101));
        long gradientMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var artwork = SourceCover.TryCreate(pixels, bitmap.Width, bitmap.Height, stride,
            new Rectangle(326, 449, 601, 88), new Rectangle(308, 431, 637, 124));
        long artworkMs = watch.ElapsedMilliseconds;
        Console.WriteLine($"SRC01 probe: plain={plain?.Classification.ToString() ?? "fallback"}; "
            + $"gradient={gradient?.Classification.ToString() ?? "fallback"}; artwork={artwork?.Classification.ToString() ?? "fallback"}.");
        Require(plain is { Classification: SourceCoverClass.Plain }, "SRC01's upper dialogue balloon must qualify as plain.");
        Require(gradient is null, "SRC01's decorated lower button must remain source-visible.");
        Require(artwork is null, "SRC01's large lettering over faces and hair must remain source-visible.");
        Console.WriteLine($"SRC01 support: plain={plainMs} ms/{plain!.CoveredPixelCount} px; "
            + $"decorated gradient=fallback ({gradientMs} ms); detailed artwork=fallback ({artworkMs} ms); CPU only.");
    }

    private static byte[] Frame(Func<int, int, DrawingColor> colorAt)
    {
        var pixels = new byte[Stride * Height];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++) Set(pixels, x, y, colorAt(x, y));
        return pixels;
    }

    private static void DrawLettering(byte[] pixels, DrawingColor color)
    {
        foreach (int left in new[] { 26, 35, 44, 51 })
        {
            for (int y = 18; y < 30; y++)
                for (int x = left; x < left + 3; x++) Set(pixels, x, y, color);
            for (int y = 23; y < 26; y++)
                for (int x = left; x < left + 7 && x < TextRegion.Right; x++) Set(pixels, x, y, color);
        }
    }

    private static bool UnchangedOutside(byte[] actual, byte[] expected, Rectangle changed)
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if (!changed.Contains(x, y) && !Pixel(actual, x, y).SequenceEqual(Pixel(expected, x, y))) return false;
        return true;
    }

    private static double MeanError(byte[] actual, byte[] expected, Rectangle area)
    {
        long error = 0;
        int samples = 0;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                var a = Pixel(actual, x, y); var e = Pixel(expected, x, y);
                error += Math.Abs(a[0] - e[0]) + Math.Abs(a[1] - e[1]) + Math.Abs(a[2] - e[2]);
                samples += 3;
            }
        return samples == 0 ? double.MaxValue : error / (double)samples;
    }

    private static Span<byte> Pixel(byte[] pixels, int x, int y) => pixels.AsSpan(y * Stride + x * 4, 4);
    private static void Set(byte[] pixels, int x, int y, DrawingColor color)
    {
        var pixel = Pixel(pixels, x, y);
        pixel[0] = color.B; pixel[1] = color.G; pixel[2] = color.R; pixel[3] = color.A;
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
