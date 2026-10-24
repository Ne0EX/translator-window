using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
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
