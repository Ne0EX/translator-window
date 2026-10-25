using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckEdgeLetteringAndArt()
    {
        var text = new Rectangle(23, 16, 34, 24);
        byte[] source = Frame((x, y) => x < 14 || x >= 66 || y < 8 || y >= 42
            ? System.Drawing.Color.Black : System.Drawing.Color.White);
        DrawLettering(source, System.Drawing.Color.Black);
        for (int y = 35; y <= 42; y++) for (int x = 30; x < 34; x++) Set(source, x, y, System.Drawing.Color.Black);
        var plan = SourceCover.TryCreateBubble(source, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => true, default);
        Require(plan is not null && plan.Covers(31, 39) && !plan.Covers(31, 42),
            "Lettering touching a container edge must be recovered up to, but never across, the contour.");
        Require(SourceCover.TryCreateBubble(source, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => false, default) is null, "An exhausted flood budget must stop qualification.");
        int inspected = 0;
        var open = SourceCover.TryCreateBubble(Frame((x, y) => System.Drawing.Color.White), Width, Height,
            text, new Rectangle(0, 0, Width, Height), null, new[] { text }, n => { inspected += n; return true; },
            default, sealGaps: true);
        Require(open is null && inspected > 0 && inspected < Width * Height,
            "An escaped flood must charge inspected pixels, not unused search space.");
        var colored = (byte[])source.Clone();
        for (int y = 12; y < 36; y++) Set(colored, 64, y, System.Drawing.Color.FromArgb(210, 225, 250));
        var coloredPlan = SourceCover.TryCreateBubble(colored, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => true, default);
        Require(coloredPlan is null || !coloredPlan.ContainsLettering(colored, Width, text, _ => { }, default, contour: true),
            "Narrow colored artwork outside lettering must not be flattened into white container paper.");
        var clipped = coloredPlan?.Within(new Rectangle(14, 8, 48, 34), _ => { }, default);
        Require(clipped is not null && clipped.ContainsLettering(colored, Width, text, _ => { }, default, contour: true),
            "Artwork excluded from this lobe must not disqualify its lettering cover.");

        bool Interior(int x, int y) => x > 10 && x < 70 && y > 4 && y < 44
            && !(x <= 38 && y >= 8 + (x - 10) * 19.0 / 28 && y <= 20 + (x - 10) * 7.0 / 28);
        var jagged = Frame((x, y) => Interior(x, y)
            && Enumerable.Range(-1, 3).All(dx => Enumerable.Range(-1, 3).All(dy => Interior(x + dx, y + dy)))
            || !Interior(x, y) ? System.Drawing.Color.White : System.Drawing.Color.Black);
        for (int y = 14; y < 36; y++) for (int x = 50; x < 54; x++) Set(jagged, x, y, System.Drawing.Color.Black);
        var jaggedText = new Rectangle(20, 10, 40, 28);
        var jaggedPlan = SourceCover.TryCreateBubble(jagged, Width, Height, jaggedText, new Rectangle(0, 0, Width, Height),
            null, new[] { jaggedText }, _ => true, default);
        Require(jaggedPlan is not null && jaggedPlan.Covers(51, 18) && !jaggedPlan.Covers(39, 27)
            && jaggedPlan.ContainsLettering(jagged, Width, jaggedText, _ => { }, default, contour: true),
            "Recovering edge lettering must retain an inward outline tip between two paper spans.");

        var shortText = new Rectangle(23, 10, 34, 16);
        var lowerArt = Frame((x, y) => x < 14 || x >= 66 || y < 6 || y >= 44
            || x >= 30 && x < 34 && (y >= 35 || y >= 13 && y < 22)
            ? System.Drawing.Color.Black : System.Drawing.Color.White);
        var shortPlan = SourceCover.TryCreateBubble(lowerArt, Width, Height, shortText,
            new Rectangle(0, 0, Width, Height), null, new[] { shortText }, _ => true, default);
        Require(shortPlan is not null && shortPlan.Covers(31, 17) && !shortPlan.Covers(31, 37),
            "Lettering recovery must not extend its source-width strip into dark art below the text fringe.");

        var clippedText = new Rectangle(28, 8, 20, 26);
        var clippedGlyph = Frame((x, y) => x < 10 || x >= 70 || y < 4 || y >= 44
            ? System.Drawing.Color.FromArgb(25, 26, 26)
            : x >= 33 && (x < 39 && y >= 29 || x < 35 && y >= 12 && y < 22)
                ? System.Drawing.Color.FromArgb(130, 124, 80) : System.Drawing.Color.White);
        Set(clippedGlyph, 35, 41, System.Drawing.Color.FromArgb(255, 255, 100));
        var edgePlan = SourceCover.TryCreateBubble(clippedGlyph, Width, Height, clippedText,
            new Rectangle(0, 0, Width, Height), null, new[] { clippedText }, _ => true, default);
        Require(edgePlan is not null && edgePlan.Covers(34, 42) && !edgePlan.Covers(35, 41) && !edgePlan.Covers(34, 44)
            && edgePlan.ContainsLettering(clippedGlyph, Width, clippedText, _ => { }, default, contour: true),
            $"A clipped glyph keeps its tinted core, bright decoration and the captured content boundary distinct: {edgePlan?.FootprintBounds}; ink={edgePlan?.Covers(34, 42)}, decoration={edgePlan?.Covers(35, 41)}, boundary={edgePlan?.Covers(34, 44)}, complete={edgePlan?.ContainsLettering(clippedGlyph, Width, clippedText, _ => { }, default, contour: true)}.");
        var localBalloon = (byte[])clippedGlyph.Clone();
        for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++)
            if (x < 9 || x >= 71 || y >= 45) Set(localBalloon, x, y, System.Drawing.Color.White);
        var localPlan = SourceCover.TryCreateBubble(localBalloon, Width, Height, clippedText,
            new Rectangle(0, 0, Width, Height), null, new[] { clippedText }, _ => true, default);
        Require(localPlan is not null && !localPlan.Covers(34, 42),
            "A fully visible balloon near the capture bottom must keep its attached outline/art below the lettering fringe.");

        const int width = 180, height = 200;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            bool glyph = x >= 50 && x < 90 && y >= 45 && y < 125 && y % 24 < 8;
            bool art = x >= 112 && x < 120 && y >= 128;
            int at = (y * width + x) * 4;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = glyph || art ? (byte)255 : (byte)24;
            pixels[at + 3] = 255;
        }
        var erased = LetteringEraser.Erase(pixels, width, height, new Rectangle(40, 35, 90, 110), default);
        Require(erased is { FlatBackground: true }, "Flat paper with a small art intrusion must remain reconstructible.");
        int Pixel(int x, int y) => ((y - erased!.Bounds.Y) * erased.Bounds.Width + x - erased.Bounds.X) * 4;
        Require(erased!.Patch[Pixel(115, 136)] == 255 && erased.Patch[Pixel(60, 50)] == 24,
            "A flat rebuild must erase glyphs and preserve edge-connected art inside the text rectangle.");
    }

    // Private saved pixels stay outside the repository; the manifest carries independent ink/art samples.
    private static void CheckSavedCovers(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string name = item.GetProperty("id").GetString()!;
            string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, item.GetProperty("image").GetString()!));
            var bitmap = new FormatConvertedBitmap(new BitmapImage(new Uri(path)), PixelFormats.Bgra32, null, 0);
            int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
            var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
            int[] r = item.GetProperty("region").EnumerateArray().Select(n => n.GetInt32()).ToArray();
            var region = new Rectangle(r[0], r[1], r[2], r[3]);
            var area = new Rectangle(0, 0, width, height);
            var mask = Rectangle.Intersect(area, Rectangle.Inflate(region, 6, 6));
            var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, region, mask);
            var search = Rectangle.Intersect(area, Rectangle.Inflate(region, Math.Max(96, Math.Max(region.Width, region.Height)), Math.Max(96, region.Height)));
            if (item.TryGetProperty("search", out var searchBox))
            {
                var s = searchBox.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                search = new Rectangle(s[0], s[1], s[2], s[3]);
            }
            var container = SourceCover.TryCreateBubble(pixels, width, height, region, search, footprint, new[] { region }, _ => true, default);
            var contour = container;
            if (container is not null && footprint is not null) container = container.IncludeFootprint(footprint, region, _ => { }, default);
            var erased = LetteringEraser.Erase(pixels, width, height, region, default);
            var styles = new SourceStyleCache(); styles.BeginFrame(pixels);
            var style = styles.Get(pixels, width, height, region, default);
            Console.WriteLine($"{name}: footprint={footprint?.FootprintBounds}, container={container?.FootprintBounds}, complete={container?.ContainsLettering(pixels, width, region, _ => { }, default, true)}, eraser-flat={erased?.FlatBackground}, ink={style.Foreground}");
            byte[] result = (byte[])pixels.Clone();
            string kind = item.GetProperty("kind").GetString()!;
            Require(kind is "container" or "eraser" or "polarity", name + ": unknown saved-pixel check kind.");
            if (kind == "container")
            {
                Require(container is not null && container.ContainsLettering(pixels, width, region, _ => { }, default, true),
                    name + ": a bounded container must cover its lettering.");
                result = container!.Apply(pixels, width, height, width * 4);
            }
            else if (kind == "eraser")
            {
                Require(erased is { FlatBackground: true }, name + ": flat paper must use the eraser.");
                for (int y = 0; y < erased!.Bounds.Height; y++)
                    erased.Patch.AsSpan(y * erased.Bounds.Width * 4, erased.Bounds.Width * 4)
                        .CopyTo(result.AsSpan(((y + erased.Bounds.Y) * width + erased.Bounds.X) * 4));
            }
            if (item.TryGetProperty("darkFill", out var dark))
                Require(style.Foreground is { } fill && (dark.GetBoolean() ? fill.R < 64 : fill.R > 224), name + ": glyph fill polarity.");
            if (item.TryGetProperty("samples", out var samples))
                foreach (var sample in samples.EnumerateArray())
                {
                    var values = sample.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                    int at = (values[1] * width + values[0]) * 4;
                    Require(Enumerable.Range(0, 3).All(c => Math.Abs(result[at + c] - values[4 - c]) <= 8), name + ": reconstructed ink at " + values[0] + "," + values[1]);
                }
            if (item.TryGetProperty("preserve", out var preserve))
                foreach (var point in preserve.EnumerateArray())
                {
                    var xy = point.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                    int at = (xy[1] * width + xy[0]) * 4;
                    Require(result.AsSpan(at, 4).SequenceEqual(pixels.AsSpan(at, 4)), name + ": preserved art at " + xy[0] + "," + xy[1]
                        + $" (contour={contour?.Covers(xy[0], xy[1])}, footprint={footprint?.Covers(xy[0], xy[1])})");
                }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, result, width * 4)));
            using var output = File.Create(Path.Combine(Path.GetDirectoryName(manifest)!, name + ".after.png")); encoder.Save(output);
        }
    }
}
