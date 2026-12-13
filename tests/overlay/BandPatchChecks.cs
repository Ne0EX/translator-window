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
    // The page around a colour plate is not the ground of the lettering on the plate.
    private static void CheckPlateReconstructionKept()
    {
        const int width = 300, height = 200;
        var plate = new Rectangle(60, 50, 180, 100);
        var lettering = Rectangle.Inflate(plate, 20, 20);
        (byte B, byte G, byte R) Accepted(Action<Graphics> source, Action<Graphics> reconstruction)
        {
            using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var canvas = Graphics.FromImage(page)) { canvas.Clear(System.Drawing.Color.White); source(canvas); }
            using var clean = new Bitmap(page);
            using (var canvas = Graphics.FromImage(clean)) reconstruction(canvas);
            var pixels = new byte[width * height * 4];
            var data = page.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); } finally { page.UnlockBits(data); }
            using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
            var found = InpaintedArt.Accept(page, lettering, payload.RootElement) is PatchState.Delivered delivered
                ? InpaintedArt.Find(delivered.ArtKey, pixels, width, height, lettering) : null;
            Require(found is not null, "The plate test reconstruction is accepted and found again.");
            var (bounds, bgra, _) = found!.Value;
            int at = ((plate.Y + 10 - bounds.Y) * bounds.Width + plate.X + 10 - bounds.X) * 4;
            return (bgra[at], bgra[at + 1], bgra[at + 2]);
        }
        try
        {
            using var ground = new SolidBrush(System.Drawing.Color.FromArgb(230, 135, 127));
            using var paler = new SolidBrush(System.Drawing.Color.FromArgb(244, 196, 191));
            var kept = Accepted(canvas => {
                canvas.FillRectangle(ground, plate);
                for (int x = 80; x <= 200; x += 40) canvas.FillRectangle(System.Drawing.Brushes.White, x, 80, 20, 40);
            }, canvas => canvas.FillRectangle(paler, plate));
            Require(kept == (191, 196, 244),
                "A plate smaller than its lettering box keeps the delivered reconstruction: the white page around it is not its ground.");
            using var residue = new SolidBrush(System.Drawing.Color.FromArgb(200, 200, 200));
            var stroke = new Rectangle(plate.X + 8, plate.Y, 6, plate.Height);
            var repaired = Accepted(canvas => canvas.FillRectangle(System.Drawing.Brushes.Black, stroke),
                canvas => canvas.FillRectangle(residue, stroke));
            Require(repaired == (255, 255, 255), "On its own paper a faded stroke in the reconstruction is still repaired to the paper.");
            Console.WriteLine("PASS: a plate under lettering keeps its reconstruction; residue on paper is repaired.");
        }
        finally { InpaintedArt.Clear(); }
    }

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
        Require(raw is null,
            "Changed band art matching the surrounding ground must be rejected as lettering fill.");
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
            Require(prepared.Evidence[0] is { Role: LetteringRole.Banner, RoleCue: "display-band",
                    Foreground: var actualInk, ForegroundGradient: var gradient }
                && actualInk == yellow && gradient == (yellow, highlight)
                && prepared.Profiles[0].Foreground == yellow,
                "A delivered pink patch cannot overwrite independently sampled yellow band fill or gradient.");
            Console.WriteLine("PASS: delivered pink art preserves independently sampled yellow band gradient.");
            var failed = region with { TitleSubstitution = new TitleSubstitution("ABC", "ABC", 0, 0, "plate-title-unreadable") };
            var plateStyle = overlay.PrepareCaptionStylesAsync(frame, new[] { failed }, new[] { "test" },
                new SourceStyleEvidence?[] { null }, profile, default).GetAwaiter().GetResult().Profiles[0];
            Require(plateStyle is { Plate: not null, Paint: { Inner: null, Outer: null, Glow: not null } }
                && plateStyle.Paint.Start == yellow,
                "A coloured backing band proves a bright core and soft support, not a solid outline around every caption glyph.");
            var nextPlate = overlay.PrepareCaptionStylesAsync(frame, new[] { failed }, new[] { "another result" },
                new SourceStyleEvidence?[] { null }, profile, default).GetAwaiter().GetResult().Profiles[0].Plate;
            Require(ReferenceEquals(plateStyle.Plate, nextPlate),
                "Progressive translations must reuse the measured plate while the source and cleaning evidence are unchanged.");
            var pairedPixels = new byte[original.Length * 2];
            Array.Copy(original, pairedPixels, original.Length); Array.Copy(original, 0, pairedPixels, original.Length, original.Length);
            for (int at = original.Length; at < pairedPixels.Length; at += 4)
                if (pairedPixels[at + 1] > 180 && pairedPixels[at] < 100) pairedPixels[at + 1]--;
            var pairedFrame = BitmapSource.Create(width, height * 2, 96, 96, PixelFormats.Bgra32, null, pairedPixels, width * 4);
            pairedFrame.Freeze(); var secondBounds = bounds; secondBounds.Offset(0, height);
            var pair = new[] { failed, failed with { Bounds = secondBounds, StyleSupport = null, Cover = RegionCover.Single(new CoverPart(local, local, new PatchState.Pending())) } };
            var preparedPair = overlay.PrepareCaptionStylesAsync(pairedFrame, pair, new[] { "first", "second" },
                new SourceStyleEvidence?[] { null, null }, profile, default).GetAwaiter().GetResult();
            var paired = preparedPair.Profiles;
            Require(paired.All(value => value.Plate is not null) && paired[0].Paint == paired[1].Paint
                && paired[0].Foreground == paired[1].Foreground && paired[0].EffectColor == paired[1].EffectColor,
                "Two titles with the same measured source paint must share the complete caption paint, including its core and support colours.");
            var restored = PreparedCaptionStyles.Restore(preparedPair.Export(pair), pair, new[] { "first", "second" });
            Require(restored.Profiles[0].Plate?.Surface is { } saved && paired[0].Plate?.Surface is { } measured
                && saved.SequenceEqual(measured) && !ReferenceEquals(paired[0].Plate, plateStyle.Plate),
                "Exported plates must retain their exact measured pixels, and a new frame must not reuse a prior frame's plate.");
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }
}
