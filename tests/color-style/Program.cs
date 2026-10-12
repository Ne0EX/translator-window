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
using Translumo.Local;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;

internal static class Program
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
            CheckPlainCover();
            CheckWhitePaperShading();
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
            Console.WriteLine("PASS: qualified source covers and accessible caption styles.");
            if (args.Length == 2 && args[0] == "--src01") CheckSrc01(args[1]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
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
        Require(headline.Role == CaptionRole.Emphasis && headline.Weight == FontWeights.Bold
            && body.Role == CaptionRole.Dialogue && body.Weight == FontWeights.Normal,
            "Automatic styling must keep body text readable and give only an obvious wide heading emphasis.");
        Require(CaptionStyles.ForRegion(dialogue,
                new TextRegion("explicit override", new Rectangle(10, 10, 360, 48))).Role == CaptionRole.Dialogue,
            "An explicit caption role must override automatic source cues.");
        var darkNarration = CaptionStyles.ForRegion(automatic,
            new TextRegion("narration", new Rectangle(10, 10, 120, 220)), narration: true);
        Require(darkNarration.Role == CaptionRole.Narration && darkNarration.Weight == FontWeights.SemiBold
            && darkNarration.Foreground == Colors.Black && darkNarration.Effect == CaptionEffect.Outline,
            "Qualified gradient narration must retain an outlined, stronger body style in Auto.");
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
