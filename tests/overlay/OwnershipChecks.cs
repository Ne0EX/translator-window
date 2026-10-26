using System;
using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckOwnership()
    {
        byte[] Png(byte[] labels, int width, int height)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8,
                null, labels, width)));
            using var stream = new MemoryStream(); encoder.Save(stream); return stream.ToArray();
        }
        JsonDocument Region(byte[] bytes, int width = 4, int height = 3) => JsonDocument.Parse(JsonSerializer.Serialize(new {
            text = "原作", letteringBounds = new[] { 2, 3, width, height }, vertical = false, rotationDeg = 12,
            ownership = new { png = Convert.ToBase64String(bytes) }
        }));
        int budget = OwnershipMask.MaxFramePixels;
        byte[] labels = { 0, 1, 2, 3, 4, 5, 0, 0, 0, 0, 0, 0 };
        using var valid = Region(Png(labels, 4, 3));
        var mask = OwnershipMask.Parse(valid.RootElement, new Size(800, 800), ref budget);
        Require(mask is { Bounds: { X: 2, Y: 3, Width: 4, Height: 3 }, Vertical: false, RotationDeg: 12 }
            && budget == 1_048_564, "A valid ownership plane must retain geometry and charge exactly twelve pixels.");
        var region = new TextRegion("原作", new Rectangle(2, 3, 4, 3));
        Require(OwnershipMask.Parse(valid.RootElement, new Size(800, 800), ref budget, expectedBounds: new Rectangle(20, 30, 4, 3)) is null,
            "A valid PNG for unrelated pixels cannot replace the region's established lettering bounds.");
        var delivered = region with { Ownership = mask };
        var reparsed = region with { Ownership = OwnershipMask.Parse(valid.RootElement, new Size(800, 800), ref budget) };
        Require(delivered == reparsed && delivered.GetHashCode() == reparsed.GetHashCode(),
            "Two parses of identical ownership must compare as equal regions.");
        Require(!mask!.Equals(mask.Shift(0, 1))
            && !mask.Equals(new OwnershipMask(mask.Bounds, labels, true, 12))
            && !mask.Equals(new OwnershipMask(mask.Bounds, labels, false, 13))
            && !mask.Equals(new OwnershipMask(mask.Bounds, new byte[12], false, 12)),
            "Ownership equality must distinguish bounds, orientation, rotation and label hash.");
        Require(delivered.Text == "原作" && delivered.ContentRevision == region.ContentRevision && delivered.MaskKind == "glyph",
            "Mask arrival must retain recognized text and translation identity.");
        Require(mask!.TakeLabels()!.SequenceEqual(labels) && mask.TakeLabels() is null,
            "Ownership labels are consumed once; only the proof survives measurement.");
        Require(delivered == reparsed && delivered.MaskKind == "rect",
            "Consuming labels preserves region equality but cannot advertise a usable glyph mask.");
        var shifted = mask.Shift(0, 40);
        Require(shifted.Bounds == new Rectangle(2, 43, 4, 3) && shifted.Hash == mask.Hash && shifted.TakeLabels() is null,
            "Verified scroll shifts ownership geometry and retains its scalar proof without retaining pixels.");
        var unconsumed = new OwnershipMask(new Rectangle(2, 3, 4, 3), labels);
        var proposed = unconsumed.Shift(0, 40);
        Require(unconsumed.TakeLabels()!.SequenceEqual(labels) && proposed.TakeLabels() is null,
            "A proposed scroll must not consume labels; both positions share one consumable plane.");

        byte[] oversizedHeader = Png(labels, 4, 3);
        BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader.AsSpan(16, 4), 100_000);
        foreach (byte[] bytes in new[] { new byte[] { 1, 2, 3 }, oversizedHeader,
                     Png(new byte[] { 0, 1, 2, 3, 4, 6, 0, 0, 0, 0, 0, 0 }, 4, 3), Png(new byte[15], 5, 3) })
        {
            using var malformed = Region(bytes);
            var rejected = region with { Ownership = OwnershipMask.Parse(malformed.RootElement, new Size(800, 800), ref budget) };
            Require(rejected.Text == "原作" && rejected.ContentRevision == region.ContentRevision && rejected.MaskKind == "rect",
                "A malformed, oversized, mismatched or invalid-label plane must keep OCR and use rect.");
        }
        using var large = Region(Png(new byte[513 * 512], 513, 512), 513, 512);
        using var badBounds = JsonDocument.Parse("""{"letteringBounds":["bad",3,4,3],"ownership":{"png":"AA=="}}""");
        Require(OwnershipMask.Parse(badBounds.RootElement, new Size(800, 800), ref budget) is null,
            "Wrong JSON types in optional mask bounds must be rejected without throwing.");
        Require(OwnershipMask.Parse(large.RootElement, new Size(800, 800), ref budget) is null,
            "A region above 262144 pixels must be rejected before decoding.");
        using var full = Region(Png(new byte[512 * 512], 512, 512), 512, 512);
        budget = OwnershipMask.MaxFramePixels;
        for (int index = 0; index < 4; index++)
            Require(OwnershipMask.Parse(full.RootElement, new Size(800, 800), ref budget) is not null,
                "Four 262144-pixel planes fit one frame.");
        Require(budget == 0 && OwnershipMask.Parse(valid.RootElement, new Size(800, 800), ref budget) is null,
            "A frame must not allocate more than 1048576 ownership pixels.");
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var pixels = Enumerable.Repeat((byte)255, 200 * 100 * 4).ToArray();
            var frame = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, pixels, 200 * 4);
            frame.Freeze();
            var measuredRegions = new[] { new TextRegion("source", new Rectangle(20, 20, 120, 40)) };
            var prepared = overlay.PrepareStyleEvidenceAsync(frame, measuredRegions, true, default).GetAwaiter().GetResult();
            Require(overlay.StyleAnalysisCount == 1 && overlay.StyleAnalysisThreadId != Environment.CurrentManagedThreadId,
                "Style measurement must run on a worker thread before dispatcher rendering.");
            overlay.RenderPrepared(new Rectangle(0, 0, 200, 100), measuredRegions, new[] { "Test" },
                SubtitleStyle.Overlay, prepared, frame: frame);
            Require(overlay.StyleAnalysisCount == 1,
                "Rendering prepared evidence must perform zero additional measurements.");
            var pendingState = typeof(SubtitleOverlay).GetField("stylePreparation",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(overlay)!;
            using var entered = new System.Threading.ManualResetEventSlim();
            using var release = new System.Threading.ManualResetEventSlim();
            var pending = System.Threading.Tasks.Task.Run(() => {
                lock (pendingState) { entered.Set(); release.Wait(TimeSpan.FromSeconds(2)); }
            });
            entered.Wait();
            var cleared = System.Diagnostics.Stopwatch.StartNew();
            try { overlay.Clear(); }
            finally { cleared.Stop(); release.Set(); pending.GetAwaiter().GetResult(); }
            Require(cleared.ElapsedMilliseconds < 100 && overlay.StyleAnalysisCount == 0,
                "Clearing for navigation must replace the style state within 100ms without waiting for an old measurement.");
        }
        finally { overlay.Clear(); overlay.Close(); }
        Console.WriteLine("PASS: check-ownership: PNG validation, per-region/frame bounds, transient labels, OCR and ContentRevision retained.");
    }
}
