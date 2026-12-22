using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;
using EventLog = Tsuzuki.Local.EventLog;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static readonly JsonSerializerOptions _jsonOptions = CreateJsonOptions();
    private static bool _inspectPaintedBounds;

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        options.Converters.Add(new BoxConverter());
        return options;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string? performanceReport = null;
        string? processingReport = null;
        string? failure = null;
        try
        {
            _reading = args.Contains("--reading") ? ParseReading(Value(args, "--reading") ?? "") : null;
            if (args.Contains("--recorded-translation-check")) { VerifyRecordedTranslation(args); return 0; }
            if (args.Contains("--reconstruction-check") || args.Contains("--reconstruction-memory-check")) { CheckReconstruction(args); return 0; }
            if (args.Contains("--title-verify-self-check")) { VerifyKeptTitle(); return 0; }
            if (args.Contains("--cleaning-replay-self-check")) { VerifyFrozenCleaningIdentity(); return 0; }
            if (Value(args, "--cleaning-replay") is { } cleaningInput) { RunCleaningReplay(args, cleaningInput); return 0; }
            if (Value(args, "--layout-bench") is { } savedViews) { RunLayoutBench(args, savedViews); return 0; }
            if (Value(args, "--split-source-check") is { } splitSources) { CheckSplitSources(args, splitSources); return 0; }
            if (Value(args, "--write-fit-proof") is { } fitInputs)
            {
                WriteFitProof(fitInputs, Value(args, "--fit-proof-out") ?? throw new ArgumentException("--fit-proof-out is required."));
                return 0;
            }
            if (args.Contains("--layout-continuity-only")) { VerifySizeContinuity(); return 0; }
            if (Value(args, "--fixed-stack-export") is { } stackExport)
            {
                VerifySavedStack(stackExport, Value(args, "--fixed-stack-source")!, Value(args, "--diagnostics"));
                return 0;
            }
            if (args.Contains("--reading-combinations-only"))
            {
                VerifyReadingCombinations(Value(args, "--diagnostics"));
                return 0;
            }
            if (args.Contains("--canonical-distribution-only"))
            {
                VerifyCanonicalDistribution(Value(args, "--diagnostics"));
                return 0;
            }
            if (Value(args, "--cover-probe") is { } probeImage)
            {
                // Diagnostic: which cover planner accepts one region of a saved view, at several mask paddings.
                var view = new BitmapImage(new Uri(Path.GetFullPath(probeImage)));
                var bgra = new FormatConvertedBitmap(view, PixelFormats.Bgra32, null, 0);
                var probePixels = Pixels(bgra);
                var r = Value(args, "--region")!.Split(',').Select(int.Parse).ToArray();
                var text = new Drawing.Rectangle(r[0], r[1], r[2], r[3]);
                foreach (int grow in new[] { 0, 3, 6, 10 })
                foreach (int pad in new[] { 6, 4 })
                {
                    Console.Write($"grow {grow} ");
                    text = Drawing.Rectangle.Inflate(new Drawing.Rectangle(r[0], r[1], r[2], r[3]), grow, grow);
                    var mask = Drawing.Rectangle.Inflate(text, pad, pad);
                    mask.Intersect(new Drawing.Rectangle(0, 0, bgra.PixelWidth, bgra.PixelHeight));
                    var footprint = SourceCover.TryCreate(probePixels, bgra.PixelWidth, bgra.PixelHeight, bgra.PixelWidth * 4, text, mask);
                    var search = Drawing.Rectangle.Inflate(text, 96, Math.Max(96, text.Height));
                    search.Intersect(new Drawing.Rectangle(0, 0, bgra.PixelWidth, bgra.PixelHeight));
                    var bubble = SourceCover.TryCreateBubble(probePixels, bgra.PixelWidth, bgra.PixelHeight, text, search, footprint,
                        new[] { text }, _ => true, default);
                    if (footprint is not null && grow == 0 && pad == 6)
                    {
                        var a = footprint.PermittedArea;
                        for (int y = a.Top; y < a.Bottom; y += Math.Max(1, a.Height / 12))
                        {
                            int run = 0, best = 0;
                            for (int x = a.Left; x < a.Right; x++) { run = footprint.Covers(x, y) ? run + 1 : 0; best = Math.Max(best, run); }
                            Console.WriteLine($"  row {y}: longest covered run {best}/{a.Width}");
                        }
                        Console.WriteLine($"  letter height {SourceCover.EstimateLetterHeight(probePixels, bgra.PixelWidth, bgra.PixelHeight, text, default)} plainWhite {footprint.IsPlainWhite(default)}");
                    }
                    Console.WriteLine($"pad {pad}: footprint={(footprint is null ? "null" : footprint.Classification + " complete=" + footprint.FootprintBounds)} bubble={(bubble is null ? "null" : bubble.Classification.ToString())}");
                }
                return 0;
            }
            _inspectPaintedBounds = args.Contains("--painted-bounds");
            if (args.Contains("--placement-footprint-check"))
            {
                VerifyGlyphGeometryMeasurements();
                VerifyPlacementFootprints();
                VerifyPlacementNegatives();
                return 0;
            }
            if (args.Contains("--performance-self-check"))
            {
                VerifyPerformanceReporting();
                return 0;
            }
            _progressiveProcessing = AppOrder(args);
            processingReport = Value(args, "--processing-report");
            string? processingSequence = Value(args, "--processing-sequence");
            Require(processingSequence is null || (processingReport is not null && Value(args, "--processing") is null),
                "--processing-sequence requires --processing-report and excludes --processing.");
            Require(processingReport is null || ((Value(args, "--processing") is not null || processingSequence is not null) && !args.Contains("--index-publication-only")),
                "--processing-report requires --processing or --processing-sequence without --index-publication-only.");
            performanceReport = Value(args, "--performance-report");
            if (performanceReport is not null)
            {
                Require(args.Contains("--performance") && Value(args, "--processing") is null && processingSequence is null
                    && !args.Contains("--index-publication-only"),
                    "--performance-report requires the fixed-text --performance mode.");
                StartPerformanceReport(args, Value(args, "--fixtures")
                    ?? Path.Combine(AppContext.BaseDirectory, "fixtures", "cases.json"));
            }
            if (args.Contains("--source-style-only"))
            {
                var suite = Read<ReplaySuite>(Path.Combine(AppContext.BaseDirectory, "fixtures", "cases.json"));
                VerifySourceInkPreservation(suite.Cases.First(fixture => fixture.Background == "colored-ink"), Value(args, "--diagnostics"));
                VerifyIndexPublication(Value(args, "--diagnostics"));
                var colored = suite.Cases.First(fixture => fixture.Background == "colored-ink");
                Verify(colored, Replay(colored, BuildFrame(colored)));
                var margin = suite.Cases.First(fixture => fixture.Id == "dense-readable-margin");
                var lockedMargin = Replay(margin, BuildFrame(margin), overrideStyle: CaptionStyles.ResolveInstalled(
                    new CaptionStyleOptions(CaptionRole.Auto, "Tahoma", CaptionWeight.Normal, "#FF000000", CaptionEffect.None)));
                Verify(margin, lockedMargin);
                Require(lockedMargin.Items.Count(item => item.Kind == "caption" && item.FallbackReason == "readable-margin") == margin.Regions.Length,
                    "Locked margin control must actually exercise the associated fallback path.");
            }
            else if (args.Contains("--index-publication-only"))
                VerifyIndexPublication(Value(args, "--diagnostics"));
            else if (processingSequence is not null)
                RunProcessingSequence(args, processingSequence, Value(args, "--root") ?? Directory.GetCurrentDirectory(), Value(args, "--diagnostics"));
            else if (Value(args, "--processing") is { } manifest)
            {
                string root = Value(args, "--root") ?? Directory.GetCurrentDirectory();
                if (processingReport is not null) StartProcessingMeasurement(args, manifest, root);
                RunProcessing(manifest, root, Value(args, "--diagnostics"));
            }
            else
                RunFixed(Value(args, "--fixtures") ?? Path.Combine(AppContext.BaseDirectory, "fixtures", "cases.json"),
                    Value(args, "--diagnostics"), args.Contains("--performance"), args.Contains("--source-scale-only"));
            return 0;
        }
        catch (Exception error)
        {
            failure = error.ToString();
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            EventLog.Close();
            if (performanceReport is not null && _performanceIdentity is not null)
                WritePerformanceReport(performanceReport, failure);
            if (processingReport is not null && _processingMeasurement is not null)
                _processingMeasurement.Write(processingReport, failure);
        }
    }

    private static void VerifyNativeParagraphPublication()
    {
        using var source = new Drawing.Bitmap(600, 300);
        var lines = new[] {
            new TextRegion("first line", new Drawing.Rectangle(40, 40, 180, 20), MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed),
            new TextRegion("second line", new Drawing.Rectangle(45, 68, 170, 20), MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed)
        };
        var blocks = SpatialOcr.ObservedIndependentRegions(source, SpatialOcr.GroupLines(lines));
        Require(blocks.Length == 1 && blocks[0].MembershipEvidence == PassageMembershipEvidence.NativeParagraph,
            "Native line assembly must remain one ordinary text block without claiming a connected manga passage.");
        var block = blocks[0];
        var fixture = new ReplayCase("native-paragraph-publication", "native-lines-to-caption", 600, 300, 96, 1,
            "en", "th", "white", new[] { new RegionFixture("paragraph", Box.From(block.Bounds), block.Text, "Native paragraph caption",
                TextCompleteness: block.TextCompleteness, ContainerCompleteness: block.ContainerCompleteness,
                MembershipEvidence: block.MembershipEvidence, MembershipConfidence: block.MembershipConfidence) },
            Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>());
        var rendered = Replay(fixture, BuildFrame(fixture));
        Require(rendered.Items.Count(item => item.Kind == "caption" && CaptionText(item.Text) == "Native paragraph caption") == 1,
            "Ordinary native multi-line paragraphs must still publish a complete caption through the real renderer.");
        Console.WriteLine("PASS native-paragraph-publication: native multi-line assembly remains one caption without joined manga membership.");
    }

    private static void VerifyIndexPublication(string? diagnostics)
    {
        VerifyNativeParagraphPublication();
        var fixture = new ReplayCase("index-publication", "progressive-final-reflow", 1200, 900, 96, 1,
            "ja", "th", "private", new[] { 160, 200, 240, 280, 320, 360, 760, 800, 840, 880, 920, 960 }
                .Select((x, index) => new RegionFixture($"entry-{index}", new Box(x, 180, 20, 500),
                    "\u7ae0", "\u0e43\u0e0a\u0e48")).ToArray(), Array.Empty<ContainerFixture>(),
            Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var pixels = Enumerable.Repeat((byte)255, fixture.Width * fixture.Height * 4).ToArray();
        foreach (var region in fixture.Regions)
            for (int y = region.Bounds.Y; y < region.Bounds.Y + region.Bounds.Height - 18; y += 28)
                Paint(pixels, fixture.Width, fixture.Height, new Drawing.Rectangle(region.Bounds.X + 5, y, 10, 18),
                    (_, _) => ((byte)20, (byte)20, (byte)20));
        var frame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
            PixelFormats.Bgra32, null, pixels, fixture.Width * 4);
        frame.Freeze();
        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No primary display is available.");
        Require(fixture.Width <= screen.Width && fixture.Height <= screen.Height,
            "The index publication fixture must fit the primary display.");
        var capture = new Drawing.Rectangle(screen.Location, new Drawing.Size(fixture.Width, fixture.Height));
        var regions = fixture.Regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
            region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
            region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing)).ToArray();
        var translations = fixture.Regions.Select(region => region.Translation).ToArray();
        var captionStyle = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
        var overlay = new SubtitleOverlay();
        try
        {
            ReplayResult Publish(bool allowMissing)
            {
                RenderComplete(overlay, capture, regions, translations, SubtitleStyle.Overwrite, 6, frame,
                    japaneseToThai: true, allowMissingTranslations: allowMissing, captionStyle: captionStyle);
                overlay.ConfirmRender();
                overlay.UpdateLayout();
                var transform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)?.CompositionTarget?.TransformFromDevice
                    ?? throw new InvalidOperationException("Subtitle overlay has no display transform.");
                var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var items = visuals.Select(border => SceneItem.From(border, fixture, capture,
                    Forms.SystemInformation.VirtualScreen, transform)).ToArray();
                var rendered = RenderCapturedView(frame, visuals, items, fixture.Width, fixture.Height);
                return new ReplayResult(items, Convert.ToHexString(SHA256.HashData(Pixels(rendered))), rendered,
                    overlay.Outcomes.ToArray());
            }

            translations[0] = "";
            var pending = Publish(allowMissing: true);
            Require(pending.Outcomes[0].Placement == "pending"
                && pending.Outcomes.All(outcome => outcome.Cover != "specialized-index")
                && pending.Items.All(item => item.RegionId != fixture.Regions[0].Id),
                "A genuinely pending index entry must defer the index panel and retain its original text.");
            var pendingPixels = Pixels(pending.Rendered);
            var pendingBounds = fixture.Regions[0].Bounds.Drawing;
            for (int y = pendingBounds.Top; y < pendingBounds.Bottom; y++)
            {
                int offset = (y * fixture.Width + pendingBounds.Left) * 4;
                Require(pixels.AsSpan(offset, pendingBounds.Width * 4)
                    .SequenceEqual(pendingPixels.AsSpan(offset, pendingBounds.Width * 4)),
                    "Other index captions must preserve every pending source pixel.");
            }
            if (diagnostics is not null)
                WriteDiagnostics(diagnostics, fixture with { Id = fixture.Id + "-pending" }, frame, pending, "fixed-text");
            translations[0] = fixture.Regions[0].Translation;

            // The last progress callback and final session publication contain identical completed results.
            var progress = Publish(allowMissing: true);
            var final = Publish(allowMissing: false);
            if (diagnostics is not null)
            {
                WriteDiagnostics(diagnostics, fixture with { Id = fixture.Id + "-progress" }, frame, progress, "fixed-text");
                WriteDiagnostics(diagnostics, fixture with { Id = fixture.Id + "-final" }, frame, final, "fixed-text");
            }
            Require(progress.Items.Count(item => item.Kind == "caption") == regions.Length
                && final.Items.Count(item => item.Kind == "caption") == regions.Length,
                "Both index publications must contain all twelve accepted captions.");
            Require(JsonSerializer.Serialize(progress.Items.Where(item => item.Kind == "caption").OrderBy(item => item.RegionId))
                == JsonSerializer.Serialize(final.Items.Where(item => item.Kind == "caption").OrderBy(item => item.RegionId)),
                "Final publication must preserve accepted index caption geometry, font, and text when all translations were already ready.");
            Require(progress.RenderHash == final.RenderHash,
                "Final publication must preserve index pixels when all translations were already ready.");
            var indexCaptions = final.Items.Where(item => item.Kind == "caption").ToArray();
            Require(indexCaptions.Any(item => !item.Bounds.Drawing.IntersectsWith(
                    fixture.Regions.Single(region => region.Id == item.RegionId).Bounds.Drawing)),
                "The index fixture must exercise a local caption displaced outside its original source column.");
            Require(final.Outcomes.All(outcome => outcome.Placement == "local")
                && indexCaptions.All(item => item.FallbackReason is null)
                && final.Items.All(item => item.Kind != "association-badge"),
                "Locally reflowed index captions must not be exported as readable-margin fallbacks.");
            var fresh = Replay(fixture, frame);
            Require(final.Outcomes.All(outcome => outcome.Cover == "specialized-index")
                && final.RenderHash == fresh.RenderHash,
                "Completed progressive index placement must match a fresh final render exactly.");
            captionStyle = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto, "Tahoma",
                CaptionWeight.Normal, "#FF000000", CaptionEffect.None));
            var locked = Publish(allowMissing: true);
            var lockedFinal = Publish(allowMissing: false);
            Require(locked.Items.Where(item => item.Kind == "caption").All(item => item.FontWeight == "Normal" && item.Foreground == "#FF000000")
                && locked.RenderHash == lockedFinal.RenderHash,
                "Specialized fallback must preserve explicit Normal/black/None across progressive/final publication.");
            Console.WriteLine("PASS index-publication: pending ink remains protected; ready progress, final, and fresh captions match exactly.");
        }
        finally { overlay.Close(); }
    }

    private static void VerifySourceInkPreservation(ReplayCase fixture, string? diagnostics)
    {
        var panel = new Drawing.Rectangle(170, 100, 261, 226);
        foreach (int polarity in new[] { 1, 2, 0 })
        {
            var sample = fixture with {
                Id = $"qualified-source-ink-{polarity}", Background = "qualified-ink-control", AutoStyle = true,
                Regions = new[] { new RegionFixture("ink", new Box(210, 145, 140, 110), "検査用文字", "ข้อความ") },
                TextContainers = new[] { new ContainerFixture("ink", Box.From(panel), true) },
                IntendedPassages = Array.Empty<PassageFixture>()
            };
            var pixels = Pixels(BuildFrame(sample));
            Paint(pixels, sample.Width, sample.Height, new Drawing.Rectangle(168, 98, 265, 230),
                (_, _) => ((byte)35, (byte)35, (byte)35));
            Paint(pixels, sample.Width, sample.Height, panel, (_, _) => ((byte)100, (byte)100, (byte)100));
            for (int glyph = 0; glyph < 6; glyph++)
            {
                int x = 222 + glyph % 3 * 42, y = 155 + glyph / 3 * 50;
                byte ink = polarity == 1 || polarity == 2 && glyph % 2 == 1 ? (byte)255 : (byte)0;
                byte halo = (byte)(255 - ink);
                var strokes = new[] { new Drawing.Rectangle(x, y, 8, 32),
                    new Drawing.Rectangle(x + 16, y, 8, 32), new Drawing.Rectangle(x + 8, y + 12, 8, 8) };
                foreach (var stroke in strokes)
                {
                    var outline = stroke; outline.Inflate(1, 1);
                    Paint(pixels, sample.Width, sample.Height, outline, (_, _) => (halo, halo, halo));
                }
                foreach (var stroke in strokes)
                    Paint(pixels, sample.Width, sample.Height, stroke, (_, _) => (ink, ink, ink));
            }
            var frame = BitmapSource.Create(sample.Width, sample.Height, sample.Dpi, sample.Dpi,
                PixelFormats.Bgra32, null, pixels, sample.Width * 4);
            frame.Freeze();
            var result = Replay(sample, frame);
            if (diagnostics is not null) WriteDiagnostics(diagnostics, sample, frame, result, "fixed-text");
            Verify(sample, result);
            var caption = result.Items.Single(item => item.Kind == "caption");
            Require(result.Outcomes.Single().Placement == "local" && caption.FontWeight == "Normal",
                "Ink polarity must retain local ordinary body treatment without inferring emphasis.");

            void CheckPixels(ReplayResult renderedResult)
            {
                var rendered = Pixels(renderedResult.Rendered);
                for (int y = 0; y < sample.Height; y++)
                for (int x = 0; x < sample.Width; x++)
                    if (!panel.Contains(x, y))
                    {
                        int offset = (y * sample.Width + x) * 4;
                        Require(pixels.AsSpan(offset, 4).SequenceEqual(rendered.AsSpan(offset, 4)),
                            "Source-ink treatment must preserve every panel border and exterior artwork pixel.");
                    }
                foreach (var point in new[] { new Drawing.Point(225, 158), new Drawing.Point(221, 158) })
                {
                    int offset = (point.Y * sample.Width + point.X) * 4;
                    Require(rendered[offset] == 100 && rendered[offset + 1] == 100 && rendered[offset + 2] == 100,
                        "Independent interior and halo probes must be covered with the qualified gray paper.");
                }
            }
            CheckPixels(result);
            var custom = Replay(sample, frame, overrideStyle: CaptionStyles.ResolveInstalled(
                new CaptionStyleOptions(CaptionRole.Auto, Weight: CaptionWeight.Bold,
                    Foreground: "FF7F50", Effect: CaptionEffect.None)));
            Verify(sample, custom);
            Require(custom.Items.Single(item => item.Kind == "caption") is { FontWeight: "Bold", Foreground: "#FFFF7F50" },
                "Measured source ink must preserve an explicit Bold/Coral caption override.");
            CheckPixels(custom);
            var locked = Replay(sample, frame, overrideStyle: CaptionStyles.ResolveInstalled(
                new CaptionStyleOptions(CaptionRole.Auto, "Tahoma", CaptionWeight.Normal, "#FF000000", CaptionEffect.None)));
            Require(locked.Items.Single(item => item.Kind == "caption") is { FontWeight: "Normal", Foreground: "#FF000000" },
                "Explicit Normal/black/None must survive source polarity in the ordinary renderer.");
            Require(caption.Foreground == (polarity == 0 ? "#FF000000" : "#FFFFFFFF"),
                $"Qualified source ink polarity {polarity}: expected {(polarity == 0 ? "black" : "white")} caption, got {caption.Foreground}.");
            if (polarity == 0)
            {
                var rendered = Pixels(result.Rendered);
                int dark = 0, light = 0;
                for (int y = caption.Bounds.Y; y < caption.Bounds.Y + caption.Bounds.Height; y++)
                for (int x = caption.Bounds.X; x < caption.Bounds.X + caption.Bounds.Width; x++)
                {
                    int offset = (y * sample.Width + x) * 4;
                    if (pixels[offset] != 100 || pixels[offset + 1] != 100 || pixels[offset + 2] != 100) continue;
                    if (rendered[offset] < 40 && rendered[offset + 1] < 40 && rendered[offset + 2] < 40) dark++;
                    if (rendered[offset] > 150 && rendered[offset + 1] > 150 && rendered[offset + 2] > 150) light++;
                }
                Require(dark > 0 && light > 0, "Measured black captions need visible dark interiors and light outline on gray paper.");

                var plain = Replay(sample, frame, overrideStyle: CaptionStyles.ResolveInstalled(
                    new CaptionStyleOptions(CaptionRole.Auto, Effect: CaptionEffect.None)));
                if (diagnostics is not null)
                    WriteDiagnostics(diagnostics, sample with { Id = sample.Id + "-no-effect" }, frame, plain, "fixed-text");
                Verify(sample, plain);
                CheckPixels(plain);
                var plainCaption = plain.Items.Single(item => item.Kind == "caption");
                Require(plainCaption.Foreground == "#FFFFFFFF",
                    $"No-effect Auto captions must retain legacy white contrast on gray paper, got {plainCaption.Foreground}.");
            }
        }
        Console.WriteLine("PASS source-style renderer: both ink polarities, mixed-polarity fallback, explicit Normal/black/None and protected pixels.");
    }

    private static void RunFixed(string fixturePath, string? diagnostics, bool performance, bool sourceScaleOnly)
    {
        if (!sourceScaleOnly && !performance) VerifyKeptTitle();
        var suite = Read<ReplaySuite>(fixturePath);
        if (!sourceScaleOnly && !performance) VerifySizeContinuity();
        if (!sourceScaleOnly && !performance) VerifyReadingCombinations(diagnostics);
        if (sourceScaleOnly) suite = suite with { Cases = suite.Cases.Where(fixture => fixture.Background == "bubble").ToArray() };
        Require(suite.SchemaVersion == 1 && suite.Cases.Length > 0, "Replay fixture schema is unsupported or empty.");
        foreach (var fixture in suite.Cases)
        {
            BitmapSource frame;
            if (fixture.CapturedView is { } captured)
            {
                using var bitmap = new Drawing.Bitmap(Path.GetFullPath(Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(fixturePath))!, captured)));
                frame = ToBitmapSource(bitmap);
                Require(frame.PixelWidth == fixture.Width && frame.PixelHeight == fixture.Height,
                    $"{fixture.Id}: captured image dimensions must match the fixture.");
            }
            else frame = BuildFrame(fixture);
            int? pendingRegion = fixture.ProgressiveRegion is { } pendingId
                ? Array.FindIndex(fixture.Regions, region => region.Id == pendingId) : null;
            Require(pendingRegion is null || pendingRegion.Value >= 0,
                $"{fixture.Id}: progressive region must identify an existing text region.");
            ReplayResult first;
            _coverOnlyPath = diagnostics is null ? null : Path.Combine(diagnostics, fixture.Id + ".cover-only.png");
            try { first = Replay(fixture, frame, performance); }
            finally { _coverOnlyPath = null; }
            // Compare fresh all-ready placement with completion through the same live renderer instance.
            var second = Replay(fixture, frame, performance: performance && pendingRegion is not null,
                pendingRegionIndex: pendingRegion);
            if (diagnostics is not null && pendingRegion is not null)
                WriteDiagnostics(diagnostics, fixture with { Id = fixture.Id + "-progressive" }, frame, second, "fixed-text");
            Require(JsonSerializer.Serialize(first.Items.OrderBy(item => item.Kind).ThenBy(item => item.RegionId))
                == JsonSerializer.Serialize(second.Items.OrderBy(item => item.Kind).ThenBy(item => item.RegionId)),
                $"{fixture.Id}: repeated geometry, lines, font or color differed.");
            Require(first.RenderHash == second.RenderHash,
                $"{fixture.Id}: repeated renderer pixels differed.");
            if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, first, "fixed-text");
            Verify(fixture, first);
            if (fixture.Background == "colored-ink") VerifySourceInkPreservation(fixture, diagnostics);
            if (fixture.Background == "display-band")
            {
                var assessedRegions = fixture.Regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
                    TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed) {
                    Cover = region.Id == "headline" ? RegionCover.Single(new CoverPart(new(0, 0, region.Bounds.Width, region.Bounds.Height),
                        new(-6, -6, region.Bounds.Width + 12, region.Bounds.Height + 12), new PatchState.Delivered("unavailable"))) : RegionCover.Unassessed
                }).ToArray();
                var assessed = Replay(fixture, frame, observedRegions: assessedRegions, reading: new ReadingSessionOptions(true, true));
                Require(assessed.Outcomes[0] is { CoverKind: "erased", CoverReason: "display" }
                    && assessed.RenderHash == first.RenderHash,
                    "A qualified display-band rebuild must survive the worker's art-patch assessment.");
                // A delivered patch stays usable when protecting a neighbour clips the core.
                using var sourceStream = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame));
                encoder.Save(sourceStream);
                sourceStream.Position = 0;
                using var page = new Drawing.Bitmap(sourceStream);
                using var patch = new Drawing.Bitmap(572, 102);
                using (var graphics = Drawing.Graphics.FromImage(patch)) graphics.Clear(Drawing.Color.FromArgb(10, 200, 30));
                using var patchStream = new MemoryStream();
                patch.Save(patchStream, ImageFormat.Png);
                using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new {
                    x = 214, y = 194, png = Convert.ToBase64String(patchStream.ToArray()) }));
                InpaintedArt.Clear();
                var art = InpaintedArt.Accept(page, new Drawing.Rectangle(214, 194, 572, 102), payload.RootElement);
                Require(art is PatchState.Delivered, "The display patch fixture must be valid.");
                var overlapping = fixture with { LocalHeadings = null, SourceInkPoints = null,
                    Regions = new[] { fixture.Regions[0], fixture.Regions[1] with { Translation = "" },
                        new RegionFixture("protected", new Box(760, 195, 35, 10), "pending", "") } };
                var overlappingRegions = assessedRegions.Select((region, index) => index == 0
                    ? region with { Cover = RegionCover.Single(new CoverPart(new(0, 0, 560, 90),
                        new(-6, -6, 572, 102), art)) } : region).Concat(new[] {
                        new TextRegion("pending", new Drawing.Rectangle(760, 195, 35, 10)) }).ToArray();
                var clipped = Replay(overlapping, frame, allowMissing: true, allowLayoutRejection: true,
                    observedRegions: overlappingRegions, reading: new ReadingSessionOptions(true, true));
                Require(clipped.Outcomes[0] is { CoverKind: "inpainted", CoverComplete: false },
                    "A clipped delivered display patch must remain inpainted and report incomplete coverage.");
                var clippedCover = clipped.Items.Single(item => item.Kind == "cover" && item.RegionId == "headline");
                Require(clippedCover.Bounds == new Box(214, 194, 572, 102),
                    $"Display patch must retain its safe extent; got {clippedCover.Bounds}.");
                int protectedPixel = (202 * fixture.Width + 765) * 4;
                Require(Pixels(frame).AsSpan(protectedPixel, 4).SequenceEqual(Pixels(clipped.Rendered).AsSpan(protectedPixel, 4)),
                    "A protected overlapping source pixel must remain unchanged.");
                int retainedPixel = (220 * fixture.Width + 765) * 4;
                Require(Pixels(clipped.Rendered).AsSpan(retainedPixel, 4).SequenceEqual(new byte[] { 30, 200, 10, 255 }),
                    "The safe patch below a shallow protected corner must remain visible.");
                InpaintedArt.Clear();
                // A neighbouring display's qualified halo extends beyond its OCR rectangle.
                var bandPixels = Pixels(frame);
                var otherBand = new Drawing.Rectangle(786, 195, 120, 20);
                Paint(bandPixels, fixture.Width, fixture.Height, otherBand, (_, _) => ((byte)250, (byte)40, (byte)85));
                for (int x = 790; x < 904; x += 8)
                    Paint(bandPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(x, 200, 3, 10),
                        (_, _) => ((byte)255, (byte)235, (byte)50));
                var qualified = DisplayLettering.TryCreate(bandPixels, fixture.Width, fixture.Height, otherBand, CancellationToken.None);
                Require(qualified is not null && qualified.Cover.FootprintBounds == new Drawing.Rectangle(784, 193, 124, 24),
                    "The neighbouring band has a qualified footprint extending two pixels beyond its OCR bounds.");
                var bandFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, bandPixels, fixture.Width * 4);
                bandFrame.Freeze();
                using var bandStream = new MemoryStream();
                var bandEncoder = new PngBitmapEncoder();
                bandEncoder.Frames.Add(BitmapFrame.Create(bandFrame));
                bandEncoder.Save(bandStream);
                bandStream.Position = 0;
                using var bandPage = new Drawing.Bitmap(bandStream);
                var bandArt = InpaintedArt.Accept(bandPage, new Drawing.Rectangle(214, 194, 572, 102), payload.RootElement);
                Require(bandArt is PatchState.Delivered, "The neighbouring-band patch fixture must be valid.");
                var bands = fixture with { LocalHeadings = null, SourceInkPoints = null,
                    Regions = new[] { fixture.Regions[0], fixture.Regions[1] with { Bounds = new Box(786, 195, 120, 20), Translation = "" } } };
                var bandRegions = new[] { assessedRegions[0] with { Cover = RegionCover.Single(
                    new CoverPart(new(0, 0, 560, 90), new(-6, -6, 572, 102), bandArt)) },
                    assessedRegions[1] with { Bounds = otherBand } };
                var bandResult = Replay(bands, bandFrame, allowMissing: true, allowLayoutRejection: true,
                    observedRegions: bandRegions, reading: new ReadingSessionOptions(true, true));
                var bandCover = bandResult.Items.Single(item => item.Kind == "cover" && item.RegionId == "headline");
                Require(bandCover.Bounds == new Box(214, 194, 572, 102),
                    $"The display patch must retain its safe extent beside a qualified halo; got {bandCover.Bounds}.");
                int protectedHalo = (200 * fixture.Width + 785) * 4;
                Require(bandPixels.AsSpan(protectedHalo, 4).SequenceEqual(Pixels(bandResult.Rendered).AsSpan(protectedHalo, 4)),
                    "A qualified neighbouring display's halo outside its OCR rectangle must remain unchanged.");
                InpaintedArt.Clear();
                int halo = (196 * fixture.Width + 333) * 4;
                Require(Pixels(first.Rendered)[halo + 1] > 220,
                    "Heading cover must remove the old red glyph halo beyond the detection rectangle.");
                var guarded = fixture with { LocalHeadings = null, SourceInkPoints = null,
                    Regions = fixture.Regions.Concat(new[] {
                        new RegionFixture("pending", new Box(224, 205, 3, 12), "pending", "") }).ToArray() };
                var pending = Replay(guarded, frame, allowMissing: true, allowLayoutRejection: true);
                int offset = (205 * fixture.Width + 225) * 4;
                Require(Pixels(frame).AsSpan(offset, 4).SequenceEqual(Pixels(pending.Rendered).AsSpan(offset, 4)),
                    "Heading cover must preserve ink belonging to a pending overlapping region.");
            }
            if (fixture.Background == "small-bubble")
            {
                var ellipsis = fixture with { Regions = new[] {
                    fixture.Regions[0] with { Translation = "…" } } };
                var ellipsisResult = Replay(ellipsis, frame);
                Verify(ellipsis, ellipsisResult);
                var caption = ellipsisResult.Items.Single(item => item.Kind == "caption").Bounds.Drawing;
                var ellipsisPixels = Pixels(ellipsisResult.Rendered);
                var dotWidths = new List<int>();
                int dotWidth = 0;
                for (int x = caption.Left; x < caption.Right; x++)
                {
                    bool ink = false;
                    for (int y = caption.Top; y < caption.Bottom; y++)
                        ink |= ellipsisPixels[(y * fixture.Width + x) * 4] < 128;
                    Require(!ink || x > caption.Left && x < caption.Right - 1,
                        "Ellipsis ink must leave an empty pixel at both horizontal caption edges.");
                    if (ink) dotWidth++;
                    else if (dotWidth > 0) { dotWidths.Add(dotWidth); dotWidth = 0; }
                }
                Require(dotWidths.Count == 3 && dotWidths.Max() - dotWidths.Min() <= 1,
                    "A single ellipsis glyph in a narrow bubble must render three complete dots of matching width.");
                foreach (var sample in new[] {
                    (Translation: "...・・・", Expected: "...・・・"),
                    (Translation: "゠", Expected: "゠"),
                    (Translation: "日本語", Expected: "แปลไม่สำเร็จ"),
                    (Translation: "ไทย日本語", Expected: "ไทย") })
                {
                    var punctuation = fixture with { Regions = new[] {
                        fixture.Regions[0] with { Translation = sample.Translation } } };
                    var punctuationResult = Replay(punctuation, frame);
                    var actual = punctuationResult.Items.Single(item => item.Kind == "caption").Text!
                        .Replace("\r", "").Replace("\n", "");
                    Require(actual == sample.Expected,
                        $"A Thai caption must preserve punctuation without accepting untranslated Japanese: {sample.Translation}");
                }
                var questionWord = fixture with { Id = "thai-question-word", Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(278, 195, 41, 77),
                        Translation = "5...แค่นั้นเหรอ?" } },
                    TextContainers = new[] { new ContainerFixture("short", new Box(250, 150, 100, 167), true) } };
                var questionFrame = BuildFrame(questionWord);
                var questionResult = Replay(questionWord, questionFrame);
                if (diagnostics is not null)
                    WriteDiagnostics(diagnostics, questionWord, questionFrame, questionResult, "fixed-text");
                Verify(questionWord, questionResult);
                var questionCaption = questionResult.Items.Single(item => item.Kind == "caption");
                Require(questionCaption.FontSize >= 20 && questionCaption.Text!.Contains("เหรอ"),
                    "A Thai question must keep เหรอ together without shrinking its 20-DIP caption.");
                var openBubble = fixture with { Background = "open-bubble", Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(275, 120, 21, 86), Translation = "ได้เลย..." } },
                    // Transparent padding may overlap the outline; the pixel checks below protect the actual border.
                    TextContainers = new[] { new ContainerFixture("short", new Box(235, 100, 101, 171), true) } };
                var openPixels = Pixels(BuildFrame(openBubble));
                Paint(openPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(235, 100, 101, 171),
                    (x, y) => {
                        double radius = y < 220 ? Math.Pow((x - 285d) / 45, 2)
                            : Math.Pow((x - 285d) / 45, 2) + Math.Pow((y - 220d) / 45, 2);
                        return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                            : radius >= 0.94 ? ((byte)18, (byte)18, (byte)18)
                            : (openPixels[(y * fixture.Width + x) * 4 + 2],
                                openPixels[(y * fixture.Width + x) * 4 + 1], openPixels[(y * fixture.Width + x) * 4]);
                    });
                Paint(openPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(296, 128, 1, 1),
                    (_, _) => ((byte)80, (byte)80, (byte)80));
                var openFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, openPixels, fixture.Width * 4);
                openFrame.Freeze();
                var openResult = Replay(openBubble, openFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    openBubble with { Id = "open-narrow-bubble" }, openFrame, openResult, "fixed-text");
                Verify(openBubble, openResult);
                var openRendered = Pixels(openResult.Rendered);
                Require(Math.Abs(openRendered[(126 * fixture.Width + 280) * 4] - 248) <= 1,
                    "An open narrow bubble must conceal original lettering while fitting the complete caption locally.");
                for (int y = 100; y < 271; y++)
                for (int x = 235; x < 336; x++)
                    if (!openBubble.Regions[0].Bounds.Drawing.Contains(x, y)
                        && openPixels[(y * fixture.Width + x) * 4] != 248)
                        Require(openPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(openRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Open bubble placement must preserve its curved border and exterior artwork.");

                var curvedOpen = fixture with { Background = "curved-open-bubble", Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(270, 158, 47, 97),
                        Translation = "...เรื่องในอดีตนั่นแหละ ฉันยังคงกังวลอยู่เลย" } },
                    TextContainers = new[] { new ContainerFixture("short", new Box(239, 125, 108, 167), true) } };
                var curvedPixels = Pixels(BuildFrame(curvedOpen));
                Paint(curvedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(235, 120, 116, 180),
                    (x, y) => {
                        double radius = Math.Pow((x - 291d) / 49, 2)
                            + (y < 176 ? Math.Pow((y - 176d) / 49, 2)
                                : y > 234 ? Math.Pow((y - 234d) / 49, 2) : 0);
                        if (y >= 279 && Math.Abs(x - 291) < 14) return ((byte)248, (byte)248, (byte)248);
                        return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                            : radius >= 0.94 ? ((byte)18, (byte)18, (byte)18)
                            : (curvedPixels[(y * fixture.Width + x) * 4 + 2],
                                curvedPixels[(y * fixture.Width + x) * 4 + 1], curvedPixels[(y * fixture.Width + x) * 4]);
                    });
                var curvedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, curvedPixels, fixture.Width * 4);
                curvedFrame.Freeze();
                var curvedResult = Replay(curvedOpen, curvedFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    curvedOpen with { Id = "curved-open-bubble" }, curvedFrame, curvedResult, "fixed-text");
                Verify(curvedOpen, curvedResult);
                var curvedRendered = Pixels(curvedResult.Rendered);
                Require(Math.Abs(curvedRendered[(163 * fixture.Width + 274) * 4] - 248) <= 1,
                    "An open curved bubble must conceal its original ink with the sampled paper fill.");
                for (int y = 120; y < 300; y++)
                for (int x = 235; x < 351; x++)
                    if (!curvedOpen.Regions[0].Bounds.Drawing.Contains(x, y)
                        && curvedPixels[(y * fixture.Width + x) * 4] != 248)
                        Require(curvedPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(curvedRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Complete local lines in an open curved bubble must preserve its border and exterior artwork.");

                // A panel crop ends both flanks together; its white gutter is not extra speech space.
                var croppedBubble = fixture with { Id = "panel-cropped-open-bottom-bubble", Background = "panel-cropped-bubble",
                    Regions = new[] { fixture.Regions[0] with { Bounds = new Box(265, 134, 88, 127),
                        RecognizedText = "今更だけど謝っておきたかったんだ",
                        Translation = "ถึงตอนนี้ก็สายไปแล้ว แต่ฉันอยากจะขอโทษจริงๆ" } },
                    TextContainers = new[] { new ContainerFixture("short", new Box(228, 107, 147, 174), true) },
                    ProtectedArtwork = Array.Empty<ProtectedFixture>() };
                var croppedPixels = Pixels(BuildFrame(croppedBubble));
                Paint(croppedPixels, fixture.Width, fixture.Height,
                    new Drawing.Rectangle(0, 0, fixture.Width, fixture.Height), (x, y) => {
                        if (x < 120 || x >= 375 || y < 107 || y >= 281)
                            return ((byte)255, (byte)255, (byte)255);
                        int left = 228 + (int)Math.Round(21 * Math.Pow((y - 197d) / 90, 2));
                        if (y < 109 || x >= 373 || x >= left && x < left + 2)
                            return ((byte)18, (byte)18, (byte)18);
                        if (x < left) return ((byte)180, (byte)180, (byte)180);
                        byte paperOrInk = croppedPixels[(y * fixture.Width + x) * 4] < 128 ? (byte)18 : (byte)255;
                        return (paperOrInk, paperOrInk, paperOrInk);
                    });
                var croppedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, croppedPixels, fixture.Width * 4);
                croppedFrame.Freeze();
                var croppedResult = Replay(croppedBubble, croppedFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    croppedBubble, croppedFrame, croppedResult, "fixed-text");
                var croppedRendered = Pixels(croppedResult.Rendered);
                for (int y = 107; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (y >= 281 || !croppedBubble.Regions[0].Bounds.Drawing.Contains(x, y)
                        && croppedPixels[(y * fixture.Width + x) * 4] != 255)
                        Require(croppedPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(croppedRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "A panel-cropped bubble must preserve every gutter, outline and exterior artwork pixel.");
                Verify(croppedBubble, croppedResult);
            }
            if (fixture.Background == "bubble")
            {
                if (!sourceScaleOnly) VerifyIndexPublication(diagnostics);
                var sourceScale = fixture with { Id = "auto-source-scale", Background = "private", AutoStyle = true,
                    Width = 900, Height = 600, Dpi = 144,
                    Regions = new[] {
                        new RegionFixture("reaction", new Box(130, 230, 150, 150), "!?", "!?"),
                        new RegionFixture("short", new Box(510, 120, 80, 100), "!?", "!?", "ordinary", 0, 2),
                        new RegionFixture("body", new Box(510, 350, 80, 100), "ordinary", "ข้อความธรรมดา", "ordinary", 1, 2) },
                    TextContainers = new[] {
                        new ContainerFixture("reaction", new Box(70, 170, 260, 260), true),
                        new ContainerFixture("short", new Box(440, 60, 220, 220), true),
                        new ContainerFixture("body", new Box(440, 290, 220, 220), true) },
                    ProtectedArtwork = Array.Empty<ProtectedFixture>(), IntendedPassages = Array.Empty<PassageFixture>() };
                var sourceScalePixels = new byte[sourceScale.Width * sourceScale.Height * 4];
                Paint(sourceScalePixels, sourceScale.Width, sourceScale.Height,
                    new Drawing.Rectangle(0, 0, sourceScale.Width, sourceScale.Height), (x, y) => {
                        double radius = Math.Min(Math.Pow((x - 200d) / 130, 2) + Math.Pow((y - 300d) / 130, 2),
                            Math.Min(Math.Pow((x - 550d) / 110, 2) + Math.Pow((y - 170d) / 110, 2),
                                Math.Pow((x - 550d) / 110, 2) + Math.Pow((y - 400d) / 110, 2)));
                        return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                            : radius >= .94 ? ((byte)18, (byte)18, (byte)18)
                            : ((byte)255, (byte)255, (byte)255);
                    });
                foreach (var region in sourceScale.Regions)
                for (int glyph = 0; glyph < 3; glyph++)
                {
                    int height = region.Id == "reaction" ? 60 : 30;
                    Paint(sourceScalePixels, sourceScale.Width, sourceScale.Height,
                        new Drawing.Rectangle(region.Bounds.X + 5 + glyph * (height / 2), region.Bounds.Y + 20,
                            height / 3, height), (_, _) => ((byte)18, (byte)18, (byte)18));
                }
                var sourceScaleFrame = BitmapSource.Create(sourceScale.Width, sourceScale.Height, sourceScale.Dpi,
                    sourceScale.Dpi, PixelFormats.Bgra32, null, sourceScalePixels, sourceScale.Width * 4);
                sourceScaleFrame.Freeze();
                var sourceScaleResult = Replay(sourceScale, sourceScaleFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, sourceScale, sourceScaleFrame, sourceScaleResult, "fixed-text");
                Verify(sourceScale, sourceScaleResult);
                var scaleCaptions = sourceScaleResult.Items.Where(item => item.Kind == "caption").ToArray();
                var ordinarySize = scaleCaptions.Single(item => item.RegionId == "body").FontSize;
                Require(scaleCaptions.Single(item => item.RegionId == "short").FontSize == ordinarySize
                    && scaleCaptions.Single(item => item.RegionId == "reaction").FontSize >= ordinarySize * 1.5,
                    "Measured large source lettering must retain its scale while identical short ordinary text keeps its passage size.");
                Require(SubtitleLayout.BodySize(new[] { 9.33, 9.33, 12d, 12.67, 22d }) == 12
                    && SubtitleLayout.BodySize(new[] { 9.33, 9.33 }) == 12,
                    "Small reliable source glyphs must set the median before the readable minimum is applied.");
                var customScale = Replay(sourceScale, sourceScaleFrame, overrideStyle: CaptionStyles.ResolveInstalled(
                    new CaptionStyleOptions(CaptionRole.Auto, Weight: CaptionWeight.Bold, Foreground: "FF7F50", Effect: CaptionEffect.None)));
                Require(customScale.Items.Where(item => item.Kind == "caption").All(item => item.FontWeight == "Bold"
                    && item.Foreground == "#FFFF7F50"), "Source scale must preserve explicit caption weight and foreground.");
                var scaleRendered = Pixels(sourceScaleResult.Rendered);
                for (int y = 0; y < sourceScale.Height; y++)
                for (int x = 0; x < sourceScale.Width; x++)
                    if (!sourceScale.Regions.Any(region => region.Bounds.Drawing.Contains(x, y))
                        && sourceScalePixels[(y * sourceScale.Width + x) * 4] != 255)
                        Require(sourceScalePixels.AsSpan((y * sourceScale.Width + x) * 4, 4)
                            .SequenceEqual(scaleRendered.AsSpan((y * sourceScale.Width + x) * 4, 4)),
                            "Source scale must preserve every bubble border and exterior artwork pixel.");
                foreach (var paper in new (int R, int G, int B, bool Enlarge)[] { (255, 255, 255, true),
                    (254, 254, 254, true), (253, 253, 253, false), (254, 254, 253, false) })
                {
                    var croppedScale = sourceScale with { Id = $"auto-source-scale-cropped-{paper.R}-{paper.G}-{paper.B}",
                        Regions = sourceScale.Regions.Select(region => region.Id == "reaction"
                            ? region with { Bounds = new Box(130, 10, 150, 150) } : region).ToArray(),
                        TextContainers = new[] { new ContainerFixture("reaction", new Box(70, 0, 260, 210), true),
                            sourceScale.TextContainers[1], sourceScale.TextContainers[2] } };
                    var croppedScalePixels = (byte[])sourceScalePixels.Clone();
                    // Crop only the upper contour; all three large glyphs and both body controls remain intact.
                    Paint(croppedScalePixels, sourceScale.Width, sourceScale.Height,
                        new Drawing.Rectangle(0, 0, 400, sourceScale.Height), (x, y) => {
                            if (y + 220 >= sourceScale.Height) return ((byte)90, (byte)120, (byte)150);
                            int offset = ((y + 220) * sourceScale.Width + x) * 4;
                            return sourceScalePixels[offset] == 255 && sourceScalePixels[offset + 1] == 255
                                && sourceScalePixels[offset + 2] == 255
                                ? ((byte)paper.R, (byte)paper.G, (byte)paper.B)
                                : (sourceScalePixels[offset + 2], sourceScalePixels[offset + 1], sourceScalePixels[offset]);
                        });
                    var croppedScaleFrame = BitmapSource.Create(croppedScale.Width, croppedScale.Height,
                        croppedScale.Dpi, croppedScale.Dpi, PixelFormats.Bgra32, null, croppedScalePixels, croppedScale.Width * 4);
                    croppedScaleFrame.Freeze();
                    var croppedScaleResult = Replay(croppedScale, croppedScaleFrame);
                    if (diagnostics is not null)
                        WriteDiagnostics(diagnostics, croppedScale, croppedScaleFrame, croppedScaleResult, "fixed-text");
                    Verify(croppedScale, croppedScaleResult);
                    var reaction = croppedScaleResult.Items.Single(item => item.Kind == "caption" && item.RegionId == "reaction");
                    double expectedSize = paper.Enlarge
                        ? scaleCaptions.Single(item => item.RegionId == "reaction").FontSize : ordinarySize;
                    Require(reaction.FontSize == expectedSize
                        && croppedScaleResult.Items.Where(item => item.Kind == "caption" && item.RegionId != "reaction")
                            .All(item => item.FontSize == ordinarySize),
                        $"Intact lettering on white/254 paper must retain its measured size; 253/tinted controls keep the body baseline: {paper}, {reaction.FontSize} DIP.");
                    Require(croppedScaleResult.Outcomes[0].Placement == "local"
                        && croppedScale.Regions[0].Bounds.Drawing.Contains(croppedScaleResult.Items
                            .Single(item => item.Kind == "cover" && item.RegionId == "reaction").Bounds.Drawing),
                        "Size calibration must not expand an open bubble's qualified lettering footprint.");
                    var croppedScaleRendered = Pixels(croppedScaleResult.Rendered);
                    for (int y = 0; y < croppedScale.Height; y++)
                    for (int x = 0; x < croppedScale.Width; x++)
                        if (!croppedScale.Regions.Any(region => region.Bounds.Drawing.Contains(x, y))
                            && croppedScalePixels[(y * croppedScale.Width + x) * 4] != 255)
                            Require(croppedScalePixels.AsSpan((y * croppedScale.Width + x) * 4, 4)
                                .SequenceEqual(croppedScaleRendered.AsSpan((y * croppedScale.Width + x) * 4, 4)),
                                "Cropped source-scale controls must preserve their border, paper and exterior artwork pixels.");
                }
                var roomyRegion = new RegionFixture("roomy", new Box(750, 220, 60, 160), "何が？", "อะไรเหรอ?");
                var roomyScale = sourceScale with { Id = "auto-roomy-tall-balloon",
                    Regions = sourceScale.Regions.Append(roomyRegion).ToArray(),
                    TextContainers = sourceScale.TextContainers.Append(
                        new ContainerFixture("roomy", new Box(690, 80, 180, 440), true)).ToArray() };
                var roomyPixels = (byte[])sourceScalePixels.Clone();
                Paint(roomyPixels, roomyScale.Width, roomyScale.Height, new Drawing.Rectangle(680, 0, 220, 600), (x, y) => {
                    double radius = Math.Pow((x - 780d) / 90, 2) + Math.Pow((y - 300d) / 220, 2);
                    return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                        : radius >= .94 ? ((byte)18, (byte)18, (byte)18)
                        : ((byte)255, (byte)255, (byte)255);
                });
                for (int glyph = 0; glyph < 3; glyph++)
                    Paint(roomyPixels, roomyScale.Width, roomyScale.Height,
                        new Drawing.Rectangle(roomyRegion.Bounds.X + 5 + glyph * 9, roomyRegion.Bounds.Y + 20, 6, 18),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                var roomyFrame = BitmapSource.Create(roomyScale.Width, roomyScale.Height, roomyScale.Dpi,
                    roomyScale.Dpi, PixelFormats.Bgra32, null, roomyPixels, roomyScale.Width * 4);
                roomyFrame.Freeze();
                var roomyResult = Replay(roomyScale, roomyFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, roomyScale, roomyFrame, roomyResult, "fixed-text");
                Verify(roomyScale, roomyResult);
                var roomyCaption = roomyResult.Items.Single(item => item.Kind == "caption" && item.RegionId == "roomy");
                Require(roomyCaption.FontSize == ordinarySize && roomyCaption.FontSize > 12
                    && roomyResult.Items.Where(item => item.Kind == "caption" && item.RegionId != "roomy")
                        .All(item => item.FontSize == scaleCaptions.Single(original => original.RegionId == item.RegionId).FontSize),
                    "Small text in a roomy tall balloon must reach the body size without enlarging ordinary or emphasis lettering.");
                var roomyProgress = Replay(roomyScale, roomyFrame, pendingRegionIndex: 1);
                var beforeRoomyArrival = roomyProgress.PendingItems!.Single(item => item.Kind == "caption" && item.RegionId == "roomy");
                Require(beforeRoomyArrival.FontSize == roomyCaption.FontSize && beforeRoomyArrival.Bounds == roomyCaption.Bounds
                    && beforeRoomyArrival.Text == roomyCaption.Text && roomyProgress.RenderHash == roomyResult.RenderHash,
                    "A grown caption must keep its size and placement when another passage finishes translating.");
                var roomyRendered = Pixels(roomyResult.Rendered);
                for (int y = 0; y < roomyScale.Height; y++)
                for (int x = 0; x < roomyScale.Width; x++)
                    if (!roomyScale.Regions.Any(region => region.Bounds.Drawing.Contains(x, y))
                        && roomyPixels[(y * roomyScale.Width + x) * 4] != 255)
                        Require(roomyPixels.AsSpan((y * roomyScale.Width + x) * 4, 4)
                            .SequenceEqual(roomyRendered.AsSpan((y * roomyScale.Width + x) * 4, 4)),
                            "Growing a roomy balloon caption must preserve its contour and surrounding artwork.");
                var arrivingScale = sourceScale with { Id = "auto-source-baseline-progress" };
                var arrivingPixels = (byte[])sourceScalePixels.Clone();
                Paint(arrivingPixels, sourceScale.Width, sourceScale.Height, sourceScale.Regions[0].Bounds.Drawing,
                    (_, _) => ((byte)255, (byte)255, (byte)255));
                for (int glyph = 0; glyph < 3; glyph++)
                    Paint(arrivingPixels, sourceScale.Width, sourceScale.Height,
                        new Drawing.Rectangle(135 + glyph * 30, 250, 20, 42),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                var arrivingFrame = BitmapSource.Create(sourceScale.Width, sourceScale.Height, sourceScale.Dpi,
                    sourceScale.Dpi, PixelFormats.Bgra32, null, arrivingPixels, sourceScale.Width * 4);
                arrivingFrame.Freeze();
                var arrivingResult = Replay(arrivingScale, arrivingFrame, pendingRegionIndex: 1);
                var beforeArrival = arrivingResult.PendingItems!.Single(item => item.Kind == "caption" && item.RegionId == "reaction");
                var afterArrival = arrivingResult.Items.Single(item => item.Kind == "caption" && item.RegionId == "reaction");
                if (diagnostics is not null) WriteDiagnostics(diagnostics, arrivingScale, arrivingFrame, arrivingResult, "fixed-text");
                Require(beforeArrival.FontSize == afterArrival.FontSize && beforeArrival.Bounds == afterArrival.Bounds
                    && beforeArrival.Text == afterArrival.Text,
                    $"Translation arrival must not resize an already-visible Auto caption: {beforeArrival.FontSize} -> {afterArrival.FontSize} DIP.");
                var arrivingFresh = Replay(arrivingScale, arrivingFrame);
                Require(arrivingResult.RenderHash == arrivingFresh.RenderHash,
                    "Auto completion through the existing renderer must match a fresh complete layout.");
                Verify(arrivingScale, arrivingResult);
                if (sourceScaleOnly) continue;
                var primary = Forms.Screen.PrimaryScreen?.Bounds ?? Drawing.Rectangle.Empty;
                if (primary.Width < 3840 || primary.Height < 2160)
                {
                    Console.WriteLine($"SKIP large and 4K capture controls: need a 3840x2160 primary display, this one is {primary.Width}x{primary.Height}.");
                    continue;
                }
                var largeBubble = fixture with { Id = "large-capture-closed-bubble", Background = "private",
                    Width = 1800, Height = 1200, Dpi = 144,
                    Regions = new[] { fixture.Regions[0] with { Bounds = new Box(875, 355, 150, 622),
                        Translation = "ฉันจะใช้ทุกสิ่งที่สามารถใช้ได้เพื่อช่วยเหลือ ไม่ว่าจะยากแค่ไหนก็ตาม!" } },
                    TextContainers = new[] { new ContainerFixture(fixture.Regions[0].Id, new Box(800, 250, 300, 820), true) },
                    ProtectedArtwork = Array.Empty<ProtectedFixture>() };
                var largePixels = new byte[largeBubble.Width * largeBubble.Height * 4];
                Paint(largePixels, largeBubble.Width, largeBubble.Height,
                    new Drawing.Rectangle(0, 0, largeBubble.Width, largeBubble.Height), (x, y) => {
                        double radius = Math.Pow((x - 950d) / 150, 2) + Math.Pow((y - 660d) / 410, 2);
                        return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                            : radius >= 0.97 ? ((byte)18, (byte)18, (byte)18)
                            : ((byte)248, (byte)248, (byte)248);
                    });
                for (int y = 370; y < 970; y += 50)
                foreach (int x in new[] { 916, 970 })
                    Paint(largePixels, largeBubble.Width, largeBubble.Height, new Drawing.Rectangle(x, y, 4, 13),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(largePixels, largeBubble.Width, largeBubble.Height, new Drawing.Rectangle(948, 286, 4, 13),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var largeFrame = BitmapSource.Create(largeBubble.Width, largeBubble.Height, largeBubble.Dpi, largeBubble.Dpi,
                    PixelFormats.Bgra32, null, largePixels, largeBubble.Width * 4);
                largeFrame.Freeze();
                var largeResult = Replay(largeBubble, largeFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, largeBubble, largeFrame, largeResult, "fixed-text");
                var largeRendered = Pixels(largeResult.Rendered);
                Require(largeRendered[(290 * largeBubble.Width + 949) * 4] == 255,
                    "A large captured view must still cover source lettering throughout its closed bubble.");
                Verify(largeBubble, largeResult);
                // The same closed bubbles across a 4K view need their full interiors regardless of result order.
                var wideBubbles = largeBubble with { Id = "wide-capture-closed-bubbles", Width = 3840, Height = 2160,
                    Regions = Enumerable.Range(0, 6).Select(i => largeBubble.Regions[0] with {
                        Id = i.ToString(), Bounds = new Box(275 + i * 600, 355, 150, 622) }).ToArray(),
                    TextContainers = Enumerable.Range(0, 6).Select(i => new ContainerFixture(i.ToString(),
                        new Box(200 + i * 600, 250, 300, 820), true)).ToArray(),
                    IntendedPassages = Enumerable.Range(0, 6).Select(i => new PassageFixture(i.ToString(),
                        largeBubble.Regions[0].RecognizedText, i.ToString(), "caption-complete")).ToArray(),
                    WhiteSourceCoverPoints = Enumerable.Range(0, 6)
                        .Select(i => new Box(349 + i * 600, 290, 1, 1)).ToArray() };
                var widePixels = new byte[wideBubbles.Width * wideBubbles.Height * 4];
                Paint(widePixels, wideBubbles.Width, wideBubbles.Height,
                    new Drawing.Rectangle(0, 0, wideBubbles.Width, wideBubbles.Height),
                    (_, _) => ((byte)90, (byte)120, (byte)150));
                for (int i = 0; i < 6; i++)
                for (int y = 0; y < largeBubble.Height; y++)
                    largePixels.AsSpan((y * largeBubble.Width + 650) * 4, 600 * 4)
                        .CopyTo(widePixels.AsSpan((y * wideBubbles.Width + 50 + i * 600) * 4));
                var wideBubblesFrame = BitmapSource.Create(wideBubbles.Width, wideBubbles.Height,
                    wideBubbles.Dpi, wideBubbles.Dpi, PixelFormats.Bgra32, null, widePixels, wideBubbles.Width * 4);
                wideBubblesFrame.Freeze();
                var wideBubblesResult = Replay(wideBubbles, wideBubblesFrame);
                Verify(wideBubbles, wideBubblesResult);
                Require(wideBubblesResult.Items.Where(item => item.Kind == "caption").All(item => item.FontSize >= 28),
                    "Every roomy bubble in a large captured view must retain a readable local caption.");
                var wideReversed = wideBubbles with { Regions = wideBubbles.Regions.Reverse().ToArray() };
                var wideReversedResult = Replay(wideReversed, wideBubblesFrame);
                Verify(wideReversed, wideReversedResult);
                Require(wideReversedResult.Items.Where(item => item.Kind == "caption").All(item => item.FontSize >= 28),
                    "Reversing results must retain readable text in every roomy bubble.");
                var wideRendered = Pixels(wideBubblesResult.Rendered);
                var wideReversedPixels = Pixels(wideReversedResult.Rendered);
                for (int y = 0; y < wideBubbles.Height; y++)
                for (int x = 0; x < wideBubbles.Width; x++)
                {
                    int center = 350 + Math.Min(x / 600, 5) * 600;
                    if (Math.Pow((x - center) / 150d, 2) + Math.Pow((y - 660d) / 410, 2) < 0.97) continue;
                    int widePixelOffset = (y * wideBubbles.Width + x) * 4;
                    // Fractional device-to-DIP brush bounds can round an edge channel by one level.
                    for (int channel = 0; channel < 4; channel++)
                    if (Math.Abs(widePixels[widePixelOffset + channel] - wideRendered[widePixelOffset + channel]) > (channel == 3 ? 0 : 1)
                        || Math.Abs(widePixels[widePixelOffset + channel] - wideReversedPixels[widePixelOffset + channel]) > (channel == 3 ? 0 : 1))
                        Require(false,
                        $"Large-view bubble covers must preserve every outline and exterior pixel in either result order at {x},{y}: "
                        + string.Join(",", widePixels.Skip(widePixelOffset).Take(4)) + " -> "
                        + string.Join(",", wideRendered.Skip(widePixelOffset).Take(4)) + " / "
                        + string.Join(",", wideReversedPixels.Skip(widePixelOffset).Take(4)));
                }
                if (diagnostics is not null) WriteDiagnostics(diagnostics, wideBubbles, wideBubblesFrame, wideBubblesResult, "fixed-text");
                for (int y = 0; y < largeBubble.Height; y++)
                for (int x = 0; x < largeBubble.Width; x++)
                    if (Math.Pow((x - 950d) / 150, 2) + Math.Pow((y - 660d) / 410, 2) >= 0.97)
                        Require(largePixels.AsSpan((y * largeBubble.Width + x) * 4, 4)
                            .SequenceEqual(largeRendered.AsSpan((y * largeBubble.Width + x) * 4, 4)),
                            "Bounded bubble search must preserve every outline and exterior artwork pixel.");
                var distantTop = fixture with { Id = "closed-bubble-with-distant-top", Background = "private",
                    Width = 1200, Height = 1000, Dpi = 144,
                    Regions = new[] { fixture.Regions[0] with { Bounds = new Box(550, 620, 100, 150),
                        Translation = "ไม่ว่าคู่ต่อสู้จะยากที่จะเอาชนะแค่ไหนก็ตาม!" } },
                    TextContainers = new[] { new ContainerFixture(fixture.Regions[0].Id, new Box(480, 400, 240, 440), true) },
                    ProtectedArtwork = Array.Empty<ProtectedFixture>(),
                    WhiteSourceCoverPoints = new[] { new Box(552, 750, 1, 1) } };
                var distantPixels = new byte[distantTop.Width * distantTop.Height * 4];
                Paint(distantPixels, distantTop.Width, distantTop.Height,
                    new Drawing.Rectangle(0, 0, distantTop.Width, distantTop.Height), (x, y) => {
                        double radius = Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2);
                        return radius > 1 ? ((byte)90, (byte)120, (byte)150)
                            : radius >= 0.97 ? ((byte)18, (byte)18, (byte)18)
                            : ((byte)255, (byte)255, (byte)255);
                    });
                foreach (int y in new[] { 642, 682, 742 })
                foreach (int x in new[] { 551, 611 })
                {
                    Paint(distantPixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(x, y, 8, 17),
                        (_, _) => ((byte)238, (byte)238, (byte)238));
                    Paint(distantPixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(x + 3, y + 3, 2, 11),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                }
                var distantPending = new Box(580, 460, 40, 40);
                Paint(distantPixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(597, 470, 3, 12),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var distantFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                    PixelFormats.Bgra32, null, distantPixels, distantTop.Width * 4);
                distantFrame.Freeze();
                foreach (byte capShade in new byte[] { 255, 211 })
                foreach (var (detectedWidth, detectedHeight) in new[] { (94, 140), (90, 140), (110, 100) })
                {
                    var insetPixels = (byte[])distantPixels.Clone();
                    for (int y = 400; y < 520; y++)
                    for (int x = 590; x < 720; x++)
                        if (insetPixels[(y * distantTop.Width + x) * 4] == 255)
                            Set(insetPixels, distantTop.Width, x, y, capShade, capShade, capShade);
                    var insetFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                        PixelFormats.Bgra32, null, insetPixels, distantTop.Width * 4);
                    insetFrame.Freeze();
                    var insetDetection = distantTop with { Id = $"roomy-oval-detection-{detectedWidth}x{detectedHeight}-paper-{capShade}",
                        Regions = new[] { distantTop.Regions[0] with { Bounds = new Box(550, 620, detectedWidth, detectedHeight) } },
                        WhiteSourceCoverPoints = new[] { new Box(600, 450, 1, 1), new Box(598, 475, 1, 1),
                            new Box(552, 750, 1, 1) } };
                    var insetResult = Replay(insetDetection, insetFrame);
                    if (diagnostics is not null) WriteDiagnostics(diagnostics,
                        insetDetection, insetFrame, insetResult, "fixed-text");
                    Verify(insetDetection, insetResult);
                    Require(insetResult.Items.Single(item => item.Kind == "caption").FontSize >= 24,
                        "Small detection changes must retain full use of the same roomy oval bubble.");
                    var insetRendered = Pixels(insetResult.Rendered);
                    for (int y = 0; y < distantTop.Height; y++)
                    for (int x = 0; x < distantTop.Width; x++)
                    {
                        if (Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2) < 0.97) continue;
                        int insetPixelOffset = (y * distantTop.Width + x) * 4;
                        for (int channel = 0; channel < 4; channel++)
                            Require(Math.Abs(insetPixels[insetPixelOffset + channel] - insetRendered[insetPixelOffset + channel])
                                <= (channel == 3 ? 0 : 1),
                                "Using an oval bubble's full area must preserve its outline and exterior pixels.");
                    }
                }
                var distantWithPending = distantTop with { Regions = distantTop.Regions.Concat(new[] {
                    new RegionFixture("pending", distantPending, "pending", "") }).ToArray() };
                var distantResult = Replay(distantWithPending, distantFrame, allowMissing: true);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, distantWithPending,
                    distantFrame, distantResult, "fixed-text");
                var distantRendered = Pixels(distantResult.Rendered);
                Verify(distantTop, distantResult);
                Require(distantResult.Items.Single(item => item.Kind == "caption").FontSize >= 24,
                    "Using the full closed bubble must retain a readable complete local caption.");
                for (int y = 0; y < distantTop.Height; y++)
                for (int x = 0; x < distantTop.Width; x++)
                    if (distantPending.Drawing.Contains(x, y)
                        || Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2) >= 0.97)
                        Require(distantPixels.AsSpan((y * distantTop.Width + x) * 4, 4)
                            .SequenceEqual(distantRendered.AsSpan((y * distantTop.Width + x) * 4, 4)),
                            "Recovering a distant bubble boundary must preserve pending text, its outline and exterior artwork.");
                var fringePixels = (byte[])distantPixels.Clone();
                Paint(fringePixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(647, 699, 3, 1),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(fringePixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(650, 699, 3, 1),
                    (_, _) => ((byte)209, (byte)209, (byte)209));
                var fringeFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                    PixelFormats.Bgra32, null, fringePixels, distantTop.Width * 4);
                fringeFrame.Freeze();
                foreach (int sourceLeft in new[] { 551, 550, 549 })
                {
                    var fringeDialogue = distantTop.Regions[0] with { Bounds = new Box(sourceLeft, 620, 100, 150) };
                    var fringeFixture = distantWithPending with { Id = $"distant-bubble-source-fringe-{sourceLeft}",
                        Regions = new[] { fringeDialogue, distantWithPending.Regions[1] },
                        WhiteSourceCoverPoints = new[] { new Box(552, 750, 1, 1), new Box(651, 699, 1, 1) } };
                    var fringeResult = Replay(fringeFixture, fringeFrame, allowMissing: true);
                    Verify(distantTop with { Regions = new[] { fringeDialogue } }, fringeResult);
                    if (diagnostics is not null) WriteDiagnostics(diagnostics, fringeFixture,
                        fringeFrame, fringeResult, "fixed-text");
                    Require(fringeResult.Items.Single(item => item.Kind == "caption").FontSize >= 24,
                        "Small detection shifts beside antialiased source ink must retain complete local bubble text.");
                    var fringeRendered = Pixels(fringeResult.Rendered);
                    for (int y = 0; y < distantTop.Height; y++)
                    for (int x = 0; x < distantTop.Width; x++)
                        if (distantPending.Drawing.Contains(x, y)
                            || Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2) >= 0.97)
                            Require(fringePixels.AsSpan((y * distantTop.Width + x) * 4, 4)
                                .SequenceEqual(fringeRendered.AsSpan((y * distantTop.Width + x) * 4, 4)),
                                "Ignoring a source-letter fringe in paper sampling must preserve pending text, the outline and exterior artwork.");
                }
                var distantOpenPixels = (byte[])distantPixels.Clone();
                Paint(distantOpenPixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(596, 0, 8, 420),
                    (_, _) => ((byte)255, (byte)255, (byte)255));
                var distantOpenFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                    PixelFormats.Bgra32, null, distantOpenPixels, distantTop.Width * 4);
                distantOpenFrame.Freeze();
                var distantOpenFixture = distantWithPending with { Id = "distant-open-bubble", WhiteSourceCoverPoints = null };
                var distantOpenResult = Replay(distantOpenFixture, distantOpenFrame, allowMissing: true);
                Verify(distantTop with { WhiteSourceCoverPoints = null }, distantOpenResult);
                var distantOpenRendered = Pixels(distantOpenResult.Rendered);
                // Whether this corridor counts as a closed bubble is asserted where it is decided (ColorStyleCheck --check-halos,
                // CheckOpenPaperHalo: same geometry, no container, open-paper evidence). The owned glyph fringe at (552,750) is
                // now cleaned on open paper as well, so its grey level no longer tells the two apart; the checks below still
                // hold pending text, the outline and exterior artwork byte-identical.
                for (int y = 0; y < distantTop.Height; y++)
                for (int x = 0; x < distantTop.Width; x++)
                    if (distantPending.Drawing.Contains(x, y)
                        || Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2) >= 0.97)
                        Require(distantOpenPixels.AsSpan((y * distantTop.Width + x) * 4, 4)
                            .SequenceEqual(distantOpenRendered.AsSpan((y * distantTop.Width + x) * 4, 4)),
                            "An open paper corridor must preserve pending text and all remaining outline and exterior pixels.");
                var dottedPixels = (byte[])distantPixels.Clone();
                for (int y = 430; y < 820; y += 10)
                for (int x = 485; x < 716; x += 15)
                    Paint(dottedPixels, distantTop.Width, distantTop.Height, new Drawing.Rectangle(x, y, 6, 3),
                        (px, py) => Math.Pow((px - 600d) / 120, 2) + Math.Pow((py - 620d) / 220, 2) < 0.90
                            ? ((byte)205, (byte)205, (byte)205)
                            : (dottedPixels[(py * distantTop.Width + px) * 4 + 2],
                                dottedPixels[(py * distantTop.Width + px) * 4 + 1], dottedPixels[(py * distantTop.Width + px) * 4]));
                var dottedFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                    PixelFormats.Bgra32, null, dottedPixels, distantTop.Width * 4);
                dottedFrame.Freeze();
                var dottedFixture = distantWithPending with { Id = "text-on-halftone-paper", WhiteSourceCoverPoints = null };
                var dottedResult = Replay(dottedFixture, dottedFrame, allowMissing: true, allowLayoutRejection: true);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, dottedFixture,
                    dottedFrame, dottedResult, "fixed-text");
                var dottedRendered = Pixels(dottedResult.Rendered);
                Require(dottedRendered[(611 * distantTop.Width + 532) * 4] == 205,
                    "Extending a search around text must not erase halftone dots outside its source region.");
                for (int y = 0; y < distantTop.Height; y++)
                for (int x = 0; x < distantTop.Width; x++)
                    if (distantPending.Drawing.Contains(x, y)
                        || Math.Pow((x - 600d) / 120, 2) + Math.Pow((y - 620d) / 220, 2) >= 0.97)
                        Require(dottedPixels.AsSpan((y * distantTop.Width + x) * 4, 4)
                            .SequenceEqual(dottedRendered.AsSpan((y * distantTop.Width + x) * 4, 4)),
                            "Textured paper reconstruction must preserve pending text and exterior artwork.");
                var roundDottedPixels = (byte[])distantPixels.Clone();
                foreach (int dotX in new[] { 520, 550, 640, 670 })
                    Paint(roundDottedPixels, distantTop.Width, distantTop.Height,
                        new Drawing.Rectangle(dotX, 540, 10, 10), (x, y) =>
                            Math.Pow(x - dotX - 4.5, 2) + Math.Pow(y - 544.5, 2) <= 25
                                ? ((byte)195, (byte)195, (byte)195)
                                : ((byte)255, (byte)255, (byte)255));
                var roundDottedFrame = BitmapSource.Create(distantTop.Width, distantTop.Height,
                    distantTop.Dpi, distantTop.Dpi, PixelFormats.Bgra32, null,
                    roundDottedPixels, distantTop.Width * 4);
                roundDottedFrame.Freeze();
                var roundDottedFixture = distantWithPending with {
                    Id = "round-halftone-art-outside-text", WhiteSourceCoverPoints = null };
                var roundDottedResult = Replay(roundDottedFixture, roundDottedFrame,
                    allowMissing: true, allowLayoutRejection: true);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    roundDottedFixture, roundDottedFrame, roundDottedResult, "fixed-text");
                var roundDottedRendered = Pixels(roundDottedResult.Rendered);
                foreach (int dotX in new[] { 520, 550, 640, 670 })
                    Require(roundDottedRendered[(544 * distantTop.Width + dotX + 4) * 4] == 195,
                        "A closed area around text must preserve repeated round halftone artwork outside the lettering.");
                var diagramPixels = (byte[])distantPixels.Clone();
                var diagramPath = new[] { new Drawing.Point(525, 519), new Drawing.Point(556, 510),
                    new Drawing.Point(564, 542), new Drawing.Point(590, 546), new Drawing.Point(585, 585),
                    new Drawing.Point(567, 605), new Drawing.Point(554, 582), new Drawing.Point(532, 594),
                    new Drawing.Point(520, 560), new Drawing.Point(525, 519) };
                var diagramInk = new HashSet<Drawing.Point>();
                for (int segment = 1; segment < diagramPath.Length; segment++)
                {
                    var start = diagramPath[segment - 1];
                    var end = diagramPath[segment];
                    int steps = Math.Max(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
                    for (int step = 0; step <= steps; step++)
                    {
                        int x = (int)Math.Round(start.X + (end.X - start.X) * step / (double)steps);
                        int y = (int)Math.Round(start.Y + (end.Y - start.Y) * step / (double)steps);
                        Set(diagramPixels, distantTop.Width, x, y, 18, 18, 18);
                        diagramInk.Add(new Drawing.Point(x, y));
                    }
                }
                var diagramFrame = BitmapSource.Create(distantTop.Width, distantTop.Height, distantTop.Dpi, distantTop.Dpi,
                    PixelFormats.Bgra32, null, diagramPixels, distantTop.Width * 4);
                diagramFrame.Freeze();
                var diagramFixture = distantWithPending with { Id = "diagram-beside-distant-text",
                    WhiteSourceCoverPoints = new[] { new Box(554, 648, 1, 1) } };
                var diagramResult = Replay(diagramFixture, diagramFrame, allowMissing: true);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, diagramFixture,
                    diagramFrame, diagramResult, "fixed-text");
                Verify(distantTop with { WhiteSourceCoverPoints = null }, diagramResult);
                var diagramRendered = Pixels(diagramResult.Rendered);
                foreach (var point in diagramInk)
                    Require(diagramPixels.AsSpan((point.Y * distantTop.Width + point.X) * 4, 4)
                        .SequenceEqual(diagramRendered.AsSpan((point.Y * distantTop.Width + point.X) * 4, 4)),
                        "Recovering a closed background around text must preserve disconnected diagram strokes outside the text regions.");
                for (int y = distantPending.Y; y < distantPending.Y + distantPending.Height; y++)
                for (int x = distantPending.X; x < distantPending.X + distantPending.Width; x++)
                    Require(diagramPixels.AsSpan((y * distantTop.Width + x) * 4, 4)
                        .SequenceEqual(diagramRendered.AsSpan((y * distantTop.Width + x) * 4, 4)),
                        "Protecting a neighboring diagram must also leave pending text untouched.");
                Require(first.Items.Single(item => item.Kind == "caption").FontSize >= 28,
                    "A roomy bubble must use a larger readable caption instead of the fixed 24-DIP ceiling.");
                var cornerNeighbor = fixture with { Regions = fixture.Regions.Concat(new[] {
                    new RegionFixture("neighbor", new Box(225, 110, 12, 15), "pending", "") }).ToArray() };
                Verify(fixture, Replay(cornerNeighbor, frame, allowMissing: true));
                var pendingNeighbor = new Box(245, 270, 110, 18);
                var neighborPixels = Pixels(frame);
                foreach (int x in new[] { 280, 288 })
                    Paint(neighborPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(x, 278, 3, 3),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                var neighborFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, neighborPixels, fixture.Width * 4);
                neighborFrame.Freeze();
                var neighborDialogue = fixture with { Background = "neighbor-bubble", Regions = new[] {
                    fixture.Regions[0] with { Translation = "ฉันจะใช้ทุกสิ่งที่สามารถใช้ได้เพื่อช่วยเหลือ!" } } };
                var neighborFixture = neighborDialogue with { Regions = neighborDialogue.Regions.Concat(new[] {
                    new RegionFixture("pending", pendingNeighbor, "…", "") }).ToArray() };
                var neighborResult = Replay(neighborFixture, neighborFrame, allowMissing: true);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    neighborFixture with { Id = "bubble-beside-pending-text" }, neighborFrame, neighborResult, "fixed-text");
                Verify(neighborDialogue, neighborResult);
                var neighborRendered = Pixels(neighborResult.Rendered);
                Require(neighborRendered[(125 * fixture.Width + 292) * 4] == 255,
                    "A neighboring pending passage must not prevent full bubble coverage of original lettering.");
                for (int y = 105; y < 300; y++)
                for (int x = 220; x < 375; x++)
                    if (pendingNeighbor.Drawing.Contains(x, y)
                        || Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        Require(neighborPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(neighborRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Fitting beside pending text must preserve that entire region and the bubble outline and exterior.");
                var headingBase = fixture with { Width = 1000 };
                var headingPixels = Pixels(BuildFrame(headingBase));
                // Like the live reader, retain a gray gutter for the conservative pending-state fallback.
                Paint(headingPixels, headingBase.Width, headingBase.Height, new Drawing.Rectangle(600, 0, 400, headingBase.Height),
                    (_, _) => ((byte)120, (byte)120, (byte)120));
                Paint(headingPixels, headingBase.Width, headingBase.Height, new Drawing.Rectangle(291, 272, 4, 12),
                    (_, _) => ((byte)248, (byte)248, (byte)248));
                Paint(headingPixels, headingBase.Width, headingBase.Height, new Drawing.Rectangle(292, 272, 3, 3),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                // The real band is below the closed balloon; only its detection's empty top overlaps punctuation.
                Paint(headingPixels, headingBase.Width, headingBase.Height, new Drawing.Rectangle(200, 305, 240, 37),
                    (_, _) => ((byte)250, (byte)40, (byte)85));
                for (int x = 204; x < 437; x += 8)
                    Paint(headingPixels, headingBase.Width, headingBase.Height, new Drawing.Rectangle(x, 308, 3, 28),
                        (_, _) => ((byte)255, (byte)235, (byte)50));
                var headingArtwork = new Drawing.Rectangle(418, 270, 6, 5);
                Paint(headingPixels, headingBase.Width, headingBase.Height, headingArtwork,
                    (_, _) => ((byte)30, (byte)90, (byte)150));
                var headingFrame = BitmapSource.Create(headingBase.Width, headingBase.Height, headingBase.Dpi, headingBase.Dpi,
                    PixelFormats.Bgra32, null, headingPixels, headingBase.Width * 4);
                headingFrame.Freeze();
                var headingFixture = headingBase with { Id = "bubble-beside-ready-heading", Background = "bubble-heading",
                    AutoStyle = true, ProgressiveRegion = "headline",
                    Regions = new[] { fixture.Regions[0] with { Bounds = new Box(260, 155, 72, 120) },
                        new RegionFixture("headline", new Box(200, 272, 240, 80), "見出し", "อ่าน") },
                    WhiteSourceCoverPoints = new[] { new Box(293, 273, 1, 1) } };
                var headingResult = Replay(headingFixture, headingFrame);
                Verify(headingFixture, headingResult);
                var unqualifiedHeading = Replay(headingFixture with { AutoStyle = false, WhiteSourceCoverPoints = null }, headingFrame);
                int protectedSourceInk = (125 * headingBase.Width + 292) * 4;
                Require(headingPixels.AsSpan(protectedSourceInk, 4)
                    .SequenceEqual(Pixels(unqualifiedHeading.Rendered).AsSpan(protectedSourceInk, 4)),
                    "An unqualified overlapping passage must not unlock an expanded bubble cover.");
                // Replay checks every pending raw-source pixel before completing on the same overlay instance.
                var headingProgressive = Replay(headingFixture, headingFrame, pendingRegionIndex: 1);
                Verify(headingFixture, headingProgressive);
                Require(headingResult.RenderHash == headingProgressive.RenderHash
                    && JsonSerializer.Serialize(headingResult.Items.OrderBy(item => item.Kind).ThenBy(item => item.RegionId))
                        == JsonSerializer.Serialize(headingProgressive.Items.OrderBy(item => item.Kind).ThenBy(item => item.RegionId)),
                    "A newly ready heading must reveal the complete bubble cover and match a fresh complete caption layer.");
                var headingRendered = Pixels(headingResult.Rendered);
                foreach (var preserved in new[] { headingArtwork, new Drawing.Rectangle(291, 105, 6, 3) })
                for (int y = preserved.Top; y < preserved.Bottom; y++)
                for (int x = preserved.Left; x < preserved.Right; x++)
                    Require(headingPixels.AsSpan((y * headingBase.Width + x) * 4, 4)
                        .SequenceEqual(headingRendered.AsSpan((y * headingBase.Width + x) * 4, 4)),
                        $"Precise heading ownership must preserve unrelated artwork and the separate bubble outline at {x},{y}.");
                if (diagnostics is not null)
                {
                    WriteDiagnostics(diagnostics, headingFixture, headingFrame, headingResult, "fixed-text");
                    WriteDiagnostics(diagnostics, headingFixture with { Id = headingFixture.Id + "-progressive" },
                        headingFrame, headingProgressive, "fixed-text");
                }
                var roundedDetection = fixture with { Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(235, 145, 120, 120) } } };
                Verify(roundedDetection, Replay(roundedDetection, frame));
                var punctuationPixels = Pixels(frame);
                Paint(punctuationPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(272, 155, 5, 4),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var punctuationFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, punctuationPixels, fixture.Width * 4);
                punctuationFrame.Freeze();
                var punctuationResult = Replay(fixture, punctuationFrame);
                Verify(fixture, punctuationResult);
                Require(punctuationResult.Items.Single(item => item.Kind == "caption").FontSize >= 28
                    && Pixels(punctuationResult.Rendered)[(156 * fixture.Width + 273) * 4] == 255,
                    "A punctuation-sized compact mark inside detected text must be covered and retain roomy bubble layout.");
                var shortUtterance = fixture with { Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(287, 165, 24, 74) } },
                    TextContainers = new[] { new ContainerFixture("dialogue", new Box(236, 118, 126, 172), true) } };
                var texturedPixels = Pixels(BuildFrame(shortUtterance));
                Paint(texturedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(256, 240, 84, 25),
                    (x, y) => Math.Pow((x - 256) % 10 - 2.5, 2) + Math.Pow((y - 240) % 10 - 2.5, 2) <= 9
                        ? ((byte)225, (byte)225, (byte)225)
                        : (texturedPixels[(y * fixture.Width + x) * 4 + 2],
                            texturedPixels[(y * fixture.Width + x) * 4 + 1], texturedPixels[(y * fixture.Width + x) * 4]));
                var texturedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, texturedPixels, fixture.Width * 4);
                texturedFrame.Freeze();
                var shortUtteranceResult = Replay(shortUtterance, texturedFrame);
                Verify(shortUtterance, shortUtteranceResult);
                var shortRendered = Pixels(shortUtteranceResult.Rendered);
                Require(Math.Abs(shortRendered[(261 * fixture.Width + 337) * 4] - 255) <= 1,
                    "A short utterance must use its full closed bubble with solid white paper over faint neutral texture.");
                for (int y = 118; y < 290; y++)
                for (int x = 236; x < 362; x++)
                    if (Math.Pow((x - 299d) / 63, 2) + Math.Pow((y - 204d) / 86, 2) >= 0.94)
                        Require(texturedPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(shortRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Filling a roomy bubble around short text must preserve its outline and exterior artwork.");
                var grayCapPixels = Pixels(frame);
                for (int y = 105; y < 300; y++)
                for (int x = 220; x < 375; x++)
                {
                    double radius = Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2);
                    if (radius >= 0.90 && radius < 0.94)
                        Set(grayCapPixels, fixture.Width, x, y, 151, 151, 151);
                    else if (radius >= 0.94 && radius <= 1 && x >= 320 && x < 324 && y < 140)
                        Set(grayCapPixels, fixture.Width, x, y, 130, 130, 130);
                    else if (radius < 0.90 && y < 153 && grayCapPixels[(y * fixture.Width + x) * 4] == 248)
                        Set(grayCapPixels, fixture.Width, x, y, 211, 211, 211);
                }
                Paint(grayCapPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(375, 120, 40, 28),
                    (x, y) => {
                        double radius = Math.Pow((x - 395d) / 20, 2) + Math.Pow((y - 134d) / 14, 2);
                        return radius < 0.78 ? ((byte)211, (byte)211, (byte)211)
                            : radius <= 1 ? ((byte)18, (byte)18, (byte)18)
                            : ((byte)248, (byte)248, (byte)248);
                    });
                var grayCapPending = new Box(270, 269, 55, 19);
                Paint(grayCapPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(278, 274, 3, 10),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var grayCapFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, grayCapPixels, fixture.Width * 4);
                grayCapFrame.Freeze();
                var grayCapFixture = fixture with { Id = "gray-cap-above-detected-text", Background = "gray-cap",
                    Regions = fixture.Regions.Concat(new[] {
                        new RegionFixture("pending", grayCapPending, "pending", "") }).ToArray(),
                    WhiteSourceCoverPoints = new[] { new Box(297, 118, 1, 1), new Box(280, 140, 1, 1),
                        new Box(315, 135, 1, 1), new Box(293, 128, 1, 1), new Box(265, 165, 1, 1) } };
                var grayCapResult = Replay(grayCapFixture, grayCapFrame, allowMissing: true);
                Verify(fixture with { Background = "gray-cap" }, grayCapResult);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, grayCapFixture,
                    grayCapFrame, grayCapResult, "fixed-text");
                Require(grayCapResult.Items.Single(item => item.Kind == "caption").FontSize >= 28,
                    "A gray cap above detected lettering must use coherent white bubble paper and readable complete local text: "
                    + string.Join(", ", grayCapResult.Items.Where(item => item.Kind == "caption").Select(item => $"{item.FontSize} {item.Bounds.Drawing}")));
                var grayCapRendered = Pixels(grayCapResult.Rendered);
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (grayCapPending.Drawing.Contains(x, y)
                        || Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.90)
                        Require(grayCapPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(grayCapRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Recovering a gray cap must preserve every outline and antialias fringe pixel, exterior art pocket and pending passage.");
                var highlightedPixels = Pixels(frame);
                for (int y = 105; y < 300; y++)
                for (int x = 220; x < 375; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                        && highlightedPixels[(y * fixture.Width + x) * 4] == 248)
                    {
                        bool highlight = y >= 175 && y < 189;
                        Set(highlightedPixels, fixture.Width, x, y, highlight ? (byte)253 : (byte)238,
                            highlight ? (byte)252 : (byte)237, highlight ? (byte)255 : (byte)242);
                    }
                Paint(highlightedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 195, 32, 12),
                    (x, y) => Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                        ? ((byte)255, (byte)255, (byte)255)
                        : (highlightedPixels[(y * fixture.Width + x) * 4 + 2],
                            highlightedPixels[(y * fixture.Width + x) * 4 + 1], highlightedPixels[(y * fixture.Width + x) * 4]));
                var highlightedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, highlightedPixels, fixture.Width * 4);
                highlightedFrame.Freeze();
                var highlightedFixture = fixture with { Background = "highlighted-bubble" };
                var highlightedResult = Replay(highlightedFixture, highlightedFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    highlightedFixture with { Id = "highlighted-bubble" }, highlightedFrame, highlightedResult, "fixed-text");
                Verify(highlightedFixture, highlightedResult);
                var highlightedRendered = Pixels(highlightedResult.Rendered);
                foreach (var point in new[] { new Drawing.Point(244, 200), new Drawing.Point(244, 210),
                    new Drawing.Point(293, 128) })
                {
                    int pixel = (point.Y * fixture.Width + point.X) * 4;
                    Require(highlightedRendered[pixel] == 255 && highlightedRendered[pixel + 1] == 255
                        && highlightedRendered[pixel + 2] == 255,
                        "Neutral near-white bubble paper must use a coherent white cover across highlights, adjacent fill and original lettering.");
                }
                foreach (var point in new[] { new Drawing.Point(293, 128), new Drawing.Point(293, 277) })
                {
                    int pixel = (point.Y * fixture.Width + point.X) * 4;
                    Require(highlightedRendered[pixel] == 255 && highlightedRendered[pixel + 1] == 255
                        && highlightedRendered[pixel + 2] == 255,
                        "A pale bubble highlight must not split source coverage or leave original lettering visible.");
                }
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        Require(highlightedPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(highlightedRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Crossing an interior highlight must preserve the closed bubble outline and exterior artwork.");
                var variablePaperPixels = Pixels(frame);
                for (int y = 174; y < 186; y++)
                for (int x = 220; x < 320; x++)
                {
                    double radius = Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2);
                    if (radius < 0.94 && variablePaperPixels[(y * fixture.Width + x) * 4] == 248)
                        Set(variablePaperPixels, fixture.Width, x, y, 232, 232, 232);
                    else if (radius >= 0.94 && radius <= 1)
                        Set(variablePaperPixels, fixture.Width, x, y, 218, 218, 218);
                }
                var variablePaperFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, variablePaperPixels, fixture.Width * 4);
                variablePaperFrame.Freeze();
                var variablePaperFixture = fixture with { Id = "variable-white-paper", Background = "variable-white-paper",
                    WhiteSourceCoverPoints = new[] { new Box(250, 178, 1, 1), new Box(261, 178, 1, 1),
                        new Box(265, 178, 1, 1), new Box(293, 128, 1, 1) } };
                var variablePaperResult = Replay(variablePaperFixture, variablePaperFrame);
                Verify(variablePaperFixture, variablePaperResult);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, variablePaperFixture,
                    variablePaperFrame, variablePaperResult, "fixed-text");
                Require(variablePaperResult.Items.Single(item => item.Kind == "caption").FontSize >= 28,
                    "A sampled gray patch inside white bubble paper must retain complete, readable local text.");
                var variablePaperRendered = Pixels(variablePaperResult.Rendered);
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        Require(variablePaperPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(variablePaperRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Covering translucent gray paper must preserve its faint outline and every exterior pixel.");
                var exposedInkPixels = Pixels(frame);
                for (int y = 105; y < 300; y++)
                for (int x = 220; x < 375; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                        && exposedInkPixels[(y * fixture.Width + x) * 4] == 248)
                        Set(exposedInkPixels, fixture.Width, x, y, 238, 237, 242);
                Paint(exposedInkPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 184, 106, 10),
                    (x, y) => Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                        && exposedInkPixels[(y * fixture.Width + x) * 4] != 18
                        ? ((byte)255, (byte)255, (byte)255)
                        : (exposedInkPixels[(y * fixture.Width + x) * 4 + 2],
                            exposedInkPixels[(y * fixture.Width + x) * 4 + 1], exposedInkPixels[(y * fixture.Width + x) * 4]));
                Set(exposedInkPixels, fixture.Width, 269, 187, 227, 221, 213);
                Set(exposedInkPixels, fixture.Width, 277, 190, 219, 236, 232);
                var exposedInkFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, exposedInkPixels, fixture.Width * 4);
                exposedInkFrame.Freeze();
                var exposedInkFixture = fixture with { Background = "source-ink-beside-highlight",
                    WhiteSourceCoverPoints = new[] { new Box(265, 165, 1, 1), new Box(297, 221, 1, 1),
                        new Box(269, 187, 1, 1), new Box(277, 190, 1, 1) } };
                var exposedInkResult = Replay(exposedInkFixture, exposedInkFrame);
                Verify(exposedInkFixture, exposedInkResult);
                var exposedInkRendered = Pixels(exposedInkResult.Rendered);
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        Require(exposedInkPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(exposedInkRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Covering lettering beside a pale highlight must preserve the outline and exterior artwork.");
                var balancedSourcePixels = Pixels(frame);
                Paint(balancedSourcePixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 105, 155, 195),
                    (x, y) => x < 222 || x >= 373 || y < 107 || y >= 298
                        ? ((byte)18, (byte)18, (byte)18) : ((byte)238, (byte)237, (byte)242));
                for (int x = 264; x < 329; x += 8)
                    Paint(balancedSourcePixels, fixture.Width, fixture.Height, new Drawing.Rectangle(x, 160, 3, 82),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(balancedSourcePixels, fixture.Width, fixture.Height, new Drawing.Rectangle(222, 184, 104, 10),
                    (x, y) => balancedSourcePixels[(y * fixture.Width + x) * 4] == 18
                        ? ((byte)18, (byte)18, (byte)18) : ((byte)255, (byte)255, (byte)255));
                var balancedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, balancedSourcePixels, fixture.Width * 4);
                balancedFrame.Freeze();
                var balancedFixture = fixture with { Background = "centered-pale-bubble" };
                var balancedResult = Replay(balancedFixture, balancedFrame);
                Verify(balancedFixture, balancedResult);
                if (diagnostics is not null) WriteDiagnostics(diagnostics,
                    balancedFixture with { Id = "centered-pale-bubble" }, balancedFrame, balancedResult, "fixed-text");
                var balancedCaption = balancedResult.Items.Single(item => item.Kind == "caption");
                Require(balancedCaption.FontSize >= 43,
                    "A complete centered caption must retain a readable font in the available bubble area.");
                var balancedPixels = Pixels(balancedResult.Rendered);
                for (int line = 0; line < balancedCaption.Lines.Length; line++)
                {
                    int firstRow = balancedCaption.Bounds.Y + balancedCaption.Bounds.Height * line / balancedCaption.Lines.Length;
                    int lastRow = balancedCaption.Bounds.Y + balancedCaption.Bounds.Height * (line + 1) / balancedCaption.Lines.Length;
                    int leftInk = fixture.Width, rightInk = -1;
                    for (int y = firstRow; y < lastRow; y++)
                    for (int x = balancedCaption.Bounds.X; x < balancedCaption.Bounds.X + balancedCaption.Bounds.Width; x++)
                    {
                        int balancedPixel = (y * fixture.Width + x) * 4;
                        if (balancedSourcePixels[balancedPixel] < 180 || balancedPixels[balancedPixel] >= 128) continue;
                        leftInk = Math.Min(leftInk, x); rightInk = Math.Max(rightInk, x);
                    }
                    Require(rightInk >= leftInk && Math.Abs((leftInk + rightInk) / 2d - 297.5) <= 6,
                        "Complete caption lines must share the bubble center when its pale interior admits a centered arrangement.");
                }
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (!new Drawing.Rectangle(222, 107, 151, 191).Contains(x, y))
                        Require(balancedSourcePixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(balancedPixels.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "A centered paragraph must preserve the bubble outline and exterior artwork.");
                var notchPixels = (byte[])exposedInkPixels.Clone();
                for (int y = 105; y <= 210; y++)
                for (int x = 248; x <= 330; x++)
                {
                    double t = Math.Clamp(((x - 260d) * 55 + (y - 105d) * 100) / 13025, 0, 1);
                    double distance = Math.Sqrt(Math.Pow(x - (260 + t * 55), 2) + Math.Pow(y - (105 + t * 100), 2));
                    if (distance < 7) Set(notchPixels, fixture.Width, x, y,
                        distance < 4 ? (byte)255 : (byte)218,
                        distance < 4 ? (byte)255 : (byte)218,
                        distance < 4 ? (byte)255 : (byte)218);
                }
                var notchFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, notchPixels, fixture.Width * 4);
                notchFrame.Freeze();
                var notchFixture = fixture with { Background = "pale-diagonal-notch",
                    WhiteSourceCoverPoints = new[] { new Box(293, 128, 1, 1) } };
                var notchResult = Replay(notchFixture, notchFrame);
                Verify(notchFixture, notchResult);
                var notchRendered = Pixels(notchResult.Rendered);
                foreach (var point in new[] { new Drawing.Point(284, 159), new Drawing.Point(303, 173),
                    new Drawing.Point(312, 189), new Drawing.Point(316, 209) })
                    for (int channel = 0; channel < 3; channel++)
                        Require(notchRendered[(point.Y * fixture.Width + point.X) * 4 + channel] == 218,
                            "A pale diagonal outline connected to the exterior must stay visible within the detected text rectangle.");
                var tintedPixels = Pixels(frame);
                for (int y = 105; y < 300; y++)
                for (int x = 220; x < 375; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                        && tintedPixels[(y * fixture.Width + x) * 4] == 248)
                        Set(tintedPixels, fixture.Width, x, y, 250, 233, 247);
                var tintedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, tintedPixels, fixture.Width * 4);
                tintedFrame.Freeze();
                var tintedFixture = fixture with { Background = "pale-tinted-bubble" };
                var tintedResult = Replay(tintedFixture, tintedFrame);
                Verify(tintedFixture, tintedResult);
                var tintedRendered = Pixels(tintedResult.Rendered);
                foreach (var point in new[] { new Drawing.Point(293, 128), new Drawing.Point(293, 277) })
                {
                    int pixel = (point.Y * fixture.Width + point.X) * 4;
                    Require(tintedRendered[pixel] == 247 && tintedRendered[pixel + 1] == 233
                        && tintedRendered[pixel + 2] == 250,
                        "A genuinely tinted pale bubble must retain its sampled color over original lettering.");
                }
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        Require(tintedPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(tintedRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Retaining a pale bubble tint must preserve its outline and exterior artwork.");
                var weakBoundaryPixels = Pixels(frame);
                Paint(weakBoundaryPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(185, 100, 195, 205),
                    (x, y) => Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) > 1
                        ? ((byte)90, (byte)120, (byte)150)
                        : (weakBoundaryPixels[(y * fixture.Width + x) * 4 + 2],
                            weakBoundaryPixels[(y * fixture.Width + x) * 4 + 1], weakBoundaryPixels[(y * fixture.Width + x) * 4]));
                Paint(weakBoundaryPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(190, 192, 30, 22),
                    (_, _) => ((byte)248, (byte)248, (byte)248));
                Paint(weakBoundaryPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 199, 3, 8),
                    (_, _) => ((byte)234, (byte)234, (byte)234));
                Paint(weakBoundaryPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(197, 199, 2, 2),
                    (_, _) => ((byte)225, (byte)225, (byte)225));
                var weakBoundaryFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, weakBoundaryPixels, fixture.Width * 4);
                weakBoundaryFrame.Freeze();
                var weakBoundaryResult = Replay(fixture, weakBoundaryFrame);
                var weakRendered = Pixels(weakBoundaryResult.Rendered);
                Verify(fixture with { Background = "weak-boundary" }, weakBoundaryResult);
                Require(weakRendered[(128 * fixture.Width + 293) * 4] == 255,
                    "A faint boundary must retain full bubble coverage of original lettering.");
                for (int y = 100; y < 305; y++)
                for (int x = 185; x < 380; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        for (int channel = 0; channel < 4; channel++)
                            Require(Math.Abs(weakBoundaryPixels[(y * fixture.Width + x) * 4 + channel]
                                - weakRendered[(y * fixture.Width + x) * 4 + channel]) <= 1,
                                "A faint bubble boundary must preserve its outline and adjacent floor within one compositor rounding level.");
                foreach (byte exteriorPaper in new byte[] { 248, 240 })
                {
                    var shadedWeakBoundaryPixels = (byte[])weakBoundaryPixels.Clone();
                    for (int y = 192; y < 214; y++)
                    for (int x = 190; x < 220; x++)
                        if (shadedWeakBoundaryPixels[(y * fixture.Width + x) * 4] == 248)
                            Set(shadedWeakBoundaryPixels, fixture.Width, x, y, exteriorPaper, exteriorPaper, exteriorPaper);
                    for (int y = 174; y < 186; y++)
                    for (int x = 220; x < 320; x++)
                        if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < 0.94
                            && shadedWeakBoundaryPixels[(y * fixture.Width + x) * 4] == 248)
                            Set(shadedWeakBoundaryPixels, fixture.Width, x, y, 232, 232, 232);
                    var shadedWeakBoundaryFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                        PixelFormats.Bgra32, null, shadedWeakBoundaryPixels, fixture.Width * 4);
                    shadedWeakBoundaryFrame.Freeze();
                    var shadedWeakBoundaryFixture = fixture with { Id = $"shaded-paper-faint-boundary-{exteriorPaper}",
                        Background = "shaded-paper-faint-boundary" };
                    var shadedWeakBoundaryResult = Replay(shadedWeakBoundaryFixture, shadedWeakBoundaryFrame);
                    Verify(shadedWeakBoundaryFixture, shadedWeakBoundaryResult);
                    if (diagnostics is not null) WriteDiagnostics(diagnostics, shadedWeakBoundaryFixture,
                        shadedWeakBoundaryFrame, shadedWeakBoundaryResult, "fixed-text");
                    var shadedWeakBoundaryRendered = Pixels(shadedWeakBoundaryResult.Rendered);
                    for (int y = 100; y < 305; y++)
                    for (int x = 185; x < 380; x++)
                        if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                            for (int channel = 0; channel < 4; channel++)
                                Require(Math.Abs(shadedWeakBoundaryPixels[(y * fixture.Width + x) * 4 + channel]
                                    - shadedWeakBoundaryRendered[(y * fixture.Width + x) * 4 + channel]) <= 1,
                                    "Observed gray paper must not admit a faint outline or paint the exterior floor beyond it.");
                }
                var weakDarkPixels = (byte[])weakBoundaryPixels.Clone();
                for (int pixel = 0; pixel < weakDarkPixels.Length; pixel += 4)
                    if (weakDarkPixels[pixel] == weakDarkPixels[pixel + 1]
                        && weakDarkPixels[pixel] == weakDarkPixels[pixel + 2])
                        weakDarkPixels[pixel] = weakDarkPixels[pixel + 1] = weakDarkPixels[pixel + 2]
                            = (byte)Math.Clamp(272 - weakDarkPixels[pixel], 0, 255);
                var weakDarkFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, weakDarkPixels, fixture.Width * 4);
                weakDarkFrame.Freeze();
                var weakDarkResult = Replay(fixture with { Background = "weak-dark-boundary" }, weakDarkFrame);
                Verify(fixture with { Background = "weak-dark-boundary" }, weakDarkResult);
                var weakDarkRendered = Pixels(weakDarkResult.Rendered);
                Require(weakDarkRendered[(128 * fixture.Width + 293) * 4] == 24,
                    "A dark bubble must still cover original lettering inside a faint light boundary.");
                for (int y = 100; y < 305; y++)
                for (int x = 185; x < 380; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                        for (int channel = 0; channel < 4; channel++)
                            Require(Math.Abs(weakDarkPixels[(y * fixture.Width + x) * 4 + channel]
                                - weakDarkRendered[(y * fixture.Width + x) * 4 + channel]) <= 1,
                                "A faint light outline around a dark bubble must preserve adjacent artwork.");
                var counterPixels = Pixels(frame);
                Paint(counterPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(310, 258, 16, 17),
                    (x, y) => x < 312 || x >= 324 || y < 260 || y >= 273
                        ? ((byte)18, (byte)18, (byte)18) : ((byte)248, (byte)248, (byte)248));
                var counterFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, counterPixels, fixture.Width * 4);
                counterFrame.Freeze();
                Verify(fixture, Replay(fixture, counterFrame));
                Paint(counterPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(310, 258, 16, 17),
                    (x, y) => x >= 315 && x < 321 && y >= 263 && y < 267
                        ? ((byte)248, (byte)248, (byte)248) : ((byte)18, (byte)18, (byte)18));
                counterFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, counterPixels, fixture.Width * 4);
                counterFrame.Freeze();
                Verify(fixture, Replay(fixture, counterFrame));
                Paint(counterPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(310, 258, 16, 17),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var compactArtwork = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, counterPixels, fixture.Width * 4);
                compactArtwork.Freeze();
                var protectedCompactArtwork = Replay(fixture, compactArtwork);
                var protectedPixels = Pixels(protectedCompactArtwork.Rendered);
                for (int y = 258; y < 275; y++)
                for (int x = 310; x < 326; x++)
                    Require(protectedPixels[(y * fixture.Width + x) * 4] == 18,
                        "A solid compact artwork component outside the text region must not be filled as lettering.");
                var connectedArtwork = Pixels(frame);
                Paint(connectedArtwork, fixture.Width, fixture.Height, new Drawing.Rectangle(252, 160, 44, 84),
                    (x, y) => Math.Abs(x - 252 - (y - 160) / 2) <= 1
                        ? ((byte)18, (byte)18, (byte)18)
                        : (connectedArtwork[(y * fixture.Width + x) * 4 + 2],
                            connectedArtwork[(y * fixture.Width + x) * 4 + 1],
                            connectedArtwork[(y * fixture.Width + x) * 4]));
                var connectedArtworkFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, connectedArtwork, fixture.Width * 4);
                connectedArtworkFrame.Freeze();
                var connectedArtworkResult = Replay(fixture with { Background = "artwork" }, connectedArtworkFrame,
                    allowLayoutRejection: true);
                Require(Pixels(connectedArtworkResult.Rendered)[(160 * fixture.Width + 252) * 4] == 18,
                    "Artwork connected through lettering must remain visible outside the text region.");
                // Readable text is typeset on the page: an opaque box may cover the lettering box and clean paper, never art.
                var lettering = Drawing.Rectangle.Inflate(fixture.Regions[0].Bounds.Drawing, 2, 2);
                var connectedSource = Pixels(connectedArtworkFrame);
                // An erase patch (image brush) repeats the source outside the lettering it removes; solid fills are the risk.
                foreach (var opaque in connectedArtworkResult.Items.Where(candidate => candidate.Kind is "caption" or "cover" && candidate.Background?.StartsWith("#") == true && candidate.Background != "#00FFFFFF"))
                    for (int y = opaque.Bounds.Drawing.Top; y < opaque.Bounds.Drawing.Bottom; y++)
                    for (int x = opaque.Bounds.Drawing.Left; x < opaque.Bounds.Drawing.Right; x++)
                        Require(lettering.Contains(x, y) || connectedSource.AsSpan((y * fixture.Width + x) * 4, 3).ToArray().All(channel => channel >= 230),
                            $"An opaque {opaque.Kind} may grow beyond the lettering box only over clean paper; art at {x},{y} was covered.");
                foreach (bool narrowGlyph in new[] { false, true })
                {
                    var glyphPixels = Pixels(frame);
                    Paint(glyphPixels, fixture.Width, fixture.Height, fixture.Regions[0].Bounds.Drawing,
                        (_, _) => ((byte)248, (byte)248, (byte)248));
                    var glyph = narrowGlyph ? new Drawing.Rectangle(294, 151, 8, 100)
                        : new Drawing.Rectangle(275, 172, 40, 40);
                    Paint(glyphPixels, fixture.Width, fixture.Height, glyph,
                        (x, y) => narrowGlyph || x < glyph.Left + 4 || x >= glyph.Right - 4
                            || y < glyph.Top + 4 || y >= glyph.Bottom - 4
                            ? ((byte)18, (byte)18, (byte)18) : ((byte)248, (byte)248, (byte)248));
                    var glyphFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                        PixelFormats.Bgra32, null, glyphPixels, fixture.Width * 4);
                    glyphFrame.Freeze();
                    var glyphFixture = narrowGlyph ? fixture with { Regions = new[] {
                        fixture.Regions[0] with { Bounds = new Box(282, 143, 32, 120) } } } : fixture;
                    Verify(glyphFixture, Replay(glyphFixture, glyphFrame));
                }
                var narrowDetection = fixture with { Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(282, 143, 32, 120),
                        Translation = "ฉันจะใช้ความสามารถทั้งหมดที่มี เพื่อทำให้ความปรารถนาของฉันเป็นจริง" } } };
                var narrowResult = Replay(narrowDetection, BuildFrame(narrowDetection));
                Verify(narrowDetection, narrowResult);
                var joined = narrowDetection with { Background = "joined-bubble", Regions = new[] {
                    narrowDetection.Regions[0] with { Translation = "ฉันจะใช้ความสามารถทั้งหมดที่มี" } } };
                var joinedPixels = Pixels(BuildFrame(narrowDetection));
                Paint(joinedPixels, fixture.Width, fixture.Height, narrowDetection.Regions[0].Bounds.Drawing,
                    (_, _) => ((byte)248, (byte)248, (byte)248));
                foreach (int inkTop in new[] { 160, 232 })
                    Paint(joinedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(292, inkTop, 4, 12),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(joinedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 196, 65, 16),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(joinedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(307, 196, 68, 16),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var joinedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, joinedPixels, fixture.Width * 4);
                joinedFrame.Freeze();
                var autoChain = joined with { Id = "auto-joined-blocks", AutoStyle = true,
                    IntendedPassages = new[] { new PassageFixture("upper", "行く", "upper", "caption-complete"),
                        new PassageFixture("lower", "すべて", "lower", "caption-complete") },
                    TextContainers = new[] { new ContainerFixture("upper", new Box(220, 105, 155, 97), true),
                        new ContainerFixture("lower", new Box(220, 203, 155, 97), true) },
                    Regions = new[] {
                        new RegionFixture("upper", new Box(288, 148, 18, 35), "行く", "ไป", "chain", 0, 2),
                        new RegionFixture("lower", new Box(288, 222, 18, 35), "すべて", "ทั้งหมด", "chain", 1, 2)
                    } };
                var autoResult = Replay(autoChain, joinedFrame, pendingRegionIndex: 1);
                Verify(autoChain, autoResult);
                var autoCaptions = autoResult.Items.Where(item => item.Kind == "caption").ToArray();
                Require(autoCaptions.Length == 2 && autoCaptions.Select(item => item.FontSize).Distinct().Count() == 1
                    && autoCaptions.All(item => item.FontSize is >= 20 and <= 24),
                    "Auto must fit one caption in each lobe at a shared bounded body size without inflating short clauses.");
                var shuffledAuto = autoChain with { Regions = autoChain.Regions.Reverse().ToArray() };
                var shuffledResult = Replay(shuffledAuto, joinedFrame);
                Verify(shuffledAuto, shuffledResult);
                Require(autoResult.RenderHash == shuffledResult.RenderHash,
                    "Auto passage placement must not depend on response order.");
                var asymmetricChain = autoChain with { Id = "auto-asymmetric-joined-blocks", Regions = new[] {
                    autoChain.Regions[0], autoChain.Regions[1] with { Bounds = new Box(288, 214, 18, 43) } } };
                var asymmetricResult = Replay(asymmetricChain, joinedFrame);
                Verify(asymmetricChain, asymmetricResult);
                Require(asymmetricResult.Outcomes.All(outcome => outcome.Placement == "local"),
                    "Unequal detection padding must keep both captions inside their physical lobes.");
                Require(Replay(asymmetricChain with { Regions = asymmetricChain.Regions.Reverse().ToArray() }, joinedFrame).RenderHash
                    == asymmetricResult.RenderHash, "Contour ownership must not depend on response order.");
                if (diagnostics is not null) WriteDiagnostics(diagnostics, asymmetricChain, joinedFrame,
                    asymmetricResult, "fixed-text");
                var mixedAuto = autoChain with { Id = "auto-unresolved-passage", Regions = new[] {
                    autoChain.Regions[0] with { Translation = new string('x', 900) }, autoChain.Regions[1],
                    new RegionFixture("independent", new Box(100, 330, 20, 22), "来る", "มา") } };
                var mixedPixels = (byte[])joinedPixels.Clone();
                Paint(mixedPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(106, 335, 4, 12),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var mixedFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, mixedPixels, fixture.Width * 4);
                mixedFrame.Freeze();
                var mixedResult = Replay(mixedAuto, mixedFrame);
                var incompleteChain = mixedAuto with { Id = "auto-missing-sibling", Regions = new[] {
                    autoChain.Regions[0], mixedAuto.Regions[2] } };
                foreach (bool allowPartial in new[] { false, true })
                {
                    var incompleteResult = Replay(incompleteChain, mixedFrame, allowMissing: allowPartial);
                    Require(incompleteResult.Items.All(item => item.RegionId != "upper")
                        && incompleteResult.Outcomes[0].Placement == (allowPartial ? "pending" : "incomplete-source")
                        && incompleteResult.Outcomes[1].Placement == "local",
                        "An incomplete connected passage must preserve its source even when every visible block has a translation.");
                    foreach (int inkTop in new[] { 160, 232 })
                        Require(Pixels(incompleteResult.Rendered).AsSpan((inkTop * fixture.Width + 292) * 4, 4)
                            .SequenceEqual(mixedPixels.AsSpan((inkTop * fixture.Width + 292) * 4, 4)),
                            "A missing sibling must not authorize a partial passage cover.");
                    if (diagnostics is not null) WriteDiagnostics(diagnostics,
                        incompleteChain with { Id = incompleteChain.Id + (allowPartial ? "-progressive" : "-final") },
                        mixedFrame, incompleteResult, "fixed-text");
                }
                Require(mixedResult.Outcomes.Take(2).All(outcome => outcome is {
                        Cover: "visible-source", Placement: "layout-failed", CoverReason: "readable-placement" })
                    && mixedResult.Outcomes[2].Placement == "local"
                    && mixedResult.Items.Count(item => item.Kind == "caption") == 1
                    && mixedResult.Items.All(item => item.RegionId == "independent"),
                    "An unplaceable passage must report its failure while another passage remains readable.");
                foreach (int inkTop in new[] { 160, 232 })
                    Require(Pixels(mixedResult.Rendered).AsSpan((inkTop * fixture.Width + 292) * 4, 4)
                        .SequenceEqual(mixedPixels.AsSpan((inkTop * fixture.Width + 292) * 4, 4)),
                        "A failed passage must retain the original lettering in every lobe.");
                if (diagnostics is not null) WriteDiagnostics(diagnostics, autoChain, joinedFrame, autoResult, "fixed-text");
                var joinedResult = Replay(joined, joinedFrame);
                Verify(joined, joinedResult);
                var shortJoined = joined with { Regions = new[] {
                    joined.Regions[0] with { Translation = "ไป มา" } } };
                var shortJoinedResult = Replay(shortJoined, joinedFrame);
                Verify(shortJoined, shortJoinedResult);
                Require(shortJoinedResult.Items.Single(item => item.Kind == "caption").FontSize >= 28,
                    "A short joined caption must use both roomy lobes even when its neck needs more rows than there are words.");
                var joinedRendered = Pixels(joinedResult.Rendered);
                var shortJoinedRendered = Pixels(shortJoinedResult.Rendered);
                for (int y = 0; y < fixture.Height; y++)
                for (int x = 0; x < fixture.Width; x++)
                    if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94
                        || y >= 196 && y < 212 && (x < 285 || x >= 307))
                    {
                        int pixel = (y * fixture.Width + x) * 4;
                        Require(joinedPixels.AsSpan(pixel, 4).SequenceEqual(joinedRendered.AsSpan(pixel, 4))
                            && joinedPixels.AsSpan(pixel, 4).SequenceEqual(shortJoinedRendered.AsSpan(pixel, 4)),
                            "Joined bubble fitting must preserve its narrow neck and exterior artwork.");
                    }
                Require(first.Items.Single(item => item.Kind == "caption").Lines.All(line => !string.IsNullOrWhiteSpace(line)),
                    "An ordinary oval must not acquire spare blank caption rows.");
                var offsetBubble = fixture with { Background = "offset-bubble", Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(277, 132, 50, 122) } },
                    TextContainers = new[] { new ContainerFixture("dialogue", new Box(220, 105, 155, 205), true) } };
                var offsetPixels = Pixels(BuildFrame(offsetBubble));
                bool InsideOffsetBubble(int x, int y) =>
                    Math.Pow((x - 326d) / 34, 2) + Math.Pow((y - 152d) / 45, 2) <= 1
                    || Math.Pow((x - 285d) / 58, 2) + Math.Pow((y - 240d) / 62, 2) <= 1;
                Paint(offsetPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(220, 105, 155, 205),
                    (x, y) => {
                        if (!InsideOffsetBubble(x, y)) return ((byte)90, (byte)120, (byte)150);
                        for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++)
                            if (!InsideOffsetBubble(x + dx, y + dy)) return ((byte)18, (byte)18, (byte)18);
                        return ((byte)248, (byte)248, (byte)248);
                    });
                foreach (var ink in new[] { new Drawing.Rectangle(320, 136, 4, 12),
                    new Drawing.Rectangle(277, 232, 4, 12) })
                    Paint(offsetPixels, fixture.Width, fixture.Height, ink,
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                var offsetFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, offsetPixels, fixture.Width * 4);
                offsetFrame.Freeze();
                var offsetResult = Replay(offsetBubble, offsetFrame);
                Verify(offsetBubble, offsetResult);
                var offsetRendered = Pixels(offsetResult.Rendered);
                foreach (var lobe in new[] { new Drawing.Rectangle(304, 126, 40, 48),
                    new Drawing.Rectangle(248, 218, 74, 58) })
                {
                    int translatedInk = 0;
                    for (int y = lobe.Top; y < lobe.Bottom; y++)
                    for (int x = lobe.Left; x < lobe.Right; x++)
                        if (offsetPixels[(y * fixture.Width + x) * 4] == 248
                            && offsetRendered[(y * fixture.Width + x) * 4] < 128) translatedInk++;
                    Require(translatedInk >= 8,
                        "Offset joined captions must use both lobes, with translated glyphs following each lobe's horizontal position.");
                }
                Require(offsetRendered[(140 * fixture.Width + 321) * 4] == 255,
                    "Offset joined bubbles must cover the upper lobe's source ink even when the OCR corners lie outside.");
                for (int y = 105; y < 310; y++)
                for (int x = 220; x < 375; x++)
                    if (!InsideOffsetBubble(x, y) || offsetPixels[(y * fixture.Width + x) * 4] == 18
                        && !new Drawing.Rectangle(320, 136, 4, 12).Contains(x, y)
                        && !new Drawing.Rectangle(277, 232, 4, 12).Contains(x, y))
                        for (int channel = 0; channel < 4; channel++)
                            Require(Math.Abs(offsetPixels[(y * fixture.Width + x) * 4 + channel]
                                - offsetRendered[(y * fixture.Width + x) * 4 + channel]) <= 1,
                                "Offset joined bubble outlines and exterior artwork must remain unchanged within one compositor rounding level.");
                var whiteOffset = offsetBubble with { Id = "white-offset-bubble", Regions = new[] {
                    offsetBubble.Regions[0] with { Bounds = new Box(277, 132, 66, 122) } } };
                var whiteOffsetPixels = (byte[])offsetPixels.Clone();
                Paint(whiteOffsetPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(155, 10, 310, 366),
                    (x, y) => InsideOffsetBubble(x, y)
                        ? (whiteOffsetPixels[(y * fixture.Width + x) * 4 + 2],
                            whiteOffsetPixels[(y * fixture.Width + x) * 4 + 1], whiteOffsetPixels[(y * fixture.Width + x) * 4])
                        : ((byte)248, (byte)248, (byte)248));
                var whiteOffsetFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, whiteOffsetPixels, fixture.Width * 4);
                whiteOffsetFrame.Freeze();
                var autoOffset = whiteOffset with { Id = "auto-white-offset-bubble", AutoStyle = true,
                    Regions = new[] { whiteOffset.Regions[0] with { Translation = "ไป" } },
                    WhiteSourceCoverPoints = new[] { new Box(321, 140, 1, 1), new Box(278, 236, 1, 1) } };
                var autoOffsetResult = Replay(autoOffset, whiteOffsetFrame);
                Verify(autoOffset, autoOffsetResult);
                Require(autoOffsetResult.Outcomes.Single().Placement == "local",
                    "A closed offset bubble must not require uniform samples across its exterior OCR corners.");
                if (diagnostics is not null) WriteDiagnostics(diagnostics, autoOffset, whiteOffsetFrame,
                    autoOffsetResult, "fixed-text");
                var offsetChain = autoOffset with { Id = "auto-offset-passage", IntendedPassages = Array.Empty<PassageFixture>(),
                    Regions = new[] {
                        new RegionFixture("upper", new Box(320, 136, 4, 12), "行く", "ไป", "offset", 0, 2),
                        new RegionFixture("lower", new Box(277, 232, 4, 12), "来る", "มา", "offset", 1, 2)
                    }, TextContainers = new[] {
                        new ContainerFixture("upper", new Box(220, 105, 155, 85), true),
                        new ContainerFixture("lower", new Box(220, 190, 155, 120), true)
                    } };
                var offsetChainResult = Replay(offsetChain, whiteOffsetFrame, pendingRegionIndex: 1);
                Verify(offsetChain, offsetChainResult);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, offsetChain, whiteOffsetFrame,
                    offsetChainResult, "fixed-text");
                Require(offsetChainResult.Outcomes.All(outcome => outcome.Placement == "local")
                    && offsetChainResult.Items.Where(item => item.Kind == "caption").Select(item => item.FontSize).Distinct().Count() == 1,
                    "Small offset children must share their passage's contour search and body size.");
                Require(Replay(offsetChain with { Regions = offsetChain.Regions.Reverse().ToArray() }, whiteOffsetFrame).RenderHash
                    == offsetChainResult.RenderHash, "Offset passage placement must not depend on response order.");
                var centeredOffsetPixels = Pixels(offsetChainResult.Rendered);
                var lowerInkXs = (from y in Enumerable.Range(215, 65)
                                  from x in Enumerable.Range(238, 95)
                                  where whiteOffsetPixels[(y * fixture.Width + x) * 4] >= 240
                                      && centeredOffsetPixels[(y * fixture.Width + x) * 4] < 128
                                  select x).ToArray();
                Require(lowerInkXs.Length > 0 && Math.Abs((lowerInkXs.Min() + lowerInkXs.Max()) / 2d - 279) <= 3,
                    $"The lower caption must center on its own source lettering (the reader's rule), not the joined contour's bounding box; ink center={(lowerInkXs.Length == 0 ? -1 : (lowerInkXs.Min() + lowerInkXs.Max()) / 2d)}.");
                var qualifiedOffset = offsetChain with { Id = "auto-qualified-offset-passage", Regions = new[] {
                    offsetChain.Regions[0] with { Bounds = new Box(312, 124, 20, 24) }, offsetChain.Regions[1] } };
                Require(SourceCover.TryCreate(whiteOffsetPixels, fixture.Width, fixture.Height, fixture.Width * 4,
                    qualifiedOffset.Regions[0].Bounds.Drawing, Drawing.Rectangle.Inflate(qualifiedOffset.Regions[0].Bounds.Drawing, 6, 6),
                    CancellationToken.None) is { Classification: SourceCoverClass.Plain },
                    "The offset regression must start with an independently qualified child footprint.");
                var qualifiedOffsetResult = Replay(qualifiedOffset, whiteOffsetFrame);
                Verify(qualifiedOffset, qualifiedOffsetResult);
                Require(qualifiedOffsetResult.Outcomes.All(outcome => outcome.Cover == "qualified-lettering-covered"
                    && outcome.Placement == "local"),
                    "A qualified small child must retry the shared contour when its local search cannot contain both lobes.");
                if (diagnostics is not null) WriteDiagnostics(diagnostics, qualifiedOffset, whiteOffsetFrame,
                    qualifiedOffsetResult, "fixed-text");
                var whiteOffsetResult = Replay(whiteOffset, whiteOffsetFrame);
                if (diagnostics is not null) WriteDiagnostics(diagnostics, whiteOffset, whiteOffsetFrame,
                    whiteOffsetResult, "fixed-text");
                Verify(whiteOffset, whiteOffsetResult);
                var whiteOffsetRendered = Pixels(whiteOffsetResult.Rendered);
                Require(whiteOffsetResult.Items.Single(item => item.Kind == "caption").FallbackReason is null
                    && whiteOffsetRendered[(140 * fixture.Width + 321) * 4] == 255
                    && whiteOffsetRendered[(236 * fixture.Width + 278) * 4] == 255,
                    "A joined bubble on matching exterior paper must conceal both source passages and retain its caption locally.");
                var whiteOffsetRepeated = Replay(whiteOffset, whiteOffsetFrame);
                Require(whiteOffsetRepeated.RenderHash == whiteOffsetResult.RenderHash,
                    "A joined bubble with matching exterior paper must render stable repeated pixels.");
                for (int y = 105; y < 310; y++)
                for (int x = 220; x < 375; x++)
                    if (!InsideOffsetBubble(x, y) || whiteOffsetPixels[(y * fixture.Width + x) * 4] == 18
                        && !new Drawing.Rectangle(320, 136, 4, 12).Contains(x, y)
                        && !new Drawing.Rectangle(277, 232, 4, 12).Contains(x, y))
                        for (int channel = 0; channel < 4; channel++)
                            Require(Math.Abs(whiteOffsetPixels[(y * fixture.Width + x) * 4 + channel]
                                - whiteOffsetRendered[(y * fixture.Width + x) * 4 + channel]) <= 1,
                                "Retrying a bubble seed must preserve the outline and matching exterior paper.");
                var openedOffsetPixels = (byte[])whiteOffsetPixels.Clone();
                Paint(openedOffsetPixels, fixture.Width, fixture.Height, new Drawing.Rectangle(225, 238, 12, 5),
                    (_, _) => ((byte)248, (byte)248, (byte)248));
                var openedOffsetFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, openedOffsetPixels, fixture.Width * 4);
                openedOffsetFrame.Freeze();
                var openedOffset = Replay(whiteOffset, openedOffsetFrame, allowLayoutRejection: true);
                var openedOffsetRendered = Pixels(openedOffset.Rendered);
                for (int y = 105; y < 310; y++)
                for (int x = 220; x < 375; x++)
                    if (openedOffsetPixels[(y * fixture.Width + x) * 4] == 18
                        && !whiteOffset.Regions[0].Bounds.Drawing.Contains(x, y))
                        Require(openedOffsetPixels.AsSpan((y * fixture.Width + x) * 4, 4)
                            .SequenceEqual(openedOffsetRendered.AsSpan((y * fixture.Width + x) * 4, 4)),
                            "Retrying an open joined bubble must not paint over its remaining outline.");
                var inkAtSeed = Pixels(frame);
                Paint(inkAtSeed, fixture.Width, fixture.Height, new Drawing.Rectangle(255, 197, 4, 12),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                var inkFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, inkAtSeed, fixture.Width * 4);
                inkFrame.Freeze();
                Verify(fixture, Replay(fixture, inkFrame));
                var offCenter = fixture with { Regions = new[] {
                    fixture.Regions[0] with { Bounds = new Box(300, 155, 40, 92) } } };
                var centered = Replay(offCenter, frame);
                var dialogue = centered.Items.Single(item => item.Kind == "caption");
                Require(Math.Abs(dialogue.Bounds.X + dialogue.Bounds.Width / 2d - 297.5) <= 4
                    && Math.Abs(dialogue.Bounds.Y + dialogue.Bounds.Height / 2d - 202.5) <= 4,
                    "Bubble captions must center in the bubble interior even when detection is off-center.");
                var wideBubble = fixture with { Regions = new[] {
                        fixture.Regions[0] with { Bounds = new Box(310, 155, 45, 130) } },
                    TextContainers = new[] { fixture.TextContainers[0] with { Bounds = new Box(190, 115, 200, 220) } } };
                var wideFrame = BuildFrame(wideBubble);
                wideBubble = wideBubble with { Background = "wide-bubble" };
                var wideResult = Replay(wideBubble, wideFrame);
                Verify(wideBubble, wideResult);
                Require(Pixels(wideResult.Rendered)[(128 * fixture.Width + 293) * 4] == 255,
                    "A tall narrow detection must find the full wider bubble and cover its original lettering.");
                var darkPixels = Pixels(inkFrame);
                for (int pixelOffset = 0; pixelOffset < darkPixels.Length; pixelOffset += 4)
                {
                    if (darkPixels[pixelOffset] != darkPixels[pixelOffset + 1]
                        || darkPixels[pixelOffset] != darkPixels[pixelOffset + 2]) continue;
                    byte shade = darkPixels[pixelOffset] == 248 ? (byte)24
                        : darkPixels[pixelOffset] == 18 ? (byte)235 : darkPixels[pixelOffset];
                    darkPixels[pixelOffset] = darkPixels[pixelOffset + 1] = darkPixels[pixelOffset + 2] = shade;
                }
                var darkFrame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                    PixelFormats.Bgra32, null, darkPixels, fixture.Width * 4);
                darkFrame.Freeze();
                var darkBubble = Replay(fixture with { SourceInkPoints = null }, darkFrame);
                Require(Pixels(darkBubble.Rendered)[(128 * fixture.Width + 293) * 4] == 24
                    && darkBubble.Items.Single(item => item.Kind == "caption").Foreground == "#FFFFFFFF",
                    "Bubble sampling must retain dark paper and contrasting light captions when a seed hits ink.");
                var progressive = fixture with { Regions = fixture.Regions.Concat(new[] {
                    new RegionFixture("pending", new Box(291, 123, 4, 12), "pending", "") }).ToArray() };
                var pending = Replay(progressive, frame, allowMissing: true);
                int offset = (128 * fixture.Width + 293) * 4;
                Require(Pixels(pending.Rendered)[offset] == 18,
                    "Progressive bubble fill must not conceal a different passage still awaiting translation.");
            }
            Console.WriteLine($"PASS {fixture.Id}: {first.Items.Count(item => item.Kind == "caption")} captions; render {first.RenderHash[..12]}.");
        }
        Console.WriteLine($"PASS fixed-text replay: {suite.Cases.Length} captured views repeated exactly.");
    }

    // Recognition conventions fixed before evaluation: width forms, spacing and ellipsis dot styles are not misreads.
    internal static bool SameSourceText(string? recognized, string? source)
    {
        static string Normalize(string value) => System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(value.Normalize(System.Text.NormalizationForm.FormKC), @"\s+", ""),
            @"[.\u30fb\uff65\u2025\u2026]+", "\u2026");
        return recognized is not null && source is not null && Normalize(recognized) == Normalize(source);
    }

    private static void RunProcessing(string manifestPath, string root, string? diagnostics,
        SpatialOcr? sharedOcr = null, LocalTranslator? sharedTranslator = null, Drawing.Bitmap? previous = null,
        ScrollAlignment.ChromeEvidence? chromeEvidence = null, string? pass = null)
    {
        Require(pass is null || _progressiveProcessing, "Only the app's page order can look twice at a page or hold its captions.");
        var input = ReadProcessingInput(manifestPath);
        string viewPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, input.CapturedView));
        _processingMeasurement?.Record("source-input", new { input.Id, input.Dpi, input.Zoom, input.AutoStyle, reading = _reading, input.SourceLanguage, input.TargetLanguage, image = ProcessingFileIdentity(viewPath), settingsSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, _jsonOptions))) });
        using var bitmap = new Drawing.Bitmap(viewPath);
        var chromeBands = chromeEvidence?.Resolve(bitmap, previous);
        var frame = ToBitmapSource(bitmap);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var ownedOcr = sharedOcr is null ? CreateProcessingOcr(root) : null;
        var ocr = sharedOcr ?? ownedOcr!;
        ocr.TitleCandidates = () => ReadingSeries.TitleCandidates(input.WindowTitle);
        int replies = 0;
        ocr.CleaningDiagnostics = diagnostics is not null && ocr.Reading.Inpainting ? response => {
            Directory.CreateDirectory(diagnostics);
            string path = Path.Combine(diagnostics, input.Id + ".cleaning-worker.json");
            // The last reply keeps the plain name: a second look at the page is cleaned again.
            if (replies > 0) File.Move(path, Path.Combine(diagnostics, $"{input.Id}.{replies}.cleaning-worker.json"), overwrite: true);
            File.WriteAllText(path, response);
            replies++;
        } : null;
        Box[]? detected = null;
        IReadOnlyList<TextRegion> regions;
        using var ownedTranslator = sharedTranslator is null ? CreateProcessingTranslator(root) : null;
        var translator = sharedTranslator ?? ownedTranslator!;
        string[] translations;
        System.Collections.Immutable.ImmutableArray<CanonicalPassageResult> canonical;
        ReplayResult? progressiveRender = null;
        var placementTrace = diagnostics is null ? null : new List<string>();
        string? coverOnlyPath = diagnostics is not null && ocr.Reading.Inpainting
            ? Path.Combine(diagnostics, input.Id + ".cover-only.png") : null;
        if (_progressiveProcessing)
        {
            try
            {
                var (progressive, rendered) = ProcessProgressively(bitmap, input, ocr, translator, cancellation.Token, previous, chromeEvidence, pass,
                    placementTrace is null ? null : placementTrace.Add, coverOnlyPath);
                progressiveRender = rendered;
                regions = progressive.Regions;
                frame = progressive.Frame ?? frame;
                translations = progressive.Translations.ToArray();
                canonical = System.Collections.Immutable.ImmutableArray.CreateRange(progressive.CanonicalPassages
                    ?? Array.Empty<CanonicalPassageResult>());
                detected = regions.Select(region => Box.From(region.Bounds)).ToArray();
                var bindings = CanonicalPassages.Bind(regions);
                _processingMeasurement?.TranslationRequest(bindings.Select(binding => binding.Source.SourceText).ToArray(),
                    bindings.Select(binding => binding.Source.Scope).ToArray(), input.SourceLanguage, input.TargetLanguage);
                _processingMeasurement?.TranslationCompleted();
            }
            finally
            {
                ocr.CleaningDiagnostics = null;
                if (placementTrace is not null)
                    WritePlacementTrace(diagnostics!, input.Id + ".placement-trace.txt", placementTrace);
            }
        }
        else
        {
        _processingMeasurement?.Begin("ocr-call");
        try
        {
            regions = ocr.RecognizeTextFrameAsync(bitmap, input.SourceLanguage, cancellation.Token, Array.Empty<TextRegion>(), progress => {
                detected ??= progress.Select(region => Box.From(region.Bounds)).ToArray();
                _processingMeasurement?.Record("recognition-progress", new { detectedCount = progress.Count, recognizedIndices = progress.Select((region, index) => (region, index)).Where(item => !string.IsNullOrWhiteSpace(item.region.Text)).Select(item => item.index).ToArray() });
                return System.Threading.Tasks.Task.CompletedTask;
            }, chromeBands: chromeBands).GetAwaiter().GetResult().Regions;
        }
        catch (Exception error)
        {
            _processingMeasurement?.End("ocr-call", false);
            _processingMeasurement?.End("processing", false);
            WriteFailureDiagnostics(diagnostics, input, frame, detected, null, null, "text-recognition", error);
            throw;
        }
        _processingMeasurement?.End("ocr-call", true);
        _processingMeasurement?.Begin("translation-call");
        try
        {
            var bindings = CanonicalPassages.Bind(regions);
            _processingMeasurement?.TranslationRequest(bindings.Select(binding => binding.Source.SourceText).ToArray(),
                bindings.Select(binding => binding.Source.Scope).ToArray(), input.SourceLanguage, input.TargetLanguage);
            canonical = translator.TranslatePassagesAsync(regions, input.SourceLanguage, input.TargetLanguage, cancellation.Token, passage => {
                _processingMeasurement?.Record("translation-region-ready", new { index = passage.RegionIndices[0], characterCount = passage.Translation.Text.Length });
                return System.Threading.Tasks.Task.CompletedTask;
            }).GetAwaiter().GetResult();
            canonical = System.Collections.Immutable.ImmutableArray.CreateRange(canonical.Select(passage => ThaiPassageDistribution.Lobes(passage)));
            translations = new string[regions.Count];
            Array.Fill(translations, "");
            foreach (var passage in canonical.Where(passage => passage.Translation.Source.Blocks.Length == 1))
                translations[passage.RegionIndices[0]] = passage.Translation.Text;
        }
        catch (Exception error)
        {
            _processingMeasurement?.End("translation-call", false);
            _processingMeasurement?.End("processing", false);
            WriteFailureDiagnostics(diagnostics, input, frame, detected, regions, null, "translation", error);
            throw;
        }
        _processingMeasurement?.End("translation-call", true);
        _processingMeasurement?.TranslationCompleted();
        if (ocr.Reading.Inpainting)
        {
            _processingMeasurement?.Begin("inpaint-call");
            try
            {
                int reconstructionRegions;
                (regions, reconstructionRegions) = ReconstructAfterRender(bitmap, frame, regions, translations,
                    canonical, input, ocr, cancellation.Token);
                _processingMeasurement?.End("inpaint-call", true);
                _processingMeasurement?.Record("inpaint-outcomes", new {
                    reconstructionRegions,
                    delivered = regions.SelectMany(region => region.Cover.Parts).Count(part => part.Patch is PatchState.Delivered),
                    missing = regions.SelectMany(region => region.Cover.Parts).Select(part => part.Patch).OfType<PatchState.Missing>()
                        .GroupBy(patch => patch.Reason).Select(group => new { reason = group.Key.ToString(), count = group.Count() }).ToArray()
                });
            }
            catch (Exception error)
            {
                _processingMeasurement?.End("inpaint-call", false);
                _processingMeasurement?.End("processing", false);
                WriteFailureDiagnostics(diagnostics, input, frame, detected, regions, translations, "inpainting", error);
                throw;
            }
        }
        }
        if (diagnostics is not null)
        {
            Directory.CreateDirectory(diagnostics);
            File.WriteAllText(Path.Combine(diagnostics, input.Id + ".style-support.json"), JsonSerializer.Serialize(
                regions.Select((region, index) => new { index, mask = region.StyleSupport })
                    .Where(item => item.mask is not null).Select(item => new {
                        item.index, bounds = Box.From(item.mask!.Bounds), scale = item.mask.Scale,
                        item.mask.Vertical, item.mask.RotationDeg, labels = item.mask.ReadLabels()
                    }), _jsonOptions));
        }
        var processingRegions = regions.Select((region, index) => new RegionFixture(index.ToString(), Box.From(region.Bounds),
            region.Text, translations[index], region.PassageId, region.PassageOrder, region.PassageCount,
            region.TextCompleteness, region.ContainerCompleteness, region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId,
            region.SourceEvidenceBounds is { } evidence ? Box.From(evidence) : null,
            region.Cover.Parts.Select(part => new CoverPartFixture(Box.From(part.Core), Box.From(part.Lettering),
                part.Patch.GetType().Name, part.Patch is PatchState.Missing missing ? missing.Reason.ToString() : null,
                part.CleaningMaskRef, part.Cleaning)).ToArray(),
            region.LatinDisposition, region.Ownership?.Kind, region.OwnershipReason,
            region.TitleUnreadable, region.TitleSubstitution, region.RecognitionScore,
            region.AccentLines?.Select(line => new AccentLineFixture(line.Text, Box.From(line.Bounds), line.Vertical)).ToArray(), region.ScriptEvidence)).ToArray();
        var fixture = new ReplayCase(input.Id, "complete-processing", bitmap.Width, bitmap.Height, input.Dpi,
            input.Zoom, input.SourceLanguage, input.TargetLanguage, "local-capture",
            processingRegions, Array.Empty<ContainerFixture>(), input.ProtectedArtwork,
            input.IntendedPassages.Select(passage => passage.RegionId is not null ? passage : passage with {
                RegionId = processingRegions.FirstOrDefault(region => SameSourceText(region.RecognizedText, passage.SourceText))?.Id
            }).ToArray(), false, false, detected ?? Array.Empty<Box>(), AutoStyle: input.AutoStyle);
        ReplayResult result;
        _processingMeasurement?.Begin("replay-call");
        var layoutClock = System.Diagnostics.Stopwatch.StartNew();
        _coverOnlyPath = coverOnlyPath;
        try { result = progressiveRender ?? Replay(fixture, frame, canonical: canonical, observedRegions: regions,
            placementTrace: placementTrace is null ? null : placementTrace.Add, emphasisTranslator: translator,
            cancellationToken: cancellation.Token); _processingMeasurement?.End("replay-call", true); }
        catch (SubtitleLayoutException error)
        {
            _processingMeasurement?.End("replay-call", false);
            _processingMeasurement?.End("processing", false);
            WriteFailureDiagnostics(diagnostics, input, frame, detected, regions, translations,
                "caption-placement", error);
            throw;
        }
        finally
        {
            _coverOnlyPath = null;
            ocr.CleaningDiagnostics = null;
            if (placementTrace is not null && !_progressiveProcessing)
                WritePlacementTrace(diagnostics!, input.Id + ".placement-trace.txt", placementTrace);
        }
        layoutClock.Stop();
        _processingMeasurement?.End("processing", true);
        // The workers are still alive here, and no span is open.
        _processingMeasurement?.Inventory(_progressiveProcessing ? "progressive-complete" : "step-by-step-complete");
        RecordTranslationRuntime(translator);
        _processingMeasurement?.Record("source-coverage", SourceCoverage(fixture));
        _processingMeasurement?.Record("renderer-result", new { captionCount = result.Items.Count(item => item.Kind == "caption"), fonts = result.Items.Where(item => item.Kind == "caption").Select(item => new { item.Typeface, item.FontWeight, item.FontSize }).Distinct().ToArray() });
        if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "complete-processing");
        // Joined passage members carry no per-region text; their captions together must show the whole passage.
        // A lobe of only marks (……, ?) shows its own marks, so punctuation is not counted as passage text; words are.
        string Squash(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)
            && !char.IsPunctuation(character) && character is not ('~' or '〜' or '･')));
        var joined = canonical.Where(passage => passage.RegionIndices.Length > 1).ToArray();
        foreach (var passage in joined)
        {
            var pieces = passage.RegionIndices.Select(index => result.Items.SingleOrDefault(item =>
                item.Kind == "caption" && item.RegionId == index.ToString())).ToArray();
            if (passage.RegionIndices.Any(index => result.Outcomes[index].Placement == "source-preserved"))
            {
                Require(passage.RegionIndices.All(index => result.Outcomes[index] is {
                        Placement: "source-preserved", Cover: "visible-source", CoverKind: "none" }
                    && !result.Items.Any(item => item.RegionId == index.ToString())),
                    $"{fixture.Id}/{passage.RegionIndices[0]}: abstaining must preserve every member of a title passage.");
                continue;
            }
            Require(pieces.All(piece => piece is not null && piece.FontSize >= 12),
                $"{fixture.Id}/{passage.RegionIndices[0]}: joined passage did not reach readable captions.");
            Require(Squash(string.Concat(pieces.Select(piece => CaptionText(piece!.Text))))
                    == Squash(ThaiPassageDistribution.LayoutText(passage.Translation.Text)),
                $"{fixture.Id}/{passage.RegionIndices[0]}: joined passage text was shortened or changed.");
        }
        var members = joined.SelectMany(passage => passage.RegionIndices).Select(index => index.ToString()).ToHashSet();
        foreach (int index in Enumerable.Range(0, result.Outcomes.Count)
                     .Where(index => result.Outcomes[index].Placement == "source-preserved"))
        {
            Require(result.Outcomes[index] is { Cover: "visible-source", CoverKind: "none" }
                && !result.Items.Any(item => item.RegionId == index.ToString()),
                $"{fixture.Id}/{index}: source preservation drew a partial replacement.");
            members.Add(index.ToString());
        }
        Verify(fixture with { Regions = fixture.Regions.Where(region => !members.Contains(region.Id)).ToArray() }, result);
        string layout = _progressiveProcessing ? "." : $" in {layoutClock.ElapsedMilliseconds} ms of layout.";
        Console.WriteLine($"PASS complete processing: {regions.Count} recognized regions reached {result.Items.Count(item => item.Kind == "caption")} captions{layout}");
    }

    private static void WritePlacementTrace(string directory, string name, IEnumerable<string> trace)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, name), trace);
    }

    private static void WriteFailureDiagnostics(string? directory, ProcessingInput input, BitmapSource frame,
        Box[]? detected, IReadOnlyList<TextRegion>? regions, string[]? translations, string stage, Exception error)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        SavePng(frame, Path.Combine(directory, input.Id + ".captured-view.png"));
        File.WriteAllText(Path.Combine(directory, input.Id + ".json"), JsonSerializer.Serialize(new {
            schemaVersion = 1,
            input.Id,
            mode = "complete-processing",
            commit = Commit(),
            captureTargetKind = "unknown",
            capturedViewEvidence = input.Id + ".captured-view.png",
            captureBounds = new[] { 0, 0, frame.PixelWidth, frame.PixelHeight },
            input.Dpi,
            input.Zoom,
            input.SourceLanguage,
            input.TargetLanguage,
            detectedRegions = detected,
            regions,
            translations,
            intendedPassages = input.IntendedPassages,
            stageOutcomes = input.IntendedPassages.Select(passage => new {
                passage.Id,
                observedStage = FailureStage(passage, detected, regions, stage)
            }),
            protectedArtwork = input.ProtectedArtwork,
            failureStage = stage,
            fallbackReason = error.Message
        }, _jsonOptions));
    }

    private static ReplayResult Replay(ReplayCase fixture, BitmapSource frame, bool performance = false,
        bool allowMissing = false, bool allowLayoutRejection = false, int? pendingRegionIndex = null,
        CaptionStyleProfile? overrideStyle = null, IReadOnlyList<CanonicalPassageResult>? canonical = null,
        IReadOnlyList<TextRegion>? observedRegions = null, ReadingSessionOptions? reading = null, bool pendingPatches = false,
        Action<string>? placementTrace = null, Action<double>? layoutMeasured = null,
        LocalTranslator? emphasisTranslator = null, CancellationToken cancellationToken = default)
    {
        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No primary display is available.");
        Require(fixture.Width <= screen.Width && fixture.Height <= screen.Height,
            $"{fixture.Id}: the synthetic captured view must fit the primary display.");
        var capture = new Drawing.Rectangle(screen.X, screen.Y, fixture.Width, fixture.Height);
        var regions = observedRegions?.ToArray() ?? fixture.Regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
            region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
            region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing)).ToArray();
        var overlay = new SubtitleOverlay { PlacementTrace = placementTrace };
        try
        {
            bool japaneseToThai = fixture.SourceLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                && fixture.TargetLanguage.StartsWith("th", StringComparison.OrdinalIgnoreCase);
            var mode = reading ?? _reading;
            var captionStyle = overrideStyle ?? CaptionStyles.ResolveInstalled(new CaptionStyleOptions(
                mode is not null || fixture.AutoStyle || fixture.Background == "colored-ink" ? CaptionRole.Auto : CaptionRole.Dialogue));
            captionStyle = captionStyle with { AutoStyling = mode?.AutoStyling ?? (fixture.AutoStyle || fixture.Background == "colored-ink") };
            SceneItem[]? pendingSnapshot = null;
            void VerifyPendingSource()
            {
                if (pendingRegionIndex is not int pendingIndex) return;
                var partialTranslations = fixture.Regions.Select((region, index) =>
                    index == pendingIndex ? "" : region.Translation).ToArray();
                RenderComplete(overlay, capture, regions, partialTranslations, SubtitleStyle.Overwrite, 6, frame,
                    japaneseToThai, allowMissingTranslations: true, captionStyle: captionStyle);
                overlay.UpdateLayout();
                var pendingTransform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)?.CompositionTarget?.TransformFromDevice
                    ?? throw new InvalidOperationException("Subtitle overlay has no display transform.");
                var pendingVisuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var pendingItems = pendingVisuals.Select(border => SceneItem.From(border, fixture, capture,
                    Forms.SystemInformation.VirtualScreen, pendingTransform)).ToArray();
                pendingSnapshot = pendingItems;
                Require(pendingItems.All(item => item.RegionId != fixture.Regions[pendingIndex].Id),
                    $"{fixture.Id}: a pending passage must not receive a caption or source cover.");
                if (fixture.AutoStyle && fixture.Regions[pendingIndex].PassageId is { } passage)
                {
                    Require(pendingItems.All(item => !fixture.Regions.Any(region => region.PassageId == passage
                        && region.Id == item.RegionId)), "A pending Auto passage must preserve every lobe until its full plan is ready.");
                    var retained = Enumerable.Range(0, regions.Length).Where(index => index != pendingIndex).ToArray();
                    RenderComplete(overlay, capture, retained.Select(index => regions[index]).ToArray(),
                        retained.Select(index => fixture.Regions[index].Translation).ToArray(),
                        SubtitleStyle.Overwrite, 6, frame, japaneseToThai, allowMissingTranslations: true, captionStyle: captionStyle);
                    Require(retained.Select((index, position) => (index, position))
                        .Where(item => regions[item.index].PassageId == passage)
                        .All(item => overlay.Outcomes[item.position].Placement == "pending"),
                        "A missing Auto sibling must stay pending on the same renderer before the complete passage arrives.");
                }
                var partial = Pixels(RenderCapturedView(frame, pendingVisuals, pendingItems,
                    fixture.Width, fixture.Height));
                var original = Pixels(frame);
                var pendingBounds = fixture.Regions[pendingIndex].Bounds.Drawing;
                for (int y = pendingBounds.Top; y < pendingBounds.Bottom; y++)
                {
                    int offset = (y * fixture.Width + pendingBounds.Left) * 4;
                    Require(original.AsSpan(offset, pendingBounds.Width * 4)
                        .SequenceEqual(partial.AsSpan(offset, pendingBounds.Width * 4)),
                        $"{fixture.Id}: another caption must preserve every pending source pixel.");
                }
            }
            VerifyPendingSource();
            if (pendingPatches)
            {
                var pending = regions.Select(region => region with { Cover = new RegionCover(region.Cover.Parts.Select(part =>
                    part with { Patch = part.Patch is PatchState.NotNeeded ? part.Patch : new PatchState.Pending() }).ToArray()) }).ToArray();
                RenderComplete(overlay, capture, pending, fixture.Regions.Select(region => region.Translation).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai, captionStyle: captionStyle);
                Require(overlay.Outcomes.All(outcome => outcome.CoverKind != "fallback-square"),
                    "Pending patches must not draw a fallback square in any reading mode.");
            }
            var measurement = performance ? BeginPerformanceMeasurement(fixture, frame, captionStyle, pendingRegionIndex) : null;
            if (measurement is not null) overlay.FrameComparisonMeasured = measurement.FrameComparisons.Add;
            var firstRender = Stopwatch.StartNew();
            PreparedCaptionStyles? exportedStyles = null;
            try
            {
                exportedStyles = RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai, allowMissingTranslations: allowMissing,
                    captionStyle: captionStyle, canonicalPassages: canonical, emphasisTranslator: emphasisTranslator,
                    source: fixture.SourceLanguage, target: fixture.TargetLanguage, cancellationToken: cancellationToken);
            }
            catch (SubtitleLayoutException) when (allowLayoutRejection)
            {
                // These two protection cases have no safe margin; rejection must leave the source untouched.
                Require(((Canvas)overlay.Content).Children.Count == 0,
                    "Rejected artwork or pending-ink placement must not leave a partial caption layer.");
            }
            overlay.UpdateLayout();
            firstRender.Stop();
            layoutMeasured?.Invoke(firstRender.Elapsed.TotalMilliseconds);
            _processingMeasurement?.Record("wpf-render-layout-complete", new { durationTicks = firstRender.ElapsedTicks, durationMilliseconds = firstRender.Elapsed.TotalMilliseconds });
            if (measurement is not null) measurement.FirstRenderMilliseconds = firstRender.Elapsed.TotalMilliseconds;
            if (performance)
            {
                Console.WriteLine($"TIMING {fixture.Id}: {(pendingRegionIndex is null ? "first layout" : "progressive completion")}={firstRender.Elapsed.TotalMilliseconds:F2} ms.");
                var translations = fixture.Regions.Select(region => region.Translation).ToArray();
                var elapsed = new double[RepeatedSampleCount];
                for (int iteration = 0; iteration < elapsed.Length; iteration++)
                {
                    var nextFrame = frame.Clone();
                    nextFrame.Freeze();
                    var watch = Stopwatch.StartNew();
                    RenderComplete(overlay, capture, regions, translations, SubtitleStyle.Overwrite, 6, nextFrame,
                        japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                    overlay.UpdateLayout();
                    watch.Stop();
                    elapsed[iteration] = watch.Elapsed.TotalMilliseconds;
                    measurement?.RepeatedMilliseconds.Add(elapsed[iteration]);
                    frame = nextFrame;
                }
                overlay.FrameComparisonMeasured = null;
                RecordPerformanceMeasurement(measurement);
                Array.Sort(elapsed);
                Console.WriteLine($"TIMING {fixture.Id}: repeated captured view n={elapsed.Length}; median={elapsed[RepeatedSampleCount / 2]:F2} ms; p95={Percentile(elapsed, 0.95):F2} ms; worst={elapsed[^1]:F2} ms.");
                Require(elapsed[RepeatedSampleCount / 2] <= RepeatedMedianBudgetMilliseconds,
                    $"{fixture.Id}: median repeated-view layout must fit one 60 Hz frame ({RepeatedMedianBudgetMilliseconds:F2} ms), observed {elapsed[RepeatedSampleCount / 2]:F2} ms.");
            }
            var canvas = (Canvas)overlay.Content;
            var desktop = Forms.SystemInformation.VirtualScreen;
            var transform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).EnsureHandle())?.CompositionTarget?.TransformFromDevice
                ?? throw new InvalidOperationException("Subtitle overlay has no display transform.");
            var visuals = canvas.Children.OfType<Border>().ToArray();
            if (overrideStyle?.Effect == CaptionEffect.None)
                Require(visuals.Select(border => border.Child).OfType<TextBlock>().All(text => text.Effect is null),
                    "An explicit no-effect caption style must not introduce an outline or shadow.");
            var items = visuals.Select(border => SceneItem.From(border, fixture, capture, desktop, transform)).ToArray();
            if (overrideStyle is not null)
                foreach (var item in items.Where(item => item.Kind == "caption"))
                {
                    Require(!overrideStyle.TypefaceExplicit || item.Typeface == overrideStyle.Typeface,
                        "Every renderer path must preserve the resolved explicit family.");
                    Require(!overrideStyle.WeightExplicit || item.FontWeight == overrideStyle.Weight.ToString(),
                        "Every renderer path must preserve explicit weight, including Normal.");
                    Require(!overrideStyle.ForegroundExplicit || item.Foreground == overrideStyle.Foreground.ToString(),
                        "Every renderer path must preserve explicit foreground, including black.");
                }
            if (measurement is not null) measurement.EffectiveFonts = items.Where(item => item.Kind == "caption")
                .Select(item => item.Typeface).Distinct().ToArray();
            var outcomes = overlay.Outcomes.ToArray();
            if (fixture.LocalHeadings is { Length: > 0 } headings)
            {
                foreach (string id in headings)
                {
                    int index = Array.FindIndex(fixture.Regions, region => region.Id == id);
                    Require(items.Any(item => item.RegionId == id && item.Kind == "caption"
                        && item.FallbackReason != "readable-margin"),
                        $"{fixture.Id}/{id}: the live heading still fell back to a margin caption.");
                    var heading = visuals.Single(border => Equals(border.Tag, index) && border.Child is TextBlock);
                    var text = (TextBlock)heading.Child;
                    var paint = (text as OutlinedTextBlock)?.Paint;
                    Require(paint is not null
                        ? paint is { End: not null, Inner: { Width: > 0, Color.A: 255 },
                            Glow: { Radius: > 0, Opacity: > 0, Color.A: > 0 } }
                        : text.Foreground is LinearGradientBrush && text.Background is DrawingBrush
                            && text.Effect is System.Windows.Media.Effects.DropShadowEffect,
                        $"{fixture.Id}/{id}: heading needs a sampled fill, solid glyph stroke and glow; "
                        + $"paint={paint}, foreground={text.Foreground}, background={text.Background}, effect={text.Effect}, "
                        + $"outcome={outcomes[index]}.");
                }
                RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                overlay.UpdateLayout();
                Require(visuals.Where(border => border.Child is TextBlock).All(border => canvas.Children.Contains(border)),
                    $"{fixture.Id}: unchanged headings must reuse their visuals.");
            }
            if (fixture.SourceInkPoints is not null || fixture.WhiteSourceCoverPoints is not null)
            {
                var coverIndices = Enumerable.Range(0, items.Length).Where(i => items[i].Kind == "cover").ToArray();
                var covered = Pixels(RenderCapturedView(frame, coverIndices.Select(i => visuals[i]).ToArray(),
                    coverIndices.Select(i => items[i]).ToArray(), fixture.Width, fixture.Height));
                foreach (var point in fixture.SourceInkPoints ?? Array.Empty<Box>())
                    Require(!(covered[(point.Y * fixture.Width + point.X) * 4 + 1] > 175
                        && covered[(point.Y * fixture.Width + point.X) * 4 + 1]
                            > covered[(point.Y * fixture.Width + point.X) * 4] + 60),
                        $"{fixture.Id}: original heading ink remains at {point.X},{point.Y} before drawing Thai: "
                        + string.Join(",", covered.Skip((point.Y * fixture.Width + point.X) * 4).Take(4)));
                foreach (var point in fixture.WhiteSourceCoverPoints ?? Array.Empty<Box>())
                {
                    int pixel = (point.Y * fixture.Width + point.X) * 4;
                    Require(covered[pixel] == 255 && covered[pixel + 1] == 255 && covered[pixel + 2] == 255,
                        $"{fixture.Id}: original bubble lettering remains at {point.X},{point.Y} before drawing captions: "
                        + string.Join(",", covered.AsSpan(pixel, 4).ToArray()));
                }
            }
            // The saved-view benchmark needs the live layout and digest, without another full-resolution raster.
            if (layoutMeasured is not null) return new ReplayResult(items, "", frame, outcomes);
            if (_coverOnlyPath is not null)
            {
                var covers = Enumerable.Range(0, items.Length).Where(index => items[index].Kind == "cover").ToArray();
                SavePng(RenderCapturedView(frame, covers.Select(index => visuals[index]).ToArray(),
                    covers.Select(index => items[index]).ToArray(), fixture.Width, fixture.Height), _coverOnlyPath);
            }
            var rendered = RenderCapturedView(frame, visuals, items, fixture.Width, fixture.Height);
            if (pendingRegionIndex is not null)
            {
                RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                overlay.UpdateLayout();
                var repeatedVisuals = canvas.Children.OfType<Border>().ToArray();
                var repeatedItems = repeatedVisuals.Select(border => SceneItem.From(border, fixture, capture,
                    desktop, transform)).ToArray();
                Require(JsonSerializer.Serialize(items.OrderBy(item => item.Kind).ThenBy(item => item.RegionId))
                    == JsonSerializer.Serialize(repeatedItems.OrderBy(item => item.Kind).ThenBy(item => item.RegionId)),
                    $"{fixture.Id}: repeated completed captions changed geometry, text or style.");
                Require(Pixels(rendered).AsSpan().SequenceEqual(Pixels(RenderCapturedView(frame,
                    repeatedVisuals, repeatedItems, fixture.Width, fixture.Height))),
                    $"{fixture.Id}: repeated completed captions changed rendered pixels.");
                VerifyPendingSource();
            }
            if (fixture.Background == "bubble" && !allowMissing)
            {
                var obstructed = BuildFrame(fixture with { Background = "dense-margins" });
                var translations = fixture.Regions.Select(region => region.Translation).ToArray();
                RenderComplete(overlay, capture, regions, translations, SubtitleStyle.Overwrite, 6, obstructed,
                    japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                overlay.UpdateLayout();
                var overArt = canvas.Children.OfType<Border>().ToArray();
                Require(!overArt.Any(border => border.Uid == "association-badge")
                    && Enumerable.Range(0, regions.Length).All(index => overArt.Any(border => Equals(border.Tag, index)
                        && border.Child is TextBlock { FontSize: >= 12 })),
                    "Readable text over artwork must be typeset on the page over its source, never as side text.");
                RenderComplete(overlay, capture, regions, translations, SubtitleStyle.Overwrite, 6, frame,
                    japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                overlay.UpdateLayout();
                var restored = canvas.Children.OfType<Border>()
                    .Select(border => SceneItem.From(border, fixture, capture, desktop, transform)).ToArray();
                Require(JsonSerializer.Serialize(restored) == JsonSerializer.Serialize(items),
                    "A changed captured view with available bubble space must restore complete captions inside the bubble.");
            }
            if (fixture.LocalHeadings is { Length: > 0 })
            {
                var custom = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto,
                    Foreground: "#0066FF", Effect: CaptionEffect.None)) with { AutoStyling = captionStyle.AutoStyling };
                RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai, captionStyle: custom);
                overlay.UpdateLayout();
                foreach (var text in canvas.Children.OfType<Border>()
                    .Where(border => border.Tag is int index && fixture.LocalHeadings.Contains(fixture.Regions[index].Id))
                    .Select(border => border.Child).OfType<TextBlock>())
                    Require(text.Foreground is SolidColorBrush color && color.Color == Color.FromRgb(0, 102, 255)
                        && text.Effect is null && text.Background is null
                        && ((text as OutlinedTextBlock)?.Paint is not { } paint
                            || paint.Start == color.Color && paint.End is null && paint.Middle is null
                                && paint.Inner is null && paint.Outer is null && paint.Glow is null && paint.Shadow is null),
                        $"{fixture.Id}: explicit color and no-effect settings must replace the automatic treatment.");
                if (fixture.Background == "display-band")
                {
                    RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                        SubtitleStyle.Overwrite, 6, frame, japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                    var changedPixels = Pixels(frame);
                    foreach (var region in fixture.Regions)
                        Paint(changedPixels, fixture.Width, fixture.Height, region.Bounds.Drawing,
                            (_, _) => ((byte)248, (byte)248, (byte)248));
                    var changed = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
                        PixelFormats.Bgra32, null, changedPixels, fixture.Width * 4);
                    changed.Freeze();
                    RenderComplete(overlay, capture, regions, fixture.Regions.Select(region => region.Translation).ToArray(),
                        SubtitleStyle.Overwrite, 6, changed, japaneseToThai, captionStyle: captionStyle, canonicalPassages: canonical);
                    overlay.UpdateLayout();
                    Require(canvas.Children.OfType<Border>().Select(border => border.Child).OfType<TextBlock>()
                        .All(text => text.Foreground is not LinearGradientBrush
                            && (text as OutlinedTextBlock)?.Paint?.End is null),
                        $"{fixture.Id}: changing source pixels must invalidate the old display treatment.");
                }
                overlay.Clear();
                Require(canvas.Children.Count == 0 && !overlay.IsVisible,
                    $"{fixture.Id}: Stop must clear the styled caption layer.");
            }
            string hash = Convert.ToHexString(SHA256.HashData(Pixels(rendered)));
            return new ReplayResult(items, hash, rendered, outcomes, pendingSnapshot, exportedStyles?.Export(regions));
        }
        finally { CloseReplayOverlay(overlay); }
    }

    private static void VerifyKeptTitle()
    {
        var region = new RegionFixture("title", new Box(0, 0, 1, 1), "見出し", "", TitleUnreadable: true);
        var fixture = new ReplayCase("kept-title", "title", 1, 1, 96, 1, "ja", "th", "local-capture",
            new[] { region }, Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>());
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        var empty = new ReplayResult(Array.Empty<SceneItem>(), "", image, Array.Empty<CaptionOutcome>());
        Verify(fixture, empty);
        foreach (string kind in new[] { "caption", "cover" })
        {
            var item = new SceneItem(kind, region.Id, region.Bounds, "x", Array.Empty<string>(), "", "", 12, "", "", null);
            bool rejected = false;
            try { Verify(fixture, empty with { Items = new[] { item } }); }
            catch (InvalidOperationException) { rejected = true; }
            Require(rejected, $"A kept title must reject a {kind}.");
        }
        bool missingRejected = false;
        try { Verify(fixture with { Regions = new[] { region with { TitleUnreadable = false } } }, empty); }
        catch (InvalidOperationException) { missingRejected = true; }
        Require(missingRejected, "A translated region must still require a caption.");
        foreach (var ineligible in new[] {
            region with { TitleUnreadable = false, TextCompleteness = SourceCompleteness.Incomplete },
            region with { TitleUnreadable = false, PassageId = "joined", PassageCount = 2,
                MembershipConfidence = PassageMembershipConfidence.Unknown }
        })
        {
            var sourceFixture = fixture with { Regions = new[] { ineligible } };
            Verify(sourceFixture, empty);
            foreach (string kind in new[] { "caption", "cover" })
            {
                bool rejected = false;
                try { Verify(sourceFixture, empty with { Items = new[] {
                    new SceneItem(kind, region.Id, region.Bounds, "x", Array.Empty<string>(), "", "", 12, "", "", null) } }); }
                catch (InvalidOperationException) { rejected = true; }
                Require(rejected, "Source-ineligible text must reject captions and covers.");
            }
            using var coverage = JsonDocument.Parse(JsonSerializer.Serialize(SourceCoverage(sourceFixture)));
            Require(coverage.RootElement.GetProperty("sourceIneligibleRegions").GetInt32() == 1,
                "Source-ineligible text must remain counted separately.");
        }
        var left = new SceneItem("caption", "left", new Box(10, 20, 175, 124), "x", Array.Empty<string>(), "", "", 12, "", "", null);
        var right = left with { RegionId = "right", Bounds = new Box(184, 0, 164, 328),
            GlyphGeometry = new GlyphGeometry(new HardFootprint(194.43, 10, 140, 300, 0), 12, false, 12, false) };
        Require(!PaintedCollision(left, right), "Overlapping hosts with separated hard glyphs must not collide.");
        Require(PaintedCollision(left, right with { GlyphGeometry = null }), "Missing geometry must retain conservative rectangles.");
        Require(PaintedCollision(left, right with { Background = "#FFFFFFFF" }), "Opaque backing overlap must fail.");
        Require(PaintedCollision(left, right with { GlyphGeometry = right.GlyphGeometry with {
            HardFootprint = new HardFootprint(184, 10, 140, 300, 0) } }), "Real hard glyph overlap must fail.");
    }

    private static bool[] TranslationEligibility(ReplayCase fixture) => TextRegion.TranslationReady(
        fixture.Regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
            region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
            region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing)).ToArray());

    private static object SourceCoverage(ReplayCase fixture)
    {
        var eligible = TranslationEligibility(fixture);
        int kept = fixture.Regions.Count(region => region.LatinDisposition == "latin-kept" || region.TitleUnreadable);
        int ineligible = fixture.Regions.Where((region, index) => !eligible[index]
            && region.LatinDisposition != "latin-kept" && !region.TitleUnreadable).Count();
        return new { totalRegions = fixture.Regions.Length, sourceIneligibleRegions = ineligible,
            keptSourceRegions = kept, translationEligibleRegions = fixture.Regions.Length - kept - ineligible };
    }

    private static Geometry PaintedGeometry(SceneItem item)
    {
        var box = item.Bounds;
        var host = new RectangleGeometry(new Rect(box.X, box.Y, box.Width, box.Height));
        if (item.GlyphGeometry is not { HardFootprint: var hard }) return host;
        var glyph = new RectangleGeometry(new Rect(hard.X, hard.Y, hard.Width, hard.Height)) {
            Transform = new RotateTransform(hard.AngleDeg, hard.X + hard.Width / 2, hard.Y + hard.Height / 2)
        };
        // Unknown or visible backing remains an obstacle, including translucent reading cards.
        if (string.IsNullOrEmpty(item.Background) || item.Background == "#00FFFFFF" || item.Background == "#00000000") return glyph;
        return Geometry.Combine(host, glyph, GeometryCombineMode.Union, null);
    }

    private static bool PaintedCollision(SceneItem first, SceneItem second) =>
        Geometry.Combine(PaintedGeometry(first), PaintedGeometry(second), GeometryCombineMode.Intersect, null)
            .GetArea() > 0;

    private static void Verify(ReplayCase fixture, ReplayResult result)
    {
        if (fixture.Background == "bubble")
        {
            var pixels = Pixels(result.Rendered);
            foreach (var point in new[] { new Drawing.Point(293, 128), new Drawing.Point(293, 277) })
            {
                int offset = (point.Y * fixture.Width + point.X) * 4;
                Require(pixels[offset] == 255 && pixels[offset + 1] == 255 && pixels[offset + 2] == 255,
                    $"Enclosed bubble {fixture.Id}: source lettering outside the detection must be covered with white paper ({point}: {pixels[offset]},{pixels[offset + 1]},{pixels[offset + 2]}).");
            }
            var source = Pixels(BuildFrame(fixture));
            for (int y = 0; y < fixture.Height; y++)
            for (int x = 0; x < fixture.Width; x++)
                if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) >= 0.94)
                {
                    int offset = (y * fixture.Width + x) * 4;
                    Require(source.AsSpan(offset, 4).SequenceEqual(pixels.AsSpan(offset, 4)),
                        "Enclosed bubble: outline and exterior artwork must remain unchanged.");
                }
        }
        var image = new Drawing.Rectangle(0, 0, fixture.Width, fixture.Height);
        Require(result.Items.All(item => image.Contains(item.Bounds.Drawing)),
            $"{fixture.Id}: caption layer escaped the captured view.");
        var eligible = TranslationEligibility(fixture);
        for (int regionIndex = 0; regionIndex < fixture.Regions.Length; regionIndex++)
        {
            var region = fixture.Regions[regionIndex];
            if (region.LatinDisposition == "latin-kept" || region.TitleUnreadable)
            {
                Require(!result.Items.Any(item => item.RegionId == region.Id && item.Kind is "caption" or "cover"),
                    $"{fixture.Id}/{region.Id}: kept source acquired a caption or cover.");
                continue;
            }
            if (!eligible[regionIndex])
            {
                Require(string.IsNullOrEmpty(region.Translation)
                    && !result.Items.Any(item => item.RegionId == region.Id && item.Kind is "caption" or "cover"),
                    $"{fixture.Id}/{region.Id}: source-ineligible region acquired a translation, caption or cover.");
                continue;
            }
            var caption = result.Items.SingleOrDefault(item => item.Kind == "caption" && item.RegionId == region.Id);
            Require(caption is not null, $"{fixture.Id}/{region.Id}: translation did not reach a caption.");
            Require(SameCaptionText(caption!.Text, region.Translation),
                $"{fixture.Id}/{region.Id}: rendered text was shortened or changed.");
            Require(caption.FontSize >= 12, $"{fixture.Id}/{region.Id}: normal Thai caption fell below 12 DIP.");
            Require(caption.Lines.Length == 0 || !string.IsNullOrWhiteSpace(caption.Lines[0]) && !string.IsNullOrWhiteSpace(caption.Lines[^1]),
                $"{fixture.Id}/{region.Id}: a caption must not open or close on a blank line.");
            if (fixture.LocalHeadings?.Contains(region.Id) == true)
                Require(caption.FallbackReason is null && caption.Bounds.Drawing.IntersectsWith(region.Bounds.Drawing),
                    $"{fixture.Id}/{region.Id}: reference heading must be typeset at its source, not in a margin.");
            if (fixture.Background == "dark")
                Require(caption.Foreground == "#FFFFFFFF", "Dark source fill needs a contrasting light caption.");
            if (fixture.Background == "colored-ink")
                Require(ColorConverter.ConvertFromString(caption.Foreground) is Color ink
                    && Math.Abs(ink.R - 200) <= 2 && Math.Abs(ink.G - 32) <= 2 && Math.Abs(ink.B - 64) <= 2,
                    "Automatic caption style must retain the actual red glyph core within two anti-alias sampling levels: " + caption.Foreground);
            var container = fixture.TextContainers.SingleOrDefault(value => value.RegionId == region.Id);
            if (container?.RequireCaptionInside == true)
            {
                Require(container.Bounds.Drawing.Contains(caption.Bounds.Drawing),
                    $"{fixture.Id}/{region.Id}: caption escaped its annotated text container.");
                Require(result.Items.Where(item => item.Kind == "cover" && item.RegionId == region.Id)
                    .All(item => container.Bounds.Drawing.Contains(item.Bounds.Drawing)),
                    $"{fixture.Id}/{region.Id}: source cover escaped its annotated text container.");
            }
        }
        var captions = result.Items.Where(item => item.Kind == "caption").ToArray();
        Require(!captions.Where((caption, index) => captions.Skip(index + 1)
                .Any(other => PaintedCollision(caption, other))).Any(),
            $"{fixture.Id}: captions collided.");
        var labels = result.Items.Where(item => item.Kind is "caption" or "association-badge").ToArray();
        Require(!labels.Where((label, index) => labels.Skip(index + 1)
                .Any(other => PaintedCollision(label, other))).Any(),
            $"{fixture.Id}: an association badge collided with a caption or badge.");
        Require(result.Items.Where(item => item.Kind == "association-badge").All(badge => captions.Any(caption
                => caption.RegionId == badge.RegionId && caption.FallbackReason == "readable-margin")),
            $"{fixture.Id}: an association badge has no margin caption.");
        foreach (var protectedArea in fixture.ProtectedArtwork)
            Require(result.Items.All(item => !item.Bounds.Drawing.IntersectsWith(protectedArea.Bounds.Drawing)),
                $"{fixture.Id}: caption layer intersected protected artwork {protectedArea.Id}.");
        if (fixture.ExpectMarginCaption)
        {
            Require(captions.Where(item => item.FallbackReason == "readable-margin")
                    .All(item => item.FontSize >= 16 && item.Foreground == "#FF000000"
                        && item.Background == "#FFFFFFFF"),
                $"{fixture.Id}: side captions need at least 16 DIP and opaque black-on-white reading cards.");
            Require(result.Items.Any(item => item.Kind == "caption" && item.FallbackReason == "readable-margin"),
                $"{fixture.Id}: dense content did not use its readable margin.");
            // Text that fits on the page in a box stays there; only regions moved to the margin carry a badge.
            Require(captions.Where(item => item.FallbackReason == "readable-margin").All(caption => result.Items.Count(item =>
                    item.Kind == "association-badge" && item.RegionId == caption.RegionId) == 1),
                $"{fixture.Id}: every margin caption needs exactly one associated badge.");
        }
        if (fixture.ExpectColoredCaption)
            Require(result.Items.Where(item => item.Kind == "caption").All(item => item.Background != "#FFFFFFFF"),
                $"{fixture.Id}: colored balloon was replaced with a broad white caption.");
        foreach (var passage in fixture.IntendedPassages)
        {
            string stage = Stage(fixture, result, passage);
            Require(stage == passage.ExpectedStage,
                $"{fixture.Id}/{passage.Id}: expected {passage.ExpectedStage}, observed {stage}.");
        }
    }

    private static void WriteDiagnostics(string directory, ReplayCase fixture, BitmapSource frame,
        ReplayResult result, string mode)
    {
        Directory.CreateDirectory(directory);
        SavePng(frame, Path.Combine(directory, fixture.Id + ".captured-view.png"));
        SavePng(result.Rendered, Path.Combine(directory, fixture.Id + ".rendered.png"));
        var report = new {
            fixture.SchemaVersion,
            fixture.Id,
            mode,
            commit = Commit(),
            captureTargetKind = mode == "fixed-text" ? "selected-area" : "unknown",
            capturedViewEvidence = fixture.Id + ".captured-view.png",
            captureBounds = new[] { 0, 0, fixture.Width, fixture.Height },
            fixture.Dpi,
            fixture.Zoom,
            fixture.SourceLanguage,
            fixture.TargetLanguage,
            regions = fixture.Regions,
            sourceCoverage = SourceCoverage(fixture),
            layoutOutcomes = result.Outcomes,
            preparedStyling = result.PreparedStyling,
            semanticAccuracy = "unreviewed",
            detectedRegions = fixture.DetectedRegions,
            intendedPassages = fixture.IntendedPassages,
            stageOutcomes = fixture.IntendedPassages.Select(passage => new {
                passage.Id,
                observedStage = Stage(fixture, result, passage)
            }),
            textContainers = fixture.TextContainers,
            protectedArtwork = fixture.ProtectedArtwork,
            captions = result.Items,
            result.RenderHash
        };
        File.WriteAllText(Path.Combine(directory, fixture.Id + ".json"), JsonSerializer.Serialize(report, _jsonOptions));
    }

    private static BitmapSource BuildFrame(ReplayCase fixture)
    {
        var pixels = new byte[checked(fixture.Width * fixture.Height * 4)];
        for (int y = 0; y < fixture.Height; y++)
        for (int x = 0; x < fixture.Width; x++)
        {
            (byte r, byte g, byte b) = fixture.Background switch {
                "dark" => ((byte)24, (byte)24, (byte)24),
                "colored" => ((byte)176, (byte)32, (byte)81),
                "gradient" => ((byte)(68 + 18 * x / fixture.Width), (byte)(98 + 18 * x / fixture.Width), (byte)(170 + 18 * x / fixture.Width)),
                "navigation-gutters" when x < 300 || x >= fixture.Width - 300 => ((byte)120, (byte)120, (byte)120),
                "navigation-gutters" => (x / 12 + y / 12) % 2 == 0
                    ? ((byte)30, (byte)30, (byte)30) : ((byte)225, (byte)225, (byte)225),
                "dense-margins-window-border" when x < 8 || x >= fixture.Width - 16 => ((byte)24, (byte)24, (byte)24),
                "dense-margins" or "dense-margins-window-border" when x < 170 || x >= fixture.Width - 170 => ((byte)120, (byte)120, (byte)120),
                "dense-margins" or "dense-margins-window-border" when (x / 12 + y / 12) % 2 == 0 => ((byte)30, (byte)30, (byte)30),
                "dense-margins" or "dense-margins-window-border" => ((byte)225, (byte)225, (byte)225),
                _ => ((byte)248, (byte)248, (byte)248)
            };
            Set(pixels, fixture.Width, x, y, r, g, b);
        }
        foreach (var area in fixture.ProtectedArtwork)
            Paint(pixels, fixture.Width, fixture.Height, area.Bounds.Drawing, (x, y) =>
                (x / 5 + y / 5) % 2 == 0 ? ((byte)25, (byte)65, (byte)105) : ((byte)210, (byte)160, (byte)40));
        if (fixture.Background is "bubble" or "small-bubble")
        {
            var bubble = fixture.TextContainers[0].Bounds.Drawing;
            Paint(pixels, fixture.Width, fixture.Height, bubble, (x, y) => {
                double radius = Math.Pow((x - bubble.Left - bubble.Width / 2d) / (bubble.Width / 2d), 2)
                    + Math.Pow((y - bubble.Top - bubble.Height / 2d) / (bubble.Height / 2d), 2);
                return radius >= 0.94 && radius <= 1 ? ((byte)18, (byte)18, (byte)18)
                    : ((byte)248, (byte)248, (byte)248);
            });
            if (fixture.Background == "bubble")
            {
                Paint(pixels, fixture.Width, fixture.Height, new Drawing.Rectangle(291, 123, 4, 12),
                    (_, _) => ((byte)18, (byte)18, (byte)18));
                Paint(pixels, fixture.Width, fixture.Height, new Drawing.Rectangle(291, 272, 4, 12),
                    (_, _) => ((byte)223, (byte)223, (byte)223));
            }
        }
        foreach (var region in fixture.Regions)
        {
            var box = region.Bounds.Drawing;
            if (fixture.Background == "display-band" && region.Id == "headline")
                Paint(pixels, fixture.Width, fixture.Height, box,
                    (_, _) => ((byte)250, (byte)40, (byte)85));
            if (fixture.Background == "colored-ink") continue;
            for (int x = box.Left + 4; x < box.Right - 3; x += 8)
                Paint(pixels, fixture.Width, fixture.Height,
                    new Drawing.Rectangle(x, box.Top + 5, 3, Math.Max(1, box.Height - 10)), (_, _) =>
                        fixture.Background == "display-band" && region.Id == "headline" ? ((byte)255, (byte)235, (byte)50)
                        : fixture.Background == "dark" ? ((byte)248, (byte)248, (byte)248)
                        : fixture.Background == "colored-ink" ? ((byte)200, (byte)32, (byte)64)
                        : ((byte)18, (byte)18, (byte)18));
        }
        if (fixture.Background == "display-band")
            Paint(pixels, fixture.Width, fixture.Height, new Drawing.Rectangle(330, 194, 7, 12),
                (_, _) => ((byte)250, (byte)40, (byte)85));
        var frame = BitmapSource.Create(fixture.Width, fixture.Height, fixture.Dpi, fixture.Dpi,
            PixelFormats.Bgra32, null, pixels, fixture.Width * 4);
        frame.Freeze();
        if (fixture.Background == "colored-ink")
        {
            // Actual source glyph contours provide the color-positive control. Repeated
            // long 3px bars are not generic glyph evidence and must not relax production qualification.
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawImage(frame, new Rect(0, 0, fixture.Width, fixture.Height));
                foreach (var region in fixture.Regions)
                {
                    var ink = new SolidColorBrush(Color.FromRgb(200, 32, 64));
                    var text = new FormattedText("H H H", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface("Tahoma"), 20, ink, 1);
                    drawing.DrawGeometry(ink, null, text.BuildGeometry(new Point(region.Bounds.X + 4, region.Bounds.Y + 20)));
                }
            }
            var glyphFrame = new RenderTargetBitmap(fixture.Width, fixture.Height, 96, 96, PixelFormats.Pbgra32);
            glyphFrame.Render(visual); glyphFrame.Freeze(); return glyphFrame;
        }
        return frame;
    }

    private static RenderTargetBitmap RenderCapturedView(BitmapSource frame, IReadOnlyList<Border> visuals,
        IReadOnlyList<SceneItem> items, int width, int height)
    {
        var drawingVisual = new DrawingVisual();
        using (var drawing = drawingVisual.RenderOpen())
        {
            drawing.DrawImage(frame, new Rect(0, 0, width, height));
            for (int i = 0; i < visuals.Count; i++)
            {
                var visual = visuals[i];
                var extent = PaintedVisualExtent(visual);
                var viewbox = extent;
                var offset = VisualTreeHelper.GetOffset(visual);
                viewbox.Offset(offset.X, offset.Y);
                double scaleX = items[i].Bounds.Width / visual.RenderSize.Width;
                double scaleY = items[i].Bounds.Height / visual.RenderSize.Height;
                drawing.DrawRectangle(new VisualBrush(visual) { Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.Absolute, Viewbox = viewbox }, null,
                    new Rect(items[i].Bounds.X + extent.X * scaleX, items[i].Bounds.Y + extent.Y * scaleY,
                        extent.Width * scaleX, extent.Height * scaleY));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawingVisual);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[checked(converted.PixelWidth * converted.PixelHeight * 4)];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
    }

    private static BitmapSource ToBitmapSource(Drawing.Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        stream.Position = 0;
        var source = new BitmapImage();
        source.BeginInit(); source.CacheOption = BitmapCacheOption.OnLoad; source.StreamSource = stream; source.EndInit();
        source.Freeze();
        return source;
    }

    private static void SavePng(BitmapSource bitmap, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    private static void Paint(byte[] pixels, int width, int height, Drawing.Rectangle rectangle,
        Func<int, int, (byte R, byte G, byte B)> color)
    {
        var clipped = Drawing.Rectangle.Intersect(new Drawing.Rectangle(0, 0, width, height), rectangle);
        for (int y = clipped.Top; y < clipped.Bottom; y++)
        for (int x = clipped.Left; x < clipped.Right; x++)
        {
            var (r, g, b) = color(x, y);
            Set(pixels, width, x, y, r, g, b);
        }
    }

    private static void Set(byte[] pixels, int width, int x, int y, byte r, byte g, byte b)
    {
        int offset = (y * width + x) * 4;
        pixels[offset] = b; pixels[offset + 1] = g; pixels[offset + 2] = r; pixels[offset + 3] = 255;
    }

    // A line break may stand for the space it replaced (display fits trim it there); a space dropped inside a line still fails.
    private static bool SameCaptionText(string? text, string? translation)
    {
        if (CaptionText(text) == translation) return true;
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        return translation is not null && lines.Length > 1
            && System.Text.RegularExpressions.Regex.IsMatch(translation, "^" + string.Join(" ?", lines.Select(System.Text.RegularExpressions.Regex.Escape)) + "$");
    }

    private static string CaptionText(string? text)
    {
        string value = (text ?? "").Replace("\r", "").Replace("\n", "");
        int separator = value.IndexOf(". ", StringComparison.Ordinal);
        return separator > 0 && value[..separator].All(char.IsDigit) ? value[(separator + 2)..] : value;
    }

    private static string Stage(ReplayCase fixture, ReplayResult result, PassageFixture passage)
    {
        if (passage.RegionId is not null && fixture.Regions.FirstOrDefault(region => region.Id == passage.RegionId) is { } matched)
        {
            var contract = fixture.Regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
                region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
                region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing)).ToArray();
            int index = Array.FindIndex(fixture.Regions, region => region.Id == matched.Id);
            if (!TextRegion.TranslationReady(contract)[index]) return "unresolved-passage";
        }
        if (passage.RegionId is not null)
            return result.Items.Any(item => item.Kind == "caption" && item.RegionId == passage.RegionId)
                ? "caption-complete" : "caption-placement-failure";
        if (passage.Bounds is not { } intended || fixture.DetectedRegions is null)
            return "unresolved-before-recognized-text";
        var detected = fixture.DetectedRegions.Where(bounds => bounds.Drawing.IntersectsWith(intended.Drawing)).ToArray();
        if (detected.Length == 0) return "detection-miss";
        bool grouped = detected.Any(region => fixture.IntendedPassages.Count(other => other.Bounds is { } bounds
            && region.Drawing.IntersectsWith(bounds.Drawing)) > 1);
        if (grouped) return "region-grouping-error";
        return fixture.Regions.Any(region => region.Bounds.Drawing.IntersectsWith(intended.Drawing))
            ? "recognition-error" : "unreadable-region";
    }

    private static string FailureStage(PassageFixture passage, Box[]? detected,
        IReadOnlyList<TextRegion>? regions, string failedStage)
    {
        if (regions is not null)
        {
            int index = regions.Select((region, position) => (region, position)).Where(item => SameSourceText(item.region.Text, passage.SourceText))
                .Select(item => item.position).DefaultIfEmpty(-1).First();
            if (index >= 0 && !TextRegion.TranslationReady(regions)[index]) return "unresolved-passage";
        }
        if (regions?.Any(region => SameSourceText(region.Text, passage.SourceText)) == true)
            return failedStage == "translation" ? "translation-failure" : "caption-placement-failure";
        if (passage.Bounds is not { } intended || detected is null)
            return "unresolved-before-recognized-text";
        var detectedMatches = detected.Where(bounds => bounds.Drawing.IntersectsWith(intended.Drawing)).ToArray();
        if (detectedMatches.Length == 0) return "detection-miss";
        return regions?.Any(region => region.Bounds.IntersectsWith(intended.Drawing)) == true
            ? "recognition-error" : "unreadable-region";
    }

    private static string Commit()
    {
        try
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            start.ArgumentList.Add("rev-parse"); start.ArgumentList.Add("HEAD");
            using var process = Process.Start(start);
            string value = process?.StandardOutput.ReadToEnd().Trim() ?? "unknown";
            process?.WaitForExit();
            return process?.ExitCode == 0 ? value : "unknown";
        }
        catch { return "unknown"; }
    }

    private static T Read<T>(string path) where T : class
        => JsonSerializer.Deserialize<T>(File.ReadAllText(path), _jsonOptions)
            ?? throw new InvalidDataException($"Could not read {path}.");

    private static string? Value(string[] args, string option)
    {
        int index = Array.IndexOf(args, option);
        if (index < 0) return null;
        if (index + 1 >= args.Length) throw new ArgumentException($"{option} needs a value.");
        return args[index + 1];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record ReplaySuite(int SchemaVersion, ReplayCase[] Cases);
    private sealed record ReplayCase(string Id, string DefectClass, int Width, int Height, double Dpi, double Zoom,
        string SourceLanguage, string TargetLanguage, string Background, RegionFixture[] Regions,
        ContainerFixture[] TextContainers, ProtectedFixture[] ProtectedArtwork, PassageFixture[] IntendedPassages,
        bool ExpectMarginCaption = false, bool ExpectColoredCaption = false, Box[]? DetectedRegions = null,
        string? CapturedView = null, bool AutoStyle = false, string[]? LocalHeadings = null,
        Box[]? SourceInkPoints = null, Box[]? WhiteSourceCoverPoints = null, string? ProgressiveRegion = null)
    {
        public int SchemaVersion => 1;
    }
    private sealed record RegionFixture(string Id, Box Bounds, string RecognizedText, string Translation,
        string? PassageId = null, int PassageOrder = 0, int PassageCount = 1,
        SourceCompleteness TextCompleteness = SourceCompleteness.Complete, SourceCompleteness ContainerCompleteness = SourceCompleteness.Unknown,
        PassageMembershipEvidence MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
        PassageMembershipConfidence MembershipConfidence = PassageMembershipConfidence.Confirmed, string? SourceAssociationId = null, Box? SourceEvidenceBounds = null,
        CoverPartFixture[]? CoverParts = null, string? LatinDisposition = null,
        string? OwnershipKind = null, string? OwnershipReason = null, bool TitleUnreadable = false,
        TitleSubstitution? TitleSubstitution = null, double? RecognitionScore = null, AccentLineFixture[]? AccentLines = null,
        ScriptEvidence? ScriptEvidence = null);
    private sealed record AccentLineFixture(string Text, Box Bounds, bool Vertical);
    private static string? _coverOnlyPath;
    private sealed record CoverPartFixture(Box Core, Box Lettering, string PatchState, string? Failure,
        string? CleaningMaskRef = null, CleaningInfo? Cleaning = null);
    private sealed record ContainerFixture(string RegionId, Box Bounds, bool RequireCaptionInside = false);
    private sealed record ProtectedFixture(string Id, Box Bounds);
    private sealed record PassageFixture(string Id, string SourceText, string? RegionId, string ExpectedStage, Box? Bounds = null);
    private sealed record ProcessingInput(string Id, string CapturedView, double Dpi, double Zoom,
        string SourceLanguage, string TargetLanguage, PassageFixture[] IntendedPassages, ProtectedFixture[] ProtectedArtwork,
        bool AutoStyle = false, string? WindowTitle = null);
    private sealed record Box(int X, int Y, int Width, int Height)
    {
        public Drawing.Rectangle Drawing => new(X, Y, Width, Height);
        public static Box From(Drawing.Rectangle value) => new(value.X, value.Y, value.Width, value.Height);
    }
    private sealed class BoxConverter : JsonConverter<Box>
    {
        public override Box Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("A box must be [x,y,width,height].");
            reader.Read(); int x = reader.GetInt32(); reader.Read(); int y = reader.GetInt32();
            reader.Read(); int width = reader.GetInt32(); reader.Read(); int height = reader.GetInt32();
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw new JsonException("A box needs four values.");
            return new Box(x, y, width, height);
        }

        public override void Write(Utf8JsonWriter writer, Box value, JsonSerializerOptions options)
        {
            writer.WriteStartArray(); writer.WriteNumberValue(value.X); writer.WriteNumberValue(value.Y);
            writer.WriteNumberValue(value.Width); writer.WriteNumberValue(value.Height); writer.WriteEndArray();
        }
    }
    private sealed record ReplayResult(IReadOnlyList<SceneItem> Items, string RenderHash, BitmapSource Rendered,
        IReadOnlyList<CaptionOutcome> Outcomes, IReadOnlyList<SceneItem>? PendingItems = null, JsonElement? PreparedStyling = null);
    private sealed record SceneItem(string Kind, string? RegionId, Box Bounds, string? Text, string[] Lines,
        string Typeface, string FontWeight, double FontSize, string Foreground, string Background,
        string? FallbackReason, Box? PaintedBounds = null, string? Treatment = null, string? Effect = null, string? Outline = null,
        GlyphGeometry? GlyphGeometry = null, Box? DrawnBounds = null)
    {
        public static SceneItem From(Border border, ReplayCase fixture, Drawing.Rectangle capture,
            Drawing.Rectangle desktop, Matrix transform)
        {
            int x = (int)Math.Round(Canvas.GetLeft(border) / transform.M11) + desktop.X - capture.X;
            int y = (int)Math.Round(Canvas.GetTop(border) / transform.M22) + desktop.Y - capture.Y;
            int width = (int)Math.Round(border.Width / transform.M11);
            int height = (int)Math.Round(border.Height / transform.M22);
            int index = border.Tag is int value ? value : -1;
            string? regionId = index >= 0 && index < fixture.Regions.Length ? fixture.Regions[index].Id : null;
            var text = border.Child as TextBlock;
            string kind = text is null ? "cover"
                : border.Uid == "association-badge" ? "association-badge" : "caption";
            var bounds = new Box(x, y, width, height);
            var drawn = text is null ? (Rect?)null : SubtitleOverlay.DrawnCaptionBounds(border);
            string? fallback = kind == "caption" && border.Parent is Panel parent
                && parent.Children.OfType<Border>().Any(other => other.Uid == "association-badge" && Equals(other.Tag, border.Tag))
                ? "readable-margin" : null;
            return new SceneItem(kind, regionId, bounds, text?.Text,
                text?.Text.Replace("\r", "").Split('\n') ?? Array.Empty<string>(),
                text?.FontFamily.Source ?? "", text?.FontWeight.ToString() ?? "", text?.FontSize ?? 0,
                text?.Foreground?.ToString() ?? "", border.Background?.ToString() ?? "", fallback,
                _inspectPaintedBounds ? PaintedBoundsFor(border, bounds) : null, string.IsNullOrEmpty(border.Uid) ? null : border.Uid,
                text?.Effect?.GetType().Name, text is OutlinedTextBlock { Paint.Inner: { Width: > 0 } inner } ? inner.Color.ToString()
                    : text is OutlinedTextBlock { StrokeWidth: > 0 } outlined ? outlined.Stroke?.ToString() : null,
                text is OutlinedTextBlock fitted && fitted.Tag is DisplayFit fit ? GlyphGeometryFor(fitted, border, bounds, transform, fit) : null,
                drawn is { } actual ? new Box((int)Math.Round(actual.X / transform.M11) + desktop.X - capture.X,
                    (int)Math.Round(actual.Y / transform.M22) + desktop.Y - capture.Y,
                    (int)Math.Round(actual.Width / transform.M11), (int)Math.Round(actual.Height / transform.M22)) : null);
        }
    }

    private sealed record HardFootprint(double X, double Y, double Width, double Height, double AngleDeg);
    private sealed record GlyphGeometry(HardFootprint HardFootprint, double LetterHeightPx, bool ClippedMarks,
        double PageBodyFontSize, bool FitLimited, double? CapturePixelsPerDip = null);
    private static GlyphGeometry GlyphGeometryFor(OutlinedTextBlock text, Border border, Box box, Matrix scale, DisplayFit fit)
    {
        Rect hard = text.HardLetteringBounds();
        if (text.Effect is System.Windows.Media.Effects.DropShadowEffect shadow)
        {
            var effect = hard;
            effect.Inflate(shadow.BlurRadius, shadow.BlurRadius);
            double angle = shadow.Direction * Math.PI / 180;
            effect.Offset(Math.Cos(angle) * shadow.ShadowDepth, -Math.Sin(angle) * shadow.ShadowDepth);
            hard.Union(effect);
        }
        else if (text.Effect is System.Windows.Media.Effects.BlurEffect blur)
            hard.Inflate(blur.Radius, blur.Radius);
        GeneralTransform actual = text.TransformToAncestor(border);
        Point origin = actual.Transform(new Point()), x = actual.Transform(new Point(1, 0)), y = actual.Transform(new Point(0, 1));
        var matrix = new Matrix(x.X - origin.X, x.Y - origin.Y, y.X - origin.X, y.Y - origin.Y, origin.X, origin.Y);
        Geometry fill = text.BuildTextGeometry();
        if (Environment.GetEnvironmentVariable("T19_FIT_TRACE") == "1")
        {
            double ppd = VisualTreeHelper.GetDpi(text).PixelsPerDip;
            var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
            var native = new FormattedText(text.Text.Replace("\r", ""), text.Language.GetEquivalentCulture(),
                text.FlowDirection, typeface, text.FontSize, text.Foreground, ppd) {
                TextAlignment = text.TextAlignment,
                MaxTextWidth = Math.Max(1, text.ActualWidth - text.Padding.Left - text.Padding.Right),
                LineHeight = text.LineHeight
            };
            var nominal = new FormattedText(text.Text.Replace("\r", ""), text.Language.GetEquivalentCulture(),
                text.FlowDirection, typeface, 100, Brushes.Black, 1) { LineHeight = 105 };
            Console.WriteLine("T19-FIT-TRACE " + JsonSerializer.Serialize(new {
                text.Text, RenderFontSize = text.FontSize, PixelsPerDip = ppd, text.ActualWidth, text.ActualHeight,
                text.Padding, SlotWidth = native.MaxTextWidth, NominalAdvance = nominal.WidthIncludingTrailingWhitespace,
                OriginBounds = native.BuildGeometry(new Point()).Bounds,
                PaddedBounds = native.BuildGeometry(new Point(text.Padding.Left, text.Padding.Top)).Bounds,
                FillBounds = fill.Bounds, HardBounds = hard, fit.Ink, fit.Width, fit.Height, FitFontSize = fit.FontSize,
                fit.PadLeft, fit.PadTop, fit.PadRight, fit.PadBottom, fit.Compression, Box = box
            }));
        }
        var inBorder = new GeometryGroup { Transform = new MatrixTransform(matrix) };
        inBorder.Children.Add(fill);
        // A layout clip can fully contain the lettering. Slot overflow alone also does not
        // establish clipping: fitted captions deliberately disable their layout-slot clip.
        bool clipped = EscapesGlyphClip(fill, VisualTreeHelper.GetClip(text))
            || EscapesGlyphClip(inBorder, VisualTreeHelper.GetClip(border));
        HardFootprint footprint = TransformHardFootprint(hard, matrix, box, scale, out double letterScale);
        return new(footprint, text.LineLetterHeight() * letterScale, clipped, fit.BodySize * scale.M22,
            fit.Steps.Contains("fit-limited", StringComparison.Ordinal), 1 / scale.M22);
    }

    private static bool EscapesGlyphClip(Geometry fill, Geometry? clip)
        => clip is not null && !Geometry.Combine(fill, clip, GeometryCombineMode.Exclude, null,
            .001, ToleranceType.Absolute).IsEmpty();

    private static HardFootprint TransformHardFootprint(Rect hard, Matrix actual, Box box, Matrix scale, out double letterScale)
    {
        // Use the visual's actual affine transform, including arrangement, border padding,
        // and LayoutTransform. A failed display fit can take a rotated base-caption path.
        var capture = new Matrix(actual.M11 / scale.M11, actual.M12 / scale.M22,
            actual.M21 / scale.M11, actual.M22 / scale.M22, actual.OffsetX / scale.M11, actual.OffsetY / scale.M22);
        double angle = Math.Atan2(capture.M12, capture.M11) * 180 / Math.PI;
        var unrotated = new Matrix(capture.M11, capture.M12, capture.M21, capture.M22, 0, 0);
        unrotated.Rotate(-angle);
        Rect aligned = new MatrixTransform(unrotated).TransformBounds(hard);
        Point center = capture.Transform(new Point(hard.X + hard.Width / 2, hard.Y + hard.Height / 2));
        // The letter height excludes horizontal compression/skew, in the lettering's own axes.
        letterScale = Math.Abs(unrotated.M22);
        return new(box.X + center.X - aligned.Width / 2, box.Y + center.Y - aligned.Height / 2,
            aligned.Width, aligned.Height, angle);
    }

    private static void VerifyGlyphGeometryMeasurements()
    {
        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-8;
        var ink = new RectangleGeometry(new Rect(2, 3, 20, 10));
        Require(!EscapesGlyphClip(ink, null)
            && !EscapesGlyphClip(ink, new RectangleGeometry(new Rect(0, 0, 30, 20)))
            && !EscapesGlyphClip(ink, new RectangleGeometry(new Rect(2, 3, 20, 10))),
            "A missing or containing clip does not clip marks.");
        Require(EscapesGlyphClip(ink, new RectangleGeometry(new Rect(2, 3, 19, 10))),
            "A one-pixel clipped glyph edge must fail.");
        var hole = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, 30, 20)), new RectangleGeometry(new Rect(10, 5, 2, 2)));
        Require(EscapesGlyphClip(ink, hole), "Clip bounds cannot hide an interior clipping hole.");
        var shifted = new GeometryGroup { Transform = new TranslateTransform(7, 11) };
        shifted.Children.Add(ink);
        Require(!EscapesGlyphClip(shifted, new RectangleGeometry(new Rect(0, 0, 30, 25)))
            && EscapesGlyphClip(shifted, new RectangleGeometry(new Rect(0, 0, 28, 25))),
            "Border clips are evaluated after the arranged child offset.");
        var box = new Box(100, 200, 100, 100);
        HardFootprint arranged = TransformHardFootprint(ink.Bounds, new Matrix(1, 0, 0, 1, 7, 11), box,
            new Matrix(2, 0, 0, 3, 0, 0), out double arrangedLetter);
        Require(Near(arranged.X, 104.5) && Near(arranged.Y, 204.66666666666667)
            && Near(arranged.Width, 10) && Near(arranged.Height, 3.3333333333333333)
            && Near(arranged.AngleDeg, 0) && Near(arrangedLetter, .3333333333333333),
            "Arranged offset and capture scaling must be included exactly once.");
        HardFootprint turned = TransformHardFootprint(ink.Bounds, new Matrix(0, 1, -1, 0, 40, 50), box,
            Matrix.Identity, out double turnedLetter);
        Require(Near(turned.X, 122) && Near(turned.Y, 257) && Near(turned.Width, 20)
            && Near(turned.Height, 10) && Near(turned.AngleDeg, 90) && Near(turnedLetter, 1),
            "A rotated fallback must report its actual angle and oriented dimensions.");
        var fitted = Matrix.Identity;
        fitted.Scale(.85, 1); fitted.Skew(10, 0); fitted.Rotate(15); fitted.Translate(40, 50);
        HardFootprint compressed = TransformHardFootprint(ink.Bounds, fitted, box, Matrix.Identity, out double fittedLetter);
        Require(Near(compressed.Width, 18.76326980708465) && Near(compressed.Height, 10)
            && Near(compressed.AngleDeg, 15) && Near(fittedLetter, 1),
            "The actual transform retains compression/skew without inflating letter height.");
    }
}
