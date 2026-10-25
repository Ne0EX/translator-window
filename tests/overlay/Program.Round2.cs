using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckRound2()
    {
        var automatic = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
        var cream = Color.FromRgb(252, 253, 238);
        var copied = CaptionStyles.FromSource(automatic, new SourceStyleEvidence(cream, Colors.Black));
        var readable = CaptionStyles.OnCover(copied, Colors.White);
        Require(readable.Foreground == Colors.Black && readable.EffectColor == cream,
            "Copied cream on a white cover must move to the outline, leaving a contrasting fill.");
        Require(CaptionStyles.OnCover(copied, Colors.DarkGreen) == copied,
            "Copied light ink that contrasts with rebuilt dark art keeps its polarity.");
        var explicitInk = copied with { Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#FFFCFDEE", Effect: CaptionEffect.None) };
        Require(CaptionStyles.OnCover(explicitInk, Colors.White) == explicitInk,
            "A cover contrast correction must retain explicit Custom properties.");
        Require(CaptionStyles.OnCover(automatic with { AutoStyling = false }, Colors.Black).Foreground == Colors.Black,
            "Base polarity remains the separately tested near-black-ground floor.");

        const int width = 180, height = 260;
        var pixels = new byte[width * height * 4];
        void Paint(int x, int y, byte shade)
        { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255; }
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) Paint(x, y, (byte)(18 + y / 5));
        var core = new Drawing.Rectangle(50, 45, 80, 170);
        for (int y = 55; y < 205; y++) for (int x = 60; x < 120; x++)
            if ((y - 55) % 35 < 24 && ((x - 60) % 28 < 5 || (y - 55) % 35 is >= 9 and < 14)) Paint(x, y, 255);
        var erased = LetteringEraser.Erase(pixels, width, height, core, default);
        Require(erased is { FlatBackground: true }, "A gentle dark band is reconstructable without LaMa or a white square.");
        int at = ((60 - erased!.Bounds.Y) * erased.Bounds.Width + 60 - erased.Bounds.X) * 4;
        Require(Math.Abs(erased.Patch[at] - 30) <= 3, "The band must retain its slope under erased glyphs.");
        for (int y = 0; y < height; y += 2) for (int x = 0; x < width; x++) Paint(x, y, (byte)(36 + y / 5));
        Require(LetteringEraser.Erase(pixels, width, height, core, default) is { FlatBackground: false },
            "A similar pale texture must not become a smooth-band erase.");

        CheckContainerPatch(automatic);
        CheckContainerFringe();
        CheckColoredFrame();
        Console.WriteLine("PASS round-2: decided-cover contrast, smooth dark band, texture rejection and closed container protection.");
    }

    private static void CheckContainerPatch(CaptionStyleProfile automatic)
    {
        const int width = 480, height = 380;
        using var bitmap = new Drawing.Bitmap(width, height);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(Drawing.Color.Gray);
            var points = Enumerable.Range(0, 24).Select(i => {
                double angle = i * Math.PI / 12, radius = i % 2 == 0 ? 155 : 125;
                return new Drawing.PointF((float)(240 + Math.Cos(angle) * radius), (float)(190 + Math.Sin(angle) * radius));
            }).ToArray();
            g.FillPolygon(Drawing.Brushes.White, points);
            using var pen = new Drawing.Pen(Drawing.Color.Black, 3);
            g.DrawPolygon(pen, points);
            for (int y = 110; y < 260; y += 30) g.FillRectangle(Drawing.Brushes.Black, 226, y, 28, 12);
        }
        using var png = new MemoryStream(); bitmap.Save(png, Drawing.Imaging.ImageFormat.Png); png.Position = 0;
        var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); frame.Freeze();
        var core = new Drawing.Rectangle(220, 100, 40, 170);
        var region = new TextRegion("source", core, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
            { Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 170),
            new(-8, -8, 56, 186), new PatchState.Delivered("unavailable"))) };
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), new[] { region }, new[] { "ข้อความ" },
                SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true, captionStyle: automatic);
            Require(overlay.Outcomes.Single() is { CoverKind: "erased", CoverReason: "container" },
                $"A closed spiky container wins over an assessed art patch: {overlay.Outcomes.Single()}.");
            var cover = ((Canvas)overlay.Content).Children.OfType<Border>().Single(b => Equals(b.Tag, 0) && b.Child is null);
            Require(cover.Background is ImageBrush, "The closed interior must retain its masked paper cover.");
        }
        finally { overlay.Close(); }
    }

    private static void CheckContainerFringe()
    {
        const int width = 240, height = 240;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            byte shade = x is >= 49 and <= 191 && y is >= 49 and <= 191 ? (byte)0 : (byte)128;
            if (x is >= 51 and < 190 && y is >= 51 and < 190) shade = 255;
            if (x is >= 100 and < 128 && y is >= 65 and < 175 && (y - 65) % 30 < 12) shade = 0;
            int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255;
        }
        var source = new Drawing.Rectangle(96, 50, 36, 130);
        var cover = SourceCover.TryCreateBubble(pixels, width, height, source, new Drawing.Rectangle(0, 0, width, height),
            null, new[] { source }, _ => true, default);
        Require(cover is not null && cover.Covers(110, 70) && !cover.Covers(110, 50),
            "One pixel of OCR outline fringe must not reject the closed interior or paint its border.");
    }

    private static void CheckColoredFrame()
    {
        const int width = 240, height = 240;
        var pixels = new byte[width * height * 4];
        void Paint(int x, int y, byte r, byte g, byte b)
        { int at = (y * width + x) * 4; pixels[at] = b; pixels[at + 1] = g; pixels[at + 2] = r; pixels[at + 3] = 255; }
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            if (x is >= 54 and < 186 && y is >= 54 and < 186) Paint(x, y, 230, 135, 127);
            else if (x is >= 44 and < 196 && y is >= 44 and < 196) Paint(x, y, 220, 84, 72);
            else Paint(x, y, 255, 255, 255);
        }
        for (int row = 0; row < 2; row++) for (int col = 0; col < 3; col++)
            for (int y = 0; y < 46; y++) for (int x = 0; x < 36; x++)
                if (x < 12 || x >= 24 || y is >= 16 and < 30) Paint(60 + col * 40 + x, 62 + row * 60 + y, 255, 255, 255);
        Paint(120, 180, 255, 255, 255);
        var source = new Drawing.Rectangle(50, 58, 140, 120);
        var cover = SourceCover.TryCreateBubble(pixels, width, height, source, new Drawing.Rectangle(0, 0, width, height),
            null, new[] { source }, _ => true, default);
        Require(cover is not null && cover.ContainsLettering(pixels, width, source, _ => { }, default)
            && cover.Covers(65, 70) && !cover.Covers(50, 70),
            "Dense light lettering in a colored frame must use its interior fill, preserving the frame.");
        var rebuilt = cover!.Apply(pixels, width, height, width * 4);
        Require(rebuilt[(70 * width + 65) * 4 + 2] == 230 && rebuilt[(70 * width + 50) * 4 + 2] == 220,
            "The frame and its differently colored paper must not be replaced with white.");
    }
}
