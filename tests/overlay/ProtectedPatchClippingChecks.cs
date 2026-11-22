using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckProtectedPatchClipping()
    {
        var patch = new Rectangle(0, 0, 100, 50);
        var neighbours = new[] { new Rectangle(85, -4, 30, 10), new Rectangle(0, 38, 20, 20) };
        var safe = CoverPolicy.PatchParts(patch, new Rectangle(10, 10, 70, 20), patch, neighbours);
        var expected = new[] { new Rectangle(0, 0, 85, 6), new Rectangle(0, 6, 100, 32), new Rectangle(20, 38, 80, 12) };
        Require(safe.Complete && safe.Parts.Count == 3 && expected.All(safe.Parts.Contains),
            "Shallow overlaps must preserve every safe part without losing complete core coverage.");
        Require(safe.Parts.Any(part => part.Contains(90, 7)) && !safe.Parts.Any(part => part.Contains(90, 2))
            && !safe.Parts.Any(part => part.Contains(5, 40)),
            "Pixels below a protected corner remain covered, and both protected neighbors remain untouched.");
        var coreClipped = CoverPolicy.PatchParts(patch, new Rectangle(70, 0, 30, 20), patch, neighbours);
        Require(!coreClipped.Complete && coreClipped.Parts.Count == 3,
            "Overlap with the detected core must remain explicitly incomplete.");
        var excluded = CoverPolicy.PatchParts(patch, patch, patch, new[] { patch });
        Require(!excluded.Complete && excluded.Parts.Count == 0, "A fully protected patch has no safe area.");
        var clipped = CoverPolicy.PatchParts(new Rectangle(-10, -5, 50, 30),
            new Rectangle(0, 0, 30, 20), patch, Array.Empty<Rectangle>());
        Require(clipped.Complete && clipped.Parts.Count == 1 && clipped.Parts[0] == new Rectangle(0, 0, 40, 25),
            "Capture clipping must preserve all visible core pixels.");

        var manyNeighbours = Enumerable.Range(0, 32).Select(i => new Rectangle(i * 3, 0, 1, 50)).ToArray();
        var fragmented = CoverPolicy.PatchParts(patch, patch, patch, manyNeighbours);
        Require(!fragmented.Complete && fragmented.Parts.Count == 32
            && fragmented.Parts.All(part => manyNeighbours.All(neighbour => !part.IntersectsWith(neighbour))),
            "Many neighbors must retain the safe gaps without touching any protected pixels.");
        var crossings = manyNeighbours.Concat(Enumerable.Range(0, 20)
            .Select(i => new Rectangle(0, i * 2, 100, 1))).ToArray();
        var capped = CoverPolicy.PatchParts(patch, patch, patch, crossings);
        Require(!capped.Complete && capped.Parts.Count <= 64
            && capped.Parts.All(part => crossings.All(neighbour => !part.IntersectsWith(neighbour))),
            "The complexity cap must fail closed without covering any neighbor.");

        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) CoverPolicy.PatchParts(patch, patch, patch, manyNeighbours);
        timer.Stop();
        Require(timer.Elapsed.TotalMilliseconds < 500, "Protected patch clipping exceeded its per-frame work budget.");
        Console.WriteLine($"PASS protected patch clipping: 100 plans with 32 neighbors in {timer.Elapsed.TotalMilliseconds:F1} ms.");
    }
}
