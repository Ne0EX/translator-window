using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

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
            bool explicitClip = false, bool clipToBounds = false, bool textured = false)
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
            if (textured)
                for (int x = 0; x < width; x += 8)
                {
                    var stripe = new Border { Width = 2, Height = height, Background = Brushes.DarkGray };
                    Canvas.SetLeft(stripe, x); canvas.Children.Add(stripe);
                }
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
        var originalStyle = style;
        var automatic = style with { AutoStyling = true, Effect = CaptionEffect.Outline, Paint = null,
            Choices = new CaptionStyleOptions(CaptionRole.Auto) };
        var source = new SourceStyleEvidence(Role: LetteringRole.Title, Foreground: Colors.Red,
            Fill: new Paint(new[] { Colors.Red }, 0));
        foreach (bool textured in new[] { false, true })
        {
            style = CaptionStyles.FromSource(automatic, source);
            Require(style.Paint?.Inner is not null, "Unknown outline evidence retains a rendered readability edge.");
            var unknown = Render(true, true, fit, textured: textured);
            Require(unknown.Pixels.SequenceEqual(Render(false, true, fit, textured: textured).Pixels),
                "The automatic display edge and Thai marks survive the constrained layout on paper and texture.");
            style = CaptionStyles.FromSource(automatic, source with { Outlines = Array.Empty<Stroke>() });
            Require(style.Paint?.Inner is null, "Proven absent outline remains absent.");
            var absent = Render(true, true, fit, textured: textured);
            Require(!unknown.Pixels.SequenceEqual(absent.Pixels), "Unknown and absent outlines must differ in actual display pixels.");
            style = CaptionStyles.FromSource(automatic with {
                Choices = new CaptionStyleOptions(CaptionRole.Auto, Effect: CaptionEffect.None), Effect = CaptionEffect.None }, source);
            Require(style.Paint?.Inner is null && WhitePixels(Render(true, true, fit, textured: textured).Pixels) == 0,
                "An explicit no-outline choice overrides unknown source evidence.");
            style = CaptionStyles.FromSource(automatic with {
                Choices = new CaptionStyleOptions(CaptionRole.Auto, Effect: CaptionEffect.Outline) }, source with { Outlines = Array.Empty<Stroke>() });
            Require(style.Paint?.Inner is not null && WhitePixels(Render(true, true, fit, textured: textured).Pixels) > 0,
                "An explicit outline overrides measured absence.");
        }
        static int WhitePixels(byte[] pixels) => Enumerable.Range(0, pixels.Length / 4)
            .Count(i => pixels[i * 4] > 245 && pixels[i * 4 + 1] > 245 && pixels[i * 4 + 2] > 245);
        style = originalStyle;
        var profiles = Enumerable.Repeat(style with { DisplayFit = fit with { PixelsPerDip = 1.5 } }, 256).ToArray();
        var held = new PreparedCaptionStyles(Array.Empty<SourceStyleEvidence?>(), profiles,
            Array.Empty<string>(), Array.Empty<CaptionHierarchy>(), Array.Empty<string>());
        Require(SubtitleOverlay.DisplayFitsCurrent(held, 1.5) && !SubtitleOverlay.DisplayFitsCurrent(held, 1),
            "A retained fit is valid only at the same host DPI.");
        var rejected = held with { Profiles = new[] { style },
            AbstainedDisplayFits = new DisplayFit?[] { fit with { Fits = false, PixelsPerDip = 1.5 } } };
        Require(SubtitleOverlay.DisplayFitsCurrent(rejected, 1.5) && !SubtitleOverlay.DisplayFitsCurrent(rejected, 1),
            "An abstained display fit must be retried after the host DPI changes.");
        var dpiTiming = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10000; i++)
            Require(SubtitleOverlay.DisplayFitsCurrent(held, 1.5), "Retained DPI must stay current.");
        dpiTiming.Stop();
        Require(dpiTiming.Elapsed.TotalMilliseconds < 1000,
            $"A 256-caption retained-DPI scan must stay below 0.1ms/frame ({dpiTiming.Elapsed.TotalMilliseconds / 10000:F4}).");
        Console.WriteLine($"PASS retained DPI: 256 captions {dpiTiming.Elapsed.TotalMilliseconds / 10000:F4} ms/frame.");
        CheckNoWrapGeometry();
        CheckHeadingPanel();
        CheckAdjacentTitleSticker();
        Console.WriteLine("PASS display rendering: 700px text / 600px slot / 0.85 compression preserve native and rich raster pixels; body, failed-fit and explicit clips remain active.");
    }

    private static void CheckAdjacentTitleSticker()
    {
        const int width = 720, height = 560;
        var pixels = new byte[width * height * 4];
        // A varied page ground must not be mistaken for a full-height flat column of viewer chrome.
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int at = (y * width + x) * 4, shade = y * 50 / height;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)(120 + shade);
            pixels[at + 3] = 255;
        }
        var series = new Drawing.Rectangle(447, 101, 57, 387);
        for (int glyph = 0; glyph < 10; glyph++)
            for (int y = series.Top + 4 + glyph * 35; y < series.Top + 24 + glyph * 35; y++)
                for (int x = series.Left + 18; x < series.Left + 38; x++)
                { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 255; }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" });
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 60, Role: LetteringRole.Title), new(LetterHeight: 20) };
        var targets = new[] { "ชื่อเรื่อง", "มังงะวรรณคดีคลาสสิก" };
        (double Size, Rect Bounds, string[] Trace) Render(int titleLeft)
        {
            var title = new Drawing.Rectangle(titleLeft, 100, 232, 400);
            var regions = new[] { new TextRegion("\u898b\u51fa\u3057", title), new TextRegion("\u30de\u30f3\u30ac\u53e4\u5178\u6587\u5b66", series,
                SourceEvidenceBounds: new Drawing.Rectangle(333, 0, 285, 560)) }
                .Select(region => region with { TextCompleteness = SourceCompleteness.Complete,
                    MembershipEvidence = PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence = PassageMembershipConfidence.Confirmed }).ToArray();
            var fit = new DisplayFit(targets[0], 60, 1, 0, 0, "title", new Rect(title.X, title.Y, title.Width, title.Height),
                new Rect(0, 0, title.Width, title.Height), 60, title.Width, title.Height, 0, 0, 0, 0, 20, true) {
                PaintedExtent = new Rect(-title.Width / 2.0, -title.Height / 2.0, title.Width, title.Height) };
            var prepared = new PreparedCaptionStyles(evidence, new[] { profile with { DisplayFit = fit }, profile },
                new[] { "title", "body" }, new[] { CaptionHierarchy.Title, CaptionHierarchy.Body }, targets);
            var trace = new System.Collections.Generic.List<string>();
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false, PlacementTrace = trace.Add };
            try
            {
                overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), regions, targets, SubtitleStyle.Overwrite,
                    evidence, 6, frame, japaneseToThai: true, captionStyle: profile, preparedCaptions: prepared,
                    schedulePreparation: false);
                var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Where(border => border.Child is TextBlock && border.Uid != "association-badge").ToArray();
                Require(captions.Any(border => Equals(border.Tag, 1)),
                    $"The series fixture must reach a caption (title x={titleLeft}): {overlay.Outcomes[1]}\n" + string.Join("\n", trace));
                var caption = captions.Single(border => Equals(border.Tag, 1));
                var titleCaption = captions.Single(border => Equals(border.Tag, 0));
                var bounds = new Rect(Canvas.GetLeft(caption), Canvas.GetTop(caption), caption.Width, caption.Height);
                var titleBounds = new Rect(Canvas.GetLeft(titleCaption), Canvas.GetTop(titleCaption), titleCaption.Width, titleCaption.Height);
                Require(overlay.Outcomes[1].Placement == "local" && !bounds.IntersectsWith(titleBounds),
                    "A narrow series remains local without overlapping the enlarged neighboring title.");
                return (((TextBlock)caption.Child).FontSize, bounds, trace.ToArray());
            }
            finally { overlay.Close(); }
        }
        var clear = Render(30);
        var adjacent = Render(200);
        Require(adjacent.Size >= clear.Size && adjacent.Trace.Any(line => line.Contains("region=1 sticker selected")),
            "A centered sticker collision must use a nearby local fit at the same font size, rather than a margin or smaller type.");
        Require(adjacent.Bounds.Left > clear.Bounds.Left,
            "The adjacent title must exercise the sticker's local horizontal collision adjustment.");
    }

    private static void CheckHeadingPanel()
    {
        const int width = 320, height = 200;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        for (int y = 0; y < height; y++)
            for (int x = 200; x < 203; x++)
            { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var region = new TextRegion("heading", new Drawing.Rectangle(100, 60, 90, 26),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed);
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 26, Role: LetteringRole.Heading) };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var fit = new DisplayFit("Heading", 26, 1, 0, 0, "heading", new Rect(100, 60, 90, 26),
            new Rect(0, 0, 90, 26), 26, 90, 26, 0, 0, 0, 0, 20, true) {
            PaintedExtent = new Rect(-60, -10, 120, 20) };
        var traces = new System.Collections.Generic.List<string>();
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false, PlacementTrace = traces.Add };
        try
        {
            void Render(DisplayFit display)
            {
                var prepared = new PreparedCaptionStyles(evidence, new[] { profile with { DisplayFit = display } },
                    new[] { "heading" }, new[] { CaptionHierarchy.Body }, new[] { "Heading" });
                overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), new[] { region }, new[] { "Heading" },
                    SubtitleStyle.Overwrite, evidence, 6, frame, captionStyle: profile, preparedCaptions: prepared,
                    schedulePreparation: false);
            }
            Render(fit);
            Require(traces.Any(line => line.Contains("display=0 refused") && line.Contains("panel=False")),
                "A 26px heading beside a 20px body must reject painted text crossing the panel's x=200 rule.");
            Render(fit with { PaintedExtent = new Rect(-40, -10, 80, 20) });
            var text = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Uid == "caption-display-fit").Select(border => (OutlinedTextBlock)border.Child).Single();
            overlay.UpdateLayout();
            Require(text.ClipToBounds && VisualTreeHelper.GetClip(text) is not null,
                "The safely placed 1.3x heading retains its WPF layout clip next to the panel rule.");
        }
        finally { overlay.Close(); }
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

        var selected = Make(thai + "\n" + thai, wide, TextAlignment.Left, TextWrapping.NoWrap, true);
        var whole = selected.BuildTextGeometry();
        var highlight = selected.BuildTextGeometry(0, thai.Length);
        var selectedInk = Geometry.Combine(whole, highlight, GeometryCombineMode.Intersect, null);
        Require(!selectedInk.IsEmpty() && selectedInk.Bounds.Bottom < whole.Bounds.Bottom,
            "A highlighted first line must retain its transformed ink without colouring the second line.");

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
