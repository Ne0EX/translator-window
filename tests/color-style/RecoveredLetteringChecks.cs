using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckRecoveredLettering()
    {
        static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const int width = 240, height = 80;
        var pixels = new byte[width * height * 4]; var labels = new byte[width * height];
        for (int i = 0; i < labels.Length; i++) pixels[i * 4 + 3] = 255;
        for (int glyph = 0; glyph < 6; glyph++)
            for (int y = 20; y < 60; y++) for (int x = 8 + glyph * 38; x < 34 + glyph * 38; x++)
            {
                int i = y * width + x;
                bool edge = y < 23 || y > 56 || x < 11 + glyph * 38 || x > 30 + glyph * 38;
                labels[i] = edge ? (byte)2 : (byte)1;
                byte color = edge ? (byte)255 : glyph == 2 ? (byte)100 : (byte)0;
                pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = color;
            }
        var paint = SourceStyleMeasurements.RecoveredPaint(pixels, width, height, labels, 1, "ABCDEF", false,
            new SourceStyleEvidence(LetterHeight: 34), default);
        Check(paint.Foreground == Colors.Black && paint.Outlines is [{ Color: var rim, Width: > 0 }] && rim == Colors.White,
            "Recovered ownership must preserve black-core / white-rim polarity.");
        Check(paint.Accents is [{ SourceText: "C" }], "Component-aligned ownership must retain the single grey accent.");
        var style = CaptionStyles.Resolve(new(CaptionRole.Auto), new[] { "Kanit" }) with { AutoStyling = true };
        var source = new SourceStyleEvidence(Role: LetteringRole.Title, GlyphOwnership: true, LetterHeight: 80,
            Footprint: new Rect(0, 0, 400, 200), Vertical: false, Foreground: Colors.Magenta,
            Fill: new Paint(new[] { Colors.Magenta }, 0), Outlines: Array.Empty<Stroke>(), StrokeEm: .07, Contrast: 1.3);
        var styles = CaptionStyles.ForPassages(style, new[] { source, source with { StrokeEm = .09 } },
            new[] { "lettering:test", "lettering:test" }, new[] { "first", "second" }, new[] { "Kanit" }, out _, matchFaces: true);
        Check(ReferenceEquals(styles[0], styles[1]), "Recovered group members must share one style object.");
        var fitted = DisplayFootprint.Fit(source, styles[0], "ALPHA BETA GAMMA", source.Footprint!.Value, 20, 1,
            new[] { "ALPHA ", "BETA ", "GAMMA" }, default, preserveSourceSpan: true);
        Check(fitted is { Fits: true } && !fitted.Text.Contains('\n'), "A recovered source row must remain one row.");
        var columns = new[] {
            source with { Footprint = new Rect(400, 50, 100, 400), Vertical = true },
            source with { Footprint = new Rect(100, 60, 100, 450), Vertical = true } };
        var boxes = new[] { new Rect(350, 50, 200, 400), new Rect(50, 60, 200, 450) };
        var words = new[] { new[] { "ONE ", "TWO ", "THREE ", "FOUR" }, new[] { "FIVE ", "SIX ", "SEVEN ", "EIGHT" } };
        var stack = DisplayFootprint.FitColumns(columns, styles[0], words, boxes, 20, 1, 1.5, default);
        Check(stack is { Length: 2 } && stack.All(fit => fit.Fits)
            && stack[0].FontSize == stack[1].FontSize,
            "A recovered column group must publish at one shared readable size.");
        Check(stack!.Select((fit, i) => fit.PaintedExtent.Width <= boxes[i].Width && fit.PaintedExtent.Height <= boxes[i].Height
            && fit.FontSize >= 20).All(value => value), "Every compact column must remain readable without clipping.");
        // Model-recorded Thai words exercise stacked marks in synthetic column geometry.
        var markedWords = new[] { new[] { "\u0e22\u0e31\u0e07", "\u0e04\u0e07", "\u0e21\u0e2d\u0e07", "\u0e02\u0e36\u0e49\u0e19" }, new[] { "\u0e44\u0e1b", "\u0e2b\u0e32", "\u0e04\u0e38\u0e13", "\u0e2d\u0e22\u0e39\u0e48" } };
        var marked = DisplayFootprint.FitColumns(columns, styles[0], markedWords,
            new[] { new Rect(350, 50, 120, 600), new Rect(50, 60, 120, 600) }, 20, 1, 1.5, default);
        double MinimumGap(DisplayFit fit)
        {
            var rowInk = fit.Text.Split('\n').Select(line => new FormattedText(line, CultureInfo.GetCultureInfo("th-TH"),
                FlowDirection.LeftToRight, new Typeface(ThaiFonts.Family(styles[0].Typeface), FontStyles.Normal,
                    styles[0].Weight, FontStretches.Normal), fit.FontSize / fit.PixelsPerDip, Brushes.Black,
                fit.PixelsPerDip).BuildGeometry(new Point()).Bounds).ToArray();
            return rowInk.Zip(rowInk.Skip(1), (above, below) => fit.LineHeight!.Value
                + (below.Top - above.Bottom) * fit.PixelsPerDip).DefaultIfEmpty(double.PositiveInfinity).Min();
        }
        Check(marked is { Length: 2 } && marked.All(fit => fit.Text.Contains('\n')),
            "The stacked-mark synthetic case must exercise multiple Thai rows.");
        var phrases = DisplayFootprint.FitColumns(columns, styles[0],
            new[] { new[] { "WIDE ", "I ", "WIDE ", "I" }, new[] { "WIDE ", "I ", "WIDE ", "I" } },
            boxes, 20, 1, 1.5, default);
        Console.WriteLine($"Column regressions: ink gaps [{string.Join(", ", marked!.Select(MinimumGap))}], phrase rows [{string.Join(", ", phrases?.Select(fit => fit.Text.Split('\n').Length) ?? Array.Empty<int>())}].");
        Check(marked!.All(fit => MinimumGap(fit) >= Math.Max(2, fit.FontSize * .1) - .001),
            "Adjacent Thai rows need measured ink clearance including stacked marks, not fixed em leading.");
        Check(phrases is { Length: 2 } && phrases.All(fit => fit.Text == "WIDE\nI\nWIDE\nI"),
            "The largest readable shared size must win over a smaller phrase-row layout.");
        var shorter = DisplayFootprint.FitColumns(columns, styles[0], markedWords,
            new[] { new Rect(350, 50, 120, 200), new Rect(50, 60, 120, 200) }, 20, 1, 1.5, default);
        Check(shorter is { Length: 2 } && shorter[0].FontSize == shorter[1].FontSize
            && shorter[0].FontSize < marked![0].FontSize && shorter.All(fit => fit.Fits
                && MinimumGap(fit) >= Math.Max(2, fit.FontSize * .1) - .001),
            "A short column must shrink the shared size enough to keep the measured mark clearance.");
        var packed = DisplayFootprint.FitColumns(columns, styles[0],
            new[] { new[] { "I ", "I ", "I ", "I" }, new[] { "I ", "I ", "I ", "I" } }, boxes, 20, 1, 1.5, default);
        Check(packed is { Length: 2 } && packed.All(fit => fit.Text == "I I I I"
            && fit.Ink.Height < fit.Footprint.Height * .7),
            "Words that fit together must share a compact row even when it covers little of the source height.");
        Check(DisplayFootprint.FitColumns(columns, styles[0], words,
            new[] { boxes[0], new Rect(50, 60, 2, 450) }, 20, 1, 1.5, default) is null,
            "One unfit column must withhold the entire group.");
        var widened = DisplayFootprint.ColumnBoxes(columns.Select(column => column.Footprint!.Value).ToArray(),
            new[] { new Rect(10, 50, 30, 450) }, new Rect(0, 0, 600, 600));
        Check(widened[0].Left >= widened[1].Right && widened[1].Left >= 40 && widened[0].Right <= 600
            && widened.Select((box, i) => box.Width <= columns[i].Footprint!.Value.Width * 3
                && box.X + box.Width / 2 == columns[i].Footprint!.Value.X + columns[i].Footprint!.Value.Width / 2).All(value => value),
            "Symmetric widening stops at neighbouring columns, other regions, the image and the three-width cap.");
        var unbroken = DisplayFootprint.FitColumns(columns, styles[0], new[] { new[] { "UNBROKEN" }, words[1] },
            boxes, 20, 1, 1.5, default);
        Check(unbroken is { Length: 2 } && unbroken[0].Text == "UNBROKEN",
            "One readable unbroken word stays one row; it need not fill the column height.");
        Console.WriteLine("PASS: recovered paint polarity, component accents, shared style and row fit.");
    }
}
