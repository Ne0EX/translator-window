using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckMeasurementRegressionsAndTiming()
    {
        foreach (int outline in new[] { 0, 3 })
        {
            var raster = MeasurementRaster(outline: outline);
            raster.Labels[5 * raster.Width + 5] = 1;
            for (int x = 5; x < 19; x++) raster.Labels[12 * raster.Width + x] = 1;
            var measured = SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels);
            Require(measured.Fill is { Stops.Length: 1 } && measured.Fill.Stops[0] == Color.FromRgb(220, 35, 45)
                && measured.Outlines?.Length == outline / 3 && measured.LetterHeight == 48,
                "A one-pixel mark and a 14-by-1 dash cannot invalidate four supported 48px glyphs or their known outline count.");
            Require(raster.Labels[5 * raster.Width + 5] == 1 && raster.Labels[12 * raster.Width + 5] == 1,
                "Dropping undersized measurement components never mutates the worker's ownership labels.");
            if (outline == 0) Require(measured.Footprint == new Rect(18, 32, 186, 48),
                "Dropped punctuation does not extend the qualified 186-by-48 glyph footprint.");
        }

        var regions = Enumerable.Range(0, 16).Select(i => MeasurementRaster(gradientAngle: i % 8 * 22.5,
            threeStops: i % 2 != 0, effect: "glow")).ToArray();
        var warmup = regions[0];
        _ = SourceStyleMeasurements.Measure(warmup.Pixels, warmup.Width, warmup.Height, warmup.Labels);
        var evidence = new SourceStyleEvidence[16];
        long before = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 16; i++)
        {
            var raster = regions[i];
            evidence[i] = SourceStyleMeasurements.Measure(raster.Pixels, raster.Width, raster.Height, raster.Labels);
        }
        timer.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        for (int i = 0; i < 16; i++)
            Require(evidence[i].Fill?.Stops.Length == (i % 2 == 0 ? 2 : 3)
                && evidence[i].Effects is { Length: 1 } && evidence[i].Effects![0].Dx == 0 && evidence[i].Effects![0].Dy == 0,
                $"Display region {i}: the known two/three-stop gradient and centered glow survive the bounded measurement path.");
        Require(timer.Elapsed.TotalMilliseconds < 1500,
            $"Sixteen 248-by-128 display regions with gradient plus glow must measure below the fixed 1500ms budget; observed {timer.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"PASS check-measure: 16 gradient+glow regions {timer.Elapsed.TotalMilliseconds:F1}ms / 1500ms, {allocated / 1048576d:F2} MiB allocated; tiny/flat components excluded.");
    }
}
