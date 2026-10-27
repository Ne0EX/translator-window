using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckDisplayRender()
    {
        const string value = "ก่ำกิ้ง รัก";
        const int width = 780, height = 200;
        var fit = new DisplayFit(value, 72, .85, 0, 0, "compress", new Rect(0, 0, 600, 160),
            new Rect(0, 0, 700, 160), 72, 700, 160, 10, 10, 10, 10, 24, true);
        var style = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Bold, Colors.Red,
            CaptionEffect.None, Colors.White) { Paint = new CaptionPaint(Colors.Red, null, Colors.Yellow, 90,
                new Stroke(Colors.White, .04), new Stroke(Colors.Blue, .04), null, null, Terminal.Rounded) };

        (OutlinedTextBlock Text, byte[] Pixels) Render(bool constrained, bool rich, DisplayFit? tag,
            bool explicitClip = false, bool clipToBounds = false)
        {
            var text = new OutlinedTextBlock {
                Text = value, FontFamily = ThaiFonts.Family("Kanit"), FontWeight = FontWeights.Bold,
                FontSize = 72, Foreground = Brushes.Red, Width = 700, Height = 160,
                Padding = new Thickness(10), TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Right,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Language = XmlLanguage.GetLanguage("th-TH"), RenderTransform = new ScaleTransform(.85, 1), Tag = tag,
                ClipToBounds = clipToBounds
            };
            if (rich) text.WithPaint(style); else text.SetStroke(Brushes.Blue, 6);
            if (explicitClip) text.Clip = new RectangleGeometry(new Rect(0, 0, 400, 160));
            var canvas = new Canvas { Width = width, Height = height, Background = Brushes.Gray };
            FrameworkElement child = constrained ? new Border { Width = 600, Height = 160, Child = text } : text;
            Canvas.SetLeft(child, 20); Canvas.SetTop(child, 20); canvas.Children.Add(child);
            canvas.Measure(new Size(width, height)); canvas.Arrange(new Rect(0, 0, width, height)); canvas.UpdateLayout();
            return (text, RasterLayer(canvas, width, height));
        }

        foreach (bool rich in new[] { false, true })
        {
            var reference = Render(false, rich, fit);
            var fitted = Render(true, rich, fit);
            Rect hard = reference.Text.HardLetteringBounds();
            Require(hard.Right > 600 && hard.Right * .85 < 600 && hard.Left >= 0 && hard.Bottom < 160,
                "The literal 700px lettering crosses its 600px layout slot before the 0.85 transform, and fits completely afterward.");
            Require(reference.Text.ActualWidth == 700 && fitted.Text.ActualWidth == 700,
                "Both native and constrained fixtures retain the literal 700px uncompressed shaping width.");
            Require(reference.Pixels.SequenceEqual(fitted.Pixels),
                $"Successful display fit must preserve every raster pixel after compression in a smaller layout slot (rich={rich}, effective clip={VisualTreeHelper.GetClip(fitted.Text)?.Bounds}).");
            Require(VisualTreeHelper.GetClip(fitted.Text) is null,
                "Successful transformed display lettering has no implicit layout-slot clip.");
            foreach (var tag in new DisplayFit?[] { null, fit with { Fits = false } })
            {
                var ordinary = Render(true, rich, tag);
                Require(VisualTreeHelper.GetClip(ordinary.Text) is not null && !ordinary.Pixels.SequenceEqual(reference.Pixels),
                    "Ordinary body and failed display fits keep the existing WPF layout clipping.");
            }
            var clipped = Render(true, rich, fit, explicitClip: true);
            Require(VisualTreeHelper.GetClip(clipped.Text)?.Bounds == new Rect(0, 0, 400, 160)
                && !clipped.Pixels.SequenceEqual(reference.Pixels), "An explicit caller clip still applies to successful display fits.");
            var bounded = Render(true, rich, fit, clipToBounds: true);
            Require(VisualTreeHelper.GetClip(bounded.Text) is not null && !bounded.Pixels.SequenceEqual(reference.Pixels),
                "An explicit ClipToBounds request still clips a successful display fit.");
        }
        var profiles = Enumerable.Repeat(style with { DisplayFit = fit with { PixelsPerDip = 1.5 } }, 256).ToArray();
        var held = new PreparedCaptionStyles(Array.Empty<SourceStyleEvidence?>(), profiles,
            Array.Empty<string>(), Array.Empty<CaptionHierarchy>(), Array.Empty<string>());
        Require(SubtitleOverlay.DisplayFitsCurrent(held, 1.5) && !SubtitleOverlay.DisplayFitsCurrent(held, 1),
            "A retained fit is valid only at the same host DPI.");
        var dpiTiming = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10000; i++)
            Require(SubtitleOverlay.DisplayFitsCurrent(held, 1.5), "Retained DPI must stay current.");
        dpiTiming.Stop();
        Require(dpiTiming.Elapsed.TotalMilliseconds < 1000,
            $"A 256-caption retained-DPI scan must stay below 0.1ms/frame ({dpiTiming.Elapsed.TotalMilliseconds / 10000:F4}).");
        Console.WriteLine($"PASS retained DPI: 256 captions {dpiTiming.Elapsed.TotalMilliseconds / 10000:F4} ms/frame.");
        CheckNoWrapGeometry();
        Console.WriteLine("PASS display rendering: 700px text / 600px slot / 0.85 compression preserve native and rich raster pixels; body, failed-fit and explicit clips remain active.");
    }

    private static void CheckNoWrapGeometry()
    {
        const string thai = "สารบัญ";
        const double narrow = 43, wide = 120, font = 21.350830078125 / 1.5;
        OutlinedTextBlock Make(string value, double width, TextAlignment alignment, TextWrapping wrapping,
            bool effects = false)
        {
            var text = new OutlinedTextBlock {
                Text = value, FontFamily = ThaiFonts.Family("Kanit"), FontWeight = FontWeights.Bold,
                FontSize = font, Foreground = Brushes.Black, Width = width, Height = 100,
                Language = XmlLanguage.GetLanguage("th-TH"), TextWrapping = wrapping, TextAlignment = alignment,
                LineHeight = font * 1.05, LineStackingStrategy = LineStackingStrategy.BlockLineHeight
            };
            if (effects) text.TextEffects = new TextEffectCollection { new TextEffect {
                PositionStart = 0, PositionCount = thai.Length, Transform = new TranslateTransform(3, 0) } };
            var canvas = new Canvas { Width = 150, Height = 120 };
            canvas.Children.Add(text);
            canvas.Measure(new Size(150, 120)); canvas.Arrange(new Rect(0, 0, 150, 120)); canvas.UpdateLayout();
            return text;
        }
        static void Near(double actual, double expected, string message)
            => Require(Math.Abs(actual - expected) < .001, $"{message}: {actual:R} != {expected:R}.");
        foreach (var alignment in new[] { TextAlignment.Left, TextAlignment.Center, TextAlignment.Right })
            foreach (bool multiline in new[] { false, true })
                foreach (bool effects in multiline ? new[] { false, true } : new[] { false })
                {
                    string value = multiline ? thai + "\n" + thai : thai;
                    var small = Make(value, narrow, alignment, TextWrapping.NoWrap, effects);
                    var large = Make(value, wide, alignment, TextWrapping.NoWrap, effects);
                    Rect a = small.BuildTextGeometry().Bounds, b = large.BuildTextGeometry().Bounds;
                    Require(a.Width > 42 && a.Height > 11.5,
                        $"NoWrap must retain the whole literal Thai heading including its final marks: {a}.");
                    Near(a.Width, b.Width, "NoWrap ink width must not lose or reflow a glyph");
                    Near(a.Height, b.Height, "NoWrap ink height must not lose or reflow a glyph");
                    double actualWidthDifference = large.ActualWidth - small.ActualWidth;
                    double difference = alignment == TextAlignment.Center ? actualWidthDifference / 2
                        : alignment == TextAlignment.Right ? actualWidthDifference : 0;
                    Near(b.X - a.X, difference,
                        $"NoWrap keeps alignment relative to arranged widths {small.ActualWidth:R}/{large.ActualWidth:R} ({alignment}, multiline={multiline}, effects={effects})");
                    Near(a.Y, b.Y, "NoWrap keeps the explicit line positions");
                    if (effects)
                    {
                        var group = (GeometryGroup)small.BuildTextGeometry();
                        Require(group.Children.Count == 2
                            && group.Children[0].Transform is TranslateTransform { X: 3 },
                            "Per-line TextEffects retain their explicit transform and both lines.");
                    }
                }

        var wrap = Make(thai + " " + thai, narrow, TextAlignment.Center, TextWrapping.Wrap);
        var legacy = new System.Windows.Media.FormattedText(wrap.Text, wrap.Language.GetEquivalentCulture(), wrap.FlowDirection,
            new Typeface(wrap.FontFamily, wrap.FontStyle, wrap.FontWeight, wrap.FontStretch), wrap.FontSize,
            wrap.Foreground, VisualTreeHelper.GetDpi(wrap).PixelsPerDip) {
                TextAlignment = wrap.TextAlignment, MaxTextWidth = narrow, LineHeight = wrap.LineHeight };
        Rect actual = wrap.BuildTextGeometry().Bounds, expected = legacy.BuildGeometry(new Point()).Bounds;
        Near(actual.X, expected.X, "Wrap control X"); Near(actual.Y, expected.Y, "Wrap control Y");
        Near(actual.Width, expected.Width, "Wrap control width"); Near(actual.Height, expected.Height, "Wrap control height");

        var timed = Enumerable.Range(0, 8).Select(_ => Make(thai, narrow, TextAlignment.Center, TextWrapping.NoWrap)).ToArray();
        foreach (var text in timed) text.BuildTextGeometry();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int frame = 0; frame < 20; frame++) foreach (var text in timed) text.BuildTextGeometry();
        watch.Stop();
        double millisecondsPerFrame = watch.Elapsed.TotalMilliseconds / 20;
        Require(millisecondsPerFrame < 50, $"Eight no-wrap geometry builds must stay below 50 ms/frame ({millisecondsPerFrame:F3}).");
        Console.WriteLine($"PASS no-wrap geometry: complete Thai, alignment, explicit lines, effects, unchanged Wrap; 8 captions {millisecondsPerFrame:F3} ms/frame.");
    }
}
