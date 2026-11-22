using System;

namespace Translumo.Local;

// Independent contour evidence: a sharp, approximately linear taper can also be asymmetric/brush-like.
// This helper never changes the legacy categorical terminal, and does not know font family or script.
internal static class PointedTerminalMeasurements
{
    internal static double? Measure(bool[] fill, int[] componentIds, int width, int height,
        int[] path, double[] lengths, int count, double stroke)
    {
        if (stroke < 4 || count < 3) return null;
        double last = lengths[count - 1];
        var profile = new Profile(fill, componentIds, width, height, path, lengths, count);
        var tip = profile.At(0); var before = profile.At(Math.Max(0, last - stroke * .5)); var end = profile.At(last);
        double dx = end.X - before.X, dy = end.Y - before.Y, norm = Math.Sqrt(dx * dx + dy * dy);
        if (norm < 1) return null;
        dx /= norm; dy /= norm;
        double extension = 0;
        while (extension < 2 * stroke && profile.Inside(tip.X - dx * extension, tip.Y - dy * extension)) extension += .25;
        if (profile.Inside(tip.X - dx * extension, tip.Y - dy * extension)) return null;
        if (last + extension < 2 * stroke) return null;
        tip = (tip.X - dx * extension, tip.Y - dy * extension);
        // Explicit slots avoid RuntimeHelpers.CreateSpan's field-handle allocation in Debug builds.
        Span<double> depths = stackalloc double[8];
        depths[0] = .125; depths[1] = .25; depths[2] = .375; depths[3] = .5;
        depths[4] = .75; depths[5] = 1; depths[6] = 1.5; depths[7] = 2;
        Span<double> left = stackalloc double[8], right = stackalloc double[8];
        int measured = 0;
        for (int at = 0; at < depths.Length; at++)
        {
            double x = tip.X + dx * depths[at] * stroke, y = tip.Y + dy * depths[at] * stroke;
            // The contour must cross its own observed stem axis, never a nearby disconnected glyph.
            if (!profile.Inside(x, y)) break;
            double bestLeft = 0, bestRight = 0;
            while (bestLeft > -2 * stroke && profile.Inside(x - dy * bestLeft, y + dx * bestLeft)) bestLeft -= .25;
            while (bestRight < 2 * stroke && profile.Inside(x - dy * bestRight, y + dx * bestRight)) bestRight += .25;
            if (bestLeft <= -2 * stroke || bestRight >= 2 * stroke) break;
            // Estimate each boundary halfway between its last inside and first outside quarter-pixel sample.
            left[at] = (bestLeft + .125) / stroke; right[at] = (bestRight - .125) / stroke; measured++;
        }
        if (measured != depths.Length) return null;
        int fitCount = Math.Min(6, measured);
        var l = Fit(depths, left, fitCount); var r = Fit(depths, right, fitCount);
        double baseWidth = right[7] - left[7];
        if (baseWidth < .6 || baseWidth > 1.6) return null;
        double intercept = r.Intercept - l.Intercept, slope = r.Slope - l.Slope;
        // Constant-width/expanding caps and a wide intercept are supported negative contour evidence.
        // A curved tip can hold one edge parallel to the trunk over its first width, then bend outward.
        // Observe both sides over the full cap; a chisel retains one parallel edge throughout that span.
        double minLeft = left[0], maxRight = right[0];
        for (int at = 1; at < measured; at++) { minLeft = Math.Min(minLeft, left[at]); maxRight = Math.Max(maxRight, right[at]); }
        double resolvedStep = .25 / stroke;
        if (slope <= 0 || minLeft > l.Intercept - resolvedStep || maxRight < r.Intercept + resolvedStep || intercept >= .3) return 0;
        // A fixed stem axis can turn a curved chisel into an apparent taper, and exaggerate a straight
        // cap's width when the trunk bends. Width and flare evidence therefore use observed local normals.
        var start = profile.At(0); var ahead = profile.At(Math.Min(stroke * .5, last));
        double outwardX = start.X - ahead.X, outwardY = start.Y - ahead.Y;
        double outwardLength = Math.Sqrt(outwardX * outwardX + outwardY * outwardY);
        if (outwardLength < 1e-6) return null;
        outwardX /= outwardLength; outwardY /= outwardLength;
        double localExtension = 0;
        while (localExtension < stroke * 2 && profile.Inside(start.X + outwardX * localExtension, start.Y + outwardY * localExtension)) localExtension += .25;
        if (profile.Inside(start.X + outwardX * localExtension, start.Y + outwardY * localExtension)
            || last < 2.25 * stroke - localExtension) return null;
        Span<double> localDepths = stackalloc double[7];
        localDepths[0] = .1; localDepths[1] = .25; localDepths[2] = .5; localDepths[3] = .75;
        localDepths[4] = 1; localDepths[5] = 1.5; localDepths[6] = 2;
        Span<double> localWidths = stackalloc double[7];
        for (int at = 0; at < localDepths.Length; at++)
        {
            double arc = localDepths[at] * stroke - localExtension;
            (double X, double Y) center; double nx, ny;
            if (arc < 0)
            { center = (start.X - outwardX * arc, start.Y - outwardY * arc); nx = outwardY; ny = -outwardX; }
            else
            {
                center = profile.At(arc); var a = profile.At(Math.Max(0, arc - stroke * .25)); var b = profile.At(arc + stroke * .25);
                nx = -(b.Y - a.Y); ny = b.X - a.X; double normalLength = Math.Sqrt(nx * nx + ny * ny);
                if (normalLength < 1e-6) return null;
                nx /= normalLength; ny /= normalLength;
            }
            if (!profile.Inside(center.X, center.Y)) return null;
            double aWidth = 0, bWidth = 0;
            while (aWidth < stroke * 2 && profile.Inside(center.X + nx * aWidth, center.Y + ny * aWidth)) aWidth += .25;
            while (bWidth < stroke * 2 && profile.Inside(center.X - nx * bWidth, center.Y - ny * bWidth)) bWidth += .25;
            if (aWidth >= stroke * 2 || bWidth >= stroke * 2) return null;
            localWidths[at] = (aWidth + bWidth - .25) / stroke;
        }
        if (localWidths[5] < .6 || localWidths[5] > 1.6 || localWidths[6] < .6 || localWidths[6] > 1.6) return null;
        if (localWidths[0] > .3 || localWidths[2] > .7 || localWidths[3] > .95) return 0;
        // A bracket/flare widens then narrows into its stem. Retain the original one-pixel width tolerance.
        for (int at = 0; at < localWidths.Length - 1; at++)
            if (localWidths[at] > localWidths[6] + 1 / stroke) return 0;
        double angle = Math.Acos(Math.Clamp((1 + l.Slope * r.Slope)
            / Math.Sqrt((1 + l.Slope * l.Slope) * (1 + r.Slope * r.Slope)), -1, 1));
        // The fixed .75px raster tolerance is motivated by half-pixel silhouette quantization and
        // quarter-pixel contour stepping; it is not a universal error bound for rotated contours.
        // R-squared alone is unstable for a thin straight edge whose total variation is only a few pixels.
        double lQuality = l.MaxError * stroke <= .75 ? 1 : l.R2;
        double rQuality = r.MaxError * stroke <= .75 ? 1 : r.R2;
        if (angle >= Math.PI / 2 || lQuality < .9 || rQuality < .9) return 0;
        // Incidence, not an invented strength curve: the raw .3 taper threshold already qualified the cap.
        return 1;
    }

    // Shared observed-path and component context stays a value throughout the endpoint measurement.
    private readonly struct Profile
    {
        private readonly bool[] fill;
        private readonly int[] componentIds, path;
        private readonly double[] lengths;
        private readonly int width, height, count, component;

        internal Profile(bool[] fill, int[] componentIds, int width, int height, int[] path, double[] lengths, int count)
        {
            this.fill = fill; this.componentIds = componentIds; this.width = width; this.height = height;
            this.path = path; this.lengths = lengths; this.count = count; component = componentIds[path[0]];
        }

        internal (double X, double Y) At(double arc)
        {
            int segment = 1; while (segment < count - 1 && lengths[segment] < arc) segment++;
            double part = (arc - lengths[segment - 1]) / (lengths[segment] - lengths[segment - 1]);
            int a = path[segment - 1], b = path[segment];
            return (a % width + .5 + (b % width - a % width) * part,
                a / width + .5 + (b / width - a / width) * part);
        }

        internal bool Inside(double x, double y) => x >= 0 && y >= 0 && x < width && y < height
            && fill[(int)y * width + (int)x] && componentIds[(int)y * width + (int)x] == component;
    }

    private static (double Slope, double Intercept, double R2, double MaxError) Fit(ReadOnlySpan<double> x, ReadOnlySpan<double> y, int count)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
        for (int i = 0; i < count; i++) { sx += x[i]; sy += y[i]; sxx += x[i] * x[i]; sxy += x[i] * y[i]; syy += y[i] * y[i]; }
        double slope = (sxy - sx * sy / count) / (sxx - sx * sx / count), intercept = (sy - slope * sx) / count;
        double total = syy - sy * sy / count, residual = 0, maxError = 0;
        for (int i = 0; i < count; i++) { double delta = y[i] - (intercept + slope * x[i]); residual += delta * delta; maxError = Math.Max(maxError, Math.Abs(delta)); }
        return (slope, intercept, total < 1e-12 ? 1 : Math.Max(0, 1 - residual / total), maxError);
    }
}
