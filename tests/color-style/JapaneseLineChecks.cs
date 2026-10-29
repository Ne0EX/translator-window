using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class JapaneseLineChecks
{
    internal static void Run()
    {
        int measured = 0, selected = 0, scaled = 0, regular = 0;
        foreach (var (family, weight) in new[] { ("Yu Gothic UI", 300), ("Yu Gothic UI", 400),
                     ("Yu Gothic UI", 700), ("Yu Mincho", 300), ("Yu Mincho", 400), ("Yu Mincho", 600) })
        {
            var face = new Typeface(new FontFamily(family), FontStyles.Normal,
                FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
            if (!face.TryGetGlyphTypeface(out var glyph) || !glyph.FamilyNames.Values.Contains(family)
                || glyph.Weight.ToOpenTypeWeight() != weight || !glyph.CharacterToGlyphMap.ContainsKey(0x65e5))
                throw new InvalidOperationException($"Exact Japanese face unavailable: {family}/{weight}");
            int expected = weight < 400 ? 300 : weight == 400 ? 400 : 700;
            foreach (bool vertical in new[] { false, true })
                foreach (string text in new[] { "\u65e5\u672c\u8a9e", "\u65e5\u672c\u8a9e\u6587\u5b57\u6f22\u5b57", "\u65e5\u672c\u8a9e\u3001\u6587\u5b57\u3002" })
                {
                    double? previous = null;
                    foreach (int size in new[] { 32, 64, 96, 128, 144 })
                    {
                        var sample = Render(face, text, size, vertical);
                        double? Read(int padding, int count) => SourceStyleMeasurements.MeasureLineWeight(sample.Pixels, sample.Clean,
                            sample.Width, sample.Height, System.Drawing.Rectangle.Intersect(new System.Drawing.Rectangle(0, 0, sample.Width, sample.Height), System.Drawing.Rectangle.Inflate(sample.Line, padding, padding)),
                            vertical, out _, characterCount: count);
                        var tight = Read(0, text.Length);
                        var padded = Read(size / 4, text.Length);
                        var uncertain = Read(0, text.Length + 1);
                        if (Read(0, 0) is not null || Read(0, 1) is not null)
                            throw new InvalidOperationException("Unknown or single-character count must abstain.");
                        foreach (var ratio in new[] { tight, padded, uncertain })
                        {
                            if (ratio is null) continue;
                            measured++;
                            int? actual = ThaiFaceMatcher.LineRidgeWeight(new[] { ratio, ratio });
                            if (actual is null) continue;
                            selected++;
                            if (actual == 400) regular++;
                            if (actual != expected)
                                throw new InvalidOperationException($"Wrong Japanese class: {family}/{weight}, {size}px, vertical={vertical}, text={text}, ratio={ratio}, selected={actual}");
                        }
                        foreach (var alternative in new[] { padded, uncertain })
                            if (tight is { } a && alternative is { } b && Math.Abs(a / b - 1) > .3)
                                throw new InvalidOperationException($"Padding or count changed Japanese line weight: {family}/{weight}, {size}px, vertical={vertical}, text={text}, {a} vs {b}");
                        if (tight is { } current && previous is { } earlier)
                        {
                            scaled++;
                            if (Math.Abs(current / earlier - 1) > .3)
                                throw new InvalidOperationException($"Scaling changed Japanese line weight: {family}/{weight}, {size}px, vertical={vertical}, text={text}, {earlier} vs {current}");
                        }
                        if (tight is not null) previous = tight;
                    }
                }
        }
        if (measured == 0 || scaled == 0) throw new InvalidOperationException("Japanese line probes must measure real glyphs at more than one size.");
        if (regular == 0) throw new InvalidOperationException("Rendered Japanese Regular must produce Regular, not only abstentions.");
        Console.WriteLine($"PASS Japanese line weight: {measured} measurements, {scaled} scale comparisons, {selected} correct classifications including {regular} Regular; others abstained.");
    }

    private static (byte[] Pixels, byte[] Clean, int Width, int Height, System.Drawing.Rectangle Line) Render(
        Typeface face, string content, int size, bool vertical)
    {
        var geometry = new GeometryGroup();
        if (vertical)
        {
            for (int i = 0; i < content.Length; i++)
            {
                var text = new FormattedText(content[i].ToString(), CultureInfo.GetCultureInfo("ja-JP"),
                    FlowDirection.LeftToRight, face, size, Brushes.Black, 1);
                geometry.Children.Add(text.BuildGeometry(new Point(0, i * size)));
            }
        }
        else
        {
            var text = new FormattedText(content, CultureInfo.GetCultureInfo("ja-JP"),
                FlowDirection.LeftToRight, face, size, Brushes.Black, 1);
            geometry.Children.Add(text.BuildGeometry(new Point()));
        }
        var bounds = geometry.Bounds;
        int margin = size / 4 + Math.Max(2, size / 16) + 4;
        int width = (int)Math.Ceiling(bounds.Width) + 2 * margin;
        int height = (int)Math.Ceiling(bounds.Height) + 2 * margin;
        // Keep high-resolution three-glyph probes inside the production allocation cap.
        if ((long)width * height > SourceStyleCache.MaxRegionPixels)
        {
            margin = 4;
            width = (int)Math.Ceiling(bounds.Width) + 2 * margin;
            height = (int)Math.Ceiling(bounds.Height) + 2 * margin;
        }
        geometry.Transform = new TranslateTransform(margin - bounds.Left, margin - bounds.Top);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            drawing.DrawGeometry(Brushes.Black, null, geometry);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
        var clean = new byte[pixels.Length]; Array.Fill(clean, (byte)255);
        int inset = Math.Min(margin / 2, Math.Max(2, size / 16));
        var line = new System.Drawing.Rectangle(margin - inset, margin - inset,
            (int)Math.Ceiling(bounds.Width) + inset * 2, (int)Math.Ceiling(bounds.Height) + inset * 2);
        return (pixels, clean, width, height, line);
    }
}
