using System;
using System.Collections.Generic;
using System.Threading;
using System.Drawing;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace Tsuzuki.Local;

// Pixel measurements for caption placement and qualification of drawn frames.
// All rectangles are capture-local; pixels are Bgra32 with stride width * 4.
internal static class ReadablePlacement
{
    static int Luma(byte[] pixels, int at) => (pixels[at + 2] * 299 + pixels[at + 1] * 587 + pixels[at] * 114) / 1000;

    // Fraction of sampled pixels in area (minus exclude) that carry drawing: a strong local gradient or solid ink.
    // Paper, page margins and soft gradients score near zero; line art, tone and faces score high.
    internal static double Detail(byte[] pixels, int width, int height, Rectangle area, Rectangle exclude)
    {
        area.Intersect(new Rectangle(0, 0, width - 3, height - 3));
        int samples = 0, detailed = 0;
        for (int y = area.Top; y < area.Bottom; y += 3)
            for (int x = area.Left; x < area.Right; x += 3)
            {
                if (exclude.Contains(x, y)) continue;
                int at = (y * width + x) * 4, value = Luma(pixels, at);
                int gradient = Math.Abs(value - Luma(pixels, at + 12)) + Math.Abs(value - Luma(pixels, at + width * 12));
                samples++;
                if (gradient > 24 || value < 90) detailed++;
            }
        return samples == 0 ? 0 : (double)detailed / samples;
    }

    // Columns that hold one flat, non-paper color through nearly the whole capture are viewer chrome around the page (a
    // browser background), not page area; captions never grow into them. A toolbar or bookmark strip crossing the top
    // must not hide the margin, so 90% of the column suffices. Sampled every 4 columns and 8 rows.
    internal static bool[] OffPageColumns(byte[] pixels, int width, int height)
        => OffPageColumns(pixels, width, height, new Rectangle(0, 0, width, height));

    internal static bool[] OffPageColumns(byte[] pixels, int width, int height, Rectangle sample)
    {
        var result = new bool[(width + 3) / 4];
        sample.Intersect(new Rectangle(0, 0, width, height));
        if (sample.Width <= 0 || sample.Height <= 0) return result;
        var values = new int[(sample.Height + 7) / 8];
        for (int x = (sample.Left + 3) / 4 * 4; x < sample.Right; x += 4)
        {
            int count = 0;
            for (int y = sample.Top; y < sample.Bottom; y += 8) values[count++] = Luma(pixels, (y * width + x) * 4);
            Array.Sort(values, 0, count);
            int median = values[count / 2], near = 0;
            for (int i = 0; i < count; i++) if (Math.Abs(values[i] - median) <= 6) near++;
            result[x / 4] = near >= count * 0.9 && median < 236;
        }
        return result;
    }

    internal static bool CoversOffPage(bool[] offPage, Rectangle area)
    {
        for (int x = Math.Max(0, area.Left); x < area.Right && x / 4 < offPage.Length; x += 4)
            if (offPage[x / 4]) return true;
        return false;
    }

    internal static bool GrowsOffPage(bool[] offPage, Rectangle source, Rectangle caption)
    {
        int sourceFirst = Math.Max(0, source.Left) / 4;
        int sourceEnd = Math.Min(offPage.Length, (Math.Max(0, source.Right) + 3) / 4);
        bool onPage = false;
        for (int x = sourceFirst; x < sourceEnd; x++) onPage |= !offPage[x];
        if (!onPage) return false;
        int captionFirst = Math.Max(0, caption.Left) / 4;
        int captionEnd = Math.Min(offPage.Length, (Math.Max(0, caption.Right) + 3) / 4);
        for (int x = captionFirst; x < captionEnd; x++)
            if ((x < sourceFirst || x >= sourceEnd) && offPage[x]) return true;
        return false;
    }

    internal static Rectangle PageArea(byte[] pixels, int width, int height, Rectangle source)
    {
        // A gutter has ruled edges on both sides; a panel's white interior margin has only one.
        int top = Math.Max(0, source.Top - 32), bottom = Math.Min(height, source.Bottom + 32);
        int left = 0, right = width, start = -1;
        for (int x = 0; x < width + 4; x += 4)
        {
            bool blank = x < width;
            for (int y = top; blank && y < bottom; y += 2)
            {
                int at = (y * width + x) * 4;
                blank = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) >= 248;
            }
            if (blank) { if (start < 0) start = x; continue; }
            if (start >= 0 && x - start >= 12 && Rule(start - 8, start) && Rule(x, x + 8))
            {
                if (x <= source.Left) left = x;
                if (start >= source.Right) right = Math.Min(right, start);
            }
            start = -1;
        }
        return Rectangle.FromLTRB(left, 0, right, height);

        bool Rule(int from, int to)
        {
            for (int x = Math.Max(0, from); x < Math.Min(width, to); x++)
            {
                int dark = 0, samples = 0;
                for (int y = top; y < bottom; y += 2)
                { samples++; if (Luma(pixels, (y * width + x) * 4) < 128) dark++; }
                if (samples >= 40 && dark >= samples * .95) return true;
            }
            return false;
        }
    }

    // A rectangular caption frame: every side of the interior is bordered by a rule darker than the paper. Returns the
    // rule's thickness, color and outer edge, or null for an open area or a rounded balloon (whose corners are not
    // inked). The interior may already include the rule (cover bounds often do), so each side is searched from 5 px
    // inside to 8 px outside; a thin anti-aliased rule at display scale can be mid gray.
    internal static (int Thickness, Color Color, Rectangle Outer)? RectangleFrame(byte[] pixels, int width, int height, Rectangle interior, int reach = 8)
    {
        if (interior.Left < 10 || interior.Top < 10 || interior.Right > width - 10 || interior.Bottom > height - 10
            || interior.Width < 12 || interior.Height < 12) return null;
        int thickness = 0;
        long r = 0, g = 0, b = 0, inked = 0;
        var outer = new int[4];
        int side = 0;
        foreach (var (dx, dy, horizontal) in new[] { (0, -1, true), (0, 1, true), (-1, 0, false), (1, 0, false) })
        {
            int length = horizontal ? interior.Width : interior.Height, samples = 0;
            var runs = new List<(int Edge, int Thickness, long R, long G, long B)>();
            for (int step = length / 10; step < length - length / 10; step += Math.Max(1, length / 40))
            {
                int x = horizontal ? interior.Left + step : dx < 0 ? interior.Left - 1 : interior.Right;
                int y = horizontal ? dy < 0 ? interior.Top - 1 : interior.Bottom : interior.Top + step;
                int run = 0, last = 0;
                long red = 0, green = 0, blue = 0;
                for (int offset = -5; offset < reach; offset++)
                {
                    int px = x + dx * offset, py = y + dy * offset;
                    if (px < 0 || py < 0 || px >= width || py >= height) break;
                    int at = (py * width + px) * 4;
                    if (Luma(pixels, at) < 200)
                    {
                        run++; last = offset;
                        red += pixels[at + 2]; green += pixels[at + 1]; blue += pixels[at];
                    }
                    else if (run > 0) break;
                }
                samples++;
                if (run is > 0 and <= 6) runs.Add((last, run, red, green, blue));
            }
            if (samples == 0 || runs.Count < samples * 0.85) return null;
            runs.Sort((a, b) => a.Edge.CompareTo(b.Edge));
            int edge = runs[runs.Count / 2].Edge;
            // Glyph runs inside the frame do not end on its outer edge and must not thicken or colour its rule.
            foreach (var run in runs)
                if (run.Edge == edge)
                {
                    thickness = Math.Max(thickness, run.Thickness);
                    r += run.R; g += run.G; b += run.B; inked += run.Thickness;
                }
            outer[side++] = edge;
        }
        var bounds = Rectangle.FromLTRB(interior.Left - 1 - outer[2], interior.Top - 1 - outer[0],
            interior.Right + outer[3] + 1, interior.Bottom + outer[1] + 1);
        return inked == 0 ? null : (Math.Clamp(thickness, 1, 6),
            Color.FromRgb((byte)(r / inked), (byte)(g / inked), (byte)(b / inked)), bounds);
    }

    internal static bool IsGenuineFrame(byte[] pixels, int width, int height,
        (int Thickness, Color Color, Rectangle Outer) rule, Rectangle lettering, IReadOnlyList<Rectangle> others,
        Rectangle? letteringFootprint = null)
    {
        var outer = rule.Outer;
        int thickness = rule.Thickness;
        var interior = Rectangle.Inflate(outer, -thickness, -thickness);
        if (!new Rectangle(0, 0, width, height).Contains(outer) || thickness <= 0
            || interior.Width <= 0 || interior.Height <= 0 || !interior.Contains(lettering)) return false;
        foreach (var other in others) if (interior.IntersectsWith(other)) return false;
        bool Coherent(Rectangle area)
        {
            int matches = 0;
            for (int y = area.Top; y < area.Bottom; y++)
                for (int x = area.Left; x < area.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    if (Math.Abs(pixels[at] - rule.Color.B) <= 40 && Math.Abs(pixels[at + 1] - rule.Color.G) <= 40
                        && Math.Abs(pixels[at + 2] - rule.Color.R) <= 40) matches++;
                }
            return matches >= (long)area.Width * area.Height * .85;
        }
        foreach (int x in new[] { outer.Left, outer.Right - thickness })
            foreach (int y in new[] { outer.Top, outer.Bottom - thickness })
                if (!Coherent(new Rectangle(x, y, thickness, thickness))) return false;
        foreach (var side in new[] {
                     new Rectangle(outer.Left, outer.Top, outer.Width, thickness),
                     new Rectangle(outer.Left, outer.Bottom - thickness, outer.Width, thickness),
                     new Rectangle(outer.Left, outer.Top, thickness, outer.Height),
                     new Rectangle(outer.Right - thickness, outer.Top, thickness, outer.Height) })
            if (!Coherent(side)) return false;
        // The existing cover footprint includes source strokes just beyond the OCR box.
        return Detail(pixels, width, height, Rectangle.Inflate(interior, -3, -3), letteringFootprint ?? lettering) <= .08;
    }

    // Lettering set on even pale paper inside drawn lines: a speech balloon (also one whose contour flood failed at a
    // tail gap or cloud edge), or prose on an open page. Nearly every direction outward crosses at least 4 px of that
    // paper, and most end at a sharp edge (an outline, anti-aliased gray at display scale) within reach. A title over
    // art has no paper margin; a soft gradient sky has no sharp edge. Such lettering is erased to paper and its Thai
    // set plain in place: a white plate on white paper only hides the balloon's shape. interior spans the paper the
    // four straight rays crossed: the room the Thai may take.
    internal static bool OnPaper(byte[] pixels, int width, int height, Rectangle lettering, out int paper, out Rectangle interior)
    {
        paper = 0;
        interior = lettering;
        if (lettering.Left < 6 || lettering.Top < 6 || lettering.Right > width - 6 || lettering.Bottom > height - 6) return false;
        int cx = lettering.Left + lettering.Width / 2, cy = lettering.Top + lettering.Height / 2;
        var sides = new[] { Luma(pixels, (cy * width + lettering.Left - 3) * 4), Luma(pixels, (cy * width + lettering.Right + 2) * 4),
            Luma(pixels, ((lettering.Top - 3) * width + cx) * 4), Luma(pixels, ((lettering.Bottom + 2) * width + cx) * 4) };
        paper = Math.Max(Math.Max(sides[0], sides[1]), Math.Max(sides[2], sides[3]));
        if (paper < 200 || Math.Min(Math.Min(sides[0], sides[1]), Math.Min(sides[2], sides[3])) < paper - 30) return false;
        int reach = Math.Max(lettering.Width, lettering.Height) * 3 / 4 + 30, margin = 0, edged = 0;
        var runs = new int[4];
        var closed = new bool[4];
        int direction = 0;
        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) })
        {
            // Start just outside the lettering box along this direction.
            int x = dx > 0 ? lettering.Right + 1 : dx < 0 ? lettering.Left - 2 : cx;
            int y = dy > 0 ? lettering.Bottom + 1 : dy < 0 ? lettering.Top - 2 : cy;
            int run = 0, before = paper, last = paper;
            for (int step = 0; step < reach; step++, x += dx, y += dy)
            {
                if (x < 0 || y < 0 || x >= width || y >= height) break;
                int value = Luma(pixels, (y * width + x) * 4);
                if (value >= paper - 40) { run++; before = last; last = value; continue; }
                if (run >= 4 && before - value >= 25) { edged++; if (direction < 4) closed[direction] = true; }
                break;
            }
            if (run >= 4) margin++;
            if (direction < 4) runs[direction] = run;
            direction++;
        }
        interior = Rectangle.FromLTRB(lettering.Left - 1 - runs[1], lettering.Top - 1 - runs[3],
            lettering.Right + 1 + runs[0], lettering.Bottom + 1 + runs[2]);
        if (margin < 7 || edged < 4) return false;
        // A balloon's paper is clean: within the oval the interior inscribes, almost nothing but the lettering is inked.
        // Speed lines or a tree's rules that the rays slipped between leave several percent. A straight ray out through
        // an opening (a balloon cut off at a panel edge) reaches the art beyond, so for this test it takes the run of the
        // opposite side where that one ends at the outline.
        for (int side = 0; side < 4; side++)
            if (!closed[side] && closed[side ^ 1]) runs[side] = Math.Min(runs[side], runs[side ^ 1]);
        var clean = Rectangle.FromLTRB(lettering.Left - 1 - runs[1], lettering.Top - 1 - runs[3],
            lettering.Right + 1 + runs[0], lettering.Bottom + 1 + runs[2]);
        var letters = Rectangle.Inflate(lettering, 3, 3);
        double halfWidth = Math.Max(1, clean.Width / 2d - 3), halfHeight = Math.Max(1, clean.Height / 2d - 3);
        double centerX = clean.Left + clean.Width / 2d, centerY = clean.Top + clean.Height / 2d;
        int sampled = 0, inked = 0;
        for (int y = clean.Top; y < clean.Bottom; y += 2)
            for (int x = clean.Left; x < clean.Right; x += 2)
            {
                double ex = (x - centerX) / halfWidth, ey = (y - centerY) / halfHeight;
                if (ex * ex + ey * ey > 0.8 || letters.Contains(x, y) || x < 0 || y < 0 || x >= width || y >= height) continue;
                sampled++;
                if (Luma(pixels, (y * width + x) * 4) < paper - 40) inked++;
            }
        return inked <= sampled * 0.03;
    }

    // Every pixel along the edge of area is paper, apart from the lettering (erased before the Thai is drawn). Within
    // the interior OnPaper measured, a box whose edge meets no line stays inside the balloon, rounded corners included.
    internal static bool PaperEdge(byte[] pixels, int width, int height, Rectangle area, Rectangle lettering, int paper)
    {
        bool Ink(int x, int y) => !lettering.Contains(x, y) && Luma(pixels, (y * width + x) * 4) < paper - 40;
        for (int x = area.Left; x < area.Right; x++)
            if (Ink(x, area.Top) || Ink(x, area.Bottom - 1)) return false;
        for (int y = area.Top; y < area.Bottom; y++)
            if (Ink(area.Left, y) || Ink(area.Right - 1, y)) return false;
        return true;
    }

    // Centred lines leave a block's corners empty: in an oval balloon each line, with the box's padding around it, must
    // keep to paper, not the whole rectangle. The first and last lines take the box's top and bottom padding.
    // side: the paper each line keeps to its left and right, where a balloon or frame outline may stand.
    internal static bool PaperLines(byte[] pixels, int width, int height, Rectangle box, int pad,
        IReadOnlyList<double> lineWidths, Rectangle lettering, int paper, int? side = null)
    {
        for (int line = 0; line < lineWidths.Count; line++)
            if (!PaperEdge(pixels, width, height, Row(box, pad, lineWidths, line, side ?? pad), lettering, paper)) return false;
        return true;
    }

    private static Rectangle Row(Rectangle box, int pad, IReadOnlyList<double> lineWidths, int line, int beside)
    {
        double lineHeight = (box.Height - 2d * pad) / lineWidths.Count, middle = box.Left + box.Width / 2d;
        return Rectangle.FromLTRB((int)Math.Floor(middle - lineWidths[line] / 2 - beside),
            line == 0 ? box.Top : (int)Math.Floor(box.Top + pad + line * lineHeight),
            (int)Math.Ceiling(middle + lineWidths[line] / 2 + beside),
            line == lineWidths.Count - 1 ? box.Bottom : (int)Math.Ceiling(box.Top + pad + (line + 1) * lineHeight));
    }

    /// <summary>The share of the edges of those lines that lies on ink; 1 where one of them leaves the page.</summary>
    internal static double PaperContact(byte[] pixels, int width, int height, Rectangle box, int pad,
        IReadOnlyList<double> lineWidths, Rectangle lettering, int paper)
    {
        int touched = 0, all = 0;
        void Look(int x, int y)
        {
            all++;
            if (!lettering.Contains(x, y) && Luma(pixels, (y * width + x) * 4) < paper - 40) touched++;
        }
        for (int line = 0; line < lineWidths.Count; line++)
        {
            var area = Row(box, pad, lineWidths, line, pad);
            if (area.Left < 0 || area.Top < 0 || area.Right > width || area.Bottom > height) return 1;
            for (int x = area.Left; x < area.Right; x++) { Look(x, area.Top); Look(x, area.Bottom - 1); }
            for (int y = area.Top; y < area.Bottom; y++) { Look(area.Left, y); Look(area.Right - 1, y); }
        }
        return touched / (double)Math.Max(1, all);
    }

    // A drawn rule (panel border, frame line) running through an area: a thin line darker than the pixels 3 px to both
    // sides of it, present along at least 60% of the area's width or height. Lettering strokes are short; dark fills
    // are not thin. Text laid across a rule cannot be read, so captions never take an area this returns true for.
    private static int RequiredRulePixels(int length) => Math.Max(40, length * 6 / 10);

    private static bool ThinRulePixel(byte[] pixels, int at, int step)
    {
        int value = Luma(pixels, at);
        return value < 200 && Luma(pixels, at - step) - value > 40 && Luma(pixels, at + step) - value > 40;
    }

    internal static bool RuleThrough(byte[] pixels, int width, int height, Rectangle area)
    {
        area.Intersect(new Rectangle(3, 3, width - 6, height - 6));
        if (area.Width < 8 || area.Height < 8) return false;
        int needX = RequiredRulePixels(area.Width), needY = RequiredRulePixels(area.Height);
        if (area.Width < needX && area.Height < needY) return false;
        if (area.Height >= needY)
            for (int x = area.Left; x < area.Right; x++)
            {
                int count = 0;
                for (int y = area.Top; y < area.Bottom && count + area.Bottom - y >= needY; y++)
                    if (ThinRulePixel(pixels, (y * width + x) * 4, 12) && ++count >= needY) return true;
            }
        if (area.Width >= needX)
            for (int y = area.Top; y < area.Bottom; y++)
            {
                int count = 0;
                for (int x = area.Left; x < area.Right && count + area.Right - x >= needX; x++)
                    if (ThinRulePixel(pixels, (y * width + x) * 4, width * 12) && ++count >= needX) return true;
            }
        return false;
    }

    internal static bool SourceBridgesRule(byte[] pixels, int width, int height, Rectangle source, Rectangle caption,
        Action<int> sampleRow, CancellationToken token)
    {
        // Integer caption placement can round either center by one pixel; this proof admits no deliberate shift.
        if (source.Width <= 0 || source.Height <= 0 || caption.Left < 0 || caption.Top < 0
            || caption.Right > width || caption.Bottom > height
            || Math.Abs(caption.Left + caption.Width / 2d - source.Left - source.Width / 2d) > 1
            || Math.Abs(caption.Top + caption.Height / 2d - source.Top - source.Height / 2d) > 1) return false;
        bool Bridges(bool rows)
        {
            int before = rows ? caption.Left : caption.Top, first = rows ? source.Left : source.Top;
            int second = rows ? source.Right : source.Bottom, after = rows ? caption.Right : caption.Bottom;
            int needBefore = RequiredRulePixels(first - before), needAfter = RequiredRulePixels(after - second);
            if (first - before < needBefore || after - second < needAfter) return false;
            int start = Math.Max(3, rows ? source.Top : source.Left);
            int stop = Math.Min((rows ? height : width) - 3, rows ? source.Bottom : source.Right);
            for (int along = start; along < stop; along++)
            {
                token.ThrowIfCancellationRequested();
                sampleRow(checked(3 * (first - before + after - second)));
                int countBefore = 0, countAfter = 0;
                for (int at = before; at < first; at++)
                    if (ThinRulePixel(pixels, (rows ? along * width + at : at * width + along) * 4,
                        rows ? width * 12 : 12)) countBefore++;
                if (countBefore < needBefore) continue;
                for (int at = second; at < after; at++)
                    if (ThinRulePixel(pixels, (rows ? along * width + at : at * width + along) * 4,
                        rows ? width * 12 : 12)) countAfter++;
                if (countAfter >= needAfter) return true;
            }
            return false;
        }
        return Bridges(true) || Bridges(false);
    }

    // Mean luminance and blockwise unevenness of an area. Block means (4x4) ignore fine screentone dots that read as
    // an even gray, so only real structure (art, gradients steeper than a caption can sit on) counts as busy.
    internal static (double Mean, double Unevenness) Underlay(byte[] pixels, int width, int height, Rectangle area)
    {
        area.Intersect(new Rectangle(0, 0, width - 3, height - 3));
        double sum = 0, squares = 0;
        int blocks = 0;
        for (int y = area.Top; y + 4 <= area.Bottom; y += 4)
            for (int x = area.Left; x + 4 <= area.Right; x += 4)
            {
                int total = 0;
                for (int by = 0; by < 4; by++)
                    for (int bx = 0; bx < 4; bx++) total += Luma(pixels, ((y + by) * width + x + bx) * 4);
                double mean = total / 16d;
                sum += mean; squares += mean * mean; blocks++;
            }
        if (blocks == 0) return (255, 0);
        double average = sum / blocks;
        return (average, Math.Sqrt(Math.Max(0, squares / blocks - average * average)));
    }

    // The reader's rule: the Thai's centre sits on the source's centre. Each source diagonal of offset costs 2, so a box
    // or fit 300 px off a column costs more than most art a centred box hides.
    internal static double OffCentre(Rectangle caption, Rectangle source)
        => 2 * Math.Sqrt(Math.Pow(caption.Left + caption.Width / 2d - source.Left - source.Width / 2d, 2)
            + Math.Pow(caption.Top + caption.Height / 2d - source.Top - source.Height / 2d, 2))
           / Math.Max(1, Math.Sqrt((double)source.Width * source.Width + (double)source.Height * source.Height));

    // The 9ae087f contrast floor: median linear luminance in 8 px blocks ignores thin lines and tone dots.
    internal static bool NearBlackGround(byte[] pixels, int width, int height, Rectangle text)
    {
        static double Linear(int channel) { double c = channel / 255d; return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4); }
        text.Intersect(new Rectangle(0, 0, width, height));
        var blocks = new List<double>();
        for (int y = text.Top; y < text.Bottom; y += 8)
            for (int x = text.Left; x < text.Right; x += 8)
            {
                double sum = 0; int count = 0;
                for (int by = y; by < Math.Min(y + 8, text.Bottom); by++)
                    for (int bx = x; bx < Math.Min(x + 8, text.Right); bx++, count++)
                    {
                        int at = (by * width + bx) * 4;
                        sum += .2126 * Linear(pixels[at + 2]) + .7152 * Linear(pixels[at + 1]) + .0722 * Linear(pixels[at]);
                    }
                blocks.Add(sum / count);
            }
        if (blocks.Count == 0) return false;
        blocks.Sort();
        return blocks[blocks.Count / 2] < .05;
    }

    // A site dialog's backdrop dims the whole page by one factor: paper turns dark grey while ink stays black. Returns
    // that brightness factor (> 1) when the paper around dark-on-light lettering is neutral grey below 200, else 1.
    // Placement geometry then runs on brightened pixels so every paper and rule threshold sees an ordinary page.
    // Dark-on-light needs ink well below its paper; a coloured or genuinely dark background (covers, night scenes,
    // light-on-dark lettering) never qualifies.
    internal static double DimFactor(byte[] pixels, int width, int height, IReadOnlyList<Rectangle> sources)
    {
        var levels = new List<int>();
        foreach (var own in sources)
        {
            var ring = Rectangle.Intersect(Rectangle.Inflate(own, 8, 8), new Rectangle(0, 0, width, height));
            var inside = Rectangle.Intersect(own, ring);
            if (inside.Width <= 0 || inside.Height <= 0) continue;
            var paper = new List<int>(); int tinted = 0;
            for (int y = ring.Top; y < ring.Bottom; y += 2)
                for (int x = ring.Left; x < ring.Right; x += 2)
                {
                    if (own.Contains(x, y)) continue;
                    int at = (y * width + x) * 4;
                    int high = Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2]));
                    int low = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2]));
                    if (high - low > 12) tinted++;
                    paper.Add(high);
                }
            if (paper.Count < 8 || tinted > paper.Count / 4) continue;
            paper.Sort();
            int level = paper[paper.Count / 2];
            var ink = new List<int>();
            for (int y = inside.Top; y < inside.Bottom; y += 2)
                for (int x = inside.Left; x < inside.Right; x += 2)
                    ink.Add(Luma(pixels, (y * width + x) * 4));
            ink.Sort();
            if (ink[ink.Count / 20] <= level / 2) levels.Add(level);
        }
        if (levels.Count < 2) return 1;
        levels.Sort();
        int median = levels[levels.Count / 2];
        return median is >= 16 and < 200 ? 255.0 / median : 1;
    }

    // Nothing on a dimmed page is brighter than its dimmed paper: a markedly brighter pixel is interface drawn above the
    // backdrop (the dialog itself), not page. It becomes mid grey, so placement treats it as art rather than paper.
    internal static byte[] Brightened(byte[] pixels, double factor)
    {
        if (factor <= 1) return pixels;
        int above = (int)Math.Round(255 / factor * 1.25) + 8;
        var lookup = new byte[256];
        for (int v = 0; v < 256; v++) lookup[v] = (byte)Math.Min(255, (int)Math.Round(v * factor));
        var result = new byte[pixels.Length];
        for (int at = 0; at < pixels.Length; at += 4)
        {
            if (Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2])) > above)
                result[at] = result[at + 1] = result[at + 2] = 128;
            else
            {
                result[at] = lookup[pixels[at]]; result[at + 1] = lookup[pixels[at + 1]]; result[at + 2] = lookup[pixels[at + 2]];
            }
            result[at + 3] = pixels[at + 3];
        }
        return result;
    }

    internal static Color Brightened(Color color, double factor) => factor <= 1 ? color : Color.FromArgb(color.A,
        (byte)Math.Min(255, (int)Math.Round(color.R * factor)), (byte)Math.Min(255, (int)Math.Round(color.G * factor)),
        (byte)Math.Min(255, (int)Math.Round(color.B * factor)));

    static void CheckDimFactor()
    {
        // Two lettered balloons on a page, then the same page dimmed by a dialog backdrop, then a coloured cover.
        const int w = 200, h = 100;
        byte[] Page(byte paperR, byte paperG, byte paperB)
        {
            var px = new byte[w * h * 4];
            for (int at = 0; at < px.Length; at += 4) { px[at] = paperB; px[at + 1] = paperG; px[at + 2] = paperR; px[at + 3] = 255; }
            foreach (int left in new[] { 30, 130 })
                for (int y = 30; y < 70; y++) for (int x = left; x < left + 20; x++)
                    if (y % 6 < 3) { int at = (y * w + x) * 4; px[at] = px[at + 1] = px[at + 2] = 0; }
            return px;
        }
        var lettering = new[] { new Rectangle(30, 30, 20, 40), new Rectangle(130, 30, 20, 40) };
        Require(DimFactor(Page(255, 255, 255), w, h, lettering) == 1, "An ordinary white page is not dimmed.");
        double factor = DimFactor(Page(31, 31, 31), w, h, lettering);
        Require(Math.Abs(factor - 255.0 / 31) < 1e-9, "A dialog backdrop's grey paper under black ink is a dimmed page.");
        Require(Brightened(Page(31, 31, 31), factor)[0] == 255 && Brightened(Page(31, 31, 31), factor)[(30 * w + 30) * 4] == 0,
            "Brightening restores white paper and keeps black ink.");
        var dialog = Page(31, 31, 31); dialog[0] = dialog[1] = dialog[2] = 255;
        Require(Brightened(dialog, factor)[0] == 128, "A dialog brighter than the dimmed paper is not page paper.");
        Require(DimFactor(Page(170, 30, 70), w, h, lettering) == 1, "A coloured cover is not a dimmed page.");
        Require(DimFactor(Page(31, 31, 31), w, h, new[] { lettering[0] }) == 1, "One region is not enough evidence.");
    }

    internal static void SelfCheck()
    {
        CheckDimFactor();
        const int width = 120, height = 120;
        var page = new byte[width * height * 4];
        Array.Fill(page, (byte)255);
        Require(PageArea(page, width, height, new Rectangle(20, 20, 20, 60)).Width == width,
            "White page paper without a separating gutter must remain usable.");
        var spread = (byte[])page.Clone();
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            if (x < 48 || x >= 64)
                for (int c = 0; c < 3; c++) spread[(y * width + x) * 4 + c] = x is 47 or 64 ? (byte)0 : (byte)220;
        Require(PageArea(spread, width, height, new Rectangle(28, 32, 16, 50)).Right == 48
            && PageArea(spread, width, height, new Rectangle(72, 32, 16, 50)).Left == 64,
            "Captions on either page of a spread must stop at the white gutter.");
        var panel = (byte[])page.Clone();
        for (int y = 0; y < height; y++)
            foreach (int x in new[] { 8, 9, 110, 111 })
                for (int c = 0; c < 3; c++) panel[(y * width + x) * 4 + c] = 0;
        for (int y = 36; y < 84; y += 16) for (int x = 56; x < 64; x++)
            for (int c = 0; c < 3; c++) panel[(y * width + x) * 4 + c] = 0;
        Require(PageArea(panel, width, height, new Rectangle(56, 32, 8, 56)) == new Rectangle(0, 0, width, height),
            "White margins inside a ruled panel are usable paper, not gutters beside its lettering.");
        void Ink(int x, int y) { int at = (y * width + x) * 4; page[at] = page[at + 1] = page[at + 2] = 0; }
        for (int x = 20; x <= 60; x++) { Ink(x, 20); Ink(x, 21); Ink(x, 100); Ink(x, 101); }
        for (int y = 20; y <= 101; y++) { Ink(20, y); Ink(21, y); Ink(59, y); Ink(60, y); }
        Require(OffCentre(new Rectangle(10, 10, 60, 80), new Rectangle(30, 20, 20, 60)) == 0
            && Math.Abs(OffCentre(new Rectangle(60, 80, 60, 80), new Rectangle(0, 0, 60, 80)) - 2) < 1e-9,
            "A caption on its source's centre costs nothing; one a source diagonal away costs 2.");
        var frame = RectangleFrame(page, width, height, Rectangle.FromLTRB(22, 22, 59, 100));
        Require(frame is { Thickness: 2 }, "A two-pixel rule around a box is a rectangular frame.");
        Require(frame?.Outer == Rectangle.FromLTRB(20, 20, 61, 102), "The frame's outer edge includes its rule.");
        Require(RectangleFrame(page, width, height, Rectangle.FromLTRB(20, 20, 61, 102)) is { Thickness: 2 },
            "Cover bounds that already include the rule still find the frame.");
        Require(RectangleFrame(page, width, height, Rectangle.FromLTRB(34, 40, 46, 80), 24)?.Outer == Rectangle.FromLTRB(20, 20, 61, 102),
            "A note frame a little away from its lettering is found within reach.");
        var lettering = Rectangle.FromLTRB(34, 40, 46, 80);
        Require(IsGenuineFrame(page, width, height, frame!.Value, lettering, Array.Empty<Rectangle>()),
            "A closed two-pixel frame on paper is genuine.");
        Require(!IsGenuineFrame(page, width, height, frame.Value, lettering, new[] { new Rectangle(48, 35, 6, 8) }),
            "A frame containing another region cannot be redrawn for this caption.");
        Require(!IsGenuineFrame(page, width, height, frame.Value, new Rectangle(20, 40, 10, 20), Array.Empty<Rectangle>()),
            "Lettering must be clear of the frame's rule.");
        var closed = (byte[])page.Clone();
        for (int y = 20; y < 22; y++) for (int x = 20; x < 22; x++)
        { int at = (y * width + x) * 4; page[at] = page[at + 1] = page[at + 2] = 255; }
        Require(!IsGenuineFrame(page, width, height, frame.Value, lettering, Array.Empty<Rectangle>()),
            "Separate rules without all four corners are not a frame.");
        page = (byte[])closed.Clone();
        for (int y = 24; y < 98; y += 4) for (int x = 24; x < 57; x += 4) Ink(x, y);
        Require(!IsGenuineFrame(page, width, height, frame.Value, lettering, Array.Empty<Rectangle>()),
            "A textured interior is not a narration frame.");
        const int labelWidth = 120, labelHeight = 200;
        var label = new byte[labelWidth * labelHeight * 4];
        for (int y = 0; y < labelHeight; y++) for (int x = 0; x < labelWidth; x++)
        {
            bool inside = x is >= 20 and < 70 && y is >= 20 and < 180;
            bool rule = inside && (x < 23 || x >= 67 || y < 23 || y >= 177);
            bool glyph = x is >= 28 and < 62 && y is >= 36 and < 164 && (y - 36) % 22 < 4;
            int at = (y * labelWidth + x) * 4;
            label[at] = label[at + 1] = label[at + 2] = rule || glyph ? (byte)0 : (byte)240;
            label[at + 3] = 255;
        }
        var labelBounds = new Rectangle(32, 34, 26, 130);
        var labelFootprint = Rectangle.Inflate(labelBounds, 6, 6);
        var labelFrame = RectangleFrame(label, labelWidth, labelHeight, Rectangle.Inflate(labelBounds, 3, 3), 65);
        Require(labelFrame is { Thickness: 3 } && IsGenuineFrame(label, labelWidth, labelHeight,
                labelFrame.Value, labelBounds, Array.Empty<Rectangle>(), labelFootprint),
            $"Source glyph runs must not thicken a three-pixel label frame or disqualify it: {labelFrame}.");
        for (int y = 26; y < 174; y += 4) for (int x = 26; x < 64; x += 4)
        { int at = (y * labelWidth + x) * 4; label[at] = label[at + 1] = label[at + 2] = 0; }
        Require(!IsGenuineFrame(label, labelWidth, labelHeight, labelFrame!.Value, labelBounds, Array.Empty<Rectangle>(), labelFootprint),
            "A coherent three-pixel rule over detailed art must still fail frame qualification.");
        page = (byte[])closed.Clone();
        for (int y = 40; y < 65; y++) for (int x = 20; x < 22; x++)
        { int at = (y * width + x) * 4; page[at] = 255; }
        Require(!IsGenuineFrame(page, width, height, frame.Value, lettering, Array.Empty<Rectangle>()),
            "Each side must keep the rule's colour along its run.");
        page = closed;
        Require(RuleThrough(page, width, height, Rectangle.FromLTRB(10, 30, 40, 95)),
            "A frame's side rule runs through an area that spans it.");
        Require(!RuleThrough(page, width, height, Rectangle.FromLTRB(24, 30, 56, 95)), "The frame's interior has no rule.");
        foreach (bool vertical in new[] { false, true })
        foreach (int ink in new[] { 47, 48, 49 })
        {
            var threshold = new byte[120 * 120 * 4];
            Array.Fill(threshold, (byte)255);
            // Put the rule at the end of the scan: early rejection must still allow exactly 60% late ink.
            for (int at = 100 - ink; at < 100; at++)
            {
                int offset = (vertical ? at * 120 + 60 : 60 * 120 + at) * 4;
                threshold[offset] = threshold[offset + 1] = threshold[offset + 2] = 0;
            }
            Require(RuleThrough(threshold, 120, 120, new Rectangle(20, 20, 80, 80)) == (ink >= 48),
                "Rule scanning must preserve the exact horizontal/vertical threshold after early termination.");
        }
        Require(RectangleFrame(page, width, height, Rectangle.FromLTRB(70, 22, 110, 100)) is null,
            "Open paper has no frame.");
        Require(Detail(page, width, height, Rectangle.FromLTRB(70, 22, 110, 100), Rectangle.Empty) == 0,
            "Blank paper costs nothing to cover.");
        Require(Detail(page, width, height, Rectangle.FromLTRB(10, 10, 70, 110), Rectangle.Empty) > 0,
            "Ruled art has detail.");
        Require(!OffPageColumns(page, width, height)[100 / 4], "White page paper is page area.");
        var gray = new byte[width * height * 4];
        Array.Fill(gray, (byte)200);
        Require(OffPageColumns(gray, width, height)[100 / 4], "A flat gray column through the capture is viewer chrome.");
        var edge = new bool[400];
        for (int x = 0; x * 4 < 1333; x++) edge[x] = true;
        var onPage = new Rectangle(1368, 199, 44, 542);
        var centered = new Rectangle(1330, 350, 120, 240);
        Require(GrowsOffPage(edge, onPage, centered), "On-page body captions must not expand into viewer chrome.");
        var shifted = SubtitleLayout.Place(onPage, centered.Size, new Rectangle(1320, 0, 140, 958),
            Array.Empty<Rectangle>(), false, 6, candidate => !GrowsOffPage(edge, onPage, candidate));
        Require(shifted is { X: 1336 }, "The nearest clear placement remains near the source.");
        var touching = new Rectangle(1328, 199, 16, 60);
        Require(!GrowsOffPage(edge, touching, touching)
            && GrowsOffPage(edge, touching, new Rectangle(1324, 199, 20, 60)),
            "Source lettering may touch chrome without permitting extra growth into it.");
        Require(!GrowsOffPage(edge, new Rectangle(800, 199, 80, 60), new Rectangle(794, 199, 92, 60))
            && !GrowsOffPage(edge, onPage, new Rectangle(1360, 199, 60, 60)),
            "Chrome-local captions and clear page fits retain their existing placement.");
        Require(Underlay(gray, width, height, new Rectangle(0, 0, 40, 40)).Unevenness < 1, "Flat gray is even.");
        var balloon = new byte[width * height * 4];
        Array.Fill(balloon, (byte)255);
        void Dot(int x, int y) { int at = (y * width + x) * 4; balloon[at] = balloon[at + 1] = balloon[at + 2] = 0; }
        for (int angle = 0; angle < 720; angle++)
        {
            double t = angle * Math.PI / 360;
            Dot(60 + (int)Math.Round(30 * Math.Cos(t)), 60 + (int)Math.Round(45 * Math.Sin(t)));
            Dot(60 + (int)Math.Round(31 * Math.Cos(t)), 60 + (int)Math.Round(46 * Math.Sin(t)));
        }
        Require(OnPaper(balloon, width, height, Rectangle.FromLTRB(52, 40, 68, 80), out int paper, out var interior) && paper == 255
            && interior.Left > 30 && interior.Right < 91 && interior.Top > 15 && interior.Bottom < 106, "Lettering ringed by an oval outline is in a balloon.");
        var open = (byte[])balloon.Clone();
        for (int y = 100; y < 110; y++) for (int x = 52; x < 69; x++) { int at = (y * width + x) * 4; open[at] = open[at + 1] = open[at + 2] = 255; }
        for (int y = 110; y < height; y++) for (int x = 1; x < width; x += 2) { int at = (y * width + x) * 4; open[at] = open[at + 1] = open[at + 2] = 0; }
        Require(OnPaper(open, width, height, Rectangle.FromLTRB(52, 40, 68, 80), out _, out _),
            "A balloon open at the bottom onto art (cut off by a panel edge) is still a balloon.");
        for (int y = 50; y < 70; y++) for (int x = 55; x < 65; x++) Dot(x, y);
        var letters = Rectangle.FromLTRB(54, 48, 66, 72);
        Require(interior.Contains(new Rectangle(45, 30, 30, 60)) && PaperEdge(balloon, width, height, new Rectangle(45, 60, 30, 30), letters, paper),
            "A box well inside the oval fits its interior on paper, its edge crossing only the erased lettering.");
        Require(!PaperEdge(balloon, width, height, new Rectangle(32, 18, 56, 84), letters, paper), "A box reaching the oval's corners crosses its outline.");
        Require(!interior.Contains(new Rectangle(20, 10, 80, 100)), "A box around the whole oval is outside its interior.");
        Require(!PaperEdge(balloon, width, height, new Rectangle(34, 30, 52, 60), letters, paper)
            && PaperLines(balloon, width, height, new Rectangle(34, 30, 52, 60), 2, new[] { 20d, 44, 20 }, letters, paper),
            "Centred short-long-short lines fit an oval whose outline cuts their block's corners.");
        Require(!PaperLines(balloon, width, height, new Rectangle(34, 30, 52, 60), 2, new[] { 20d, 44, 20 }, letters, paper, side: 9),
            "The same lines do not fit when each needs more paper beside it than the oval leaves.");
        Require(!OnPaper(page, width, height, Rectangle.FromLTRB(80, 40, 96, 80), out _, out _), "Lettering on open paper is not in a balloon.");
        Require(!OnPaper(gray, width, height, Rectangle.FromLTRB(52, 40, 68, 80), out _, out _), "Lettering on gray art is not in a balloon.");
        var lined = (byte[])balloon.Clone();
        for (int i = 0; i < 50; i++) foreach (int x0 in new[] { 38, 44, 72, 78 }) for (int w = 0; w < 3; w++)
            { int at = ((35 + i) * width + x0 + w + i / 5) * 4; lined[at] = lined[at + 1] = lined[at + 2] = 0; }
        Require(!OnPaper(lined, width, height, Rectangle.FromLTRB(52, 40, 68, 80), out _, out _), "Speed lines inside the ring are art, not balloon paper.");
        var sky = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            { int at = (y * width + x) * 4; sky[at] = sky[at + 1] = sky[at + 2] = (byte)(255 - Math.Abs(x - 60) * 2 / 3); sky[at + 3] = 255; }
        Require(!OnPaper(sky, width, height, Rectangle.FromLTRB(52, 40, 68, 80), out _, out _), "A soft gradient sky has no drawn edge: not paper in lines.");

    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
