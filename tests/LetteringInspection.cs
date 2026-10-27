using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

internal static class LetteringInspection
{
    internal static Rect HardLetteringBounds(this OutlinedTextBlock text)
    {
        var geometry = text.BuildTextGeometry();
        double radius = text.Paint is null ? text.StrokeWidth / 2 : ((text.Paint.Inner?.Width ?? 0) + (text.Paint.Outer?.Width ?? 0)) * text.FontSize;
        return radius <= 0 ? geometry.Bounds : geometry.GetRenderBounds(new Pen(Brushes.Black, radius * 2) {
            LineJoin = text.LayerJoin, MiterLimit = 2.5 });
    }

    internal static double LineLetterHeight(this OutlinedTextBlock text)
    {
        var heights = new List<double>();
        foreach (string line in text.Text.Replace("\r", "").Split('\n'))
        {
            var shape = new FormattedText(line, text.Language.GetEquivalentCulture(), text.FlowDirection,
                new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black,
                VisualTreeHelper.GetDpi(text).PixelsPerDip).BuildGeometry(new Point()).Bounds;
            if (!shape.IsEmpty) heights.Add(shape.Height);
        }
        heights.Sort();
        return heights.Count == 0 ? 0 : heights[heights.Count / 2];
    }
}
