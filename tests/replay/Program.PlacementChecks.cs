using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static Rect PaintedVisualExtent(Border visual)
    {
        var extent = VisualTreeHelper.GetDescendantBounds(visual);
        extent.Union(new Rect(new Point(), visual.RenderSize));
        if (visual.Child is TextBlock { Effect: System.Windows.Media.Effects.DropShadowEffect shadow })
            extent.Inflate(shadow.BlurRadius + shadow.ShadowDepth, shadow.BlurRadius + shadow.ShadowDepth);
        return extent;
    }

    private static Box PaintedBoundsFor(Border visual, Box allocated)
    {
        var extent = PaintedVisualExtent(visual);
        double scaleX = allocated.Width / visual.RenderSize.Width, scaleY = allocated.Height / visual.RenderSize.Height;
        int left = (int)Math.Floor(extent.Left * scaleX), top = (int)Math.Floor(extent.Top * scaleY);
        int width = (int)Math.Ceiling(extent.Right * scaleX) - left;
        int height = (int)Math.Ceiling(extent.Bottom * scaleY) - top;
        var blank = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            new byte[checked(width * height * 4)], width * 4);
        var item = new SceneItem("footprint", null, new Box(-left, -top, allocated.Width, allocated.Height),
            null, Array.Empty<string>(), "", "", 0, "", "", null);
        var pixels = Pixels(RenderCapturedView(blank, new[] { visual }, new[] { item }, width, height));
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            if (pixels[(y * width + x) * 4 + 3] != 0)
            {
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            }
        return maxX < 0 ? new Box(allocated.X, allocated.Y, 0, 0)
            : new Box(allocated.X + left + minX, allocated.Y + top + minY, maxX - minX + 1, maxY - minY + 1);
    }

    private static void VerifyPlacementFootprints()
    {
        var text = new TextBlock { Text = "กิ้", FontSize = 24, FontFamily = new FontFamily("Leelawadee UI"),
            Foreground = Brushes.Black, TextEffects = new TextEffectCollection {
                new TextEffect { PositionStart = 0, PositionCount = 3, Transform = new TranslateTransform(90, 0) }
            } };
        var border = new Border { Width = 80, Height = 50, Child = text };
        border.Measure(new Size(80, 50));
        border.Arrange(new Rect(0, 0, 80, 50));
        border.UpdateLayout();
        var pixels = new byte[200 * 100 * 4];
        Array.Fill(pixels, (byte)255);
        var frame = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, pixels, 800);
        frame.Freeze();
        var item = new SceneItem("caption", "overhang", new Box(20, 20, 80, 50), text.Text,
            new[] { text.Text }, text.FontFamily.Source, "Normal", 24, "#FF000000", "#00FFFFFF", null);
        var rendered = Pixels(RenderCapturedView(frame, new[] { border }, new[] { item }, 200, 100));
        bool paintedBeyondSlot = false;
        for (int y = 0; y < 100; y++)
        for (int x = 100; x < 200; x++)
        {
            int offset = (y * 200 + x) * 4;
            paintedBeyondSlot |= rendered[offset] != 255 || rendered[offset + 1] != 255 || rendered[offset + 2] != 255;
        }
        Require(paintedBeyondSlot, "Saved rendering must expose actual Thai glyph overhang beyond its allocation, rather than shrinking it into the slot.");
        text.TextEffects[0].Transform = new TranslateTransform(45, 0);
        text.Effect = new System.Windows.Media.Effects.DropShadowEffect {
            Color = Colors.Black, Direction = 0, ShadowDepth = 40, BlurRadius = 6, Opacity = 1
        };
        border.UpdateLayout();
        rendered = Pixels(RenderCapturedView(frame, new[] { border }, new[] { item }, 200, 100));
        paintedBeyondSlot = false;
        for (int y = 0; y < 100; y++)
        for (int x = 100; x < 200; x++)
        {
            int offset = (y * 200 + x) * 4;
            paintedBeyondSlot |= rendered[offset] != 255 || rendered[offset + 1] != 255 || rendered[offset + 2] != 255;
        }
        Require(paintedBeyondSlot, "Saved rendering must include a shadow outside the caption allocation.");
        var canvas = new Canvas { Width = 500, Height = 500 };
        Canvas.SetLeft(border, 210); Canvas.SetTop(border, 180);
        canvas.Children.Add(border);
        canvas.Measure(new Size(500, 500));
        canvas.Arrange(new Rect(0, 0, 500, 500));
        canvas.UpdateLayout();
        var attached = Pixels(RenderCapturedView(frame, new[] { border }, new[] { item }, 200, 100));
        Require(rendered.AsSpan().SequenceEqual(attached),
            "A positioned caption must preserve its local pixels when the saved renderer maps it into capture coordinates.");
        Console.WriteLine("PASS placement footprint: translated Thai marks beyond the allocated slot remain visible to the pixel oracle.");
    }
}
