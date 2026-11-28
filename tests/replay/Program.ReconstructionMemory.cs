using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckReconstructionMemory(string[] args, string output, byte[] source,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<string> translations, ProcessingInput input,
        ReplayCase fixture, SpatialOcr ocr)
    {
        int views = int.Parse(Value(args, "--memory-views") ?? "30");
        Require(views > 0, "Memory check needs at least one measured view.");
        File.WriteAllText(Path.Combine(output, "mode.txt"), "deliver");
        using var process = Process.GetCurrentProcess();
        long baseline = 0, peak = 0, managedBaseline = 0, managedPeak = 0;
        string? expectedHash = null;
        const int warmup = 3;
        for (int view = 1; view <= warmup + views; view++)
        {
            string hash = ReconstructionMemoryView(output, source, regions, translations, input, fixture, ocr);
            expectedHash ??= hash;
            Require(hash == expectedHash, "Repeated reconstruction must preserve fixed-text rendered pixels.");
            // Measure retained data, excluding collectible garbage and native finalizers from the last view.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            process.Refresh();
            long bytes = process.PrivateMemorySize64, managed = GC.GetTotalMemory(false);
            if (view == warmup) { baseline = peak = bytes; managedBaseline = managedPeak = managed; }
            if (view > warmup) { peak = Math.Max(peak, bytes); managedPeak = Math.Max(managedPeak, managed); }
            Console.WriteLine($"MEMORY view={view} managed={managed} private={bytes} hash={hash}");
        }
        long growth = peak - baseline, managedGrowth = managedPeak - managedBaseline;
        Console.WriteLine($"MEMORY views={views} private-growth={growth} private-per-view={(double)growth / views:F0} "
            + $"managed-growth={managedGrowth} managed-per-view={(double)managedGrowth / views:F0} bytes.");
        // Four BGRA frames of allocator slack; the regression retains roughly six frames per view.
        Require(growth <= 128L * 1024 * 1024, "Reconstruction private bytes grew more than 128 MiB after warmup.");
        Console.WriteLine($"PASS reconstruction memory: {views} page-sized views after {warmup} warmups, identical rendered pixels.");
    }

    // Keep view locals out of the sampling scope even in a Debug build.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReconstructionMemoryView(string output, byte[] source,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<string> translations, ProcessingInput input,
        ReplayCase fixture, SpatialOcr ocr)
    {
        InpaintedArt.Clear();
        var frame = BitmapSource.Create(fixture.Width, fixture.Height, 96, 96, PixelFormats.Bgra32, null, source, fixture.Width * 4);
        frame.Freeze();
        using var bitmap = new Drawing.Bitmap(Path.Combine(output, "source.png"));
        var (completed, count) = ReconstructAfterRender(bitmap, frame, regions, translations, [], input, ocr, default);
        Require(count == 1 && completed[1].Cover.Parts[0].Patch is PatchState.Delivered,
            "Each memory-check view must reconstruct the rejected cover through the fake worker.");
        var rendered = Replay(fixture, frame, observedRegions: completed, reading: ocr.Reading);
        return rendered.RenderHash;
    }
}
