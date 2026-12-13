using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Tsuzuki brand generator: draws the seal and wordmark with WPF, the renderer and fonts the app's title bar uses, and writes
// favicon.ico, logo.png, logo_full.png and logo.svg. The mark is the brand in LocalWindow.cs: a 26-unit rounded square (radius 4)
// in Shu #C8321E, turned -4 degrees, holding a white bold 続, then "Tsuzuki" in bold Georgia 17, ink #111111.
//   dotnet run --project scripts/brand -c Release [-- <output folder>]     default: src/Translumo/Resources/Icons
//   dotnet run --project scripts/brand -c Release -- --check                the drawn seal against the app's own elements
// Needs Windows with Georgia and Yu Mincho. Microsoft's font FAQ allows logos and images made with the fonts Windows supplies,
// commercial use included (learn.microsoft.com/typography/fonts/font-faq, read 2026-12-13); the font files themselves may not be
// shipped or converted. A build off Windows needs a bundled open face: change the family in Serif (for example Noto Serif JP) and rerun.
static class Brand
{
    const double Side = 26, Radius = 4, Turn = -4, Box = 28; // Box: the rotated seal's bounds, rounded up
    static readonly Brush Shu = Solid(0xC8, 0x32, 0x1E), Ink = Solid(0x11, 0x11, 0x11), White = Brushes.White;
    static readonly Typeface Serif = new(new FontFamily("Georgia, Yu Mincho"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    // Up to 32 px the turn smears the edges and thin strokes vanish: those sizes stand upright, fill the square, and carry a larger,
    // heavier kanji (picked by eye on enlarged and true-size renders). From 40 px up the seal is the app's mark.
    static readonly (int Size, double Turn, double Glyph, double Heavy)[] Cuts =
    {
        (16, 0, 1.25, 0.55), (20, 0, 1.25, 0.45), (24, 0, 1.22, 0.4), (32, 0, 1.15, 0.3), (40, Turn, 1.05, 0.2),
        (48, Turn, 1, 0), (64, Turn, 1, 0), (128, Turn, 1, 0), (256, Turn, 1, 0),
    };

    static Brush Solid(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }

    static FormattedText Text(string text, double size, Brush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Serif, size, brush, 1.0);

    // The kanji outline in the seal's 26-unit frame, centred as the title bar's TextBlock centres its line box.
    static readonly Geometry Kanji = Centred(Text("続", 16, White));

    static Geometry Centred(FormattedText t) => t.BuildGeometry(new Point((Side - t.Width) / 2, (Side - t.Height) / 2));

    // One seal centred at (cx, cy), `unit` pixels per design unit; `glyph` enlarges the kanji about the seal centre and `heavy` thickens it.
    static void Seal(DrawingContext dc, double cx, double cy, double unit, double turn, double glyph, double heavy)
    {
        dc.PushTransform(new TranslateTransform(cx, cy));
        dc.PushTransform(new RotateTransform(turn));
        dc.PushTransform(new ScaleTransform(unit, unit));
        dc.PushTransform(new TranslateTransform(-Side / 2, -Side / 2));
        dc.DrawRoundedRectangle(Shu, null, new Rect(0, 0, Side, Side), Radius, Radius);
        dc.PushTransform(new ScaleTransform(glyph, glyph, Side / 2, Side / 2));
        dc.DrawGeometry(White, heavy > 0 ? new Pen(White, heavy) { LineJoin = PenLineJoin.Round } : null, Kanji);
        for (int i = 0; i < 5; i++) dc.Pop();
    }

    static BitmapSource Render(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var straight = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        straight.Freeze();
        return straight;
    }

    static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // The classic icon frame: a bottom-up 32-bit BGRA bitmap plus an all-clear AND mask (the alpha channel does the cut-out).
    static byte[] Dib(BitmapSource image)
    {
        int w = image.PixelWidth, h = image.PixelHeight, stride = w * 4, maskStride = (w + 31) / 32 * 4;
        var pixels = new byte[stride * h];
        image.CopyPixels(pixels, stride, 0);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(40); writer.Write(w); writer.Write(h * 2); writer.Write((short)1); writer.Write((short)32);
        writer.Write(0); writer.Write((stride + maskStride) * h); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
        for (int y = h - 1; y >= 0; y--) writer.Write(pixels, y * stride, stride);
        writer.Write(new byte[maskStride * h]);
        return stream.ToArray();
    }

    static byte[] Ico(List<(int Size, byte[] Data)> frames)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((short)0); writer.Write((short)1); writer.Write((short)frames.Count);
        int offset = 6 + 16 * frames.Count;
        foreach (var (size, data) in frames)
        {
            writer.Write((byte)(size == 256 ? 0 : size)); writer.Write((byte)(size == 256 ? 0 : size)); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((short)1); writer.Write((short)32); writer.Write(data.Length); writer.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in frames) writer.Write(data);
        return stream.ToArray();
    }

    static string Num(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
    static string At(Point p) => Num(p.X) + " " + Num(p.Y);

    // SVG path data for an outline, so the file needs no font.
    static string PathData(Geometry geometry)
    {
        var d = new StringBuilder();
        foreach (var figure in geometry.GetOutlinedPathGeometry().Figures)
        {
            d.Append('M').Append(At(figure.StartPoint));
            foreach (var segment in figure.Segments)
                switch (segment)
                {
                    case LineSegment s: d.Append('L').Append(At(s.Point)); break;
                    case PolyLineSegment s: foreach (var p in s.Points) d.Append('L').Append(At(p)); break;
                    case QuadraticBezierSegment s: d.Append('Q').Append(At(s.Point1)).Append(' ').Append(At(s.Point2)); break;
                    case PolyQuadraticBezierSegment s: for (int i = 0; i + 1 < s.Points.Count; i += 2) d.Append('Q').Append(At(s.Points[i])).Append(' ').Append(At(s.Points[i + 1])); break;
                    case BezierSegment s: d.Append('C').Append(At(s.Point1)).Append(' ').Append(At(s.Point2)).Append(' ').Append(At(s.Point3)); break;
                    case PolyBezierSegment s: for (int i = 0; i + 2 < s.Points.Count; i += 3) d.Append('C').Append(At(s.Points[i])).Append(' ').Append(At(s.Points[i + 1])).Append(' ').Append(At(s.Points[i + 2])); break;
                    default: throw new NotSupportedException(segment.GetType().Name);
                }
            if (figure.IsClosed) d.Append('Z');
        }
        return d.ToString();
    }

    static string Svg() =>
        $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {Box} {Box}\" width=\"512\" height=\"512\" role=\"img\" aria-label=\"Tsuzuki\">\n" +
        $"  <g transform=\"rotate({Turn} {Box / 2} {Box / 2}) translate({(Box - Side) / 2} {(Box - Side) / 2})\">\n" +
        $"    <rect width=\"{Side}\" height=\"{Side}\" rx=\"{Radius}\" fill=\"#C8321E\"/>\n" +
        $"    <path fill=\"#FFFFFF\" d=\"{PathData(Kanji)}\"/>\n" +
        "  </g>\n</svg>\n";

    // The seal at 512 px, and the seal with the wordmark as the title bar sets them (10 units apart, centred on one line).
    static BitmapSource Logo() => Render(512, 512, dc => Seal(dc, 256, 256, 512 / Box, Turn, 1, 0));

    static BitmapSource LogoFull()
    {
        const double pad = 1, gap = 10, unit = 10;
        var word = Text("Tsuzuki", 17, Ink);
        double left = pad + (Box - Side) / 2, width = left + Side + gap + word.Width + pad, height = Box + 2 * pad;
        return Render((int)Math.Ceiling(width * unit), (int)Math.Ceiling(height * unit), dc =>
        {
            Seal(dc, (left + Side / 2) * unit, height / 2 * unit, unit, Turn, 1, 0);
            dc.PushTransform(new ScaleTransform(unit, unit));
            dc.DrawGeometry(Ink, null, word.BuildGeometry(new Point(left + Side + gap, (height - word.Height) / 2)));
            dc.Pop();
        });
    }

    static BitmapSource Cut((int Size, double Turn, double Glyph, double Heavy) c) =>
        Render(c.Size, c.Size, dc => Seal(dc, c.Size / 2.0, c.Size / 2.0, c.Size / (c.Turn == 0 ? Side : Box), c.Turn, c.Glyph, c.Heavy));

    // The drawn seal must match the elements LocalWindow.cs builds, and the SVG path text must draw the same kanji.
    static int Check()
    {
        const int scale = 8, size = (int)Box * scale;
        var app = new Grid { Width = Box, Height = Box, LayoutTransform = new ScaleTransform(scale, scale) };
        app.Children.Add(new Border
        {
            Width = Side, Height = Side, CornerRadius = new CornerRadius(Radius), Background = Shu, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(Turn),
            Child = new TextBlock { Text = "続", FontFamily = Serif.FontFamily, FontWeight = FontWeights.Bold, FontSize = 16, Foreground = White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        app.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        app.Arrange(new Rect(app.DesiredSize));
        app.UpdateLayout();
        var reference = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        reference.Render(app);
        var drawn = Render(size, size, dc => Seal(dc, size / 2.0, size / 2.0, scale, Turn, 1, 0));
        BitmapSource Fill(Geometry g) => Render(size, size, dc =>
        {
            dc.PushTransform(new TranslateTransform((Box - Side) / 2 * scale, (Box - Side) / 2 * scale));
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.DrawGeometry(White, null, g);
            dc.Pop(); dc.Pop();
        });
        var shown = new FormatConvertedBitmap(reference, PixelFormats.Bgra32, null, 0);
        double seal = Differing(shown, drawn), path = Differing(Fill(Kanji), Fill(Geometry.Parse("F1" + PathData(Kanji))));
        double covered = Differing(shown, Render(size, size, _ => { })); // a blank reference must not pass
        Console.WriteLine($"seal vs app elements: {seal:P2} of pixels differ; svg path vs outline: {path:P2}; seal covers {covered:P0}");
        return seal < 0.01 && path < 0.001 && covered > 0.5 ? 0 : 1;
    }

    static double Differing(BitmapSource a, BitmapSource b)
    {
        int n = a.PixelWidth * a.PixelHeight * 4, bad = 0;
        var x = new byte[n]; var y = new byte[n];
        a.CopyPixels(x, a.PixelWidth * 4, 0); b.CopyPixels(y, b.PixelWidth * 4, 0);
        for (int i = 0; i < n; i += 4)
            if (Math.Abs(x[i] - y[i]) > 64 || Math.Abs(x[i + 1] - y[i + 1]) > 64 || Math.Abs(x[i + 2] - y[i + 2]) > 64 || Math.Abs(x[i + 3] - y[i + 3]) > 64) bad++;
        return bad / (n / 4.0);
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--check"]) return Check();
        string folder = args.Length == 1 ? args[0] : Path.Combine("src", "Translumo", "Resources", "Icons");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "favicon.ico"), Ico(Cuts.Select(c => (c.Size, c.Size == 256 ? Png(Cut(c)) : Dib(Cut(c)))).ToList()));
        File.WriteAllBytes(Path.Combine(folder, "logo.png"), Png(Logo()));
        File.WriteAllBytes(Path.Combine(folder, "logo_full.png"), Png(LogoFull()));
        File.WriteAllText(Path.Combine(folder, "logo.svg"), Svg(), new UTF8Encoding(false));
        return 0;
    }
}
