using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static ReadingSessionOptions? _reading;

    private static ReadingSessionOptions ParseReading(string value)
    {
        var parts = value.Split(':');
        return parts switch {
            ["fast"] => new(false, false),
            ["best"] => new(true, true),
            ["custom", "on" or "off", "on" or "off"] => new(parts[1] == "on", parts[2] == "on"),
            _ => throw new ArgumentException("--reading requires fast, best, or custom:<inpaint>:<style> (on|off).")
        };
    }

    private static void VerifyReadingCombinations(string? diagnostics)
    {
        VerifyBaseContrast(diagnostics);
        VerifyDisplayPanel(diagnostics);
        VerifyCopiedCover(diagnostics);
        Require(ParseReading("fast") == new ReadingSessionOptions(false, false)
            && ParseReading("best") == new ReadingSessionOptions(true, true)
            && ParseReading("custom:on:off") == new ReadingSessionOptions(true, false)
            && ParseReading("custom:off:on") == new ReadingSessionOptions(false, true), "Replay mode switches must stay independent.");
        foreach (string invalid in new[] { "", "quality", "custom:on", "custom:yes:off", "fast:on", "custom:on:off:off" })
        {
            bool rejected = false;
            try { ParseReading(invalid); } catch (ArgumentException) { rejected = true; }
            Require(rejected, "Malformed reading modes must fail before starting workers.");
        }
        Require(AppOrder(Array.Empty<string>()) && AppOrder(new[] { "--processing-progressive" }) && !AppOrder(new[] { "--processing-step-by-step" }),
            "Processing must follow the app's order unless the step-by-step control is asked for.");
        bool bothRejected = false;
        try { AppOrder(new[] { "--processing-progressive", "--processing-step-by-step" }); } catch (InvalidOperationException) { bothRejected = true; }
        Require(bothRejected, "Asking for both processing orders must fail before starting workers.");
        var core = new Drawing.Rectangle(280, 90, 40, 120);
        var lettering = new Drawing.Rectangle(275, 85, 50, 130);
        var fixture = new ReplayCase("reading-free-art", "reading-combinations", 600, 300, 96, 1, "ja", "th", "private",
            new[] { new RegionFixture("free", Box.From(core), "本文", "ข้อความ") },
            Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var pixels = new byte[600 * 300 * 4];
        var clean = new byte[pixels.Length];
        for (int y = 0; y < 300; y++)
        for (int x = 0; x < 600; x++)
        {
            bool art = x is >= 200 and < 400 && y is >= 40 and < 260;
            byte ground = !art ? (byte)255 : (byte)(40 + (y - 40) * 4 / 5);
            bool ink = x is >= 288 and < 312 && y is >= 96 and < 200 && (y - 96) % 22 < 4 || art && x is >= 283 and < 285;
            byte shade = ink ? (byte)0 : ground;
            Set(pixels, 600, x, y, shade, shade, shade);
            Set(clean, 600, x, y, ground, ground, ground);
        }
        var frame = BitmapSource.Create(600, 300, 96, 96, PixelFormats.Bgra32, null, pixels, 2400);
        frame.Freeze();
        using var pageBytes = new MemoryStream();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(frame)); encoder.Save(pageBytes);
        using var page = new Drawing.Bitmap(pageBytes);
        var cleanFrame = BitmapSource.Create(600, 300, 96, 96, PixelFormats.Bgra32, null, clean, 2400);
        using var patchBytes = new MemoryStream();
        var patch = new PngBitmapEncoder();
        patch.Frames.Add(BitmapFrame.Create(new CroppedBitmap(cleanFrame, new Int32Rect(275, 85, 50, 130))));
        patch.Save(patchBytes);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 275, y = 85, png = Convert.ToBase64String(patchBytes.ToArray()) }));
        var sheet = new System.Collections.Generic.List<BitmapSource> { frame };
        foreach (string mode in new[] { "fast", "best", "custom:on:off", "custom:off:on" })
        {
            InpaintedArt.Clear();
            var reading = ParseReading(mode);
            PatchState state = reading.Inpainting ? InpaintedArt.Accept(page, lettering, payload.RootElement)
                : new PatchState.Missing(PatchFailure.Disabled);
            Require(!reading.Inpainting || state is PatchState.Delivered, "The recorded art patch must pass validation.");
            var region = new TextRegion("本文", core, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) {
                Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 120), new(-5, -5, 50, 130), state))
            };
            var sample = fixture with { Id = fixture.Id + "-" + mode.Replace(':', '-') };
            var result = Replay(sample, frame, observedRegions: new[] { region }, reading: reading, pendingPatches: true);
            var caption = result.Items.Single(item => item.Kind == "caption");
            var outcome = result.Outcomes.Single();
            Require(caption.Background == "#00FFFFFF" && caption.Treatment == "caption-outline",
                "Free text must be transparent over the decided cover in every reading mode.");
            Require(reading.AutoStyling || caption.Foreground == "#FF000000" && caption.Outline == "#FFFFFFFF"
                && outcome.CaptionBranch == "base-bare" && outcome.StyleEvidence is null,
                "Base free text is literal black on a white outline, without automatic style evidence.");
            Require(outcome.CoverKind == (reading.Inpainting ? "inpainted" : "fallback-square"),
                "Inpainting and styling switches must not change each other's decisions.");
            var white = result.Items.Where(item => item.Kind == "cover" && item.Background == "#FFFFFFFF").ToArray();
            Require(white.Length == (reading.Inpainting ? 0 : 1)
                && white.All(item => item.Treatment == "cover-fallback")
                && (reading.Inpainting || outcome.CoverReason == "disabled"),
                "Every opaque white free-text cover must be a fallback square with its literal failure reason.");
            var fresh = Replay(sample, frame, observedRegions: new[] { region }, reading: reading);
            Require(result.RenderHash == fresh.RenderHash, "Pending-to-final patches must match a fresh final render.");
            var custom = Replay(sample, frame, observedRegions: new[] { region }, reading: reading,
                overrideStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#FFFF0000", Effect: CaptionEffect.None)));
            Require(custom.Items.Single(item => item.Kind == "caption") is
                { Foreground: "#FFFF0000", Background: "#00FFFFFF", Effect: null, Outline: null },
                "Explicit red and Effect None must win without adding a plate, stroke or halo.");
            sheet.Add(result.Rendered);
            if (diagnostics is not null) WriteDiagnostics(diagnostics, sample, frame, result, "reading-combinations");
        }
        InpaintedArt.Clear();
        if (diagnostics is not null)
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
                for (int i = 0; i < sheet.Count; i++) drawing.DrawImage(sheet[i], new Rect(i * 600, 0, 600, 300));
            var combined = new RenderTargetBitmap(3000, 300, 96, 96, PixelFormats.Pbgra32); combined.Render(visual);
            SavePng(combined, Path.Combine(diagnostics, "reading-free-art-source-fast-best-custom-on-off-custom-off-on.png"));
        }
        Console.WriteLine("PASS reading-combinations: four modes, progressive covers, transparent base, explicit red/None and reasoned white fallbacks.");
    }

    private static void VerifyDisplayPanel(string? diagnostics)
    {
        var regions = new[] {
            new RegionFixture("body-a", new Box(80, 100, 100, 70), "本文文字", "ข้อความ"),
            new RegionFixture("body-b", new Box(240, 100, 100, 70), "本文文字", "ข้อความ"),
            new RegionFixture("body-c", new Box(400, 100, 100, 70), "本文文字", "ข้อความ"),
            new RegionFixture("display", new Box(650, 170, 70, 235), "大文字", "เอ่อ…เก่งจังเลย") };
        var fixture = new ReplayCase("reading-display-panel", "reading-combinations", 900, 600, 96, 1, "ja", "th", "private",
            regions, Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 900, 600));
            drawing.DrawRectangle(Brushes.Black, null, new Rect(600, 30, 3, 540));
            drawing.DrawRectangle(Brushes.Black, null, new Rect(760, 30, 3, 540));
            foreach (var region in regions)
            {
                bool display = region.Id == "display";
                for (int glyph = 0; glyph < 3; glyph++)
                {
                    int x = region.Bounds.X + 8 + (display ? 0 : glyph * 20);
                    int y = region.Bounds.Y + 8 + (display ? glyph * 72 : 0);
                    int w = display ? 40 : 12, h = display ? 60 : 18, stroke = display ? 10 : 3;
                    drawing.DrawRectangle(Brushes.Black, null, new Rect(x, y, stroke, h));
                    drawing.DrawRectangle(Brushes.Black, null, new Rect(x + w - stroke, y, stroke, h));
                    drawing.DrawRectangle(Brushes.Black, null, new Rect(x, y + h / 2 - stroke / 2, w, stroke));
                }
            }
        }
        var frame = new RenderTargetBitmap(900, 600, 96, 96, PixelFormats.Pbgra32); frame.Render(visual); frame.Freeze();
        var sourceStyles = new SourceStyleCache(); sourceStyles.BeginFrame(frame);
        var pixels = Pixels(frame);
        Require(regions.Select(region => sourceStyles.Get(pixels, 900, 600, region.Bounds.Drawing, default).LetterHeight)
            .SequenceEqual(new double?[] { 18, 18, 18, 60 }), "The panel fixture needs three body controls and independently measured display glyphs.");
        var result = Replay(fixture, frame, reading: new ReadingSessionOptions(false, true));
        var caption = result.Items.Single(item => item.Kind == "caption" && item.RegionId == "display");
        double bodySize = result.Items.Where(item => item.Kind == "caption" && item.RegionId != "display").Max(item => item.FontSize);
        Require(result.Outcomes[3].MeasuredStyle?.Role == LetteringRole.Title && caption.FontSize >= bodySize * 1.5
            && caption.Bounds.X >= 603 && caption.Bounds.X + caption.Bounds.Width <= 760,
            $"Display lettering must shrink or reflow inside panel rules, got {caption.Bounds} at {caption.FontSize}: {result.Outcomes[3]}.");
        if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "reading-combinations");
        Console.WriteLine("PASS reading-display-panel: enlarged source lettering stays within panel rules.");
    }

    private static void VerifyCopiedCover(string? diagnostics)
    {
        const int width = 440, height = 300;
        var core = new Drawing.Rectangle(140, 100, 160, 70);
        var fixture = new ReplayCase("reading-copied-cover", "reading-combinations", width, height, 96, 1, "ja", "th", "private",
            new[] { new RegionFixture("light", Box.From(core), "明文字", "ข้อความ") },
            Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        { byte shade = (byte)(140 + y % 2 * 32); Set(pixels, width, x, y, shade, shade, shade); }
        for (int glyph = 0; glyph < 3; glyph++)
        {
            int start = 160 + glyph * 42;
            for (int y = 119; y < 153; y++) for (int x = start - 1; x < start + 25; x++)
                if (x < start + 9 || x >= start + 15 || y is >= 131 and < 141) Set(pixels, width, x, y, 0, 0, 0);
            for (int y = 120; y < 152; y++) for (int x = start; x < start + 24; x++)
                if (x < start + 8 || x >= start + 16 || y is >= 132 and < 140) Set(pixels, width, x, y, 252, 253, 238);
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
        var region = new TextRegion("明文字", core, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) {
            Cover = RegionCover.Single(new CoverPart(new(0, 0, 160, 70), new(-8, -8, 176, 86), new PatchState.Missing(PatchFailure.Disabled))) };
        var result = Replay(fixture, frame, observedRegions: new[] { region }, reading: new ReadingSessionOptions(false, true));
        var caption = result.Items.Single(item => item.Kind == "caption");
        Require(result.Outcomes.Single() is { CoverKind: "fallback-square", StyleEvidence: { } evidence }
            && evidence.Contains("cover-contrast") && caption.Foreground == "#FF000000" && caption.Outline != "#FF000000",
            $"Copied pale lettering on a white fallback must retain a dark fill and light outline, got {caption} / {result.Outcomes.Single()}.");
        var baseResult = Replay(fixture, frame, observedRegions: new[] { region }, reading: new ReadingSessionOptions(false, false));
        Require(baseResult.Outcomes.Single().CoverKind == "fallback-square"
            && !(baseResult.Outcomes.Single().StyleEvidence?.Contains("cover-contrast") ?? false),
            "Base lettering on the same fallback must not claim an automatic source-colour correction.");
        if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "reading-combinations");
        Console.WriteLine("PASS reading-copied-cover: source glyph colour is contrasted against the drawn fallback; base mode reports no automatic correction.");
    }

    private static void VerifyBaseContrast(string? diagnostics)
    {
        // sRGB 62/64 straddle linear luminance .05; sRGB 124 is approximately .2.
        foreach (var (shade, foreground, outline, reason) in new[] {
                     (30, "#FFFFFFFF", "#FF000000", "near-black-ground"),
                     (62, "#FFFFFFFF", "#FF000000", "near-black-ground"),
                     (64, "#FF000000", "#FFFFFFFF", (string?)null),
                     (124, "#FF000000", "#FFFFFFFF", (string?)null) })
        {
            var fixture = new ReplayCase("reading-base-contrast-" + shade, "reading-combinations", 600, 420, 96, 1, "ja", "th", "private",
                new[] { new RegionFixture("free", new Box(260, 155, 72, 92), "本文", "ข้อความ") },
                Array.Empty<ContainerFixture>(), Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);
            var pixels = new byte[600 * 420 * 4];
            for (int y = 0; y < 420; y++) for (int x = 0; x < 600; x++)
            {
                bool ink = x is >= 264 and < 329 && y is >= 160 and < 242 && (x - 264) % 8 < 3;
                byte value = ink ? (byte)248 : (byte)shade;
                Set(pixels, 600, x, y, value, value, value);
            }
            var frame = BitmapSource.Create(600, 420, 96, 96, PixelFormats.Bgra32, null, pixels, 2400);
            frame.Freeze();
            var result = Replay(fixture, frame, reading: ReadingSessionOptions.Fast);
            var caption = result.Items.Single(item => item.Kind == "caption");
            if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "reading-combinations");
            Require(caption.Foreground == foreground && caption.Outline == outline && caption.Background == "#00FFFFFF"
                && result.Outcomes.Single() is { CaptionBranch: "base-bare" } outcome && outcome.StyleEvidence == reason,
                $"Base contrast on sRGB {shade} must be {foreground}/{outline}, transparent, with reason {reason ?? "none"}; got {caption.Foreground}/{caption.Outline}, {caption.Background}, {result.Outcomes.Single()}.");
            if (shade == 30)
            {
                var custom = Replay(fixture, frame, reading: ReadingSessionOptions.Fast,
                    overrideStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#FFFF0000", Effect: CaptionEffect.None)));
                Require(custom.Items.Single(item => item.Kind == "caption") is
                    { Foreground: "#FFFF0000", Background: "#00FFFFFF", Effect: null, Outline: null }
                    && custom.Outcomes.Single().StyleEvidence is null,
                    "Explicit red and None override the near-black contrast floor.");
                var noEffect = Replay(fixture, frame, reading: ReadingSessionOptions.Fast,
                    overrideStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto, Effect: CaptionEffect.None)));
                Require(noEffect.Items.Single(item => item.Kind == "caption") is
                    { Foreground: "#FFFFFFFF", Effect: null, Outline: null },
                    "Explicit None must survive the automatic near-black fill.");
            }
        }
        Console.WriteLine("PASS reading-base-contrast: near-black white/black, mid-grey black/white, 0.05 boundary and Custom overrides.");
    }
}
