using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Color = System.Windows.Media.Color;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

internal static partial class Program
{
    private static void CheckDeliveredBandPaint()
    {
        const int width = 360, height = 160;
        var bounds = new Rectangle(40, 50, 280, 60);
        var pink = Color.FromRgb(230, 40, 60);
        var yellow = Color.FromRgb(255, 230, 30);
        var highlight = Color.FromRgb(255, 205, 50);
        using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var canvas = Graphics.FromImage(page))
        {
            canvas.Clear(System.Drawing.Color.White);
            using var bandBrush = new SolidBrush(System.Drawing.Color.FromArgb(pink.R, pink.G, pink.B));
            canvas.FillRectangle(bandBrush, bounds);
            using var topBrush = new SolidBrush(System.Drawing.Color.FromArgb(yellow.R, yellow.G, yellow.B));
            using var bottomBrush = new SolidBrush(System.Drawing.Color.FromArgb(highlight.R, highlight.G, highlight.B));
            for (int x = 70; x <= 220; x += 75)
            {
                canvas.FillRectangle(topBrush, x, 60, 20, 20);
                canvas.FillRectangle(bottomBrush, x, 80, 20, 20);
            }
        }
        using var clean = new Bitmap(page);
        using (var canvas = Graphics.FromImage(clean))
            // A broad reconstruction can change band art independently of the yellow source lettering.
            for (int x = 100; x <= 250; x += 75)
            {
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 60, 8, 40);
                canvas.FillRectangle(System.Drawing.Brushes.White, x + 16, 60, 8, 40);
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 76, 24, 8);
            }
        byte[] Pixels(Bitmap image)
        {
            var result = new byte[width * height * 4];
            var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data.Scan0, result, 0, result.Length); } finally { image.UnlockBits(data); }
            return result;
        }
        var original = Pixels(page); var rebuilt = Pixels(clean);
        var support = new bool[width * height];
        var labels = new byte[bounds.Width * bounds.Height];
        for (int y = bounds.Top; y < bounds.Bottom; y++) for (int x = bounds.Left; x < bounds.Right; x++)
            if (original[(y * width + x) * 4] != rebuilt[(y * width + x) * 4])
            { support[y * width + x] = true; labels[(y - bounds.Top) * bounds.Width + x - bounds.Left] = 1; }
        var raw = SourceStyleMeasurements.MeasurePatch(original, rebuilt, width, height, support: support);
        Require(raw is { PatchEvidence: true, Foreground: var rawFill } && rawFill == pink,
            "Changed band art independently measures as pink, so this fixture exercises the fill overwrite hazard.");
        var sourceBand = DisplayLettering.MeasureBand(original, width, height, bounds, default, measureGeometry: true);
        Require(sourceBand is { LetterHeight: 40, Ink: var sourceInk, Highlight: var sourceHighlight }
            && sourceInk == yellow && sourceHighlight == highlight,
            "The unchanged source establishes yellow gradient lettering and 40px band geometry.");
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, original, width * 4);
        frame.Freeze();
        using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
        var delivered = InpaintedArt.Accept(page, bounds, payload.RootElement);
        Require(delivered is PatchState.Delivered, "The band reconstruction is accepted through the normal delivery boundary.");
        var local = new Rectangle(0, 0, bounds.Width, bounds.Height);
        var region = new TextRegion("ABC", bounds) {
            Cover = RegionCover.Single(new CoverPart(local, local, delivered)),
            StyleSupport = new OwnershipMask(bounds, labels) };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var prepared = overlay.PrepareCaptionStylesAsync(frame, new[] { region }, new[] { "test" },
                new SourceStyleEvidence?[] { null }, profile, default).GetAwaiter().GetResult();
            Require(prepared.Evidence[0] is { Role: LetteringRole.Banner, RoleCue: "display-band", PatchEvidence: true,
                    Foreground: var actualInk, ForegroundGradient: var gradient, Fill: { } fill }
                && actualInk == yellow && gradient == (yellow, highlight)
                && fill.Stops.SequenceEqual(new[] { yellow, highlight }) && fill.AngleDeg == 90
                && prepared.Profiles[0].Foreground == yellow,
                "A delivered pink patch cannot overwrite independently sampled yellow band fill or gradient.");
            Console.WriteLine("PASS: delivered pink art preserves independently sampled yellow band gradient.");
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }
}
