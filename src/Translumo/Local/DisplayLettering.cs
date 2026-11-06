using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace Translumo.Local;

internal sealed record TitlePlate(Rect SourceSpan, Rect Bounds, Color Top, Color Bottom, int Feather, string Reason,
    byte[]? Surface = null, int RetainedErasePixels = 0)
{
    internal static bool Required(string? failure) => failure is "title-erase-unproven" or "title-incomplete-footprint"
        or "title-incomplete-span" or "title-unproven-group-mask" or "title-unreadable";

    internal Rect CaptionSpan(IReadOnlyList<TextRegion> regions, TextRegion owner)
    {
        var available = SourceSpan;
        foreach (var region in regions)
        {
            if (ReferenceEquals(region, owner)) continue;
            var b = region.Bounds; var other = new Rect(b.X, b.Y, b.Width, b.Height);
            if (!available.IntersectsWith(other)) continue;
            var candidates = new List<Rect>();
            if (other.Bottom < available.Bottom) candidates.Add(new Rect(available.Left, Math.Max(available.Top, other.Bottom),
                available.Width, available.Bottom - Math.Max(available.Top, other.Bottom)));
            if (other.Top > available.Top) candidates.Add(new Rect(available.Left, available.Top,
                available.Width, Math.Min(available.Bottom, other.Top) - available.Top));
            if (other.Right < available.Right) candidates.Add(new Rect(Math.Max(available.Left, other.Right), available.Top,
                available.Right - Math.Max(available.Left, other.Right), available.Height));
            if (other.Left > available.Left) candidates.Add(new Rect(available.Left, available.Top,
                Math.Min(available.Right, other.Left) - available.Left, available.Height));
            if (candidates.Count == 0) return Rect.Empty;
            available = candidates.OrderByDescending(box => box.Width * box.Height).First();
        }
        return available;
    }

    internal static TitlePlate? Measure(byte[] pixels, int width, int height, Rectangle source,
        SourceStyleEvidence? evidence, string reason, IReadOnlyList<TextRegion> regions,
        (Rectangle Bounds, byte[] Bgra)? verifiedErase = null)
    {
        if (evidence?.Role is not (LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Display)) return null;
        if (DisplayLettering.MeasureBand(pixels, width, height, source, default, measureGeometry: true, collectCore: true)
            is { Core: { } core } band && core.ReadLabels() is { } labels)
            if (MeasureBandPlate(core, labels, band) is { } measured) return measured;
        var span = source;
        if (evidence.Footprint is { IsEmpty: false } footprint)
            span = Rectangle.Union(span, Rectangle.FromLTRB((int)Math.Floor(footprint.Left), (int)Math.Floor(footprint.Top),
                (int)Math.Ceiling(footprint.Right), (int)Math.Ceiling(footprint.Bottom)));
        var image = new Rectangle(0, 0, width, height);
        span = Rectangle.Intersect(image, Rectangle.Inflate(span, 2, 2));
        int feather = Math.Max(2, (int)Math.Ceiling((evidence.LetterHeight ?? source.Height) / 8));
        var area = Rectangle.Intersect(image, Rectangle.Inflate(span, feather, feather));
        if (area.Width == 0 || area.Height == 0 || (long)area.Width * area.Height > OwnershipMask.MaxRegionPixels) return null;
        var top = new List<Color>(); var bottom = new List<Color>();
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                if (span.Contains(x, y) || regions.Any(region => region.Bounds != source && region.Bounds.Contains(x, y))) continue;
                int at = (y * width + x) * 4;
                (y < span.Top + span.Height / 2 ? top : bottom).Add(Color.FromRgb(pixels[at + 2], pixels[at + 1], pixels[at]));
            }
        if (top.Count == 0 || bottom.Count == 0) return null;
        return new TitlePlate(new Rect(span.X, span.Y, span.Width, span.Height),
            new Rect(area.X, area.Y, area.Width, area.Height), SourceStyleMeasurements.MedianColor(top),
            SourceStyleMeasurements.MedianColor(bottom), feather, reason);

        TitlePlate? MeasureBandPlate(OwnershipMask core, byte[] labels, DisplayLettering.BandColors band)
        {
            int margin = 2 + (int)Math.Ceiling(DisplayLettering.MeasureBandRadius(pixels, width, height, source, band.Ink));
            int fade = Math.Max(2, margin - 2);
            var envelope = band.CoreFootprint!.Value;
            var coreSpan = Rectangle.FromLTRB((int)envelope.Left, (int)envelope.Top, (int)envelope.Right, (int)envelope.Bottom);
            coreSpan = Rectangle.Union(coreSpan, source);
            var opaque = Rectangle.Intersect(new Rectangle(0, 0, width, height), Rectangle.Inflate(coreSpan, 2, 2));
            var bounds = Rectangle.Intersect(new Rectangle(0, 0, width, height), Rectangle.Inflate(opaque, fade, fade));
            if ((long)bounds.Width * bounds.Height > OwnershipMask.MaxRegionPixels) return null;
            var outside = Enumerable.Repeat(true, bounds.Width * bounds.Height).ToArray();
            for (int y = 0; y < bounds.Height; y++) for (int x = 0; x < bounds.Width; x++)
                if (core.Bounds.Contains(bounds.X + x, bounds.Y + y))
                    outside[y * bounds.Width + x] = core.LabelAt(labels, bounds.X + x - core.Bounds.X, bounds.Y + y - core.Bounds.Y) == 0;
            var distance = SourceStyleMeasurements.Distance(outside, bounds.Width, bounds.Height, default);
            var surface = new byte[bounds.Width * bounds.Height * 4];
            var allowed = distance.Select(value => value > 2).ToArray();
            foreach (var neighbor in regions)
            {
                if (neighbor.Bounds == source) continue;
                var overlap = Rectangle.Intersect(bounds, neighbor.Bounds);
                for (int y = overlap.Top; y < overlap.Bottom; y++) for (int x = overlap.Left; x < overlap.Right; x++)
                    allowed[(y - bounds.Y) * bounds.Width + x - bounds.X] = false;
            }
            int stepX = Math.Max(2, (int)Math.Ceiling((band.LetterHeight ?? source.Height) / 2));
            int columns = (bounds.Width - 1 + stepX - 1) / stepX + 1;
            int rows = (bounds.Height - 1 + fade - 1) / fade + 1;
            var grid = new Color[columns * rows];
            for (int gy = 0; gy < rows; gy++) for (int gx = 0; gx < columns; gx++)
            {
                int cx = (int)Math.Round((double)gx * (bounds.Width - 1) / (columns - 1));
                int cy = (int)Math.Round((double)gy * (bounds.Height - 1) / (rows - 1));
                var samples = new List<Color>();
                for (int y = Math.Max(0, cy - fade / 2); y <= Math.Min(bounds.Height - 1, cy + fade / 2); y++)
                for (int x = Math.Max(0, cx - stepX); x <= Math.Min(bounds.Width - 1, cx + stepX); x++)
                    if (allowed[y * bounds.Width + x])
                    {
                        int at = ((bounds.Y + y) * width + bounds.X + x) * 4;
                        samples.Add(Color.FromRgb(pixels[at + 2], pixels[at + 1], pixels[at]));
                    }
                // A fully covered cell uses its measured row outside the lettering, never a paint preset.
                if (samples.Count == 0)
                    for (int x = 0; x < bounds.Width; x++)
                        if (allowed[cy * bounds.Width + x])
                        {
                            int at = ((bounds.Y + cy) * width + bounds.X + x) * 4;
                            samples.Add(Color.FromRgb(pixels[at + 2], pixels[at + 1], pixels[at]));
                        }
                if (samples.Count == 0) return null;
                grid[gy * columns + gx] = SourceStyleMeasurements.MedianColor(samples);
            }
            int retained = 0;
            for (int y = 0; y < bounds.Height; y++) for (int x = 0; x < bounds.Width; x++)
            {
                int at = (y * bounds.Width + x) * 4, original = ((bounds.Y + y) * width + bounds.X + x) * 4;
                if (verifiedErase is { } clean && clean.Bounds.Contains(bounds.X + x, bounds.Y + y))
                {
                    int from = ((bounds.Y + y - clean.Bounds.Y) * clean.Bounds.Width + bounds.X + x - clean.Bounds.X) * 4;
                    Array.Copy(clean.Bgra, from, surface, at, 4); retained++; continue;
                }
                double edge = Math.Max(Math.Max(opaque.Left - bounds.X - x, bounds.X + x - opaque.Right + 1),
                    Math.Max(opaque.Top - bounds.Y - y, bounds.Y + y - opaque.Bottom + 1));
                double alpha = Math.Clamp(1 - edge / fade, 0, 1);
                alpha = alpha * alpha * (3 - 2 * alpha);
                double px = (double)x * (columns - 1) / (bounds.Width - 1), py = (double)y * (rows - 1) / (bounds.Height - 1);
                int ix = Math.Min(columns - 2, (int)px), iy = Math.Min(rows - 2, (int)py);
                double tx = px - ix, ty = py - iy;
                var a = grid[iy * columns + ix]; var b = grid[iy * columns + ix + 1];
                var c = grid[(iy + 1) * columns + ix]; var d = grid[(iy + 1) * columns + ix + 1];
                surface[at] = Blend(a.B, b.B, c.B, d.B, pixels[original]);
                surface[at + 1] = Blend(a.G, b.G, c.G, d.G, pixels[original + 1]);
                surface[at + 2] = Blend(a.R, b.R, c.R, d.R, pixels[original + 2]); surface[at + 3] = 255;
                byte Blend(byte a, byte b, byte c, byte d, byte old) => (byte)Math.Round(
                    ((a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty) * alpha + old * (1 - alpha));
            }
            var first = Color.FromRgb(surface[2], surface[1], surface[0]);
            int last = surface.Length - 4;
            return new TitlePlate(new Rect(opaque.X, opaque.Y, opaque.Width, opaque.Height),
                new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height), first,
                Color.FromRgb(surface[last + 2], surface[last + 1], surface[last]), fade, reason, surface, retained);
        }
    }

    internal SourceCoverPlan Cover(byte[] pixels, int width, int height)
    {
        var area = new Rectangle((int)Bounds.X, (int)Bounds.Y, (int)Bounds.Width, (int)Bounds.Height);
        if (!new Rectangle(0, 0, width, height).Contains(area)) throw new ArgumentException("Title plate lies outside the frame.");
        var patch = new byte[checked(area.Width * area.Height * 4)];
        var mask = Enumerable.Repeat(true, area.Width * area.Height).ToArray();
        if (Surface is { } surface && surface.Length == patch.Length)
            return new SourceCoverPlan(SourceCoverClass.Gradient, new Rectangle(0, 0, width, height), area, area, mask, surface, mask.Length);
        for (int y = 0; y < area.Height; y++) for (int x = 0; x < area.Width; x++)
        {
            double px = area.X + x, py = area.Y + y;
            double distance = Math.Max(Math.Max(SourceSpan.Left - px, px - SourceSpan.Right + 1),
                Math.Max(SourceSpan.Top - py, py - SourceSpan.Bottom + 1));
            double opacity = Math.Clamp(1 - distance / Feather, 0, 1);
            opacity = opacity * opacity * (3 - 2 * opacity);
            double t = Math.Clamp((py - SourceSpan.Top) / Math.Max(1, SourceSpan.Height - 1), 0, 1);
            int at = (y * area.Width + x) * 4, original = ((area.Y + y) * width + area.X + x) * 4;
            patch[at] = Blend(Top.B, Bottom.B, pixels[original]);
            patch[at + 1] = Blend(Top.G, Bottom.G, pixels[original + 1]);
            patch[at + 2] = Blend(Top.R, Bottom.R, pixels[original + 2]); patch[at + 3] = 255;
            byte Blend(byte a, byte b, byte old) => (byte)Math.Round((a + (b - a) * t) * opacity + old * (1 - opacity));
        }
        return new SourceCoverPlan(SourceCoverClass.Gradient, new Rectangle(0, 0, width, height), area, area, mask, patch, mask.Length);
    }
}

internal sealed record DisplayLettering(SourceCoverPlan Cover, Color Ink, Color Highlight, Color Outline, byte[] SourcePixels)
{
    private Brush? patch;
    internal readonly record struct BandColors(Color Ink, Color Highlight, Color Outline,
        Rect? CoreFootprint = null, double? LetterHeight = null, OwnershipMask? Core = null);

    internal Brush Patch(CancellationToken token)
    {
        if (patch is not null) return patch;
        var area = Cover.FootprintBounds;
        var bitmap = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgra32,
            null, Cover.CreatePatch(token), area.Width * 4);
        bitmap.Freeze();
        patch = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        patch.Freeze();
        return patch;
    }

    internal bool Matches(byte[] pixels, int width)
    {
        var area = Cover.PermittedArea;
        for (int y = 0; y < area.Height; y++)
            if (!pixels.AsSpan(((area.Y + y) * width + area.X) * 4, area.Width * 4)
                .SequenceEqual(SourcePixels.AsSpan(y * area.Width * 4, area.Width * 4))) return false;
        return true;
    }

    internal static bool CanMeasureBand(Rectangle source)
        => source.Width >= 120 && source.Width >= (long)source.Height * 3 && source.Height >= 16
            && (long)source.Width * source.Height <= 250_000;

    internal static Rectangle BandGeometryBounds(Rectangle source, int width, int height)
        => Rectangle.Intersect(new Rectangle(0, 0, width, height),
            Rectangle.Inflate(source, Math.Max(6, (int)Math.Ceiling(source.Height * .15)),
                Math.Max(6, (int)Math.Ceiling(source.Height * .15))));

    internal static double MeasureBandRadius(byte[] pixels, int width, int height, Rectangle source, Color fill)
    {
        var runs = new List<int>();
        var directions = new[] { (-1, 0), (1, 0), (0, -1), (0, 1) };
        bool white = Math.Max(fill.R, Math.Max(fill.G, fill.B)) - Math.Min(fill.R, Math.Min(fill.G, fill.B)) < 32;
        for (int y = source.Top + 1; y < source.Bottom - 1; y += 2)
        for (int x = source.Left + 1; x < source.Right - 1; x += 2)
        {
            if (!Core(x, y)) continue;
            foreach (var (dx, dy) in directions)
            {
                if (Core(x + dx, y + dy)) continue;
                int length = 0;
                for (int step = 1; step <= source.Height / 2; step++)
                {
                    int xx = x + dx * step, yy = y + dy * step;
                    if (xx < 0 || yy < 0 || xx >= width || yy >= height) break;
                    int at = (yy * width + xx) * 4;
                    if (!BandPixel(pixels[at + 2], pixels[at + 1], pixels[at]))
                    { if (length > 0 || step > 2) break; continue; }
                    length++;
                }
                if (length > 0) runs.Add(length);
            }
        }
        return runs.Count == 0 ? 0 : runs.Order().ElementAt(runs.Count / 2);
        bool Core(int x, int y)
        {
            int at = (y * width + x) * 4;
            return white ? CorePixel(pixels[at + 2], pixels[at + 1], pixels[at]) == 1
                : InkPixel(pixels[at + 2], pixels[at + 1], pixels[at]);
        }
    }

    // Channel-order invariance admits the same saturated-band / bright-core pattern at every primary hue.
    private static bool BandPixel(int r, int g, int b)
    {
        int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
        int middle = r + g + b - high - low;
        return high > 180 && low < 130 && middle < 180 && high - low > 90 && high - middle > 55;
    }

    private static bool InkPixel(int r, int g, int b)
    {
        int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
        return high > 210 && r + g + b - high - low > 175 && low < 140;
    }

    private static byte CorePixel(int r, int g, int b)
    {
        int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
        return high > 215 && r + g + b - high - low > 200 && (low < 185 || low > 228)
            ? low < 185 ? (byte)2 : (byte)1 : (byte)0;
    }

    internal static BandColors? MeasureBand(byte[] pixels, int width, int height,
        Rectangle source, CancellationToken token, bool measureGeometry = false, bool collectCore = false)
    {
        // shortcut: bright chromatic/white cores on saturated primary bands; other textures need owned patch evidence.
        if (!CanMeasureBand(source) || !new Rectangle(0, 0, width, height).Contains(source)
            || pixels.LongLength < (long)width * height * 4) return null;
        int count = source.Width * source.Height;
        var columns = new int[source.Width];
        var bandColors = new List<Color>();
        var inkRows = new long[3, 2];
        var inkSamples = new int[2];
        var whiteRows = new long[3, 2];
        var whiteSamples = new int[2];
        int bandCount = 0, inkCount = 0;
        long ri = 0, gi = 0, bi = 0;
        for (int y = 0; y < source.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < source.Width; x++)
            {
                int offset = ((source.Y + y) * width + source.X + x) * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                if (BandPixel(r, g, b))
                {
                    columns[x]++; bandCount++;
                    if (Interior(x, y)) bandColors.Add(Color.FromRgb((byte)r, (byte)g, (byte)b));
                }
                if (InkPixel(r, g, b))
                {
                    inkCount++; ri += r; gi += g; bi += b;
                    int half = y < source.Height / 2 ? 0 : 1;
                    inkSamples[half]++; inkRows[0, half] += r; inkRows[1, half] += g; inkRows[2, half] += b;
                }
                else if (CorePixel(r, g, b) == 1)
                {
                    int half = y < source.Height / 2 ? 0 : 1;
                    whiteSamples[half]++; whiteRows[0, half] += r; whiteRows[1, half] += g; whiteRows[2, half] += b;
                }
            }
        }
        int coveredColumns = 0;
        foreach (int n in columns) if (n >= source.Height * 0.08) coveredColumns++;
        if (bandCount < count * 0.18 || coveredColumns < source.Width * 0.7)
            return null;
        // As in owned-ring sampling, exclude one native pixel of boundary blends before testing paint purity.
        if (bandColors.Count == 0) return null;
        // T20's flat-colour rule: 90% of the ring samples must be within DeltaE00 10 of their median.
        var outline = SourceStyleMeasurements.MedianColor(bandColors);
        if (bandColors.GroupBy(color => color).Where(group => SourceStyleMeasurements.DeltaE(group.Key, outline) <= 10)
            .Sum(group => group.Count()) < bandColors.Count * .9) return null;
        bool whiteOnly = inkCount < count * 0.025;
        if (whiteOnly)
        {
            inkCount = whiteSamples.Sum();
            if (inkCount < count * 0.025) return null;
            inkSamples = whiteSamples; inkRows = whiteRows;
            ri = whiteRows[0, 0] + whiteRows[0, 1];
            gi = whiteRows[1, 0] + whiteRows[1, 1];
            bi = whiteRows[2, 0] + whiteRows[2, 1];
        }
        var ink = Color.FromRgb((byte)(ri / inkCount), (byte)(gi / inkCount), (byte)(bi / inkCount));
        var geometry = measureGeometry || whiteOnly ? MeasureBandGeometry(pixels, width, height, source, token, collectCore) : default;
        // White paper also passes the colour test; require repeated enclosed glyphs before trusting white-only ink.
        if (whiteOnly && geometry.LetterHeight is null) return null;
        if (!measureGeometry) geometry = default;
        return new BandColors(SampleInk(0), SampleInk(1), outline, geometry.Footprint, geometry.LetterHeight, geometry.Core);

        bool Interior(int x, int y)
        {
            if (x == 0 || y == 0 || x == source.Width - 1 || y == source.Height - 1) return false;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int offset = ((source.Y + y + dy) * width + source.X + x + dx) * 4;
                if (!BandPixel(pixels[offset + 2], pixels[offset + 1], pixels[offset])) return false;
            }
            return true;
        }

        Color SampleInk(int half) => inkSamples[half] == 0 ? ink : Color.FromRgb(
            (byte)(inkRows[0, half] / inkSamples[half]), (byte)(inkRows[1, half] / inkSamples[half]),
            (byte)(inkRows[2, half] / inkSamples[half]));
    }

    private static (Rect? Footprint, double? LetterHeight, OwnershipMask? Core) MeasureBandGeometry(byte[] pixels, int width, int height,
        Rectangle source, CancellationToken token, bool collectCore)
    {
        var area = BandGeometryBounds(source, width, height);
        long count = (long)area.Width * area.Height;
        if (count is <= 0 or > OwnershipMask.MaxRegionPixels) return default;
        int length = (int)count;
        var core = new byte[length]; var queue = new int[length];
        var keptCore = collectCore ? new byte[length] : null;
        for (int y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < area.Width; x++)
            {
                int offset = ((area.Y + y) * width + area.X + x) * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                core[y * area.Width + x] = CorePixel(r, g, b);
            }
        }
        var glyphs = new System.Collections.Generic.List<(int Height, int Area)>();
        Rectangle footprint = Rectangle.Empty;
        for (int seed = 0; seed < length; seed++)
        {
            if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
            if (core[seed] is 0 or >= 4) continue;
            int head = 0, tail = 1, yellow = 0, adjacent = 0;
            int left = area.Width, right = 0, top = area.Height, bottom = 0;
            core[seed] |= 4; queue[0] = seed;
            while (head < tail)
            {
                if ((head & 1023) == 0) token.ThrowIfCancellationRequested();
                int i = queue[head++], x = i % area.Width, y = i / area.Width;
                if ((core[i] & 3) == 2) yellow++;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                    int offset = ((area.Y + ny) * width + area.X + nx) * 4;
                    if (BandPixel(pixels[offset + 2], pixels[offset + 1], pixels[offset])) adjacent++;
                    int next = ny * area.Width + nx;
                    if (core[next] is 0 or >= 4) continue;
                    core[next] |= 4; queue[tail++] = next;
                }
            }
            int w = right - left + 1, h = bottom - top + 1;
            var bounds = new Rectangle(area.X + left, area.Y + top, w, h);
            if (tail < 2 || left == 0 || top == 0 || right == area.Width - 1 || bottom == area.Height - 1
                || !bounds.IntersectsWith(source) || yellow == 0 && adjacent < tail / 8
                || tail > source.Height * source.Height / 2) continue;
            footprint = footprint.IsEmpty ? bounds : Rectangle.Union(footprint, bounds);
            if (keptCore is not null) for (int i = 0; i < tail; i++) keptCore[queue[i]] = 1;
            if (tail >= 16 && Math.Min(w, h) >= 6 && w <= h * 2 && h <= w * 2.5 && tail >= w * h * .12)
            {
                if (glyphs.Count == 128) return default;
                glyphs.Add((h, tail));
            }
        }
        if (glyphs.Count < 3) return default;
        int largest = 0, tallest = 0;
        foreach (var glyph in glyphs) largest = Math.Max(largest, glyph.Area);
        foreach (var glyph in glyphs) if (glyph.Area >= largest / 4.0) tallest = Math.Max(tallest, glyph.Height);
        var heights = new int[glyphs.Count]; int kept = 0;
        foreach (var glyph in glyphs)
            if (glyph.Area >= largest / 4.0 && glyph.Height >= tallest / 1.8) heights[kept++] = glyph.Height;
        if (kept < 3) return default;
        Array.Sort(heights, 0, kept);
        // shortcut: qualified band cores establish size and extent only; outlines/rotation still need ownership evidence.
        return (new Rect(footprint.X, footprint.Y, footprint.Width, footprint.Height), heights[kept * 4 / 5],
            keptCore is null ? null : new OwnershipMask(area, keptCore));
    }

    internal static DisplayLettering? TryCreate(byte[] pixels, int width, int height,
        Rectangle source, CancellationToken token)
    {
        if (MeasureBand(pixels, width, height, source, token) is not { } band) return null;
        var outline = band.Outline;
        int count = source.Width * source.Height;
        int padding = Math.Clamp(source.Height / 8, 2, 18);
        var area = Rectangle.Intersect(new Rectangle(0, 0, width, height),
            Rectangle.Inflate(source, padding, padding));
        int length = area.Width * area.Height;
        var core = new bool[length];
        var original = new byte[length * 4];
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int i = y * area.Width + x, offset = ((area.Y + y) * width + area.X + x) * 4;
            pixels.AsSpan(offset, 4).CopyTo(original.AsSpan(i * 4, 4));
            int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
            core[i] = CorePixel(r, g, b) != 0;
        }
        var seen = new bool[length];
        var mask = new bool[length];
        var queue = new int[length];
        int expansion = Math.Clamp(source.Height / 24, 2, 5);
        for (int start = 0; start < length; start++)
        {
            if (!core[start] || seen[start]) continue;
            int head = 0, tail = 0, yellow = 0, adjacent = 0;
            bool edge = false;
            seen[start] = true; queue[tail++] = start;
            while (head < tail)
            {
                if ((head & 1023) == 0) token.ThrowIfCancellationRequested();
                int i = queue[head++], x = i % area.Width, y = i / area.Width;
                edge |= x == 0 || y == 0 || x == area.Width - 1 || y == area.Height - 1;
                if (CorePixel(original[i * 4 + 2], original[i * 4 + 1], original[i * 4]) == 2) yellow++;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                    int n = ny * area.Width + nx;
                    if (BandPixel(original[n * 4 + 2], original[n * 4 + 1], original[n * 4])) adjacent++;
                    if (!core[n] || seen[n]) continue;
                    seen[n] = true; queue[tail++] = n;
                }
            }
            if (tail < 2 || (yellow == 0 && (edge || adjacent < tail / 8))
                || tail > source.Height * source.Height / 2) continue;
            for (int k = 0; k < tail; k++)
            {
                int x = queue[k] % area.Width, y = queue[k] / area.Width;
                for (int dy = -expansion; dy <= expansion; dy++)
                for (int dx = -expansion; dx <= expansion; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx >= 0 && ny >= 0 && nx < area.Width && ny < area.Height)
                        mask[ny * area.Width + nx] = true;
                }
            }
        }
        // Include the old colored stroke/halo, otherwise its Japanese letter shapes survive the fill cover.
        for (int i = 0; i < length; i++)
        {
            int x = i % area.Width + area.X, y = i / area.Width + area.Y;
            int b = original[i * 4], g = original[i * 4 + 1], r = original[i * 4 + 2];
            int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
            if (high > 180 && high - low > 45 && high - (r + g + b - high - low) > 30) mask[i] = true;
            if (source.Contains(x, y) && Math.Abs(y - (source.Top + source.Height * .55)) < source.Height * .3)
                mask[i] = true;
        }
        var rebuilt = (byte[])original.Clone();
        var distance = new int[length];
        Array.Fill(distance, -1);
        int front = 0, end = 0, covered = 0;
        for (int i = 0; i < length; i++)
        {
            if (mask[i]) { covered++; continue; }
            distance[i] = 0; queue[end++] = i;
        }
        if (covered < count * 0.04 || covered > length * 0.95) return null;
        while (front < end)
        {
            if ((front & 1023) == 0) token.ThrowIfCancellationRequested();
            int i = queue[front++], x = i % area.Width, y = i / area.Width;
            if (mask[i])
            {
                int n = 0, r = 0, g = 0, b = 0;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                    int neighbor = ny * area.Width + nx;
                    if (distance[neighbor] < 0 || distance[neighbor] >= distance[i]) continue;
                    b += rebuilt[neighbor * 4]; g += rebuilt[neighbor * 4 + 1]; r += rebuilt[neighbor * 4 + 2]; n++;
                }
                if (n > 0) { rebuilt[i * 4] = (byte)(b / n); rebuilt[i * 4 + 1] = (byte)(g / n); rebuilt[i * 4 + 2] = (byte)(r / n); }
            }
            if (x > 0) Visit(i, i - 1);
            if (x + 1 < area.Width) Visit(i, i + 1);
            if (y > 0) Visit(i, i - area.Width);
            if (y + 1 < area.Height) Visit(i, i + area.Width);
        }
        // Rebuild a smooth band over the inferred background; never retain the old glyph-shaped glow.
        for (int i = 0; i < length; i++)
        {
            if (!mask[i]) continue;
            double x = i % area.Width + area.X, y = i / area.Width + area.Y;
            double vertical = Math.Clamp((.5 - Math.Abs((y - source.Top) / source.Height - .55)) / .2, 0, 1);
            double horizontal = Math.Clamp(Math.Min(x - area.Left, area.Right - 1 - x) / padding, 0, 1);
            double alpha = vertical * horizontal;
            rebuilt[i * 4] = (byte)(rebuilt[i * 4] * (1 - alpha) + outline.B * alpha);
            rebuilt[i * 4 + 1] = (byte)(rebuilt[i * 4 + 1] * (1 - alpha) + outline.G * alpha);
            rebuilt[i * 4 + 2] = (byte)(rebuilt[i * 4 + 2] * (1 - alpha) + outline.R * alpha);
        }
        var cover = new SourceCoverPlan(SourceCoverClass.Gradient, new Rectangle(0, 0, width, height),
            area, area, mask, rebuilt, covered);
        return new DisplayLettering(cover, band.Ink, band.Highlight, outline, original);

        void Visit(int from, int to)
        {
            if (distance[to] >= 0) return;
            distance[to] = distance[from] + 1; queue[end++] = to;
        }
    }

    internal static SourceStyleEvidence Evidence(DisplayLettering display)
        => new(display.Ink, display.Outline, ForegroundGradient: (display.Ink, display.Highlight));

    internal TextBlock CreateText(string value, CaptionStyleProfile style, double size)
    {
        Brush fill = style.Gradient is { } pair && !style.ForegroundExplicit
            ? new LinearGradientBrush(pair.Top, pair.Bottom, 90) : new SolidColorBrush(style.Foreground);
        fill.Freeze();
        double stroke = style.Effect == CaptionEffect.Outline ? Math.Max(1.2, size * (style.EffectRatio > 0 ? Math.Min(style.EffectRatio, .12) : 0.07)) : 0;
        double blur = Math.Max(3, size * 0.18);
        // Stroke half-width and glow both lie outside the glyph advance; reserve them so fitting sees the painted extent.
        double pad = style.Effect == CaptionEffect.None ? 0 : Math.Ceiling(Math.Max(stroke / 2, blur / 2));
        var text = new OutlinedTextBlock {
            Tag = Cover,
            Text = value, FontFamily = ThaiFonts.Family(style.Typeface), FontWeight = style.Weight,
            FontSize = size, Foreground = fill, Padding = new Thickness(pad),
            Effect = style.Effect == CaptionEffect.None ? null : new DropShadowEffect { Color = style.EffectColor, BlurRadius = blur,
                ShadowDepth = style.Effect == CaptionEffect.Shadow ? 2 : 0, Opacity = 0.95 },
            TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("th-TH")
        };
        text.SetStroke(new SolidColorBrush(style.EffectColor), stroke);
        return text.WithPaint(style);
    }
}

/// <summary>Text with a crisp outline drawn behind its fill, as lettered comics stroke their type.</summary>
internal sealed class OutlinedTextBlock : TextBlock
{
    internal Brush? Stroke { get; private set; }
    internal double StrokeWidth { get; private set; }

    private static readonly SolidColorBrush SuppressedFill = new(Colors.Transparent);
    private CaptionPaint? paint;
    private ContainerVisual? layers;
    private bool reserveReadability;
    private bool plateSupport;
    private bool layersDirty, drawingLayers;
    private TextEffect? fillSuppression;
    internal Rect PaintedBounds { get; private set; }
    private Vector glyphOffset;
    internal Vector GlyphOffset
    {
        get => glyphOffset;
        set
        {
            if (glyphOffset == value) return;
            glyphOffset = value;
            DrawStroke();
        }
    }
    internal bool HasPaint => paint is not null;
    internal CaptionPaint? Paint => paint;
    internal (FontFamily Font, FontWeight Weight, double Size, Rect Ink, CaptionPaint Paint)? LayoutReference { get; set; }
    internal (object Key, CaptionStyleProfile Profile, bool Contained)? PlacedStyle { get; set; }
    private bool captionInkContained;
    internal bool CaptionInkContained
    {
        get => captionInkContained;
        set { if (captionInkContained != value) { captionInkContained = value; InvalidateArrange(); } }
    }
    private object? formattedKey;
    private readonly Dictionary<string, (FormattedText Text, double Shift)> formattedLayouts = new();
    private (int Start, int Count, Matrix Transform)[] geometryEffects = Array.Empty<(int, int, Matrix)>();
    private Geometry? cachedGeometry, shiftedGeometry;
    private Vector shiftedOffset;
    internal PenLineJoin LayerJoin => paint?.Terminals is Terminal.Pointed or Terminal.Square ? PenLineJoin.Miter : PenLineJoin.Round;

    public OutlinedTextBlock() => SizeChanged += (_, _) => DrawStroke();

    // The footprint contains the transformed ink; clipping its larger uncompressed layout slot loses final glyphs.
    protected override Geometry? GetLayoutClip(Size layoutSlotSize)
    {
        if (LayoutReference is not null || CaptionInkContained || Tag is DisplayFit { Fits: true } or DisplayFit { BodyFallback: true })
        {
            if (!ClipToBounds) return null;
            // A styled face may exceed the reference text box while still fitting the placed footprint.
            if ((LayoutReference is not null || CaptionInkContained) && Parent is Border { Width: > 0, Height: > 0 } border
                && TransformToAncestor(border).Inverse is Transform inverse)
                return new RectangleGeometry(new Rect(0, 0, border.Width, border.Height)) { Transform = inverse };
        }
        return base.GetLayoutClip(layoutSlotSize);
    }

    internal OutlinedTextBlock WithPaint(CaptionStyleProfile style)
    {
        if (style.Paint is not { } selected) return this;
        paint = selected.FollowForeground && Foreground is SolidColorBrush fill
            ? selected with { Start = fill.Color } : selected;
        plateSupport = style.Plate is not null;
        CoerceValue(ForegroundProperty);
        Effect = null;
        Background = null;
        reserveReadability = style.AutoStyling && !style.ForegroundExplicit && !style.EffectExplicit;
        SetPaintPadding();
        if (layers is null)
        {
            layers = new ContainerVisual(); AddVisualChild(layers);
        }
        layersDirty = true;
        ScheduleLayers();
        InvalidateVisual();
        return this;
    }

    internal void ClearPaint()
    {
        if (paint is null) return;
        paint = null;
        CoerceValue(ForegroundProperty);
        if (layers is not null) { RemoveVisualChild(layers); layers = null; }
        if (fillSuppression is not null && TextEffects is not null)
        {
            var effects = new TextEffectCollection();
            foreach (var effect in TextEffects)
                if (!ReferenceEquals(effect, fillSuppression)) effects.Add(effect);
            TextEffects = effects;
        }
        fillSuppression = null;
        layersDirty = false;
        PaintedBounds = Rect.Empty;
        LayoutUpdated -= UpdateLayers;
        DrawStroke();
        InvalidateVisual();
    }

    internal void ApplyReadability()
    {
        if (paint is null || Foreground is not SolidColorBrush fill) return;
        var glow = Effect is DropShadowEffect edge
            ? new Halo(edge.Color, edge.BlurRadius / FontSize, edge.Opacity, 0, 0) : null;
        paint = paint with { Start = fill.Color, Middle = null, End = null, Glow = glow, Shadow = null };
        Effect = null;
        SetPaintPadding();
        layersDirty = true;
        ScheduleLayers();
        InvalidateVisual();
    }

    private void SetPaintPadding()
    {
        if (paint is null) return;
        Padding = paint.Padding(FontSize, reserveReadability);
    }

    protected override int VisualChildrenCount => base.VisualChildrenCount + (layers is null ? 0 : 1);
    protected override Visual GetVisualChild(int index)
        => index < base.VisualChildrenCount ? base.GetVisualChild(index)
            : layers is not null && index == base.VisualChildrenCount ? layers : throw new ArgumentOutOfRangeException(nameof(index));

    static OutlinedTextBlock()
    {
        SuppressedFill.Freeze();
        foreach (var property in new[] { TextProperty, FontFamilyProperty, FontSizeProperty, FontStyleProperty,
            FontWeightProperty, FontStretchProperty, TextAlignmentProperty, TextEffectsProperty, LineHeightProperty,
            PaddingProperty, FlowDirectionProperty })
            property.OverrideMetadata(typeof(OutlinedTextBlock), new FrameworkPropertyMetadata(
                property.GetMetadata(typeof(TextBlock)).DefaultValue, PaintPropertyChanged));
        ForegroundProperty.OverrideMetadata(typeof(OutlinedTextBlock), new FrameworkPropertyMetadata(
            ForegroundProperty.GetMetadata(typeof(TextBlock)).DefaultValue, PaintPropertyChanged,
            (owner, value) => {
                if (((OutlinedTextBlock)owner).paint is null || value is not Brush foreground) return value;
                var hidden = foreground.CloneCurrentValue();
                hidden.Opacity = 0;
                hidden.Freeze();
                return hidden;
            }));
    }

    private static void PaintPropertyChanged(DependencyObject owner, DependencyPropertyChangedEventArgs change)
    {
        var text = (OutlinedTextBlock)owner;
        if (text.paint is null || text.drawingLayers) return;
        if (change.Property == ForegroundProperty && text.paint.FollowForeground && change.NewValue is SolidColorBrush fill)
            text.paint = text.paint with { Start = fill.Color };
        text.layersDirty = true;
        text.ScheduleLayers();
        text.InvalidateVisual();
    }

    private void ScheduleLayers()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        LayoutUpdated -= UpdateLayers;
        LayoutUpdated += UpdateLayers;
    }

    private void UpdateLayers(object? sender, EventArgs e)
    {
        LayoutUpdated -= UpdateLayers;
        if (layersDirty) DrawLayers();
    }

    private void DrawLayers()
    {
        if (layers is null || paint is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        Geometry geometry = Geometry.Empty;
        var bounds = Rect.Empty;
        drawingLayers = true;
        try
        {
            if (fillSuppression is null || TextEffects is null || !TextEffects.Contains(fillSuppression)
                || fillSuppression.PositionCount != Text.Length)
            {
                var effects = new TextEffectCollection();
                if (TextEffects is not null)
                    foreach (var effect in TextEffects) if (!ReferenceEquals(effect.Foreground, SuppressedFill)) effects.Add(effect);
                fillSuppression = new TextEffect { PositionStart = 0, PositionCount = Text.Length, Foreground = SuppressedFill };
                effects.Add(fillSuppression);
                TextEffects = effects;
            }
            layers.Children.Clear();
            geometry = BuildTextGeometry();
            geometry.Freeze();
            double inner = (paint.Inner?.Width ?? 0) * FontSize;
            double outer = inner + (paint.Outer?.Width ?? 0) * FontSize;
            bounds = geometry.Bounds;
            PaintedBounds = bounds;
            if (outer > 0) PaintedBounds = geometry.GetRenderBounds(Pen(Colors.Black, outer));
            DrawHalo(paint.Shadow, 0);
            DrawHalo(paint.Glow, outer, plateSupport && outer == 0);
            var hard = new DrawingVisual();
            using (var draw = hard.RenderOpen())
            {
                if (paint.Outer is { } outside) draw.DrawGeometry(null, Pen(outside.Color, outer), geometry);
                if (paint.Inner is { } inside) draw.DrawGeometry(null, Pen(inside.Color, inner), geometry);
                draw.DrawGeometry(paint.Brush(bounds), null, geometry);
                if (TextEffects is not null)
                    foreach (var effect in TextEffects)
                        if (effect.Foreground is not null && !ReferenceEquals(effect.Foreground, SuppressedFill)
                            && effect.PositionStart >= 0 && effect.PositionCount > 0
                            && effect.PositionStart + effect.PositionCount <= Text.Length)
                        {
                            var highlight = BuildTextGeometry(effect.PositionStart, effect.PositionCount);
                            draw.DrawGeometry(effect.Foreground, null,
                                Geometry.Combine(geometry, highlight, GeometryCombineMode.Intersect, null));
                        }
            }
            layers.Children.Add(hard);
            layersDirty = false;
        }
        finally { drawingLayers = false; }

        Pen Pen(Color color, double radius)
        {
            var pen = new Pen(new SolidColorBrush(color), 2 * radius) { LineJoin = LayerJoin, MiterLimit = 2.5 };
            pen.Freeze(); return pen;
        }
        void DrawHalo(Halo? halo, double radius, bool support = false)
        {
            if (halo is null || halo.Opacity <= 0) return;
            // A thin Thai core needs filled support before blur; split the measured reach without enlarging it.
            double spread = support ? halo.Radius * FontSize / 2 : 0;
            double blur = halo.Radius * FontSize - spread;
            radius += spread;
            var visual = new DrawingVisual { Opacity = halo.Opacity,
                Offset = new Vector(halo.Dx * FontSize, halo.Dy * FontSize),
                Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian } };
            var brush = new SolidColorBrush(halo.Color); brush.Freeze();
            using (var draw = visual.RenderOpen()) draw.DrawGeometry(brush, radius > 0 ? Pen(halo.Color, radius) : null, geometry);
            layers.Children.Add(visual);
            var extent = radius > 0 ? geometry.GetRenderBounds(Pen(halo.Color, radius)) : bounds;
            extent.Inflate(blur, blur);
            extent.Offset(halo.Dx * FontSize, halo.Dy * FontSize);
            PaintedBounds = Rect.Union(PaintedBounds, extent);
        }
    }

    internal void SetStroke(Brush? stroke, double width)
    {
        if (stroke is { CanFreeze: true, IsFrozen: false }) stroke.Freeze();
        (Stroke, StrokeWidth) = (stroke, Math.Max(0, width));
        DrawStroke();
    }

    // Each line as laid out, including the per-line offsets and line height a balloon fit sets.
    internal Geometry BuildTextGeometry(int? selectionStart = null, int selectionLength = 0)
    {
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        object key = (Text, FontFamily, FontStyle, FontWeight, FontStretch, FontSize, Language,
            FlowDirection, LineHeight, ActualWidth, Padding, TextWrapping, TextAlignment, pixelsPerDip);
        if (!Equals(formattedKey, key))
        {
            formattedKey = key;
            formattedLayouts.Clear();
            cachedGeometry = null;
        }
        (FormattedText Text, double Shift) Format(string value)
        {
            if (formattedLayouts.TryGetValue(value, out var cached)) return cached;
            var formatted = new FormattedText(value, Language.GetEquivalentCulture(), FlowDirection,
                new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, Brushes.Black, pixelsPerDip);
            if (LineHeight > 0) formatted.LineHeight = LineHeight;
            double slot = Math.Max(1, ActualWidth - Padding.Left - Padding.Right);
            double width = TextWrapping == TextWrapping.NoWrap
                ? Math.Max(slot, formatted.WidthIncludingTrailingWhitespace + 1 / pixelsPerDip) : slot;
            formatted.TextAlignment = TextAlignment;
            formatted.MaxTextWidth = width;
            double excess = width - slot;
            double shift = TextAlignment == TextAlignment.Center ? -excess / 2
                : TextAlignment == TextAlignment.Right ? -excess : 0;
            return formattedLayouts[value] = (formatted, shift);
        }
        string value = Text.Replace("\r", "");
        int startSelection = selectionStart.HasValue
            ? Text[..selectionStart.Value].Count(character => character != '\r') : 0;
        int endSelection = selectionStart.HasValue
            ? Text[..(selectionStart.Value + selectionLength)].Count(character => character != '\r') : 0;
        var transforms = TextEffects?.Where(effect => effect.Transform is not null)
            .Select(effect => (effect.PositionStart, effect.PositionCount, effect.Transform.Value)).ToArray()
            ?? Array.Empty<(int, int, Matrix)>();
        if (!selectionStart.HasValue && cachedGeometry is not null && geometryEffects.SequenceEqual(transforms))
            return Offset(cachedGeometry);
        if (TextEffects is not { Count: > 0 } effects || effects.All(effect => effect.Transform is null))
        {
            var formatted = Format(value);
            var origin = new Point(Padding.Left + formatted.Shift, Padding.Top);
            if (selectionStart.HasValue)
                return Offset(formatted.Text.BuildHighlightGeometry(origin, startSelection, endSelection - startSelection));
            return Remember(formatted.Text.BuildGeometry(origin));
        }
        var lines = value.Split('\n');
        double lineHeight = LineHeight > 0 ? LineHeight : Format(value).Text.Height / lines.Length;
        var group = new GeometryGroup();
        for (int line = 0, start = 0; line < lines.Length; start += lines[line++].Length + 1)
        {
            var formatted = Format(lines[line]);
            var origin = new Point(Padding.Left + formatted.Shift, Padding.Top + line * lineHeight);
            int first = Math.Max(start, startSelection), last = Math.Min(start + lines[line].Length, endSelection);
            var geometry = selectionStart.HasValue
                ? last > first ? formatted.Text.BuildHighlightGeometry(origin, first - start, last - first) : Geometry.Empty
                : formatted.Text.BuildGeometry(origin);
            if (geometry == Geometry.Empty) continue;
            geometry.Transform = effects.FirstOrDefault(effect => effect.PositionStart == start
                && effect.PositionCount == lines[line].Length)?.Transform?.CloneCurrentValue();
            group.Children.Add(geometry);
        }
        return selectionStart.HasValue ? Offset(group) : Remember(group);

        Geometry Remember(Geometry geometry)
        {
            geometry.Freeze();
            cachedGeometry = geometry;
            geometryEffects = transforms;
            shiftedGeometry = null;
            return Offset(geometry);
        }

        Geometry Offset(Geometry geometry)
        {
            if (glyphOffset == default || geometry.IsEmpty()) return geometry;
            if (!selectionStart.HasValue && shiftedGeometry is not null && shiftedOffset == glyphOffset)
                return shiftedGeometry;
            // Keep cached paths immutable; centering reuses the same unshifted glyphs.
            var shifted = new GeometryGroup { Transform = new TranslateTransform(glyphOffset.X, glyphOffset.Y) };
            shifted.Children.Add(geometry);
            shifted.Freeze();
            if (!selectionStart.HasValue) { shiftedGeometry = shifted; shiftedOffset = glyphOffset; }
            return shifted;
        }
    }

    private void DrawStroke()
    {
        if (paint is not null) { layersDirty = true; ScheduleLayers(); InvalidateVisual(); return; }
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
