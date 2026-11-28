using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Brushes = System.Windows.Media.Brushes;

internal static partial class Program
{
    private static bool CheckContours(string[] args)
    {
        if (args.Length == 2 && args[0] == "--saved-contours") { Saved(args[1]); return true; }
        if (args.Contains("--check-cover-controls"))
        {
            CheckPlainCover(); CheckPaperColumns(); CheckResidueRepair(); CheckWhitePaperShading(); CheckSealedGapBubble();
            CheckEdgeLetteringAndArt(); CheckUnclaimedContainerInk(); CheckBodyLetteringScale(); CheckGradientCover();
            CheckOutlinedDarkCover(); CheckStripedArtworkFallback(); CheckInteriorArtworkFallback(); CheckCompactArtworkFallback();
            CheckThinConnectorFallback(); CheckArtworkFallback(); CheckBoundedCover(); CheckCancellation();
            Console.WriteLine("PASS existing source-cover, CoverPixelChecks and paper-column controls.");
            return true;
        }
        if (args.Length == 0 || args.Contains("--check-contours")) Synthetic();
        return args.Contains("--check-contours");
    }

    private static void Synthetic()
    {
        CheckNotchedBubbleLettering();
        const int width = 180, height = 220;
        var failures = new System.Collections.Generic.List<string>();
        foreach (string name in new[] { "enclosed-budget", "crown", "arc", "foliage", "edge-glyph-ruby", "joined-gap", "footprint-contour" })
        {
            int previousFailures = failures.Count;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(Rectangle area, byte shade)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = shade;
            }
            Paint(new Rectangle(0, 0, width, height), 128);
            Paint(new Rectangle(20, 20, 140, 180), 255);
            var owner = new Rectangle(55, 45, 70, 110);
            var owners = new[] { owner };
            var japanese = Rectangle.Empty;
            var ruby = Rectangle.Empty;
            foreach (int y in new[] { 55, 80, 105 })
            {
                Paint(new Rectangle(70, y, 3, 14), 0);
                Paint(new Rectangle(70, y + 5, 15, 3), 0);
                Paint(new Rectangle(82, y, 3, 14), 0);
            }
            var art = new Rectangle(95, 145, 14, 55);
            if (name == "crown")
            {
                Paint(art, 0);
                Paint(new Rectangle(90, 155, 25, 45), 0);
            }
            if (name == "arc")
            {
                art = new Rectangle(40, 162, 100, 3);
                Paint(art, 0); Paint(new Rectangle(40, 162, 3, 38), 0); Paint(new Rectangle(137, 162, 3, 38), 0);
            }
            if (name == "foliage")
            {
                art = new Rectangle(100, 160, 7, 40);
                Paint(art, 0);
                for (int y = 160; y < 200; y += 10) Paint(new Rectangle(90, y, 25, 4), 0);
            }
            if (name == "footprint-contour")
            {
                art = new Rectangle(95, 145, 3, 55);
                Paint(art, 0);
            }
            if (name == "joined-gap")
            {
                owners = new[] { new Rectangle(55, 45, 70, 80), new Rectangle(55, 175, 70, 20) };
                owner = Rectangle.Union(owners[0], owners[1]);
                Paint(new Rectangle(70, 180, 3, 10), 0);
                art = new Rectangle(100, 135, 8, 25);
                Paint(art, 0); Paint(new Rectangle(100, 155, 60, 5), 0);
            }
            if (name == "edge-glyph-ruby")
            {
                owner = new Rectangle(55, 45, 70, 150); owners = new[] { owner };
                japanese = Glyph("\u65e5", 24, 70, 200);
                ruby = Glyph("\u306b\u3061", 8, 110, 65);
            }
            int charged = 0;
            var plan = SourceCover.TryCreateBubble(pixels, width, height, owner,
                new Rectangle(0, 0, width, height), null, owners,
                count => (charged += count) <= (name == "enclosed-budget" ? width * height : int.MaxValue), default);
            Require(plan is not null, name + ": container must remain available for local lettering.");
            if (name == "footprint-contour")
            {
                var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, owner, Rectangle.Inflate(owner, 6, 6));
                Require(footprint is not null, name + ": sampled footprint must exercise inclusion.");
                plan = plan!.IncludeFootprint(footprint!, owner, _ => { }, default);
            }
            var output = plan!.Apply(pixels, width, height, width * 4);
            Require(output[(60 * width + 71) * 4] == 255, name + ": known lettering must be erased.");
            if (name == "edge-glyph-ruby")
            {
                foreach (var box in new[] { japanese, ruby })
                {
                    int ink = 0, remaining = 0;
                    for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    {
                        int at = (y * width + x) * 4;
                        if (pixels[at] > 215) continue;
                        if (output[at] < 240) remaining++;
                        ink++;
                    }
                    Require(ink >= 8, name + ": Japanese and ruby controls need actual raster ink.");
                    if (remaining > 0) failures.Add(name + $": {remaining}/{ink} Japanese lettering pixels remain in {box}.");
                }
                Require(output[(200 * width + 71) * 4] == 128, name + ": original boundary must survive.");
            }
            else
            {
                int damage = 0;
                for (int y = art.Top; y < art.Bottom; y++) for (int x = art.Left; x < art.Right; x++)
                    if (!output.AsSpan((y * width + x) * 4, 4).SequenceEqual(pixels.AsSpan((y * width + x) * 4, 4))) damage++;
                if (damage > 0) failures.Add(name + $": {damage} protected art pixels changed.");
            }
            Console.WriteLine((failures.Count == previousFailures ? "PASS" : "FAIL") + " contour: " + name);

            Rectangle Glyph(string text, int size, int left, int bottom)
            {
                var formatted = new System.Windows.Media.FormattedText(text, System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                    System.Windows.FlowDirection.LeftToRight, new Typeface("Yu Gothic UI"), size, Brushes.Black, 1);
                var geometry = formatted.BuildGeometry(new System.Windows.Point());
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, width, height));
                    drawing.PushTransform(new TranslateTransform(left - geometry.Bounds.Left, bottom - geometry.Bounds.Bottom));
                    drawing.DrawGeometry(Brushes.Black, null, geometry);
                    drawing.Pop();
                }
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var glyph = new byte[pixels.Length]; bitmap.CopyPixels(glyph, width * 4, 0);
                for (int at = 0; at < glyph.Length; at += 4)
                    if (glyph[at] < 255) glyph.AsSpan(at, 4).CopyTo(pixels.AsSpan(at, 4));
                return Rectangle.FromLTRB(left, (int)Math.Floor(bottom - geometry.Bounds.Height),
                    left + (int)Math.Ceiling(geometry.Bounds.Width), bottom);
            }
        }
        Require(failures.Count == 0, string.Join("\n", failures));
    }

    private static void CheckNotchedBubbleLettering()
    {
        const int width = 600, height = 420;
        var pixels = Enumerable.Repeat((byte)248, width * height * 4).ToArray();
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var owner = new Rectangle(260, 155, 72, 92);
        for (int y = 105; y < 300; y++) for (int x = 220; x < 375; x++)
        {
            double radius = Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2);
            if (radius >= .94 && radius <= 1) Set(x, y, 18, 18, 18);
            else if (radius < .94) Set(x, y, 242, 237, 238);
        }
        for (int x = owner.Left + 4; x < owner.Right - 3; x += 8)
            Fill(new Rectangle(x, owner.Top + 5, 3, owner.Height - 10), 18);
        Fill(new Rectangle(291, 123, 4, 12), 18);
        Fill(new Rectangle(291, 272, 4, 12), 223);
        for (int y = 184; y < 194; y++) for (int x = 220; x < 326; x++)
            if (Math.Pow((x - 297.5) / 77.5, 2) + Math.Pow((y - 202.5) / 97.5, 2) < .94
                && pixels[(y * width + x) * 4] != 18) Set(x, y, 255, 255, 255);
        Set(269, 187, 213, 221, 227); Set(277, 190, 232, 236, 219);
        for (int y = 105; y <= 210; y++) for (int x = 248; x <= 330; x++)
        {
            double t = Math.Clamp(((x - 260d) * 55 + (y - 105d) * 100) / 13025, 0, 1);
            double distance = Math.Sqrt(Math.Pow(x - (260 + t * 55), 2) + Math.Pow(y - (105 + t * 100), 2));
            if (distance < 7)
            {
                byte shade = distance < 4 ? (byte)255 : (byte)218;
                Set(x, y, shade, shade, shade);
            }
        }
        var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, owner, Rectangle.Inflate(owner, 6, 6));
        var plan = SourceCover.TryCreateBubble(pixels, width, height, owner, Rectangle.Inflate(owner, 96, 96),
            footprint, new[] { owner }, _ => true, default);
        Require(plan is not null, "A notched closed bubble must retain its container.");
        foreach (var point in new[] { new Point(284, 159), new Point(303, 173), new Point(312, 189), new Point(316, 209) })
            Require(!plan!.Covers(point.X, point.Y), $"The pale notch must remain outside the container at {point}.");
        if (footprint is not null) plan = plan!.IncludeFootprint(footprint, owner, _ => { }, default);
        var output = plan!.Apply(pixels, width, height, width * 4);
        foreach (var box in new[] { owner, new Rectangle(291, 123, 4, 12), new Rectangle(291, 272, 4, 12) })
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                if (pixels[(y * width + x) * 4] is 18 or 223)
                    Require(output[(y * width + x) * 4] == 255, $"Notched bubble lettering remains at {x},{y}.");
        foreach (var point in new[] { new Point(284, 159), new Point(303, 173), new Point(312, 189), new Point(316, 209) })
            Require(output[(point.Y * width + point.X) * 4] == 218, $"The pale notch must survive footprint inclusion at {point}.");
        var paper = LetteringEraser.Erase(pixels, width, height, owner, default);
        Require(paper is { FlatBackground: true }, "The notched bubble must exercise final residue repair.");
        var patch = LetteringEraser.RepairResidue(pixels, width, owner, plan.FootprintBounds, plan.CreatePatch(),
            paper!, false, Array.Empty<Rectangle>(), default);
        foreach (var point in new[] { new Point(284, 159), new Point(303, 173), new Point(312, 189), new Point(316, 209) })
        {
            int at = ((point.Y - plan.FootprintBounds.Top) * plan.FootprintBounds.Width + point.X - plan.FootprintBounds.Left) * 4;
            Require(patch[at + 3] == 0, $"Final residue repair must preserve the transparent contour at {point}.");
        }
        Console.WriteLine("PASS enclosed notched bubble: complete lettering removal and pale contour preservation.");

        void Fill(Rectangle area, byte shade)
        {
            for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++) Set(x, y, shade, shade, shade);
        }
        void Set(int x, int y, byte b, byte g, byte r)
        {
            int at = (y * width + x) * 4;
            pixels[at] = b; pixels[at + 1] = g; pixels[at + 2] = r;
        }
    }

    // Manifest boxes are [x,y,width,height]; images are read in place and never exported.
    private static void Saved(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        int failures = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            string Resolve(string field) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, item.GetProperty(field).GetString()!));
            var pixels = Read(Resolve("image"), out int width, out int height);
            var before = Read(Resolve("cover"), out int beforeWidth, out int beforeHeight);
            Require(width == beforeWidth && height == beforeHeight, id + ": mismatched images.");
            var region = Box(item.GetProperty("region"));
            var owners = item.GetProperty("owners").EnumerateArray().Select(Box).ToArray();
            var containerSource = item.TryGetProperty("containerSource", out var union) ? Box(union) : region;
            var image = new Rectangle(0, 0, width, height);
            var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, region,
                Rectangle.Intersect(image, Rectangle.Inflate(region, 6, 6)));
            int sx = Math.Max(96, Math.Max(containerSource.Width, containerSource.Height)), sy = Math.Max(96, containerSource.Height);
            var search = Rectangle.Intersect(image, Rectangle.Inflate(containerSource, sx, sy));
            while (!SourceCover.IsWithinBudget(search))
            {
                sx /= 2; sy /= 2;
                search = Rectangle.Intersect(image, Rectangle.Inflate(containerSource, sx, sy));
            }
            bool sampled = item.TryGetProperty("kind", out var kind) && kind.GetString() == "sampled";
            var plan = sampled ? footprint : SourceCover.TryCreateBubble(pixels, width, height, containerSource, search, footprint, owners, _ => true, default);
            var contour = plan?.Apply(pixels, width, height, width * 4);
            if (plan is not null && footprint is not null) plan = plan.IncludeFootprint(footprint, region, _ => { }, default);
            var after = plan?.Apply(pixels, width, height, width * 4);
            var art = item.GetProperty("art").EnumerateArray().Select(Box).ToArray();
            var lettering = item.GetProperty("lettering").EnumerateArray().Select(Box).ToArray();
            int Count(byte[] output, Rectangle[] boxes) => boxes.Sum(box =>
            {
                int count = 0;
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    if (Enumerable.Range(0, 3).All(c => pixels[at + c] <= 215 && output[at + c] >= 240)) count++;
                }
                return count;
            });
            int artBefore = Count(before, art), inkBefore = Count(before, lettering);
            int artAfter = after is null ? -1 : Count(after, art), inkAfter = after is null ? -1 : Count(after, lettering);
            bool complete = plan?.ContainsLettering(pixels, width, region, _ => { }, default, true) == true;
            Console.WriteLine($"{id}: art={artBefore}->{artAfter}; contour-art={(contour is null ? -1 : Count(contour, art))}; lettering={inkBefore}->{inkAfter}; complete={complete}; footprint={footprint is not null}; container={plan?.FootprintBounds}");
            if (after is null || artAfter > item.GetProperty("maxArt").GetInt32() || inkAfter < item.GetProperty("minLettering").GetInt32() || !complete) failures++;
        }
        Require(failures == 0, $"{failures} saved contour controls failed.");
    }

    private static Rectangle Box(JsonElement value)
    {
        int[] b = value.EnumerateArray().Select(n => n.GetInt32()).ToArray();
        return new Rectangle(b[0], b[1], b[2], b[3]);
    }

    private static byte[] Read(string path, out int width, out int height)
    {
        var frame = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        width = bitmap.PixelWidth; height = bitmap.PixelHeight;
        var pixels = new byte[checked(width * height * 4)];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }
}
