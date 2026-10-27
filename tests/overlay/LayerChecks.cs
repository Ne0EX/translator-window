using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckLayers()
    {
        var selected = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var evidence = new SourceStyleEvidence(Fill: new Paint(new[] { Colors.Red, Colors.Yellow, Colors.Blue }, 45),
            Outlines: new[] { new Stroke(Colors.Orange, .05), new Stroke(Colors.Navy, .07) },
            Effects: new[] { new Halo(Colors.Black, 8, .8, 0, 0), new Halo(Colors.Blue, 6, .7, 4, 5) },
            LetterHeight: 80, Role: LetteringRole.Title, Terminals: Terminal.Pointed);
        var rich = CaptionStyles.FromSource(selected, evidence);
        Require(rich.Paint is { Start: var start, Middle: var middle, End: var end, Angle: 45,
                Inner.Width: .05, Outer.Width: .07, Glow.Radius: .1, Shadow.Dx: .05, Shadow.Dy: .0625 }
            && start == Colors.Red && middle == Colors.Yellow && end == Colors.Blue,
            "A title independently retains all three fill stops, both outlines, normalized glow and offset shadow.");
        var equal = CaptionStyles.FromSource(selected, evidence with {
            Fill = new Paint(new[] { Colors.Red, Colors.Yellow, Colors.Blue }, 45),
            Outlines = new[] { new Stroke(Colors.Orange, .05), new Stroke(Colors.Navy, .07) },
            Effects = new[] { new Halo(Colors.Black, 8, .8, 0, 0), new Halo(Colors.Blue, 6, .7, 4, 5) } });
        Require(rich == equal && rich.GetHashCode() == equal.GetHashCode(), "Equivalent layer evidence has value-equal caption styles.");
        foreach (var role in new[] { LetteringRole.Body, LetteringRole.Aside, LetteringRole.Display })
            Require(CaptionStyles.FromSource(selected, evidence with { Role = role }).Paint is null,
                $"{role} must never receive layered visuals.");
        foreach (var role in new[] { LetteringRole.Title, LetteringRole.Banner, LetteringRole.Heading, LetteringRole.Credit })
            Require(CaptionStyles.FromSource(selected, evidence with { Role = role }).Paint is not null,
                $"{role} receives independently measured layers.");
        Require(CaptionStyles.FromSource(selected, evidence with { Role = LetteringRole.Banner,
                RoleCue = "display-band", GlyphOwnership = true }).Paint is { Inner.Width: .05, Outer.Width: .07, Glow.Radius: .1 }
            && CaptionStyles.FromSource(selected, evidence with { Role = LetteringRole.Banner,
                RoleCue = "display-band", GlyphOwnership = false }).Paint is null,
            "Owned band layers use rich paint; the unowned legacy band retains its existing stroke/glow renderer.");
        Require(CaptionStyles.FromSource(selected with { AutoStyling = false }, evidence).Paint is null,
            "Auto-styling off cannot opt into layered paint.");
        var explicitStyle = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#008000", Effect: CaptionEffect.None),
            new[] { "Leelawadee UI" }) with { AutoStyling = true };
        Require(CaptionStyles.FromSource(explicitStyle, evidence).Paint is { Start: var explicitFill, Middle: null, End: null,
                Inner: null, Outer: null, Glow: null, Shadow: null } && explicitFill == Colors.Green,
            "Explicit foreground and no-effect win independently over every measured layer.");
        var asymmetric = new CaptionPaint(Colors.White, null, null, 0, new Stroke(Colors.Red, .05),
            new Stroke(Colors.Blue, .03), new Halo(Colors.Black, .1, 1, 0, 0),
            new Halo(Colors.Black, .2, 1, .15, -.1), Terminal.Rounded);
        Require(asymmetric.Padding(100) == new Thickness(18, 30, 35, 18),
            "Paint padding includes both 8px outlines, 10px glow and the signed 15,-10 shadow offset with its 20px blur.");
        Require((asymmetric with { Glow = null, Shadow = null, Terminals = Terminal.Pointed }).Padding(100) == new Thickness(20),
            "Pointed joins reserve the literal 2.5 miter limit.");
        var brush = (LinearGradientBrush)rich.Paint!.Brush(new Rect(10, 20, 200, 100));
        Require(brush.MappingMode == BrushMappingMode.Absolute && brush.GradientStops.Count == 3
            && brush.GradientStops[1].Offset == .5 && brush.ColorInterpolationMode == ColorInterpolationMode.SRgbLinearInterpolation
            && Math.Abs(brush.StartPoint.X - 35) < .001 && Math.Abs(brush.StartPoint.Y + 5) < .001
            && Math.Abs(brush.EndPoint.X - 185) < .001 && Math.Abs(brush.EndPoint.Y - 145) < .001,
            "A 45-degree three-stop fill has one absolute sRGB axis across the complete wrapped geometry.");

        foreach (var (name, paint, outlineCount, glow) in new[] {
            ("solid", new CaptionPaint(Color.FromRgb(40, 160, 205), null, null, 0, null, null, null, null, (Terminal?)null), 0, false),
            ("two-outlines", new CaptionPaint(Color.FromRgb(40, 160, 205), null, null, 0,
                new Stroke(Color.FromRgb(245, 175, 30), 3d / 72), new Stroke(Color.FromRgb(25, 75, 210), 4d / 72), null, null, null), 2, false),
            ("gradient", new CaptionPaint(Color.FromRgb(220, 35, 45), null, Color.FromRgb(35, 80, 230), 45,
                null, null, null, null, null), 0, false),
            ("glow", new CaptionPaint(Color.FromRgb(40, 160, 205), null, null, 0,
                null, null, new Halo(Colors.Black, 12d / 72, 1, 0, 0), null, null), 0, true) })
        {
            var (text, pixels, labels) = LayerRaster(paint);
            var measured = SourceStyleMeasurements.Measure(pixels, 480, 136, labels);
            Require(measured.Fill is { Stops.Length: > 0 }, name + " round trip must measure a non-default fill: " + string.Join(",", measured.UnknownReasons ?? Array.Empty<string>()));
            double firstError = SourceStyleMeasurements.DeltaE(measured.Fill!.Stops[0], paint.Start);
            Require(firstError <= (paint.End is null ? 8 : 10), name + $" fill DeltaE00 {firstError:F3} exceeds its round-trip gate.");
            if (paint.End is { } last)
                Require(measured.Fill.Stops.Length >= 2 && SourceStyleMeasurements.DeltaE(measured.Fill.Stops[^1], last) <= 10,
                    name + " round trip must recover the gradient endpoint within DeltaE00 10.");
            Require(measured.Outlines is not null && measured.Outlines.Length == outlineCount,
                name + " round trip must recover exactly the known outline count: " + string.Join(",", measured.UnknownReasons ?? Array.Empty<string>()));
            for (int at = 0; at < outlineCount; at++)
            {
                var expected = at == 0 ? paint.Inner! : paint.Outer!;
                double nativeWidth = measured.Outlines![at].Width * measured.LetterHeight!.Value;
                double expectedWidth = at == 0 ? 3 : 4;
                Require(SourceStyleMeasurements.DeltaE(measured.Outlines[at].Color, expected.Color) <= 10
                    && Math.Abs(nativeWidth - expectedWidth) <= expectedWidth * .30,
                    name + $" outline {at} must recover its color (DeltaE00 <=10) and {expectedWidth}px outward width +/-30%, got {nativeWidth:F3}.");
                Console.WriteLine($"check-layers {name}: outline={at}, width={nativeWidth:F3}px, colorDeltaE00={SourceStyleMeasurements.DeltaE(measured.Outlines[at].Color, expected.Color):F3}");
            }
            Require(measured.Effects is not null && measured.Effects.Any(effect => effect.Dx == 0 && effect.Dy == 0) == glow,
                name + " glow must be detected iff present: " + string.Join(",", measured.UnknownReasons ?? Array.Empty<string>()));
            Require(text.PaintedBounds.Width > 0 && text.PaintedBounds.Height > 0
                && new Rect(0, 0, 480, 136).Contains(text.PaintedBounds), name + " fitter padding must contain the complete painted extent.");
            Console.WriteLine($"check-layers {name}: fillDeltaE00={firstError:F3}, outlines={outlineCount}, glow={glow}, extent={text.PaintedBounds}");
        }
        var shadowRaster = LayerRaster(new CaptionPaint(Colors.White, null, null, 0,
            new Stroke(Colors.Orange, .04), new Stroke(Colors.Navy, .04),
            new Halo(Colors.Yellow, .06, .8, 0, 0), new Halo(Colors.Black, .08, .9, .12, .05), Terminal.Pointed));
        Require(shadowRaster.Text.LayerJoin == PenLineJoin.Miter && VisualTreeHelper.GetChildrenCount(shadowRaster.Text) > 0
            && new Rect(0, 0, 480, 136).Contains(shadowRaster.Text.PaintedBounds),
            "A pointed title renders all independent layers with miter joins and contains its offset shadow.");
        var titleParent = (FrameworkElement)shadowRaster.Text.Parent;
        shadowRaster.Text.Text = "月 月 月 月";
        titleParent.UpdateLayout();
        Require(!RasterLayer(titleParent, 480, 136).SequenceEqual(shadowRaster.Pixels),
            "Changing text inside the same fixed-size caption must rebuild layered geometry.");
        shadowRaster.Text.Text = "日 日 日 日";
        titleParent.UpdateLayout();
        Require(RasterLayer(titleParent, 480, 136).SequenceEqual(shadowRaster.Pixels),
            "Restoring same-size text must restore identical layered pixels, without a surviving base fill.");
        var copied = new OutlinedTextBlock { Text = "日 日 日 日", FontFamily = new FontFamily("Yu Gothic"), FontSize = 72,
            Width = 480, Height = 136, TextEffects = shadowRaster.Text.TextEffects }.WithPaint(rich);
        RenderLayerElement(copied, 480, 136, Colors.Gray);
        Require(copied.TextEffects.Count == 1,
            "Reusing cached text effects must replace the old fill suppression, never accumulate hidden layers.");
        CheckRichPadding();
        CheckInlineEmphasisRaster();
        CheckBodyDigests(selected);
        var watch = Stopwatch.StartNew();
        for (int index = 0; index < 8; index++) LayerRaster(rich.Paint!);
        watch.Stop();
        Require(watch.Elapsed.TotalMilliseconds <= 250, $"Eight layered captions exceed the 250ms model-free rendering guard: {watch.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS check-layers: round-trip color/outline/glow gates; role/override/equality/padding/gradient checks; eight-caption render={watch.Elapsed.TotalMilliseconds:F1}ms.");
    }

    private static void CheckInlineEmphasisRaster()
    {
        const string canonical = "\u0e22\u0e31\u0e07\u0e04\u0e07\u0e21\u0e2d\u0e07\u0e02\u0e36\u0e49\u0e19\u0e44\u0e1b\u0e2b\u0e32\u0e04\u0e38\u0e13\u0e2d\u0e22\u0e39\u0e48";
        const string target = "\u0e04\u0e38\u0e13";
        var span = new EmphasisSpan("\u541b", target, canonical.IndexOf(target, StringComparison.Ordinal), Colors.DeepPink);
        foreach (bool layered in new[] { false, true })
        {
            var text = new OutlinedTextBlock { Text = canonical.Insert(12, "\n"), FontFamily = ThaiFonts.Family("Kanit"),
                FontWeight = FontWeights.Bold, FontSize = 32, Foreground = Brushes.Black,
                Language = XmlLanguage.GetLanguage("th-TH"), Width = 400, Height = 100 };
            text.TextEffects = InlineEmphasis.Effects(text.Text, canonical, new[] { span });
            Require(text.TextEffects is { Count: 1 }, "An inserted line break retains the mapped foreground effect.");
            if (layered)
                text.WithPaint(new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Bold, Colors.Black,
                    CaptionEffect.None, Colors.White) { Paint = new CaptionPaint(Colors.Black, null, null, 0, null, null, null, null, null) });
            var pixels = RenderLayerElement(text, 400, 100, Colors.White);
            int pink = 0;
            for (int at = 0; at < pixels.Length; at += 4)
                if (pixels[at + 2] > 180 && pixels[at + 2] > pixels[at + 1] + 60 && pixels[at] > pixels[at + 1] + 30) pink++;
            Require(pink > 20, $"The mapped Thai span must paint pink with layered={layered}; got {pink} pixels.");
        }
    }

    private static void CheckRichPadding()
    {
        var style = new CaptionStyleProfile(CaptionRole.Auto, "Yu Gothic", FontWeights.Normal, Colors.Red,
            CaptionEffect.None, Colors.White) { Paint = new CaptionPaint(Colors.Red, null, null, 0,
                new Stroke(Colors.White, .1), new Stroke(Colors.Blue, .1), null, null, Terminal.Rounded) };
        OutlinedTextBlock Text() => new OutlinedTextBlock { FontFamily = new FontFamily("Yu Gothic"), FontSize = 72,
            Language = XmlLanguage.GetLanguage("ja-JP"), Foreground = Brushes.Red,
            TextWrapping = TextWrapping.NoWrap }.WithPaint(style);
        var boundary = Text();
        Require(boundary.Padding == new Thickness(15)
            && !SubtitleOverlay.WrapWords(boundary, new[] { "\u65e5\u65e5" }, 173)
            && SubtitleOverlay.WrapWords(boundary, new[] { "\u65e5\u65e5" }, 174),
            "Two 72px glyphs and two 15px painted insets require exactly 174px; 173px must reject the unbreakable run.");
        var wrapped = Text();
        Require(SubtitleOverlay.WrapWords(wrapped, new[] { "\u65e5", "\u65e5" }, 160)
            && wrapped.Text.Replace("\r", "") == "\u65e5\n\u65e5",
            "A 160px caption must wrap two 72px glyphs onto separate lines after reserving its 30px paint padding.");
        wrapped.Measure(new Size(160, double.PositiveInfinity));
        int height = (int)Math.Ceiling(wrapped.DesiredSize.Height);
        Require(height > 144 && height < 360, $"The wrapped title must allocate two real lines plus painted insets, got {height}px.");
        var pixels = RenderLayerElement(wrapped, 160, height, Colors.Transparent);
        int redPixels = 0;
        for (int at = 0; at < pixels.Length; at += 4)
            if (pixels[at + 2] > 180 && pixels[at] < 80 && pixels[at + 1] < 80) redPixels++;
        Require(wrapped.HasPaint && wrapped.PaintedBounds.Width > 60 && wrapped.PaintedBounds.Height > 144
            && new Rect(0, 0, 160, height).Contains(wrapped.PaintedBounds) && redPixels > 100,
            "The actual wrapped title must paint visible fill and both outlines entirely inside its measured tight bounds.");
        Console.WriteLine($"check-layers tight-padding: reject=173px, accept=174px, wrap=160x{height}, redPixels={redPixels}, extent={wrapped.PaintedBounds}");
    }

    private static (OutlinedTextBlock Text, byte[] Pixels, byte[] Labels) LayerRaster(CaptionPaint paint)
    {
        const int width = 480, height = 136;
        var style = new CaptionStyleProfile(CaptionRole.Auto, "Yu Gothic", FontWeights.Normal, Colors.Black,
            CaptionEffect.None, Colors.White) { Paint = paint };
        var text = new OutlinedTextBlock { Text = "日 日 日 日", FontFamily = new FontFamily("Yu Gothic"), FontSize = 72,
            Language = XmlLanguage.GetLanguage("ja-JP"), Foreground = Brushes.Black, TextWrapping = TextWrapping.NoWrap,
            Width = width, Height = height }.WithPaint(style);
        byte[] pixels = RenderLayerElement(text, width, height, Color.FromRgb(185, 185, 185));
        var geometry = text.BuildTextGeometry();
        byte[] Mask(double radius)
        {
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                context.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
                context.DrawGeometry(Brushes.White, radius > 0 ? new Pen(Brushes.White, radius * 2) {
                    LineJoin = text.LayerJoin, MiterLimit = 2.5 } : null, geometry);
            }
            return RasterLayer(drawing, width, height);
        }
        var fill = Mask(0);
        var inner = paint.Inner is { } first ? Mask(first.Width * 72) : fill;
        var outer = paint.Outer is { } second ? Mask(((paint.Inner?.Width ?? 0) + second.Width) * 72) : inner;
        var labels = new byte[width * height];
        for (int index = 0; index < labels.Length; index++)
        {
            int at = index * 4;
            labels[index] = fill[at] >= 250 ? (byte)1 : inner[at] >= 250 ? (byte)2 : outer[at] >= 250 ? (byte)3
                : outer[at] > 0 ? (byte)5 : paint.Glow is not null || paint.Shadow is not null
                    ? Math.Abs(pixels[at] - 185) + Math.Abs(pixels[at + 1] - 185) + Math.Abs(pixels[at + 2] - 185) > 6 ? (byte)4 : (byte)0
                    : (byte)0;
        }
        return (text, pixels, labels);
    }

    private static byte[] RenderLayerElement(FrameworkElement element, int width, int height, Color background)
    {
        var parent = new Border { Background = new SolidColorBrush(background), Width = width, Height = height, Child = element };
        parent.Measure(new Size(width, height)); parent.Arrange(new Rect(0, 0, width, height)); parent.UpdateLayout();
        return RasterLayer(parent, width, height);
    }

    private static byte[] RasterLayer(Visual visual, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var result = new byte[width * height * 4]; bitmap.CopyPixels(result, width * 4, 0); return result;
    }

    private static void CheckBodyDigests(CaptionStyleProfile selected)
    {
        foreach (var (value, width, height, stroke) in new[] {
            ("ตัวหนังสือภาษาไทย\nมีวรรณยุกต์", 300, 110, 0d),
            ("Reading body 123", 300, 70, 4d),
            ("บทสนทนาและคำบรรยาย", 300, 90, 2d) })
        {
            var current = new OutlinedTextBlock(); var baseline = new LegacyOutlinedTextBlock();
            foreach (TextBlock text in new TextBlock[] { current, baseline })
            {
                text.Text = value; text.FontFamily = ThaiFonts.Family("Leelawadee UI"); text.FontSize = 24;
                text.Foreground = Brushes.Black; text.Language = XmlLanguage.GetLanguage("th-TH");
                text.Padding = new Thickness(5); text.TextAlignment = TextAlignment.Center;
            }
            current.SetStroke(Brushes.White, stroke); baseline.SetStroke(Brushes.White, stroke);
            current.WithPaint(CaptionStyles.FromSource(selected, new SourceStyleEvidence(Role: LetteringRole.Body)));
            string actual = Convert.ToHexString(SHA256.HashData(RenderLayerElement(current, width, height, Colors.Gray)));
            string expected = Convert.ToHexString(SHA256.HashData(RenderLayerElement(baseline, width, height, Colors.Gray)));
            Require(actual == expected, "Body caption pixels must equal the unchanged pre-T19 layer renderer.");
            Console.WriteLine($"check-layers body-digest stroke={stroke}: {actual}");
        }
    }
}

// Frozen renderer from baseline 9d1dc8b, used only for byte-for-byte body comparisons.
internal sealed class LegacyOutlinedTextBlock : TextBlock
{
    internal Brush? Stroke { get; private set; }
    internal double StrokeWidth { get; private set; }

    public LegacyOutlinedTextBlock() => SizeChanged += (_, _) => DrawStroke();

    internal void SetStroke(Brush? stroke, double width)
    {
        if (stroke is { CanFreeze: true, IsFrozen: false }) stroke.Freeze();
        (Stroke, StrokeWidth) = (stroke, Math.Max(0, width));
        DrawStroke();
    }

    // Each line as laid out, including the per-line offsets and line height a balloon fit sets.
    internal Geometry BuildTextGeometry()
    {
        FormattedText Format(string value)
        {
            var formatted = new FormattedText(value, Language.GetEquivalentCulture(), FlowDirection,
                new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, Foreground,
                VisualTreeHelper.GetDpi(this).PixelsPerDip) {
                TextAlignment = TextAlignment, MaxTextWidth = Math.Max(1, ActualWidth - Padding.Left - Padding.Right)
            };
            if (LineHeight > 0) formatted.LineHeight = LineHeight;
            return formatted;
        }
        string value = Text.Replace("\r", "");
        if (TextEffects is not { Count: > 0 } effects || effects.All(effect => effect.Transform is null))
            return Format(value).BuildGeometry(new Point(Padding.Left, Padding.Top));
        var lines = value.Split('\n');
        double lineHeight = LineHeight > 0 ? LineHeight : Format(value).Height / lines.Length;
        var group = new GeometryGroup();
        for (int line = 0, start = 0; line < lines.Length; start += lines[line++].Length + 1)
        {
            var geometry = Format(lines[line]).BuildGeometry(new Point(Padding.Left, Padding.Top + line * lineHeight));
            geometry.Transform = effects.FirstOrDefault(effect => effect.PositionStart == start
                && effect.PositionCount == lines[line].Length)?.Transform;
            group.Children.Add(geometry);
        }
        return group;
    }

    private void DrawStroke()
    {
        if (Stroke is null || StrokeWidth <= 0 || ActualWidth <= 0 || ActualHeight <= 0) { Background = null; return; }
        var drawing = new GeometryDrawing(null, new Pen(Stroke, StrokeWidth) { LineJoin = PenLineJoin.Round }, BuildTextGeometry());
        drawing.Freeze();
        var brush = new DrawingBrush(drawing) {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, ActualWidth, ActualHeight),
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, ActualWidth, ActualHeight),
            Stretch = Stretch.None
        };
        brush.Freeze(); Background = brush;
    }
}
