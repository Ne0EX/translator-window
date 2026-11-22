using System;
using System.Threading;

namespace Translumo.Local;

// Independent of categorical terminal shape. A serif or slanted cut is not a brush stroke.
internal static class BrushDescriptor
{
    internal readonly record struct Observation(double? Score, double Pressure, double? Roughness,
        int Samples, int Chains, int Components);
    private readonly record struct Sample(double Width, double Cos2, double Sin2,
        double LeftX, double LeftY, double RightX, double RightY,
        double Cos4 = 0, double Sin4 = 0, double MeanWidth = 0);

    internal static Observation? Measure(bool[] fill, bool[] skeleton, double[] distance, int[] glyphIds,
        int width, int height, double letterHeight, CancellationToken token = default)
    {
        int length = fill.Length;
        if (width < 1 || height < 1 || length != (long)width * height || length > 65_536 || skeleton.Length != length
            || distance.Length != length || glyphIds.Length != length || !double.IsFinite(letterHeight) || letterHeight < 12) return null;
        // A crop boundary cannot stand in for an observed stroke edge.
        for (int x = 0; x < width; x++) if (fill[x] || fill[(height - 1) * width + x]) return null;
        for (int y = 0; y < height; y++) if (fill[y * width] || fill[y * width + width - 1]) return null;
        int skeletonCount = 0, maximumId = -1;
        for (int i = 0; i < length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!skeleton[i]) continue;
            if ((uint)glyphIds[i] >= (uint)length || !double.IsFinite(distance[i]) || distance[i] <= 0) return null;
            skeletonCount++; maximumId = Math.Max(maximumId, glyphIds[i]);
        }
        if (skeletonCount < 24 || maximumId < 0) return null;
        double spacing = Math.Max(1, letterHeight / 24);
        var seen = new bool[length];
        var supportedComponents = new bool[maximumId + 1];
        var roughComponents = new bool[maximumId + 1];
        var path = new int[skeletonCount];
        var arc = new double[skeletonCount];
        var widths = new double[skeletonCount];
        var samples = new Sample[(int)Math.Ceiling(Math.Sqrt(2) * skeletonCount / spacing) + 1];
        var neighbors = new int[8];
        double pressureSquares = 0, roughSquares = 0;
        int sampleCount = 0, roughCount = 0, chains = 0, components = 0, roughComponentCount = 0;
        for (int seed = 0; seed < length; seed++)
        {
            if ((seed & 4095) == 0) token.ThrowIfCancellationRequested();
            if (seen[seed] || !skeleton[seed] || Neighbors(seed, neighbors) != 2) continue;
            int first = neighbors[0], second = neighbors[1], count = 1;
            path[0] = seed; seen[seed] = true;
            int firstBoundaryDegree = Walk(seed, first);
            Array.Reverse(path, 0, count);
            int secondBoundaryDegree = Walk(seed, second);
            if (count < 9) continue;
            arc[0] = 0;
            for (int i = 0; i < count; i++)
            {
                widths[i] = 2 * distance[path[i]];
                if (i > 0)
                {
                    int dx = path[i] % width - path[i - 1] % width;
                    int dy = path[i] / width - path[i - 1] / width;
                    arc[i] = arc[i - 1] + Math.Sqrt(dx * dx + dy * dy);
                }
            }
            Array.Sort(widths, 0, count);
            double nominalWidth = widths[count / 2];
            // A sub-three-pixel stroke cannot separate pressure from raster quantization.
            if (nominalWidth < 3) continue;
            // Terminal shape occupies the first two stem widths. It belongs to
            // the terminal descriptor, not interior pressure/edge roughness.
            double startTrim = Math.Max((firstBoundaryDegree == 1 ? 2 : 1) * nominalWidth, spacing);
            double endTrim = Math.Max((secondBoundaryDegree == 1 ? 2 : 1) * nominalWidth, spacing);
            if (arc[count - 1] - startTrim - endTrim < 5 * spacing) continue;
            int measured = 0;
            for (double at = startTrim; at <= arc[count - 1] - endTrim; at += spacing)
            {
                if ((measured & 63) == 0) token.ThrowIfCancellationRequested();
                double tangentWindow = Math.Max(spacing, nominalWidth);
                var before = At(at - tangentWindow); var center = At(at); var after = At(at + tangentWindow);
                double tx = after.X - before.X, ty = after.Y - before.Y;
                double norm = Math.Sqrt(tx * tx + ty * ty);
                if (norm < spacing) { measured = 0; break; }
                tx /= norm; ty /= norm;
                double nx = -ty, ny = tx;
                double left = Ray(center.X, center.Y, nx, ny, nominalWidth * 4);
                double right = Ray(center.X, center.Y, -nx, -ny, nominalWidth * 4);
                if (left <= 0 || right <= 0) { measured = 0; break; }
                samples[sampleCount + measured++] = new Sample(left + right, tx * tx - ty * ty, 2 * tx * ty,
                    center.X + nx * left, center.Y + ny * left,
                    center.X - nx * right, center.Y - ny * right);
            }
            if (measured < 6) continue;
            double sum = 0, sumCos2 = 0, sumSin2 = 0, sumCos4 = 0, sumSin4 = 0;
            for (int i = 0; i < measured; i++)
            {
                var point = samples[sampleCount + i];
                sum += point.Width; sumCos2 += point.Cos2; sumSin2 += point.Sin2;
                sumCos4 += point.Cos2 * point.Cos2 - point.Sin2 * point.Sin2;
                sumSin4 += 2 * point.Cos2 * point.Sin2;
            }
            double mean = sum / measured;
            double localRoughness = 0;
            for (int i = 0; i < measured; i++)
            {
                int at = sampleCount + i;
                var point = samples[at];
                samples[at] = point with { Width = point.Width - mean, MeanWidth = mean,
                    Cos2 = point.Cos2 - sumCos2 / measured, Sin2 = point.Sin2 - sumSin2 / measured,
                    Cos4 = point.Cos2 * point.Cos2 - point.Sin2 * point.Sin2 - sumCos4 / measured,
                    Sin4 = 2 * point.Cos2 * point.Sin2 - sumSin4 / measured };
                if (i < 4 || i + 4 >= measured) continue;
                double lx = Fourth(i, true, true), ly = Fourth(i, true, false);
                double rx = Fourth(i, false, true), ry = Fourth(i, false, false);
                double rough = (Math.Sqrt(lx * lx + ly * ly) + Math.Sqrt(rx * rx + ry * ry)) / 32;
                localRoughness += Math.Max(0, rough * rough - .25) / (mean * mean);
            }
            roughSquares += localRoughness;
            int component = glyphIds[seed];
            if ((uint)component < (uint)supportedComponents.Length && !supportedComponents[component])
            { supportedComponents[component] = true; components++; }
            if (measured >= 9 && !roughComponents[component]) { roughComponents[component] = true; roughComponentCount++; }
            sampleCount += measured; roughCount += Math.Max(0, measured - 8); chains++;

            int Walk(int previous, int current)
            {
                while (!seen[current] && Neighbors(current, neighbors) == 2)
                {
                    if ((count & 4095) == 0) token.ThrowIfCancellationRequested();
                    seen[current] = true; path[count++] = current;
                    int next = neighbors[0] == previous ? neighbors[1] : neighbors[0];
                    previous = current; current = next;
                }
                return Neighbors(current, neighbors);
            }
            (double X, double Y) At(double position)
            {
                int lo = 0, hi = count - 1;
                while (lo + 1 < hi) { int mid = (lo + hi) / 2; if (arc[mid] <= position) lo = mid; else hi = mid; }
                double t = (position - arc[lo]) / (arc[hi] - arc[lo]);
                return (path[lo] % width + .5 + (path[hi] % width - path[lo] % width) * t,
                    path[lo] / width + .5 + (path[hi] / width - path[lo] / width) * t);
            }
            double Fourth(int index, bool left, bool x)
            {
                double Value(int at) => left ? x ? samples[sampleCount + at].LeftX : samples[sampleCount + at].LeftY
                    : x ? samples[sampleCount + at].RightX : samples[sampleCount + at].RightY;
                return Value(index - 4) - 4 * Value(index - 2) + 6 * Value(index)
                    - 4 * Value(index + 2) + Value(index + 4);
            }
        }
        if (components < 3 || chains < 3 || sampleCount < 24) return null;
        // Joint least squares: one intercept per chain, one common direction model.
        // Centering both width and basis per chain estimates the intercepts exactly;
        // different direction coverage cannot masquerade as pressure variation.
        var (a, b, c, d) = OrientationFit(samples, sampleCount, token);
        for (int i = 0; i < sampleCount; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var point = samples[i];
            double predicted = a * point.Cos2 + b * point.Sin2 + c * point.Cos4 + d * point.Sin4;
            double residual = point.Width - predicted;
            // Half-pixel raster uncertainty is removed as variance, not subtracted
            // from every amplitude; the residual coefficient is unitless.
            pressureSquares += Math.Max(0, residual * residual - .25) / (point.MeanWidth * point.MeanWidth);
        }
        double pressure = Math.Sqrt(pressureSquares / sampleCount);
        double? roughness = roughCount >= 12 && roughComponentCount >= 3 ? Math.Sqrt(roughSquares / roughCount) : null;
        // The scalar represents both measurements. Missing roughness is not zero.
        double? score = roughness is { } observedRoughness
            ? Math.Clamp(Math.Sqrt(pressure * pressure + observedRoughness * observedRoughness), 0, 1) : null;
        return new Observation(score,
            pressure, roughness, sampleCount, chains, components);

        int Neighbors(int index, Span<int> result)
        {
            int x = index % width, y = index / width, count = 0;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0 || x + dx < 0 || x + dx >= width || y + dy < 0 || y + dy >= height) continue;
                int next = index + dy * width + dx;
                if (!skeleton[next] || dx != 0 && dy != 0 && (skeleton[index + dx] || skeleton[index + dy * width])) continue;
                result[count++] = next;
            }
            return count;
        }
        double Ray(double x, double y, double dx, double dy, double maximum)
        {
            double along = 0;
            while (along < maximum)
            {
                int px = (int)Math.Floor(x + dx * along), py = (int)Math.Floor(y + dy * along);
                if ((uint)px >= width || (uint)py >= height || !fill[py * width + px]) return Math.Max(0, along - .125);
                along += .25;
            }
            return 0; // Another stroke or junction did not yield a bounded cross-section.
        }
    }

    private static (double A, double B, double C, double D) OrientationFit(Sample[] samples, int count, CancellationToken token)
    {
        Span<double> matrix = stackalloc double[20];
        Span<double> basis = stackalloc double[4];
        // Two periodic harmonics describe smooth direction-dependent pen contrast.
        // Fallback preserves support when the observed directions lack rank.
        for (int terms = count >= 12 ? 4 : 2; terms >= 2; terms -= 2)
        {
            matrix.Clear();
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                basis[0] = samples[i].Cos2; basis[1] = samples[i].Sin2;
                basis[2] = samples[i].Cos4; basis[3] = samples[i].Sin4;
                for (int row = 0; row < terms; row++)
                {
                    for (int column = 0; column < terms; column++) matrix[row * 5 + column] += basis[row] * basis[column];
                    matrix[row * 5 + 4] += basis[row] * samples[i].Width;
                }
            }
            bool supported = true;
            for (int column = 0; column < terms; column++)
            {
                int pivot = column;
                for (int row = column + 1; row < terms; row++)
                    if (Math.Abs(matrix[row * 5 + column]) > Math.Abs(matrix[pivot * 5 + column])) pivot = row;
                if (Math.Abs(matrix[pivot * 5 + column]) < count * .001) { supported = false; break; }
                if (pivot != column) for (int at = column; at < 5; at++)
                    (matrix[column * 5 + at], matrix[pivot * 5 + at]) = (matrix[pivot * 5 + at], matrix[column * 5 + at]);
                double divisor = matrix[column * 5 + column];
                for (int at = column; at < 5; at++) matrix[column * 5 + at] /= divisor;
                for (int row = 0; row < terms; row++)
                {
                    if (row == column) continue;
                    double factor = matrix[row * 5 + column];
                    for (int at = column; at < 5; at++) matrix[row * 5 + at] -= factor * matrix[column * 5 + at];
                }
            }
            if (supported) return (matrix[4], matrix[9], terms == 4 ? matrix[14] : 0, terms == 4 ? matrix[19] : 0);
        }
        return (0, 0, 0, 0);
    }
}
