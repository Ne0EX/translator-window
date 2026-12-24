using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace Tsuzuki.Local;

public enum SourceCoverClass { Plain, Gradient }

public sealed class SourceCoverPlan
{
    private readonly Rectangle image;
    private readonly bool[] mask;
    private readonly byte[] reconstruction;
    private IReadOnlyList<(Rectangle Area, SourceCoverPlan? Cover)> Exclusions { get; init; }
        = Array.Empty<(Rectangle, SourceCoverPlan?)>();

    internal SourceCoverPlan(SourceCoverClass classification, Rectangle image, Rectangle permittedArea,
        Rectangle footprintBounds, bool[] mask, byte[] reconstruction, int coveredPixelCount)
    {
        Classification = classification;
        this.image = image;
        PermittedArea = permittedArea;
        FootprintBounds = footprintBounds;
        this.mask = mask;
        this.reconstruction = reconstruction;
        CoveredPixelCount = coveredPixelCount;
    }

    public SourceCoverClass Classification { get; }
    public Rectangle PermittedArea { get; }
    public Rectangle FootprintBounds { get; }
    public int CoveredPixelCount { get; }
    // Open-paper plans keep the original paper pixels; their sampled paper color decides white-paper calibration.
    internal bool WhitePaper { get; init; }
    internal Rectangle ClippedLettering { get; init; }

    internal bool IsPlainWhite(CancellationToken token)
    {
        if (Classification != SourceCoverClass.Plain) return false;
        if (WhitePaper) return true;
        // Sizing calibration tolerates one level of white-paper sampling noise; cover pixels remain unchanged.
        for (int i = 0; i < mask.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (mask[i] && (reconstruction[i * 4] < 254 || reconstruction[i * 4 + 1] < 254
                || reconstruction[i * 4 + 2] < 254)) return false;
        }
        return true;
    }

    internal bool Covers(int x, int y) => PermittedArea.Contains(x, y)
        && mask[(y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left];

    internal bool CoversRow(int x, int y, int width) => width >= 0 && y >= PermittedArea.Top && y < PermittedArea.Bottom
        && x >= PermittedArea.Left && x <= PermittedArea.Right - width
        && !mask.AsSpan((y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left, width).Contains(false);

    internal bool ContainsFootprint(SourceCoverPlan footprint, Action<int> sampleRow, CancellationToken token)
    {
        for (int y = footprint.FootprintBounds.Top; y < footprint.FootprintBounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            sampleRow(footprint.FootprintBounds.Width);
            if (CoversRow(footprint.FootprintBounds.Left, y, footprint.FootprintBounds.Width)) continue;
            for (int x = footprint.FootprintBounds.Left; x < footprint.FootprintBounds.Right; x++)
                if (footprint.Covers(x, y) && !Covers(x, y)) return false;
        }
        return true;
    }

    internal bool ContainsLettering(byte[] pixels, int width, Rectangle text, Action<int> sampleRow,
        CancellationToken token, bool contour = false, Rectangle? lobe = null)
    {
        if (Classification != SourceCoverClass.Plain) return false;
        bool whitePaper = reconstruction[0] >= 232 && reconstruction[1] >= 232 && reconstruction[2] >= 232;
        int padding = contour ? Math.Clamp(Math.Min(text.Width, text.Height) / 8, 6, 16) : 2;
        var area = Rectangle.Intersect(Rectangle.Inflate(text, padding, padding), PermittedArea);
        // The lobes of a passage tile their container: a glyph that crosses into the next lobe is erased by the two
        // together, so like an outline it leaves this lobe's area instead of making it incomplete.
        if (lobe is { } own) area.Intersect(own);
        if (!SourceCover.IsWithinBudget(area)) return false;
        if (contour && whitePaper && ContainsColoredArtwork()) return false;
        int length = checked(area.Width * area.Height), lettering = 0;
        var seen = new bool[length];
        var queue = new int[length];
        // Disconnected glyphs must be covered; a connected container outline is protected, not counted as lettering.
        for (int seed = 0; seed < length; seed++)
        {
            if (seed % area.Width == 0) { token.ThrowIfCancellationRequested(); sampleRow(area.Width); }
            if (seen[seed] || !Ink(seed)) continue;
            int head = 0, tail = 0;
            bool edge = false, covered = true, interior = false, owned = false;
            Add(seed);
            while (head < tail)
            {
                if ((head & 255) == 0) token.ThrowIfCancellationRequested();
                int index = queue[head++], x = index % area.Width, y = index / area.Width;
                edge |= x == 0 || y == 0 || x + 1 == area.Width || y + 1 == area.Height;
                covered &= Covers(x + area.Left, y + area.Top);
                owned |= text.Contains(x + area.Left, y + area.Top);
                if (contour && !interior) interior = InsideContour(x + area.Left, y + area.Top);
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (x + dx >= 0 && x + dx < area.Width && y + dy >= 0 && y + dy < area.Height)
                        Add(index + dy * area.Width + dx);
            }
            // An outline crossing the detected rectangle belongs to the container, not the lettering.
            // Preserved ink outside the detected lettering stays excluded from layout, but does not make its owner incomplete.
            if (edge || tail < 4 || !owned) continue;
            if (!covered && (!contour || interior)) return false;
            lettering += tail;

            void Add(int index)
            {
                if (seen[index]) return;
                seen[index] = true;
                if (Ink(index)) queue[tail++] = index;
            }
        }
        return lettering >= 8;

        bool ContainsColoredArtwork()
        {
            // Qualify the clipped lobe: colored strokes in a neighbouring lobe must not disqualify this one.
            var fringe = Rectangle.Intersect(Rectangle.Inflate(text, 16, 16), image);
            var lettering = Rectangle.Inflate(text, 6, 6);
            int colored = 0;
            for (int y = fringe.Top; y < fringe.Bottom; y++)
            {
                token.ThrowIfCancellationRequested(); sampleRow(fringe.Width);
                for (int x = fringe.Left; x < fringe.Right; x++)
                {
                    if (lettering.Contains(x, y) || ClippedLettering.Contains(x, y) || !Covers(x, y)) continue;
                    int at = (y * width + x) * 4;
                    int shade = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2]));
                    if (Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) - shade <= 16) continue;
                    bool ridge = false;
                    for (int step = 1; step <= 3 && !ridge; step += 2)
                        ridge = x - step >= image.Left && x + step < image.Right && Brighter(at - step * 4) && Brighter(at + step * 4)
                            || y - step >= image.Top && y + step < image.Bottom && Brighter(at - step * width * 4) && Brighter(at + step * width * 4);
                    if (ridge && ++colored >= 16) return true;
                    bool Brighter(int offset) => Math.Min(pixels[offset], Math.Min(pixels[offset + 1], pixels[offset + 2])) > shade + 12;
                }
            }
            return false;
        }

        bool InsideContour(int x, int y)
        {
            if (Covers(x, y)) return true;
            // An OCR rectangle includes the art outside a jagged contour; only ink surrounded by its paper is lettering.
            bool left = false, right = false, top = false, bottom = false;
            for (int px = FootprintBounds.Left; px < x && !left; px++) left = Covers(px, y);
            for (int px = x + 1; px < FootprintBounds.Right && !right; px++) right = Covers(px, y);
            if (!left || !right) return false;
            for (int py = FootprintBounds.Top; py < y && !top; py++) top = Covers(x, py);
            for (int py = y + 1; py < FootprintBounds.Bottom && !bottom; py++) bottom = Covers(x, py);
            return top && bottom;
        }

        bool Ink(int index)
        {
            int offset = ((area.Top + index / area.Width) * width + area.Left + index % area.Width) * 4;
            return whitePaper ? Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2])) < 192
                : Math.Max(Math.Abs(pixels[offset] - reconstruction[0]), Math.Max(Math.Abs(pixels[offset + 1] - reconstruction[1]),
                    Math.Abs(pixels[offset + 2] - reconstruction[2]))) >= 40;
        }
    }

    internal SourceCoverPlan IncludeFootprint(SourceCoverPlan footprint, Rectangle source,
        Action<int> sampleRow, CancellationToken cancellationToken)
    {
        var overlap = Rectangle.Intersect(source, Rectangle.Intersect(FootprintBounds, footprint.FootprintBounds));
        bool[]? combined = null;
        int covered = CoveredPixelCount;
        for (int y = overlap.Top; y < overlap.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sampleRow(overlap.Width);
            if (CoversRow(overlap.Left, y, overlap.Width)) continue;
            for (int x = overlap.Left; x < overlap.Right; x++)
            {
                if (Covers(x, y) || !footprint.Covers(x, y)) continue;
                combined ??= (bool[])mask.Clone();
                combined[(y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left] = true;
                covered++;
            }
        }
        if (combined is null) return this;

        // Recovered lettering can enclose pale gaps that were connected to the exterior before the union.
        // Fill only those holes inside the original text region; preserve every gap still reaching its edges.
        var interior = Rectangle.Intersect(source, FootprintBounds);
        int count = checked(interior.Width * interior.Height);
        var exterior = new bool[count];
        var pending = new int[count];
        int head = 0, tail = 0;
        for (int y = 0; y < interior.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sampleRow(interior.Width);
            Visit(y * interior.Width);
            Visit((y + 1) * interior.Width - 1);
        }
        for (int x = 0; x < interior.Width; x++)
        {
            Visit(x);
            Visit((interior.Height - 1) * interior.Width + x);
        }
        while (head < tail)
        {
            if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            int index = pending[head++], x = index % interior.Width, y = index / interior.Width;
            if (x > 0) Visit(index - 1);
            if (x + 1 < interior.Width) Visit(index + 1);
            if (y > 0) Visit(index - interior.Width);
            if (y + 1 < interior.Height) Visit(index + interior.Width);
        }
        for (int y = 0; y < interior.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sampleRow(interior.Width);
            for (int x = 0; x < interior.Width; x++)
            {
                int index = y * interior.Width + x;
                int offset = (y + interior.Top - PermittedArea.Top) * PermittedArea.Width
                    + x + interior.Left - PermittedArea.Left;
                if (exterior[index] || combined[offset]) continue;
                combined[offset] = true;
                covered++;
            }
        }
        var result = new SourceCoverPlan(Classification, image, PermittedArea,
            FootprintBounds, combined, reconstruction, covered) { ClippedLettering = ClippedLettering };
        // A sampled footprint cannot reclaim a contour or neighboring passage explicitly excluded from this plan.
        return Exclusions.Count == 0 ? result : result.Excluding(Exclusions, sampleRow, cancellationToken) ?? this;

        void Visit(int index)
        {
            if (exterior[index]) return;
            int offset = (index / interior.Width + interior.Top - PermittedArea.Top) * PermittedArea.Width
                + index % interior.Width + interior.Left - PermittedArea.Left;
            if (combined[offset]) return;
            exterior[index] = true;
            pending[tail++] = index;
        }
    }

    internal SourceCoverPlan? Excluding(IReadOnlyList<(Rectangle Area, SourceCoverPlan? Cover)> areas, Action<int> sampleRow,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clipped = (bool[])mask.Clone();
        int covered = CoveredPixelCount;
        foreach (var (area, cover) in areas)
        {
            var overlap = Rectangle.Intersect(area, PermittedArea);
            for (int y = overlap.Top; y < overlap.Bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sampleRow(overlap.Width);
                for (int x = overlap.Left; x < overlap.Right; x++)
                {
                    int offset = (y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left;
                    if (!clipped[offset] || cover is not null && !cover.Covers(x, y)) continue;
                    clipped[offset] = false;
                    covered--;
                }
            }
        }
        return covered == 0 ? null : new SourceCoverPlan(Classification, image, PermittedArea,
            FootprintBounds, clipped, reconstruction, covered)
            { ClippedLettering = ClippedLettering, Exclusions = Exclusions.Concat(areas).ToArray() };
    }

    internal SourceCoverPlan? Within(Rectangle area, Action<int> sampleRow, CancellationToken token)
    {
        var bounds = Rectangle.Intersect(FootprintBounds, area);
        if (bounds == FootprintBounds) return this;
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        var clipped = (bool[])mask.Clone();
        int covered = 0;
        for (int y = FootprintBounds.Top; y < FootprintBounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            sampleRow(FootprintBounds.Width);
            for (int x = FootprintBounds.Left; x < FootprintBounds.Right; x++)
            {
                int offset = (y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left;
                if (!bounds.Contains(x, y)) clipped[offset] = false;
                if (clipped[offset]) covered++;
            }
        }
        return covered == 0 ? null : new SourceCoverPlan(Classification, image, PermittedArea,
            bounds, clipped, reconstruction, covered) { ClippedLettering = ClippedLettering, Exclusions = Exclusions };
    }

    /// <summary>Bounds of covered pixels that visibly differ from the reconstruction: the source lettering to replace.</summary>
    internal Rectangle ChangedBounds(byte[] pixels, int width, Action<int> sampleRow, CancellationToken token)
    {
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        for (int y = FootprintBounds.Top; y < FootprintBounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            sampleRow(FootprintBounds.Width);
            for (int x = FootprintBounds.Left; x < FootprintBounds.Right; x++)
            {
                int maskOffset = (y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left;
                if (!mask[maskOffset]) continue;
                int source = (y * width + x) * 4, rebuilt = maskOffset * 4;
                if (Math.Abs(pixels[source] - reconstruction[rebuilt]) <= 24
                    && Math.Abs(pixels[source + 1] - reconstruction[rebuilt + 1]) <= 24
                    && Math.Abs(pixels[source + 2] - reconstruction[rebuilt + 2]) <= 24) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
        }
        return left > right ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    public byte[] CreatePatch(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var patch = new byte[checked(FootprintBounds.Width * FootprintBounds.Height * 4)];
        for (int y = FootprintBounds.Top; y < FootprintBounds.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = FootprintBounds.Left; x < FootprintBounds.Right; x++)
            {
                int maskOffset = (y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left;
                if (!mask[maskOffset]) continue;
                int source = maskOffset * 4;
                int target = ((y - FootprintBounds.Top) * FootprintBounds.Width + x - FootprintBounds.Left) * 4;
                reconstruction.AsSpan(source, 4).CopyTo(patch.AsSpan(target, 4));
            }
        }
        return patch;
    }

    /// <summary>The source pixels of <paramref name="area"/> with this plan's reconstruction where it covers them.</summary>
    internal byte[] Ground(byte[] sourceBgra32, int width, Rectangle area)
    {
        var result = new byte[checked(area.Width * area.Height * 4)];
        for (int y = area.Top; y < area.Bottom; y++)
        {
            Array.Copy(sourceBgra32, (y * width + area.Left) * 4, result, (y - area.Top) * area.Width * 4, area.Width * 4);
            for (int x = area.Left; x < area.Right; x++)
                if (Covers(x, y))
                    reconstruction.AsSpan(((y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left) * 4, 4)
                        .CopyTo(result.AsSpan(((y - area.Top) * area.Width + x - area.Left) * 4, 4));
        }
        return result;
    }

    public byte[] Apply(byte[] sourceBgra32, int width, int height, int stride)
    {
        SourceCover.Validate(sourceBgra32, width, height, stride);
        if (width != image.Width || height != image.Height)
            throw new ArgumentException("The source dimensions differ from the qualified source cover.", nameof(sourceBgra32));
        var result = (byte[])sourceBgra32.Clone();
        int reconstructionOffset = 0;
        for (int y = PermittedArea.Top; y < PermittedArea.Bottom; y++)
            for (int x = PermittedArea.Left; x < PermittedArea.Right; x++, reconstructionOffset += 4)
            {
                int maskOffset = (y - PermittedArea.Top) * PermittedArea.Width + x - PermittedArea.Left;
                if (!mask[maskOffset]) continue;
                reconstruction.AsSpan(reconstructionOffset, 4).CopyTo(result.AsSpan(y * stride + x * 4, 4));
            }
        return result;
    }
}

public static class SourceCover
{
    private const int MaxPermittedPixels = 1_000_000;

    internal static bool IsWithinBudget(Rectangle area)
        => area.Width > 0 && area.Height > 0
            && (long)area.Width * area.Height <= MaxPermittedPixels;

    internal static double? EstimateLetterHeight(byte[] pixels, int width, int height, Rectangle text,
        CancellationToken token)
    {
        if (!IsWithinBudget(text) || !new Rectangle(0, 0, width, height).Contains(text)) return null;
        int length = checked(text.Width * text.Height);
        var visited = new bool[length];
        var queue = new int[length];
        var heights = new List<int>();
        int column = 0;
        int head = 0, tail = 0;
        for (int seed = 0; seed < length; seed++)
        {
            if (seed % text.Width == 0) token.ThrowIfCancellationRequested();
            if (visited[seed] || !Ink(seed)) continue;
            head = tail = 0;
            int left = text.Width, right = 0, top = text.Height, bottom = 0;
            Visit(seed);
            while (head < tail)
            {
                if ((head & 1023) == 0) token.ThrowIfCancellationRequested();
                int index = queue[head++], x = index % text.Width, y = index / text.Width;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                if (x > 0) Visit(index - 1);
                if (x + 1 < text.Width) Visit(index + 1);
                if (y > 0) Visit(index - text.Width);
                if (y + 1 < text.Height) Visit(index + text.Width);
            }
            int extent = bottom - top + 1, span = right - left + 1;
            // ponytail: connected body strokes estimate glyph scale; disconnected scripts may use the fallback.
            if (tail >= 8 && extent >= 6 && extent < text.Height * .7 && extent < span * 4)
            {
                if (span < text.Width * .7) heights.Add(extent);
                // A glyph of a box one column wide is as wide as the box; it does not vote, but see below.
                else if (extent * 4 <= text.Width * 5 && span * 2 < extent * 3) column = Math.Max(column, extent);
            }
        }
        heights.Sort();
        if (heights.Count < 3) return null;
        int result = heights[heights.Count * 4 / 5];
        // Under a third of the box's width the votes are the dots of a leader or furigana, not its letters.
        return result * 3 < text.Width && column > 0 ? column : result;

        bool Ink(int index)
        {
            int offset = ((text.Top + index / text.Width) * width + text.Left + index % text.Width) * 4;
            return Math.Min(pixels[offset], Math.Min(pixels[offset + 1], pixels[offset + 2])) < 200;
        }
        void Visit(int index)
        {
            if (visited[index]) return;
            visited[index] = true;
            if (Ink(index)) queue[tail++] = index;
        }
    }

    internal static SourceCoverPlan? TryCreateBubble(byte[] pixels, int width, int height,
        Rectangle text, Rectangle search, SourceCoverPlan? footprint, IReadOnlyList<Rectangle> letteringAreas,
        Func<int, bool> reserveFlood,
        CancellationToken cancellationToken, bool sealGaps = false, bool alternateFill = false, bool relaxedPaper = false,
        Action? observedOpenPaper = null, TextRegion? region = null)
    {
        if (!IsWithinBudget(search) || !search.Contains(text)) return null;
        var originalSearch = search;
        // ponytail: bounded closed bubbles with nearly uniform fill; open borders and stronger textures use the footprint fallback.
        int stride = width * 4;
        // Sample around the text: one fixed seed can land on a glyph or furigana.
        var samples = new (int X, int Y, Pixel Color)[12];
        for (int i = 0; i < samples.Length; i++)
        {
            int fraction = i % 3 + 1;
            int x = (i / 3) switch { 0 => text.Left - 3, 1 => text.Right + 2,
                _ => text.Left + text.Width * fraction / 4 };
            int y = (i / 3) switch { 2 => text.Top - 3, 3 => text.Bottom + 2,
                _ => text.Top + text.Height * fraction / 4 };
            x = Math.Clamp(x, search.Left, search.Right - 1);
            y = Math.Clamp(y, search.Top, search.Bottom - 1);
            int offset = y * stride + x * 4;
            samples[i] = (x, y, new Pixel(pixels[offset], pixels[offset + 1], pixels[offset + 2]));
        }
        int selected = 0, support = 0;
        long nearest = long.MaxValue;
        Pixel? excluded = null;
        for (int choice = 0; choice <= (alternateFill ? 1 : 0); choice++)
        {
            selected = -1; support = 0; nearest = long.MaxValue;
            for (int i = 0; i < samples.Length; i++)
            {
                if (excluded is { } previous && Math.Abs(samples[i].Color.B - previous.B) <= 16
                    && Math.Abs(samples[i].Color.G - previous.G) <= 16 && Math.Abs(samples[i].Color.R - previous.R) <= 16) continue;
                int matches = 0;
                foreach (var sample in samples)
                    if (Math.Abs(sample.Color.B - samples[i].Color.B) <= 16
                        && Math.Abs(sample.Color.G - samples[i].Color.G) <= 16
                        && Math.Abs(sample.Color.R - samples[i].Color.R) <= 16) matches++;
                int dx = samples[i].X * 2 - text.Left - text.Right;
                int dy = samples[i].Y * 2 - text.Top - text.Bottom;
                long distance = (long)dx * dx + (long)dy * dy;
                if (matches > support || matches == support && distance < nearest)
                { support = matches; nearest = distance; selected = i; }
            }
            if (selected < 0) return null;
            excluded = samples[selected].Color;
        }
        var (seedX, seedY, fill) = samples[selected];
        int brighterTolerance = 0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B >= 145 ? 16 : 12;
        bool whitePaper = fill.B >= 232 && fill.G >= 232 && fill.R >= 232
            && Math.Max(fill.B, Math.Max(fill.G, fill.R)) - Math.Min(fill.B, Math.Min(fill.G, fill.R)) <= 8;
        // Antialiased glyphs can nearly touch their outline; neutral light gaps still belong to the paper.
        int lowerB = whitePaper && relaxedPaper ? 210 : fill.B - 12;
        int lowerG = whitePaper && relaxedPaper ? 210 : fill.G - 12;
        int lowerR = whitePaper && relaxedPaper ? 210 : fill.R - 12;
        // Qualified lettering can sit over pale shading. Admit the paper shades that supported
        // this seed, without lowering the boundary threshold for uniformly sampled bubbles.
        if (whitePaper && footprint?.Classification == SourceCoverClass.Plain)
            foreach (var sample in samples)
                if (Math.Abs(sample.Color.B - fill.B) <= 16
                    && Math.Abs(sample.Color.G - fill.G) <= 16 && Math.Abs(sample.Color.R - fill.R) <= 16)
                {
                    lowerB = Math.Min(lowerB, sample.Color.B);
                    lowerG = Math.Min(lowerG, sample.Color.G);
                    lowerR = Math.Min(lowerR, sample.Color.R);
                }
        int count = search.Width * search.Height;
        if (!reserveFlood(0)) return null;
        var inside = new bool[count];
        var pending = new int[count];
        int head = 0, tail = 0;
        int minX = seedX, maxX = seedX, minY = seedY, maxY = seedY;
        int enlargements = 0;
        Rectangle panelCut = Rectangle.Empty;
        // ponytail: one alternate seed and two bounded enlargements; unresolved contours retain the footprint fallback.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt != 0)
            {
                if (!reserveFlood(0)) return null;
                if (inside.Length != count)
                {
                    inside = new bool[count];
                    pending = new int[count];
                }
                else Array.Clear(inside);
            }
            head = tail = 0;
            minX = maxX = seedX; minY = maxY = seedY;
            int seed = (seedY - search.Top) * search.Width + seedX - search.Left;
            inside[seed] = true;
            pending[tail++] = seed;
            Point? escaped = null;
            int charged = 0;
            while (head < tail)
            {
                if ((head & 255) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((head & 1023) == 0)
                    {
                        int block = Math.Min(1024, count - charged);
                        if (!reserveFlood(block)) return null;
                        charged += block;
                    }
                }
                int index = pending[head++];
                int x = index % search.Width + search.Left, y = index / search.Width + search.Top;
                if (x == search.Left || x == search.Right - 1 || y == search.Top || y == search.Bottom - 1)
                { escaped = new Point(x, y); break; }
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                Visit(index - 1, x - 1, y); Visit(index + 1, x + 1, y);
                Visit(index - search.Width, x, y - 1); Visit(index + search.Width, x, y + 1);
            }
            // Escaped floods only inspect their visited pixels; completed contours also scan the whole search.
            if (escaped is null)
            {
                if (!reserveFlood(count - charged)) return null;
                break;
            }
            if (sealGaps) return null;
            if (attempt == 3 || enlargements >= 2 || !panelCut.IsEmpty) return SealedAt(escaped.Value);

            // Matching exterior paper can win the seed tie; retry once outside that escaped component.
            selected = -1;
            nearest = long.MaxValue;
            for (int i = 0; attempt == 0 && i < samples.Length; i++)
            {
                var sample = samples[i];
                int index = (sample.Y - search.Top) * search.Width + sample.X - search.Left;
                if (inside[index] || !MatchesFill(sample.Color.B, sample.Color.G, sample.Color.R)) continue;
                int dx = sample.X * 2 - text.Left - text.Right;
                int dy = sample.Y * 2 - text.Top - text.Bottom;
                long distance = (long)dx * dx + (long)dy * dy;
                if (distance < nearest) { nearest = distance; selected = i; }
            }
            if (selected >= 0)
            {
                (seedX, seedY, _) = samples[selected];
                continue;
            }

            // A larger closed component may enclose artwork; require independently qualified lettering.
            if (footprint is null) return null;
            if (enlargements == 0 && footprint.Classification == SourceCoverClass.Plain)
            {
                var cut = FindPanelCut();
                if (!cut.IsEmpty)
                {
                    panelCut = cut;
                    continue;
                }
            }
            var edge = escaped.Value;
            // Reaching the captured image edge cannot be repaired by enlarging the search.
            if (edge.X == 0 || edge.X == width - 1 || edge.Y == 0 || edge.Y == height - 1) return SealedAt(edge);
            int extraX = edge.X == search.Left || edge.X == search.Right - 1
                ? Math.Max(text.Left - search.Left, search.Right - text.Right) : 0;
            int extraY = edge.Y == search.Top || edge.Y == search.Bottom - 1
                ? Math.Max(text.Top - search.Top, search.Bottom - text.Bottom) : 0;
            Rectangle enlarged;
            do
            {
                enlarged = search;
                enlarged.Inflate(extraX, extraY);
                enlarged.Intersect(new Rectangle(0, 0, width, height));
                if (IsWithinBudget(enlarged)) break;
                if (enlargements == 0) return Sealed();
                extraX /= 2;
                extraY /= 2;
            } while (extraX > 0 || extraY > 0);
            if (enlarged == search || !IsWithinBudget(enlarged)) return Sealed();
            search = enlarged;
            count = search.Width * search.Height;
            enlargements++;
        }
        var bounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        // Narrow lettering can occupy little of a bubble; also allow a square twice the utterance's length.
        long letteringLength = Math.Max(text.Width, text.Height);
        long maximumArea = Math.Max(96 * 96,
            Math.Max((long)text.Width * text.Height * 8, letteringLength * letteringLength * 4));
        // A detected box can include its frame: a thin closed ring is not the paper inside it.
        if (tail < text.Width * text.Height / 2)
            return alternateFill ? null : TryCreateBubble(pixels, width, height, text, originalSearch, footprint,
                letteringAreas, reserveFlood, cancellationToken, sealGaps, alternateFill: true, relaxedPaper: relaxedPaper, region: region);
        // Detector rounding can include the outline's antialias fringe; the contour mask still excludes that outline.
        bool containsText = Rectangle.Inflate(bounds, 2, 2).Contains(text);
        if ((!containsText && (whitePaper || !Rectangle.Inflate(bounds,
                Math.Min(12, text.Width / 20), Math.Min(12, text.Height / 20)).Contains(text)))
            // Tinted artwork still needs the conservative extent limit; it is not white bubble paper.
            || !whitePaper && (long)bounds.Width * bounds.Height > maximumArea) return null;

        // Flood the complement from outside: disconnected holes are lettering, the connected outline is preserved.
        if (whitePaper) RecoverPaper();
        bounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        var exterior = new bool[count];
        head = tail = 0;
        exterior[0] = true;
        pending[tail++] = 0;
        while (head < tail)
        {
            if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            int index = pending[head++], x = index % search.Width, y = index / search.Width;
            if (x > 0) Outside(index - 1);
            if (x + 1 < search.Width) Outside(index + 1);
            if (y > 0) Outside(index - search.Width);
            if (y + 1 < search.Height) Outside(index + search.Width);
        }
        int covered = 0, ink = 0;
        var holes = new bool[count];
        for (int y = 0, index = 0; y < search.Height; y++)
        {
            int offset = ((y + search.Top) * width + search.Left) * 4;
            for (int x = 0; x < search.Width; x++, index++, offset += 4)
            {
                // Enclosed white counters belong to the bubble fill, not the glyph's ink density.
                holes[index] = !exterior[index] && !inside[index]
                    && (Math.Abs(pixels[offset] - fill.B) > 16 || Math.Abs(pixels[offset + 1] - fill.G) > 16
                        || Math.Abs(pixels[offset + 2] - fill.R) > 16);
                if (holes[index]) ink++;
                // ponytail: pale neutral islands inside a closed white contour are paper; textured artwork needs segmentation.
                int darkest = whitePaper ? Math.Min(pixels[offset], Math.Min(pixels[offset + 1], pixels[offset + 2])) : 0;
                if (whitePaper && darkest >= 210
                    && Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2])) - darkest <= 8)
                    holes[index] = false;
                inside[index] = !exterior[index];
                if (inside[index]) covered++;
            }
        }
        // Charge the closed contour, not the empty corners of its enclosing rectangle.
        bool coloredFrame = !whitePaper && covered >= (long)bounds.Width * bounds.Height * .9;
        bool exteriorPaperReady = false;
        // Recover complete glyph-sized components, never a clipped strip of a contour or exterior artwork.
        int letteringFringe = Math.Clamp(Math.Min(text.Width, text.Height) / 8, 6, 16);
        var owners = letteringAreas is { Count: > 0 } ? letteringAreas : new[] { text };
        var recoveryArea = Rectangle.Intersect(bounds, Rectangle.Inflate(text, letteringFringe, letteringFringe));
        bool[]? recoverySeen = null;
        bool recoveryExhausted = false;
        for (int y = recoveryArea.Top; y < recoveryArea.Bottom && !recoveryExhausted; y++)
        for (int x = Math.Max(bounds.Left, text.Left); x < Math.Min(bounds.Right, text.Right) && !recoveryExhausted; x++)
        {
            int seed = (y - search.Top) * search.Width + x - search.Left;
            if (inside[seed] || recoverySeen?[(y - recoveryArea.Top) * recoveryArea.Width + x - recoveryArea.Left] == true) continue;
            int sourceAt = (y * width + x) * 4;
            if (MatchesFill(pixels[sourceAt], pixels[sourceAt + 1], pixels[sourceAt + 2])) continue;
            if (recoverySeen is null)
            {
                recoverySeen = new bool[recoveryArea.Width * recoveryArea.Height];
                if (whitePaper) PrepareExteriorPaper();
            }
            head = tail = 0;
            int left = x, right = x, top = y, bottom = y;
            bool clipped = false;
            RecoverVisit(x, y);
            while (head < tail && !recoveryExhausted)
            {
                if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                int index = pending[head++], px = index % search.Width + search.Left, py = index / search.Width + search.Top;
                left = Math.Min(left, px); right = Math.Max(right, px);
                top = Math.Min(top, py); bottom = Math.Max(bottom, py);
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) RecoverVisit(px + dx, py + dy);
            }
            // Optional recovery must not discard the qualified contour or claim a partially examined component.
            if (recoveryExhausted || clipped || tail < 4) continue;
            var component = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            // Contained strokes can span a whole narrow text column; the glyph-size bound applies to protruding ink.
            bool supported = owners.Any(owner => owner.IntersectsWith(text) && owner.IntersectsWith(component)
                && Rectangle.Inflate(owner, letteringFringe, letteringFringe).Contains(component)
                && (owner.Contains(component) || Math.Max(component.Width, component.Height) <= Math.Min(owner.Width, owner.Height)));
            if (!supported) continue;
            for (int n = 0; n < tail; n++)
            {
                int index = pending[n];
                if (whitePaper && BesideExteriorPaper(index % search.Width + search.Left,
                    index / search.Width + search.Top)) continue;
                inside[index] = true; covered++;
                holes[index] = true; ink++;
            }

            void RecoverVisit(int px, int py)
            {
                if (!bounds.Contains(px, py)) return;
                if (!recoveryArea.Contains(px, py)) { clipped = true; return; }
                int index = (py - search.Top) * search.Width + px - search.Left;
                int local = (py - recoveryArea.Top) * recoveryArea.Width + px - recoveryArea.Left;
                if (recoverySeen[local] || inside[index] || recoveryExhausted) return;
                if (!reserveFlood(1)) { recoveryExhausted = true; return; }
                recoverySeen[local] = true;
                int at = (py * width + px) * 4;
                if (!MatchesFill(pixels[at], pixels[at + 1], pixels[at + 2])) pending[tail++] = index;
            }
        }
        var clippedLettering = Rectangle.Empty;
        bool clippedTop = whitePaper && text.Height > text.Width && text.Top < text.Width && CaptureEdge(bounds.Top - 1, -1);
        bool clippedBottom = whitePaper && text.Height > text.Width && height - text.Bottom < text.Width && CaptureEdge(bounds.Bottom, 1);
        if (clippedTop || clippedBottom)
            RecoverClippedLettering();
        var components = new List<(Rectangle Bounds, int Pixels, int Owner)>();
        if (!containsText && !coloredFrame || covered > maximumArea || ink < 4 || ink > covered * (coloredFrame ? .5 : .35)
            || HasLargeNonTextComponent(holes, search, bounds, ink, cancellationToken, text, owners,
                (component, componentPixels, owner) => components.Add((component, componentPixels, owner)))) return null;
        var anchors = StrokeAnchors().Distinct().GroupBy(c => c.Owner).ToArray();
        var present = components.Where(c => c.Owner >= 0).Select(c => c.Owner).Distinct().ToArray();
        var supportContour = anchors.Length > 0 && components.Any(c => c.Owner < 0 && Stem(c.Bounds, c.Pixels))
            && reserveFlood(count) ? (bool[])inside.Clone() : null;
        int supportChecks = 0;
        int[]? rowSpans = null, columnSpans = null;
        // Decided for all of them first: putting one back takes the paper around the next one out of the contour.
        // A dot is small beside its lettering: half a letter can be as round, and like the letters next to it.
        // A box that holds nothing but dots is measured by the letters of the other boxes.
        var owned = components.Where(c => c.Owner >= 0).ToArray();
        var tallest = owned.GroupBy(c => c.Owner).ToDictionary(group => group.Key,
            group => (group.All(c => Round(c.Bounds, c.Pixels)) ? owned : group.AsEnumerable()).Max(c => Math.Max(c.Bounds.Width, c.Bounds.Height)));
        var dots = owned.Where(c => Round(c.Bounds, c.Pixels) && 3 * Math.Max(c.Bounds.Width, c.Bounds.Height) <= tallest[c.Owner]).Take(65).ToArray();
        foreach (var component in components.Where(c => c.Owner < 0 && !SupportedStem(c.Bounds, c.Pixels) && !TerminalDot(c.Bounds)
            && !NextDot(c.Bounds, c.Pixels) && !Detected(c.Bounds, c.Pixels)).ToArray())
            PreserveUnclaimed(component.Bounds);
        // OCR corners can cross the exterior of offset joined bubbles; only the qualified contour is painted.
        // Neutral near-white paper uses white reconstruction; retain the sampled color for qualification and tinted fills.
        var reconstructionFill = whitePaper ? new Pixel(255, 255, 255) : fill;
        var reconstruction = new byte[count * 4];
        uint pixel = (uint)(reconstructionFill.B | reconstructionFill.G << 8 | reconstructionFill.R << 16) | 0xff000000u;
        if (!BitConverter.IsLittleEndian) pixel = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(pixel);
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(reconstruction.AsSpan()).Fill(pixel); // C# 14 would otherwise pick the ReadOnlySpan overload
        var plan = new SourceCoverPlan(SourceCoverClass.Plain, new Rectangle(0, 0, width, height),
            search, bounds, inside, reconstruction, covered) { ClippedLettering = clippedLettering };
        if (whitePaper && !relaxedPaper && UncoveredInk() && !plan.ContainsLettering(pixels, width, text, _ => { }, cancellationToken, contour: true))
        {
            var retry = TryCreateBubble(pixels, width, height, text, originalSearch, footprint, letteringAreas, reserveFlood,
                cancellationToken, sealGaps, alternateFill, relaxedPaper: true, region: region);
            if (retry is null) return plan;
            // Relax interior gaps, never the strict contour's pale outline or exterior paper.
            var contour = new List<(Rectangle Area, SourceCoverPlan? Cover)>();
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int start = -1;
                for (int x = bounds.Left; x <= bounds.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    bool keep = x < bounds.Right && !inside[(y - search.Top) * search.Width + x - search.Left]
                        && Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) >= 192 && BesideExteriorPaper(x, y);
                    if (keep) { if (start < 0) start = x; }
                    else if (start >= 0) { contour.Add((new Rectangle(start, y, x - start, 1), null)); start = -1; }
                }
            }
            if (!bounds.Contains(retry.FootprintBounds)) retry = retry.Within(bounds, _ => { }, cancellationToken);
            return retry?.Excluding(contour, _ => { }, cancellationToken) ?? plan;
        }
        return plan;

        static bool Stem(Rectangle area, int pixels) => Math.Max(area.Width, area.Height) >= 2.5 * Math.Min(area.Width, area.Height)
            && pixels >= .8 * area.Width * area.Height;

        bool TerminalDot(Rectangle dot) => components.Any(stem => stem.Owner >= 0
            && owners[stem.Owner].IntersectsWith(text)
            && Rectangle.Inflate(owners[stem.Owner], letteringFringe, letteringFringe).Contains(dot)
            && stem.Bounds.Height >= 1.5 * stem.Bounds.Width
            && dot.Width <= stem.Bounds.Width && dot.Height <= stem.Bounds.Height / 2
            && dot.Top >= stem.Bounds.Bottom && dot.Top - stem.Bounds.Bottom <= Math.Max(3, dot.Height)
            && Math.Abs(dot.Left + dot.Right - stem.Bounds.Left - stem.Bounds.Right) <= 2 * stem.Bounds.Width
            && stem.Bounds.Bottom >= owners[stem.Owner].Bottom - letteringFringe);

        // A box can end before the last dot of a row: a like dot one more step along two owned ones is theirs. A field of dots is tone.
        bool NextDot(Rectangle dot, int dotPixels)
        {
            if (dots.Length > 64 || !Round(dot, dotPixels)) return false;
            foreach (var near in dots.Where(c => Like(c.Bounds, dot)))
                foreach (var far in dots.Where(c => c.Owner == near.Owner && c.Bounds != near.Bounds && Like(c.Bounds, near.Bounds)))
                {
                    double stepX = Middle(near.Bounds).X - Middle(far.Bounds).X, stepY = Middle(near.Bounds).Y - Middle(far.Bounds).Y;
                    double step = Math.Sqrt(stepX * stepX + stepY * stepY);
                    double offX = Middle(near.Bounds).X + stepX - Middle(dot).X, offY = Middle(near.Bounds).Y + stepY - Middle(dot).Y;
                    if (step <= 4 * Math.Max(dot.Width, dot.Height) && Math.Sqrt(offX * offX + offY * offY) <= Math.Max(2, step / 4)) return true;
                }
            return false;
            static (double X, double Y) Middle(Rectangle area) => (area.X + area.Width / 2d, area.Y + area.Height / 2d);
            static bool Like(Rectangle a, Rectangle b) => Math.Max(a.Width, a.Height) <= 1.5 * Math.Max(b.Width, b.Height) + 1
                && Math.Max(b.Width, b.Height) <= 1.5 * Math.Max(a.Width, a.Height) + 1;
        }

        static bool Round(Rectangle area, int pixels) => Math.Max(area.Width, area.Height) <= 1.5 * Math.Min(area.Width, area.Height) + 1
            && pixels >= .5 * area.Width * area.Height;

        // The box can cut its own lettering by a pixel or two while the mask still covers it.
        // The mask also covers lines nobody read: they lie farther out and must stay. A ruled line runs on past the fringe.
        bool Detected(Rectangle island, int islandPixels)
        {
            if (region?.StyleSupport is not { } mask || mask.ReadLabels() is not { } labels
                || !Rectangle.Inflate(region.Bounds, 3, 3).IntersectsWith(island) || !Fringed(region.Bounds, island)
                // A line drawn through the lettering goes with the fill: that cover must stay incomplete, the art patch keeps the line.
                || components.Any(c => c.Owner >= 0 && !Fringed(owners[c.Owner], c.Bounds))) return false;
            int bare = 0; // ink the mask leaves out; lettering inside a drawn bracket's rectangle must not vote for the bracket
            var around = Rectangle.Intersect(Rectangle.Inflate(island, 1, 1), search);
            for (int y = around.Top; y < around.Bottom; y++)
            for (int x = around.Left; x < around.Right; x++)
            {
                int index = (y - search.Top) * search.Width + x - search.Left;
                if (!inside[index]) return false; // a piece of the outline, joined to it by a corner
                if (holes[index] && !(mask.Bounds.Contains(x, y) && mask.LabelAt(labels, x - mask.Bounds.X, y - mask.Bounds.Y) == 1)) bare++;
            }
            return bare * 2 < islandPixels;
        }

        bool Fringed(Rectangle box, Rectangle ink) => Rectangle.Inflate(box, letteringFringe, letteringFringe).Contains(ink);

        List<(Rectangle Bounds, int Owner)> StrokeAnchors()
        {
            var result = new List<(Rectangle Bounds, int Owner)>();
            if (!components.Any(c => c.Owner < 0 && Stem(c.Bounds, c.Pixels))) return result;
            foreach (var component in components.Where(c => c.Owner >= 0))
            {
                if (result.Count >= 128) break;
                if (Stem(component.Bounds, component.Pixels)) { result.Add((component.Bounds, component.Owner)); continue; }
                var area = Rectangle.Intersect(component.Bounds, owners[component.Owner]);
                if (area.IsEmpty || !reserveFlood(area.Width * area.Height)) continue;
                // Connected known glyphs can supply separate stems; never decompose unclaimed ink into evidence.
                var active = new Dictionary<(int Top, int Bottom), Rectangle>();
                for (int x = area.Left; x < area.Right && result.Count < 128; x++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var next = new Dictionary<(int Top, int Bottom), Rectangle>();
                    for (int y = area.Top; y < area.Bottom;)
                    {
                        if (!holes[(y - search.Top) * search.Width + x - search.Left]) { y++; continue; }
                        int top = y++;
                        while (y < area.Bottom && holes[(y - search.Top) * search.Width + x - search.Left]) y++;
                        var key = (top, y);
                        next[key] = active.TryGetValue(key, out var previous)
                            ? new Rectangle(previous.Left, top, previous.Width + 1, y - top) : new Rectangle(x, top, 1, y - top);
                    }
                    foreach (var pair in active)
                        if (!next.ContainsKey(pair.Key)) Add(pair.Value);
                    active = next;
                }
                foreach (var run in active.Values) Add(run);

                void Add(Rectangle run)
                {
                    if (result.Count < 128 && Stem(run, run.Width * run.Height)) result.Add((run, component.Owner));
                }
            }
            return result;
        }

        bool SupportedStem(Rectangle component, int componentPixels)
        {
            if (supportContour is null || !Stem(component, componentPixels)) return false;
            // A gap between actual regions has no owner, even when their union encloses it.
            for (int a = 0; a < present.Length; a++)
            for (int b = a + 1; b < present.Length; b++)
                if (Rectangle.Union(owners[present[a]], owners[present[b]]).Contains(component)) return false;
            foreach (var group in anchors)
            {
                if (!owners[group.Key].IntersectsWith(text)) continue;
                int support = 0;
                foreach (var anchor in group)
                {
                    var area = anchor.Bounds;
                    int thin = Math.Min(component.Width, component.Height), otherThin = Math.Min(area.Width, area.Height);
                    int stemLength = Math.Max(area.Width, area.Height);
                    // Sparse lettering is scaled by its actual source column, not by one disconnected stroke.
                    int reach = Math.Max(stemLength, 2 * Math.Min(owners[group.Key].Width, owners[group.Key].Height));
                    int dx = Math.Max(0, Math.Max(component.Left - area.Right, area.Left - component.Right));
                    int dy = Math.Max(0, Math.Max(component.Top - area.Bottom, area.Top - component.Bottom));
                    if ((component.Height > component.Width) != (area.Height > area.Width)
                        || thin > otherThin * 2 || otherThin > thin * 2
                        || Math.Max(component.Width, component.Height) > stemLength * 2
                        || (long)dx * dx + (long)dy * dy > (long)reach * reach) continue;
                    // Bound optional recovery; additional unproven fragments remain visible.
                    if (++supportChecks > 64) return false;
                    bool vertical = area.Height > area.Width;
                    int crossAxis = vertical ? Math.Abs(component.Left + component.Right - area.Left - area.Right)
                        : Math.Abs(component.Top + component.Bottom - area.Top - area.Bottom);
                    bool continuation = crossAxis <= 2 * Math.Max(thin, otherThin)
                        && (vertical ? dy : dx) <= 3 * stemLength;
                    // shortcut: Solid decoration can resemble matching stems; full glyph segmentation would disambiguate it.
                    if (SameLobe(component, area, group.Key)
                        && (++support == 2 || stemLength >= 4 * Math.Max(component.Width, component.Height) || continuation)) return true;
                }
            }
            return false;
        }

        bool SameLobe(Rectangle component, Rectangle anchor, int owner)
        {
            if (rowSpans is null)
            {
                // Measure the filled contour once, before exclusions can introduce false necks.
                rowSpans = new int[search.Height]; columnSpans = new int[search.Width];
                for (int y = 0; y < search.Height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int x = 0; x < search.Width; x++)
                        if (supportContour![y * search.Width + x]) { rowSpans[y]++; columnSpans[x]++; }
                }
            }
            int ax = component.Left + component.Width / 2 - search.Left, ay = component.Top + component.Height / 2 - search.Top;
            int bx = anchor.Left + anchor.Width / 2 - search.Left, by = anchor.Top + anchor.Height / 2 - search.Top;
            int length = Math.Max(Math.Abs(bx - ax), Math.Abs(by - ay));
            bool vertical = Math.Abs(by - ay) >= Math.Abs(bx - ax);
            var spans = vertical ? rowSpans : columnSpans!;
            int minimum = Math.Min(spans[vertical ? ay : ax], spans[vertical ? by : bx]);
            var corridor = Rectangle.Union(component, anchor);
            var separators = owners.Where((area, index) => index != owner && area.IntersectsWith(corridor)).ToArray();
            for (int step = 0; step <= length; step++)
            {
                int x = length == 0 ? ax : ax + (bx - ax) * step / length;
                int y = length == 0 ? ay : ay + (by - ay) * step / length;
                if (!supportContour![y * search.Width + x] || spans[vertical ? y : x] < minimum * .75
                    || separators.Any(area => area.Contains(x + search.Left, y + search.Top))) return false;
            }
            return true;
        }

        void PreserveUnclaimed(Rectangle component)
        {
            // Unknown lettering and its antialias fringe are neither erase pixels nor caption space.
            component.Inflate(2, 2);
            component.Intersect(search);
            for (int y = component.Top; y < component.Bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int x = component.Left; x < component.Right; x++)
                {
                    int index = (y - search.Top) * search.Width + x - search.Left;
                    if (inside[index]) { inside[index] = false; covered--; }
                }
            }
        }

        bool CaptureEdge(int start, int direction)
        {
            // A full-width neutral strip is captured chrome; a nearby balloon's own outline is not a capture edge.
            for (int y = start; y >= 0 && y < height; y += direction)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int center = (y * width + width / 2) * 4, matching = 0, sampled = 0;
                for (int x = 0; x < width; x += Math.Max(1, width / 64))
                {
                    int at = (y * width + x) * 4;
                    int high = Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2]));
                    sampled++;
                    if (high < 96 && high - Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) <= 16
                        && Math.Max(Math.Abs(pixels[at] - pixels[center]), Math.Max(Math.Abs(pixels[at + 1] - pixels[center + 1]),
                            Math.Abs(pixels[at + 2] - pixels[center + 2]))) <= 12) matching++;
                }
                if (matching < sampled * .9) return false;
            }
            return true;
        }

        void RecoverClippedLettering()
        {
            // A glyph cut by the capture edge is connected to the exterior, unlike a closed lettering hole.
            var fringe = Rectangle.Intersect(new Rectangle(search.Left, bounds.Top, search.Width, bounds.Height),
                Rectangle.Inflate(text, letteringFringe, text.Width));
            var seen = new bool[count];
            for (int y = fringe.Top; y < fringe.Bottom; y++)
            for (int x = fringe.Left; x < fringe.Right; x++)
            {
                int seed = (y - search.Top) * search.Width + x - search.Left;
                if (seen[seed] || !GlyphInk(x, y)) continue;
                head = tail = 0;
                int left = x, right = x, top = y, bottom = y;
                bool touchesText = false;
                Add(x, y);
                while (head < tail)
                {
                    if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int index = pending[head++], px = index % search.Width + search.Left, py = index / search.Width + search.Top;
                    left = Math.Min(left, px); right = Math.Max(right, px);
                    top = Math.Min(top, py); bottom = Math.Max(bottom, py);
                    touchesText |= text.Contains(px, py);
                    for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) Add(px + dx, py + dy);
                }
                if (!touchesText || tail < 4
                    || !(clippedTop && top <= bounds.Top || clippedBottom && bottom >= bounds.Bottom - 1)
                    || left == fringe.Left || right == fringe.Right - 1
                    || right - left >= text.Width * 1.5 || bottom - top >= text.Width * 1.5) continue;
                for (int n = 0; n < tail; n++)
                {
                    int px = pending[n] % search.Width + search.Left, py = pending[n] / search.Width + search.Top;
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                    {
                        if (!fringe.Contains(px + dx, py + dy)) continue;
                        int index = (py + dy - search.Top) * search.Width + px + dx - search.Left;
                        int at = ((py + dy) * width + px + dx) * 4;
                        // Keep bright colored decoration; the nearby darker fringe belongs to the glyph's antialiasing.
                        if (inside[index] || Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) >= 248) continue;
                        inside[index] = true; covered++;
                        holes[index] = true; ink++;
                    }
                }
                var glyph = Rectangle.Intersect(fringe, Rectangle.Inflate(Rectangle.FromLTRB(left, top, right + 1, bottom + 1), 2, 2));
                bounds = Rectangle.Union(bounds, glyph);
                clippedLettering = clippedLettering.IsEmpty ? glyph : Rectangle.Union(clippedLettering, glyph);

                void Add(int px, int py)
                {
                    if (!fringe.Contains(px, py)) return;
                    int index = (py - search.Top) * search.Width + px - search.Left;
                    if (seen[index]) return;
                    seen[index] = true;
                    if (GlyphInk(px, py)) pending[tail++] = index;
                }
            }
            bool GlyphInk(int x, int y)
            {
                int at = (y * width + x) * 4;
                int high = Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2]));
                return high < 192 || high < 224 && high - Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) <= 16;
            }
        }

        bool UncoveredInk()
        {
            var area = Rectangle.Intersect(search, Rectangle.Inflate(text,
                Math.Clamp(Math.Min(text.Width, text.Height) / 8, 6, 16), Math.Clamp(Math.Min(text.Width, text.Height) / 8, 6, 16)));
            for (int y = area.Top; y < area.Bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int x = area.Left; x < area.Right; x++)
                {
                    if (inside[(y - search.Top) * search.Width + x - search.Left]) continue;
                    int at = (y * width + x) * 4;
                    if (Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) < 192) return true;
                }
            }
            return false;
        }
        void PrepareExteriorPaper()
        {
            exteriorPaperReady = true;
            // Separate exterior paper from white counters inside lettering joined to the contour.
            Array.Clear(exterior); head = tail = 0;
            for (int x = bounds.Left; x < bounds.Right; x++) { ExteriorPaper(x, bounds.Top, seed: true); ExteriorPaper(x, bounds.Bottom - 1, seed: true); }
            for (int y = bounds.Top; y < bounds.Bottom; y++) { ExteriorPaper(bounds.Left, y, seed: true); ExteriorPaper(bounds.Right - 1, y, seed: true); }
            while (head < tail)
            {
                if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                int index = pending[head++], x = index % search.Width + search.Left, y = index / search.Width + search.Top;
                ExteriorPaper(x - 1, y); ExteriorPaper(x + 1, y); ExteriorPaper(x, y - 1); ExteriorPaper(x, y + 1);
            }
        }

        void ExteriorPaper(int x, int y, bool seed = false)
        {
            if (!bounds.Contains(x, y)) return;
            int index = (y - search.Top) * search.Width + x - search.Left;
            if (exterior[index] || inside[index]) return;
            if (!PaperPixel(x, y)) return;
            // A counter touching the contour's bounding box is exterior only if paper continues beyond that box.
            if (seed && !(x == bounds.Left && PaperPixel(x - 1, y) || x == bounds.Right - 1 && PaperPixel(x + 1, y)
                || y == bounds.Top && PaperPixel(x, y - 1) || y == bounds.Bottom - 1 && PaperPixel(x, y + 1))) return;
            exterior[index] = true; pending[tail++] = index;

            bool PaperPixel(int px, int py)
            {
                if (!search.Contains(px, py)) return false;
                int at = (py * width + px) * 4;
                // Exterior white highlights may be brighter than the sampled interior paper.
                int darkest = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2]));
                int spread = Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) - darkest;
                return darkest >= Math.Max(fill.B, Math.Max(fill.G, fill.R)) && spread <= 8
                    || spread > 16 || MatchesFill(pixels[at], pixels[at + 1], pixels[at + 2]);
            }
        }

        bool BesideExteriorPaper(int x, int y)
        {
            if (!exteriorPaperReady) PrepareExteriorPaper();
            // A concave outline tip also has paper on both sides; retain its edge facing exterior paper.
            for (int py = Math.Max(search.Top, y - 3); py <= Math.Min(search.Bottom - 1, y + 3); py++)
            for (int px = Math.Max(search.Left, x - 3); px <= Math.Min(search.Right - 1, x + 3); px++)
            {
                if (exterior[(py - search.Top) * search.Width + px - search.Left]) return true;
            }
            return false;
        }

        // A balloon outline can stop one pixel short of an effect or a neighbouring balloon. Retry once on the original
        // search with every wall one pixel thicker; qualified lettering and the closed-contour checks still apply.
        SourceCoverPlan? Sealed() => whitePaper && footprint?.Classification == SourceCoverClass.Plain
            ? TryCreateBubble(pixels, width, height, text, originalSearch, footprint, letteringAreas, reserveFlood,
                cancellationToken, sealGaps: true, alternateFill: alternateFill, relaxedPaper: relaxedPaper, region: region) : null;

        SourceCoverPlan? SealedAt(Point edge)
        {
            var plan = Sealed();
            // Only a qualified white-paper flood reaching the capture edge supplies absence evidence.
            if (plan is null && whitePaper && footprint?.Classification == SourceCoverClass.Plain
                && (edge.X == 0 || edge.X == width - 1 || edge.Y == 0 || edge.Y == height - 1))
                observedOpenPaper?.Invoke();
            return plan;
        }

        void Visit(int index, int x, int y)
        {
            if (inside[index] || panelCut.Contains(x, y)) return;
            int offset = y * stride + x * 4;
            if (!MatchesFill(pixels[offset], pixels[offset + 1], pixels[offset + 2])) return;
            bool Fill(int at) => MatchesFill(pixels[at], pixels[at + 1], pixels[at + 2]);
            if (sealGaps && x > 0 && x + 1 < width && y > 0 && y + 1 < height
                && !(Fill(offset - 4) && Fill(offset + 4) && Fill(offset - stride) && Fill(offset + stride))) return;
            // Light screentone is a one-pixel checker whose paper-white pixels chain a balloon into the tone, where nearby
            // lettering (a line written outside the balloon) would be erased as its own. A one-pixel channel between grey
            // pixels is tone, not paper; faint shading inside a balloon leaves wider gaps and still floods.
            bool Tone(int at) => !MatchesFill(pixels[at], pixels[at + 1], pixels[at + 2]) && pixels[at] + pixels[at + 1] + pixels[at + 2] > 3 * 96;
            if (x > 0 && x + 1 < width && y > 0 && y + 1 < height
                && (Tone(offset - 4) && Tone(offset + 4) || Tone(offset - stride) && Tone(offset + stride))) return;
            if ((pixels[offset] < fill.B - 12 || pixels[offset + 1] < fill.G - 12 || pixels[offset + 2] < fill.R - 12)
                && (Ridge(x, y, 3, 0) || Ridge(x, y, 0, 3))) return;
            inside[index] = true;
            pending[tail++] = index;
        }

        // ponytail: this detects thin ridges only; wider faint boundaries need contour segmentation.
        bool Ridge(int x, int y, int dx, int dy)
        {
            int ax = x - dx, ay = y - dy, bx = x + dx, by = y + dy;
            if (ax < 0 || ay < 0 || bx >= width || by >= height) return false;
            int offset = y * stride + x * 4, a = ay * stride + ax * 4, b = by * stride + bx * 4;
            int first = 255, second = 255;
            for (int channel = 0; channel < 3; channel++)
            {
                first = Math.Min(first, pixels[a + channel] - pixels[offset + channel]);
                second = Math.Min(second, pixels[b + channel] - pixels[offset + channel]);
            }
            return first > 0 && second > 0 && Math.Max(first, second) > 12;
        }

        void RecoverPaper()
        {
            // ponytail: recover smooth light shading inside closed white contours; stronger textures need container segmentation.
            // Stay inside the reserved search. The final covered-pixel, density and
            // artwork checks below still validate the complete cover.
            var states = new byte[count];
            var ridges = new sbyte[count];
            for (int seed = 0; seed < count; seed++)
            {
                if ((seed & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int sx = seed % search.Width, sy = seed / search.Width;
                if (inside[seed] || sx == 0 || sy == 0 || sx + 1 == search.Width || sy + 1 == search.Height
                    || !(inside[seed - 1] || inside[seed + 1] || inside[seed - search.Width] || inside[seed + search.Width])) continue;
                byte seedKind = Classify(seed);
                if (seedKind != 2) continue;
                head = tail = 0;
                bool open = false, touchesText = false;
                states[seed] = 4; pending[tail++] = seed;
                int left = minX, right = maxX, top = minY, bottom = maxY;
                while (head < tail)
                {
                    if ((head & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int index = pending[head++], x = index % search.Width, y = index / search.Width;
                    if (x == 0 || y == 0 || x + 1 == search.Width || y + 1 == search.Height) { open = true; continue; }
                    left = Math.Min(left, x + search.Left); right = Math.Max(right, x + search.Left);
                    top = Math.Min(top, y + search.Top); bottom = Math.Max(bottom, y + search.Top);
                    touchesText |= text.Contains(x + search.Left, y + search.Top);
                    Add(index - 1); Add(index + 1); Add(index - search.Width); Add(index + search.Width);
                }
                // Tiny neutral islands can be artwork's antialias fringe, not paper shading.
                if (open || tail < 16 && !touchesText) continue;
                for (int n = 0; n < tail; n++) inside[pending[n]] = true;
                minX = left; maxX = right; minY = top; maxY = bottom;

                void Add(int index)
                {
                    if (inside[index]) return;
                    byte kind = Classify(index);
                    if (kind == 3) open = true;
                    if (kind != 2) return;
                    states[index] = 4; pending[tail++] = index;
                }
            }
            byte Classify(int index)
            {
                if (states[index] != 0) return states[index];
                int x = index % search.Width + search.Left, y = index / search.Width + search.Top;
                for (int py = Math.Max(0, y - 2); py <= Math.Min(height - 1, y + 2); py++)
                for (int px = Math.Max(0, x - 2); px <= Math.Min(width - 1, x + 2); px++)
                {
                    int local = search.Contains(px, py) ? (py - search.Top) * search.Width + px - search.Left : -1;
                    sbyte ridge = local >= 0 ? ridges[local] : (sbyte)0;
                    if (ridge != 0)
                    {
                        if (ridge > 0) return Cache(1);
                        continue;
                    }
                    int offset = py * stride + px * 4;
                    bool boundary = Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2])) < 128
                        || Ridge(px, py, 3, 0) || Ridge(px, py, 0, 3) || ColorEdge(px, py);
                    if (local >= 0) ridges[local] = boundary ? (sbyte)1 : (sbyte)-1;
                    if (boundary) return Cache(1);
                }
                int sample = y * stride + x * 4;
                int low = Math.Min(pixels[sample], Math.Min(pixels[sample + 1], pixels[sample + 2]));
                return Cache(low >= 192 ? (byte)2 : (byte)3);

                byte Cache(byte kind)
                {
                    states[index] = kind;
                    return kind;
                }
            }
        }

        bool ColorEdge(int x, int y)
        {
            int offset = (y * width + x) * 4;
            var color = new Pixel(pixels[offset], pixels[offset + 1], pixels[offset + 2]);
            if (Math.Max(color.B, Math.Max(color.G, color.R)) - Math.Min(color.B, Math.Min(color.G, color.R)) <= 8)
                return false;
            ReadOnlySpan<(int X, int Y)> directions = stackalloc (int, int)[] { (-1, 0), (1, 0), (0, -1), (0, 1) };
            foreach (var (dx, dy) in directions)
            {
                int px = x + dx, py = y + dy;
                if (px < 0 || py < 0 || px >= width || py >= height) continue;
                int neighbor = (py * width + px) * 4;
                if (Math.Max(Math.Abs(color.B - pixels[neighbor]), Math.Max(Math.Abs(color.G - pixels[neighbor + 1]),
                    Math.Abs(color.R - pixels[neighbor + 2]))) > 12) return true;
            }
            return false;
        }

        // Keep faint darker outlines closed while allowing brighter highlights inside a pale bubble.
        bool MatchesFill(byte b, byte g, byte r) => b >= lowerB && b <= fill.B + brighterTolerance
            && g >= lowerG && g <= fill.G + brighterTolerance
            && r >= lowerR && r <= fill.R + brighterTolerance
            && (!whitePaper || Math.Min(b, Math.Min(g, r)) >= Math.Min(fill.B, Math.Min(fill.G, fill.R)) - 12
                || Math.Max(b, Math.Max(g, r)) - Math.Min(b, Math.Min(g, r)) <= 8);
        Rectangle FindPanelCut()
        {
            // ponytail: panel cuts need an opposing straight rule and paired endpoints at a clean paper gutter.
            int darkest = Math.Min(fill.B, Math.Min(fill.G, fill.R));
            if (darkest < 232 || Math.Max(fill.B, Math.Max(fill.G, fill.R)) - darkest > 8)
                return Rectangle.Empty;
            int middle = text.Top + text.Height / 2;
            int initialLeft = text.Left - 1, initialRight = text.Right;
            while (initialLeft > search.Left && !Dark(initialLeft, middle)) initialLeft--;
            while (initialRight < search.Right - 1 && !Dark(initialRight, middle)) initialRight++;
            if (initialLeft <= search.Left || initialRight >= search.Right - 1) return Rectangle.Empty;
            foreach (int direction in new[] { 1, -1 })
            {
                int ruleWidth = Math.Max(64, text.Width);
                int ruleLeft = text.Left + (text.Width - ruleWidth) / 2;
                bool panelRule = false;
                if (ruleLeft <= search.Left || ruleLeft + ruleWidth >= search.Right) continue;
                for (int y = direction > 0 ? text.Top - 2 : text.Bottom;
                     y > search.Top && y + 1 < search.Bottom; y -= direction)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    panelRule = true;
                    for (int x = ruleLeft; x < ruleLeft + ruleWidth && panelRule; x++)
                        panelRule = Dark(x, y) && Dark(x, y + 1);
                    if (panelRule) break;
                }
                if (!panelRule) continue;
                int left = initialLeft, right = initialRight;
                for (int y = middle + direction; y > search.Top && y < search.Bottom - 1; y += direction)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int nextLeft = Follow(left, y), nextRight = Follow(right, y);
                    if (nextLeft >= 0 && nextRight >= 0)
                    {
                        if (nextLeft >= text.Left || nextRight < text.Right) break;
                        left = nextLeft; right = nextRight;
                        continue;
                    }
                    if (nextLeft >= 0 || nextRight >= 0 || y >= text.Top && y < text.Bottom
                        || Math.Abs(y - middle) < Math.Max(12, text.Height / 2)) break;
                    bool paper = true;
                    for (int row = 0; row < 8 && paper; row++)
                    {
                        int sampleY = y + direction * row;
                        if (sampleY <= search.Top || sampleY >= search.Bottom - 1) { paper = false; break; }
                        for (int x = left; x <= right; x++)
                        {
                            int offset = (sampleY * width + x) * 4;
                            if (Math.Min(pixels[offset], Math.Min(pixels[offset + 1], pixels[offset + 2])) < 232
                                || Math.Abs(pixels[offset] - fill.B) > 24
                                || Math.Abs(pixels[offset + 1] - fill.G) > 24
                                || Math.Abs(pixels[offset + 2] - fill.R) > 24)
                            { paper = false; break; }
                        }
                    }
                    if (paper) return new Rectangle(left, y, right - left + 1, 1);
                    break;
                }
            }
            return Rectangle.Empty;

            int Follow(int x, int y)
            {
                for (int step = 0; step <= 3; step++)
                {
                    if (x - step > search.Left && Dark(x - step, y)) return x - step;
                    if (step > 0 && x + step < search.Right - 1 && Dark(x + step, y)) return x + step;
                }
                return -1;
            }
            bool Dark(int x, int y)
            {
                int offset = (y * width + x) * 4;
                return Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2])) < 128;
            }
        }
        void Outside(int index)
        {
            if (inside[index] || exterior[index]) return;
            exterior[index] = true;
            pending[tail++] = index;
        }
    }

    public static SourceCoverPlan? TryCreate(byte[] sourceBgra32, int width, int height, int stride,
        Rectangle textRegion, Rectangle permittedArea, CancellationToken cancellationToken = default, TextRegion? region = null)
    {
        Validate(sourceBgra32, width, height, stride);
        cancellationToken.ThrowIfCancellationRequested();
        if (!new Rectangle(0, 0, width, height).Contains(permittedArea) || !permittedArea.Contains(textRegion)
            || !IsWithinBudget(permittedArea)) return null;
        var sampled = TryCreateSampled(sourceBgra32, width, height, stride, textRegion, permittedArea, cancellationToken);
        return TryCreatePlainPaper(sourceBgra32, width, height, stride, textRegion, sampled, cancellationToken, region: region)
            ?? sampled
            ?? TryCreateOutlinedDark(sourceBgra32, width, height, stride, textRegion, permittedArea, cancellationToken);
    }

    // Lettering printed on open, uniform paper (no balloon) with furigana or dots beside the detected box.
    // Edge sampling fails there because the ruby sits in the sample strips; judge the paper from a wider ring instead.
    private static SourceCoverPlan? TryCreatePlainPaper(byte[] pixels, int width, int height, int stride,
        Rectangle text, SourceCoverPlan? sampled, CancellationToken token, bool localSupport = false, TextRegion? region = null)
    {
        int margin = Math.Max(16, Math.Min(text.Width, text.Height) / 4);
        var area = Rectangle.Intersect(Rectangle.Inflate(text, margin, margin), new Rectangle(0, 0, width, height));
        if (text.Width < 8 || text.Height < 8 || !area.Contains(text) || !IsWithinBudget(area)) return null;
        int Channel(int x, int y, int c) => pixels[y * stride + x * 4 + c];
        var ring = new List<(byte B, byte G, byte R)>();
        for (int y = area.Top; y < area.Bottom; y += 2)
            for (int x = area.Left; x < area.Right; x += 2)
                if (!text.Contains(x, y)) ring.Add(((byte)Channel(x, y, 0), (byte)Channel(x, y, 1), (byte)Channel(x, y, 2)));
        if (ring.Count < 64) return null;
        byte Median(Func<(byte B, byte G, byte R), byte> pick) { var values = ring.Select(pick).ToArray(); Array.Sort(values); return values[values.Length / 2]; }
        var paper = new Pixel(Median(p => p.B), Median(p => p.G), Median(p => p.R));
        if (Math.Min(paper.B, Math.Min(paper.G, paper.R)) < 200
            || Math.Max(paper.B, Math.Max(paper.G, paper.R)) - Math.Min(paper.B, Math.Min(paper.G, paper.R)) > 16) return null;
        int Distance(int x, int y) => Math.Max(Math.Abs(Channel(x, y, 0) - paper.B),
            Math.Max(Math.Abs(Channel(x, y, 1) - paper.G), Math.Abs(Channel(x, y, 2) - paper.R)));
        bool Labelled(ReadOnlySpan<int> stroke)
        {
            if (region?.StyleSupport is not { } mask || mask.ReadLabels() is not { } labels) return false;
            int named = 0;
            foreach (int index in stroke)
            {
                int x = index % area.Width + area.Left, y = index / area.Width + area.Top;
                if (mask.Bounds.Contains(x, y) && mask.LabelAt(labels, x - mask.Bounds.X, y - mask.Bounds.Y) == 1) named++;
            }
            return named * 2 > stroke.Length;
        }
        // Clean paper beside free lettering is its caption space, like a balloon interior; it is repainted in the same color.
        var ringArea = area;
        // Complete erasure must not enlarge an already qualified caption placement.
        var captionArea = sampled?.FootprintBounds ?? Rectangle.Intersect(Rectangle.Inflate(text, Math.Max(margin, text.Width / 2), margin), new Rectangle(0, 0, width, height));
        int annotationReach = margin + Math.Max(6, Math.Min(text.Width, text.Height) / 2) / 2;
        area = Rectangle.Intersect(Rectangle.Inflate(text, annotationReach + margin, annotationReach + margin), new Rectangle(0, 0, width, height));
        if (localSupport) area = captionArea;
        if (!IsWithinBudget(area)) area = ringArea;

        int length = checked(area.Width * area.Height);
        var ink = new bool[length];
        for (int y = area.Top; y < area.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = area.Left; x < area.Right; x++) ink[(y - area.Top) * area.Width + x - area.Left] = Distance(x, y) >= 40;
        }
        var seen = new bool[length];
        var queue = new int[length];
        int small = Math.Max(6, Math.Min(text.Width, text.Height) / 2), inkInText = 0, rubyComponents = 0;
        var protectedInk = new bool[length];
        var footprints = new List<Rectangle> { text };
        var combined = text;
        for (int start = 0; start < length; start++)
        {
            if (!ink[start] || seen[start]) continue;
            token.ThrowIfCancellationRequested();
            int head = 0, tail = 1, minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            queue[0] = start; seen[start] = true;
            bool edge = false, touchesText = false;
            while (head < tail)
            {
                int index = queue[head++], x = index % area.Width, y = index / area.Width;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                edge |= x == 0 || y == 0 || x == area.Width - 1 || y == area.Height - 1;
                touchesText |= text.Contains(x + area.Left, y + area.Top);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                        int next = ny * area.Width + nx;
                        if (!ink[next] || seen[next]) continue;
                        seen[next] = true; queue[tail++] = next;
                    }
            }
            var component = new Rectangle(area.Left + minX, area.Top + minY, maxX - minX + 1, maxY - minY + 1);
            // Ruby belongs to the column even when its inner edge overlaps the OCR box.
            bool ruby = !edge && tail >= 2 && (text.Height > text.Width
                    ? component.Width <= small : component.Height <= small)
                && (text.Height > text.Width
                    ? component.Top >= text.Top && component.Bottom <= text.Bottom
                        && component.Left >= text.Right - small / 2 && component.Right <= text.Right + annotationReach
                    : component.Left >= text.Left && component.Right <= text.Right
                        && component.Bottom <= text.Top + small / 2 && component.Top >= text.Top - annotationReach);
            // Ink from the lettering that runs out of the context is artwork crossing the text: keep the source.
            if (touchesText && edge) return null;
            // Glyphs barely overhang their detected box; a stroke reaching well past it is art drawn through the text.
            int overhang = Math.Max(6, Math.Min(text.Width, text.Height) / 12);
            if (touchesText && !ruby && !Rectangle.Inflate(text, overhang, overhang).Contains(component)) return null;
            // As in a balloon, a stroke the box cut off by a pixel or two is lettering when the region's mask has it.
            bool cutOff = !touchesText && !ruby && !edge && Rectangle.Inflate(text, 3, 3).IntersectsWith(component)
                && Rectangle.Inflate(text, overhang, overhang).Contains(component) && Labelled(queue.AsSpan(0, tail));
            if (!touchesText && !ruby && !cutOff)
            {
                // A bordering art field is not open paper, even when a narrow inner ring happens to be clear.
                if (!localSupport && edge && component.Width > small && component.Height > small)
                    return TryCreatePlainPaper(pixels, width, height, stride, text, sampled, token, localSupport: true, region: region);
                for (int i = 0; i < tail; i++) protectedInk[queue[i]] = true;
                continue;
            }
            if (ruby && !touchesText) rubyComponents++;
            footprints.Add(component);
            combined = Rectangle.Union(combined, component);
            if (touchesText) inkInText += tail;
        }
        if (inkInText < 16 || inkInText > text.Width * text.Height * .55) return null;
        // Furigana is a few marks beside the columns; a dense field of small marks is screentone, not paper.
        long ringPixels = (long)ringArea.Width * ringArea.Height - (long)text.Width * text.Height;
        if (rubyComponents > Math.Max(8, ringPixels / 400)) return null;
        // Validate original paper beyond all owned ink, never the ruby-contaminated OCR edges.
        var sample = Rectangle.Intersect(Rectangle.Inflate(combined, margin, margin), new Rectangle(0, 0, width, height));
        if (!IsWithinBudget(sample)) return null;
        var fringe = Rectangle.Inflate(combined, 3, 3);
        ring.Clear();
        for (int y = sample.Top; y < sample.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = sample.Left; x < sample.Right; x++)
                if (!fringe.Contains(x, y)) ring.Add(((byte)Channel(x, y, 0), (byte)Channel(x, y, 1), (byte)Channel(x, y, 2)));
        }
        if (ring.Count < 64) return null;
        paper = new Pixel(Median(p => p.B), Median(p => p.G), Median(p => p.R));
        if (ring.Count(p => Math.Max(Math.Abs(p.B - paper.B), Math.Max(Math.Abs(p.G - paper.G), Math.Abs(p.R - paper.R))) <= 8)
            < ring.Count * .90) return null;
        var lettering = new bool[length];
        // Confirmed lettering bounds include pale counters and fringes that have no dark seed.
        foreach (var footprint in footprints)
        {
            var paint = Rectangle.Intersect(Rectangle.Inflate(footprint, 2, 2), area);
            for (int y = paint.Top; y < paint.Bottom; y++)
                for (int x = paint.Left; x < paint.Right; x++)
                {
                    int index = (y - area.Top) * area.Width + x - area.Left;
                    lettering[index] = !protectedInk[index];
                }
        }
        // Faint fringe can be disconnected by paper pixels; require the whole component inside lettering support.
        var deviations = ring.Select(p => Math.Max(Math.Abs(p.B - paper.B), Math.Max(Math.Abs(p.G - paper.G), Math.Abs(p.R - paper.R)))).Order().ToArray();
        int noise = deviations.Last(value => value <= 8);
        int reach = Math.Clamp(Math.Min(text.Width, text.Height) / 2, 6, 32);
        var support = new bool[length];
        foreach (var footprint in footprints)
        {
            var bounds = Rectangle.Intersect(Rectangle.Inflate(footprint, reach, reach), area);
            for (int y = bounds.Top; y < bounds.Bottom; y++)
                for (int x = bounds.Left; x < bounds.Right; x++) support[(y - area.Top) * area.Width + x - area.Left] = true;
        }
        var ownedLettering = (bool[])lettering.Clone();
        Array.Clear(seen);
        for (int start = 0; start < length; start++)
        {
            if (seen[start] || Distance(start % area.Width + area.Left, start / area.Width + area.Top) <= noise) continue;
            int head = 0, tail = 1;
            queue[0] = start; seen[start] = true;
            bool owned = false, bounded = true, edge = false;
            int minX = area.Width, minY = area.Height, maxX = -1, maxY = -1;
            while (head < tail)
            {
                int index = queue[head++], x = index % area.Width, y = index / area.Width;
                minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                owned |= ownedLettering[index];
                edge |= x == 0 || y == 0 || x == area.Width - 1 || y == area.Height - 1;
                bounded &= !protectedInk[index] && support[index] && x > 0 && y > 0 && x < area.Width - 1 && y < area.Height - 1;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                    int next = ny * area.Width + nx;
                    if (seen[next] || Distance(nx + area.Left, ny + area.Top) <= noise) continue;
                    seen[next] = true; queue[tail++] = next;
                }
            }
            token.ThrowIfCancellationRequested();
            if (edge)
            {
                if (owned) return null;
                for (int i = 0; i < tail; i++)
                { protectedInk[queue[i]] = true; lettering[queue[i]] = false; }
                continue;
            }
            if (bounded)
                for (int y = Math.Max(0, minY - 2); y <= Math.Min(area.Height - 1, maxY + 2); y++)
                    for (int x = Math.Max(0, minX - 2); x <= Math.Min(area.Width - 1, maxX + 2); x++)
                    {
                        int index = y * area.Width + x;
                        if (support[index] && !protectedInk[index]) lettering[index] = true;
                    }
        }
        // Keep existing placement when the sampled plan already covers every pixel this treatment would clean.
        if (sampled is not null && !Enumerable.Range(0, length).Any(i => lettering[i]
            && Distance(i % area.Width + area.Left, i / area.Width + area.Top) > 0
            && !sampled.Covers(i % area.Width + area.Left, i / area.Width + area.Top))) return sampled;
        var expanded = (bool[])lettering.Clone();
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
                if (captionArea.Contains(x, y) && Distance(x, y) < 24) expanded[(y - area.Top) * area.Width + x - area.Left] = true;
        int covered = 0, fx0 = area.Width, fy0 = area.Height, fx1 = -1, fy1 = -1;
        var rebuilt = new byte[checked(length * 4)];
        for (int i = 0; i < length; i++)
        {
            // Only lettering is repainted; surrounding paper keeps its own pixels so faint tone shows no patch edge.
            int x0 = i % area.Width + area.Left, y0 = i / area.Width + area.Top;
            rebuilt[i * 4] = lettering[i] ? paper.B : (byte)Channel(x0, y0, 0);
            rebuilt[i * 4 + 1] = lettering[i] ? paper.G : (byte)Channel(x0, y0, 1);
            rebuilt[i * 4 + 2] = lettering[i] ? paper.R : (byte)Channel(x0, y0, 2);
            rebuilt[i * 4 + 3] = 255;
            if (!expanded[i]) continue;
            covered++;
            int x = i % area.Width, y = i / area.Width;
            fx0 = Math.Min(fx0, x); fy0 = Math.Min(fy0, y); fx1 = Math.Max(fx1, x); fy1 = Math.Max(fy1, y);
        }
        return new SourceCoverPlan(SourceCoverClass.Plain, new Rectangle(0, 0, width, height), area,
            Rectangle.FromLTRB(area.Left + fx0, area.Top + fy0, area.Left + fx1 + 1, area.Top + fy1 + 1), expanded, rebuilt, covered)
            { WhitePaper = sampled?.IsPlainWhite(token) ?? Math.Min(paper.B, Math.Min(paper.G, paper.R)) >= 240 };
    }

    private static SourceCoverPlan? TryCreateOutlinedDark(byte[] pixels, int width, int height, int stride,
        Rectangle text, Rectangle area, CancellationToken token)
    {
        // ponytail: neutral dark linear backgrounds and isolated bright glyphs only; richer textures retain the margin.
        if (text.Width < 30 || text.Height < 40 || !new Rectangle(0, 0, width, height).Contains(area)
            || !area.Contains(text) || (long)area.Width * area.Height > 250_000
            || text.Left - area.Left < 2 || area.Right - text.Right < 2) return null;
        int sampleWidth = Math.Min(6, Math.Min(text.Left - area.Left, area.Right - text.Right));
        var left = new double[text.Height];
        var right = new double[text.Height];
        double n = 0, sy = 0, syy = 0, sv = 0, syv = 0;
        for (int row = 0; row < text.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            left[row] = Sample(text.Left - sampleWidth, text.Top + row);
            right[row] = Sample(text.Right, text.Top + row);
            if (left[row] > 96 || Math.Abs(left[row] - right[row]) >= 20) continue;
            double value = (left[row] + right[row]) / 2;
            n++; sy += row; syy += row * row; sv += value; syv += row * value;
        }
        if (n < text.Height * .75) return null;
        double slope = (n * syv - sy * sv) / (n * syy - sy * sy);
        double intercept = (sv - slope * sy) / n;
        for (int row = 0; row < text.Height; row++)
        {
            double expected = intercept + slope * row;
            if (expected < 0 || expected > 96 || Math.Abs(left[row] - expected) > 20
                || Math.Abs(left[row] - right[row]) < 20 && Math.Abs(right[row] - expected) > 20) return null;
        }
        int length = checked(area.Width * area.Height);
        var bright = new bool[length];
        var seen = new bool[length];
        var protectedArt = new bool[length];
        var lettering = new bool[length];
        var queue = new int[length];
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            {
                int at = (y + area.Top) * stride + (x + area.Left) * 4;
                bright[y * area.Width + x] = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) > 160;
            }
        int glyphs = 0, ink = 0;
        for (int start = 0; start < length; start++)
        {
            token.ThrowIfCancellationRequested();
            if (!bright[start] || seen[start]) continue;
            int head = 0, tail = 1, minX = area.Width, maxX = 0, minY = area.Height, maxY = 0;
            bool edge = false;
            queue[0] = start; seen[start] = true;
            while (head < tail)
            {
                int index = queue[head++], x = index % area.Width, y = index / area.Width;
                if ((head & 1023) == 0) token.ThrowIfCancellationRequested();
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                edge |= x == 0 || y == 0 || x == area.Width - 1 || y == area.Height - 1;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= area.Width || ny >= area.Height) continue;
                        int next = ny * area.Width + nx;
                        if (!bright[next] || seen[next]) continue;
                        seen[next] = true; queue[tail++] = next;
                    }
            }
            if (!edge && tail >= 2)
            {
                if (maxX - minX > text.Width * .75 || maxY - minY > text.Height * .4) return null;
                glyphs++; ink += tail;
            }
            for (int i = 0; i < tail; i++) Expand(edge ? protectedArt : lettering, queue[i], edge ? 6 : 10);
        }
        if (glyphs < 6 || ink < text.Width * text.Height * .025 || ink > text.Width * text.Height * .4) return null;
        var mask = new bool[length];
        var rebuilt = new byte[length * 4];
        int covered = 0;
        for (int y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            double expected = intercept + slope * (y + area.Top - text.Top);
            if (expected < 0 || expected > 96) return null;
            for (int x = 0; x < area.Width; x++)
            {
                int index = y * area.Width + x, at = (y + area.Top) * stride + (x + area.Left) * 4;
                if (protectedArt[index]) continue;
                // Allow pale background variation; unexplained dark strokes still reject the cover.
                if (!lettering[index] && (Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) < expected - 20
                    || Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) > expected + 40)) return null;
                mask[index] = true; covered++;
                rebuilt[index * 4] = rebuilt[index * 4 + 1] = rebuilt[index * 4 + 2] = (byte)Math.Round(expected);
                rebuilt[index * 4 + 3] = 255;
            }
        }
        return new SourceCoverPlan(SourceCoverClass.Gradient, new Rectangle(0, 0, width, height),
            area, area, mask, rebuilt, covered);

        double Sample(int x, int y)
        {
            Span<byte> values = stackalloc byte[sampleWidth];
            for (int i = 0; i < sampleWidth; i++)
            {
                int at = y * stride + (x + i) * 4;
                values[i] = (byte)((pixels[at] + pixels[at + 1] + pixels[at + 2]) / 3);
            }
            values.Sort(); return (values[(sampleWidth - 1) / 2] + values[sampleWidth / 2]) / 2.0;
        }
        void Expand(bool[] target, int index, int radius)
        {
            int x = index % area.Width, y = index / area.Width;
            for (int ny = Math.Max(0, y - radius); ny <= Math.Min(area.Height - 1, y + radius); ny++)
                for (int nx = Math.Max(0, x - radius); nx <= Math.Min(area.Width - 1, x + radius); nx++)
                    target[ny * area.Width + nx] = true;
        }
    }

    private static SourceCoverPlan? TryCreateSampled(byte[] sourceBgra32, int width, int height, int stride,
        Rectangle textRegion, Rectangle permittedArea, CancellationToken cancellationToken)
    {
        Validate(sourceBgra32, width, height, stride);
        cancellationToken.ThrowIfCancellationRequested();
        var image = new Rectangle(0, 0, width, height);
        if (textRegion.Width < 3 || textRegion.Height < 3 || !image.Contains(permittedArea)
            || !permittedArea.Contains(textRegion)) return null;
        // ponytail: one million pixels bounds UI-thread reconstruction; tile only if oversized text regions become supported.
        if (!IsWithinBudget(permittedArea)) return null;
        int sampleWidth = Math.Min(6, Math.Min(textRegion.Left - permittedArea.Left,
            permittedArea.Right - textRegion.Right));
        if (sampleWidth < 2) return null;
        var left = new Pixel[textRegion.Height];
        var right = new Pixel[textRegion.Height];
        long sampleError = 0;
        int sampleCount = 0, sampleInset = 0;
        for (int attempt = 0; attempt < sampleWidth - 1; attempt++)
        {
            sampleInset = attempt;
            sampleError = 0; sampleCount = 0;
            for (int row = 0; row < textRegion.Height; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int y = textRegion.Top + row;
                left[row] = Median(textRegion.Left - sampleWidth, textRegion.Left - sampleInset, y);
                right[row] = Median(textRegion.Right + sampleInset, textRegion.Right + sampleWidth, y);
                AccumulateError(textRegion.Left - sampleWidth, textRegion.Left - sampleInset, y, left[row]);
                AccumulateError(textRegion.Right + sampleInset, textRegion.Right + sampleWidth, y, right[row]);
            }
            if (sampleCount == 0 || sampleError / (double)(sampleCount * 3) > 20) return null;
            if (IsSmoothLinear(left) && IsSmoothLinear(right)) break;
            // Retry past adjacent lettering within the same band; keep qualified paper and at least two samples.
            if (sampleWidth - sampleInset == 2) return null;
        }

        long horizontalChange = 0;
        for (int row = 0; row < textRegion.Height; row++)
            horizontalChange += Difference(left[row], right[row]);
        int verticalChange = Difference(left[0], left[^1]) + Difference(right[0], right[^1]);
        var classification = horizontalChange / (double)(textRegion.Height * 3) <= 18
            && verticalChange / 6.0 <= 8
            ? SourceCoverClass.Plain : SourceCoverClass.Gradient;

        var mask = new bool[permittedArea.Width * permittedArea.Height];
        var reconstruction = new byte[checked(permittedArea.Width * permittedArea.Height * 4)];
        int candidates = 0;
        for (int y = permittedArea.Top; y < permittedArea.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sampleRow = Math.Clamp(y - textRegion.Top, 0, textRegion.Height - 1);
            for (int x = permittedArea.Left; x < permittedArea.Right; x++)
            {
                double t = (x - (textRegion.Left - (sampleWidth + sampleInset) / 2.0))
                    / (textRegion.Width + sampleWidth + sampleInset);
                var expected = Pixel.Lerp(left[sampleRow], right[sampleRow], Math.Clamp(t, 0, 1));
                int local = (y - permittedArea.Top) * permittedArea.Width + x - permittedArea.Left;
                int rebuilt = local * 4;
                reconstruction[rebuilt] = expected.B;
                reconstruction[rebuilt + 1] = expected.G;
                reconstruction[rebuilt + 2] = expected.R;
                reconstruction[rebuilt + 3] = 255;
                if (!textRegion.Contains(x, y)) continue;
                int source = y * stride + x * 4;
                if (Math.Max(Math.Abs(sourceBgra32[source] - expected.B), Math.Max(
                    Math.Abs(sourceBgra32[source + 1] - expected.G),
                    Math.Abs(sourceBgra32[source + 2] - expected.R))) < 40) continue;
                mask[local] = true;
                candidates++;
            }
        }
        if (candidates < 4 || candidates > textRegion.Width * textRegion.Height * 0.55) return null;
        if (HasLargeNonTextComponent(mask, permittedArea, textRegion, candidates, cancellationToken)) return null;

        var expanded = (bool[])mask.Clone();
        for (int y = textRegion.Top; y < textRegion.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = textRegion.Left; x < textRegion.Right; x++)
            {
                int local = (y - permittedArea.Top) * permittedArea.Width + x - permittedArea.Left;
                if (!mask[local]) continue;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int px = x + dx, py = y + dy;
                        if (textRegion.Contains(px, py))
                            expanded[(py - permittedArea.Top) * permittedArea.Width + px - permittedArea.Left] = true;
                    }
            }
        }
        mask = expanded;
        // Use independently qualified paper for owned ink; fringe-contaminated flank strips are not paper evidence.
        // Even a shallow coherent ramp must retain its sampled reconstruction.
        bool IsRamp(Pixel[] values) => Difference(values[0], values[^1]) > 0
            && Enumerable.Range(1, values.Length - 1).All(i => Difference(values[i - 1], values[i])
                + Difference(values[i], values[^1]) == Difference(values[i - 1], values[^1]));
        bool sampledRamp = IsRamp(left) || IsRamp(right)
            || Enumerable.Range(0, textRegion.Height).All(row => Difference(left[row], right[row]) > 0);
        if (classification == SourceCoverClass.Plain && !sampledRamp && stride == width * 4
            && LetteringEraser.Erase(sourceBgra32, width, height, textRegion, cancellationToken, requireFlat: true)
                is { BackgroundRows: null } paper)
        {
            var original = new byte[reconstruction.Length];
            for (int y = permittedArea.Top; y < permittedArea.Bottom; y++)
                sourceBgra32.AsSpan(y * stride + permittedArea.Left * 4, permittedArea.Width * 4)
                    .CopyTo(original.AsSpan((y - permittedArea.Top) * permittedArea.Width * 4));
            reconstruction = LetteringEraser.RepairResidue(sourceBgra32, width, textRegion, permittedArea,
                original, paper, false, Array.Empty<Rectangle>(), cancellationToken, includeOuterHalo: true,
                ownedLettering: mask);
            for (int i = 0; i < mask.Length; i++)
                mask[i] |= !original.AsSpan(i * 4, 3).SequenceEqual(reconstruction.AsSpan(i * 4, 3));
        }
        int covered = 0, minX = textRegion.Right, minY = textRegion.Bottom, maxX = textRegion.Left, maxY = textRegion.Top;
        for (int y = permittedArea.Top; y < permittedArea.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = permittedArea.Left; x < permittedArea.Right; x++)
                if (mask[(y - permittedArea.Top) * permittedArea.Width + x - permittedArea.Left])
                {
                    covered++; minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
        }
        if (covered == 0) return null;
        return new SourceCoverPlan(classification, image, permittedArea,
            Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1), mask, reconstruction, covered);

        Pixel Median(int startX, int endX, int y)
        {
            int count = endX - startX;
            Span<byte> b = stackalloc byte[count], g = stackalloc byte[count], r = stackalloc byte[count];
            for (int x = startX; x < endX; x++)
            {
                int offset = y * stride + x * 4;
                b[x - startX] = sourceBgra32[offset];
                g[x - startX] = sourceBgra32[offset + 1];
                r[x - startX] = sourceBgra32[offset + 2];
            }
            b.Sort(); g.Sort(); r.Sort();
            int lower = (count - 1) / 2, upper = count / 2;
            return new Pixel((byte)((b[lower] + b[upper]) / 2),
                (byte)((g[lower] + g[upper]) / 2), (byte)((r[lower] + r[upper]) / 2));
        }
        void AccumulateError(int startX, int endX, int y, Pixel average)
        {
            for (int x = startX; x < endX; x++)
            {
                int offset = y * stride + x * 4;
                sampleError += Math.Abs(sourceBgra32[offset] - average.B)
                    + Math.Abs(sourceBgra32[offset + 1] - average.G)
                    + Math.Abs(sourceBgra32[offset + 2] - average.R);
                sampleCount++;
            }
        }
    }

    internal static void Validate(byte[] pixels, int width, int height, int stride)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0 || stride < checked(width * 4)
            || pixels.Length < checked(stride * height))
            throw new ArgumentException("Expected a complete BGRA32 image.", nameof(pixels));
    }

    private static int Difference(Pixel first, Pixel second) => Math.Abs(first.B - second.B)
        + Math.Abs(first.G - second.G) + Math.Abs(first.R - second.R);

    private static bool IsSmoothLinear(Pixel[] samples)
    {
        for (int row = 1; row < samples.Length - 1; row++)
            if (Difference(samples[row], Pixel.Lerp(samples[0], samples[^1], row / (double)(samples.Length - 1))) > 60)
                return false;
        return true;
    }

    private static bool HasLargeNonTextComponent(bool[] mask, Rectangle permittedArea,
        Rectangle textRegion, int candidateCount, CancellationToken cancellationToken, Rectangle? letteringArea = null,
        IReadOnlyList<Rectangle>? letteringAreas = null, Action<Rectangle, int, int>? inspectComponent = null)
    {
        var seen = new bool[mask.Length];
        var pending = new int[candidateCount];
        int minimumPixels = Math.Max(8, textRegion.Width * textRegion.Height / 5);
        int minimumWidth = Math.Max(4, (textRegion.Width + 2) / 3);
        int minimumHeight = Math.Max(4, (textRegion.Height + 2) / 3);
        int compactOutsideLettering = 0;
        for (int y = textRegion.Top; y < textRegion.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = textRegion.Left; x < textRegion.Right; x++)
            {
                int start = (y - permittedArea.Top) * permittedArea.Width + x - permittedArea.Left;
                if (!mask[start] || seen[start]) continue;
                int top = 0, count = 0, minX = x, maxX = x, minY = y, maxY = y;
                int owner = -1;
                seen[start] = true;
                pending[top++] = start;
                while (top > 0)
                {
                    if ((count & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int current = pending[--top];
                    int currentY = current / permittedArea.Width + permittedArea.Top;
                    int currentX = current % permittedArea.Width + permittedArea.Left;
                    if (inspectComponent is not null && owner < 0)
                    {
                        if ((letteringAreas is null || letteringAreas.Count == 0)
                            && letteringArea?.Contains(currentX, currentY) == true) owner = 0;
                        if (letteringAreas is not null)
                            for (int i = 0; i < letteringAreas.Count; i++)
                                if (letteringAreas[i].Contains(currentX, currentY)) { owner = i; break; }
                    }
                    count++;
                    minX = Math.Min(minX, currentX); maxX = Math.Max(maxX, currentX);
                    minY = Math.Min(minY, currentY); maxY = Math.Max(maxY, currentY);
                    // ponytail: coarse component gate; use glyph segmentation if connected display lettering is needed.
                    if (count >= minimumPixels && maxX - minX + 1 >= minimumWidth
                        && maxY - minY + 1 >= minimumHeight) return true;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nextX = currentX + dx, nextY = currentY + dy;
                            if ((dx == 0 && dy == 0) || !textRegion.Contains(nextX, nextY)) continue;
                            int next = (nextY - permittedArea.Top) * permittedArea.Width + nextX - permittedArea.Left;
                            if (!mask[next] || seen[next]) continue;
                            seen[next] = true;
                            pending[top++] = next;
                        }
                }
                int componentWidth = maxX - minX + 1, componentHeight = maxY - minY + 1;
                if (owner >= 0)
                {
                    var ownerArea = letteringAreas is { Count: > 0 } ? letteringAreas[owner] : letteringArea!.Value;
                    int reach = Math.Min(ownerArea.Width, ownerArea.Height);
                    if (!Rectangle.Inflate(ownerArea, reach, reach).Contains(
                        new Rectangle(minX, minY, componentWidth, componentHeight))) owner = -1;
                }
                inspectComponent?.Invoke(new Rectangle(minX, minY, componentWidth, componentHeight), count, owner);
                // ponytail: large disconnected strokes outside the source can be artwork; large neighboring lettering needs segmentation.
                if (letteringArea is { } lettering && componentWidth >= lettering.Width / 2d
                    && componentHeight > lettering.Height / 2d
                    && (!lettering.IntersectsWith(new Rectangle(minX, minY, componentWidth, componentHeight))
                        || count >= candidateCount / 5 && componentHeight > lettering.Width)) return true;
                // ponytail: near-span strokes are treated as chart connectors; use glyph segmentation to recover display text.
                if ((componentWidth >= Math.Max(8, textRegion.Width * 3 / 4) && componentHeight <= 2)
                    || (componentHeight >= Math.Max(8, textRegion.Height * 3 / 4) && componentWidth <= 2)) return true;
                // ponytail: near-solid compact components are treated as artwork; glyph segmentation is needed to distinguish them fully.
                // Keep tiny punctuation inside detected lettering; this size heuristic does not classify general artwork.
                bool smallPunctuation = letteringArea is { } source
                    && source.Contains(new Rectangle(minX, minY, componentWidth, componentHeight))
                    && Math.Max(componentWidth, componentHeight) * 6 <= Math.Min(source.Width, source.Height);
                bool compact = count >= 12 && componentWidth >= 4 && componentHeight >= 4
                    && componentWidth >= componentHeight * 0.65 && componentHeight >= componentWidth * 0.65;
                if (compact && count >= componentWidth * componentHeight * 0.95 && !smallPunctuation) return true;
                // ponytail: four compact islands outside lettering qualify as texture; glyph segmentation is needed for missed decorative marks.
                if (compact && letteringArea is { } detected && count >= componentWidth * componentHeight * 0.65)
                {
                    var component = new Rectangle(minX, minY, componentWidth, componentHeight);
                    bool isLettering = detected.IntersectsWith(component);
                    if (!isLettering && letteringAreas is not null)
                        foreach (var area in letteringAreas)
                            if (area.IntersectsWith(component)) { isLettering = true; break; }
                    if (!isLettering && ++compactOutsideLettering >= 4) return true;
                }
            }
        }
        return false;
    }

    private readonly record struct Pixel(byte B, byte G, byte R)
    {
        public static Pixel Lerp(Pixel first, Pixel second, double amount) => new(
            (byte)Math.Round(first.B * (1 - amount) + second.B * amount),
            (byte)Math.Round(first.G * (1 - amount) + second.G * amount),
            (byte)Math.Round(first.R * (1 - amount) + second.R * amount));
    }
}
