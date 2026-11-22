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
        JsonDocument ScaledRegion(byte[] bytes, int width, int height, object? scale) => JsonDocument.Parse(JsonSerializer.Serialize(new {
            text = "原作", letteringBounds = new[] { 2, 3, width, height },
            ownership = new { png = Convert.ToBase64String(bytes), scale }
        }));
        int budget = OwnershipMask.MaxFramePixels;
        byte[] labels = { 0, 1, 2, 3, 4, 5, 0, 0, 0, 0, 0, 0 };
        using var valid = Region(Png(labels, 4, 3));
        var mask = OwnershipMask.Parse(valid.RootElement, new Size(800, 800), ref budget);
        Require(mask is { Bounds: { X: 2, Y: 3, Width: 4, Height: 3 }, Vertical: false, RotationDeg: 12 }
            && budget == 1_048_564, "A valid ownership plane must retain geometry and charge exactly twelve pixels.");
        byte[] inkLabels = { 0, 1, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        using var ink = JsonDocument.Parse(JsonSerializer.Serialize(new {
            letteringBounds = new[] { 2, 3, 4, 3 }, ownership = new { png = Convert.ToBase64String(Png(inkLabels, 4, 3)), kind = "ink" }
        }));
        var inkMask = OwnershipMask.Parse(ink.RootElement, new Size(800, 800), ref budget);
        Require(inkMask is { Kind: "ink" } && inkMask.Shift(0, 1).Kind == "ink"
            && !inkMask.Equals(new OwnershipMask(inkMask.Bounds, inkLabels)),
            "Ink kind survives parsing and scrolling and is part of cache identity.");
        using var badInk = JsonDocument.Parse(valid.RootElement.GetRawText().Replace("\"ownership\":{", "\"ownership\":{\"kind\":\"ink\","));
        Require(OwnershipMask.Parse(badInk.RootElement, new Size(800, 800), ref budget) is null,
            "Ink planes cannot claim glyph layer labels.");
        using var badKind = JsonDocument.Parse(ink.RootElement.GetRawText().Replace("\"ink\"", "\"other\""));
        Require(OwnershipMask.Parse(badKind.RootElement, new Size(800, 800), ref budget) is null,
            "Unknown mask kinds are rejected.");
        using var support = JsonDocument.Parse(ink.RootElement.GetRawText().Replace("\"ownership\"", "\"styleSupport\""));
        int supportBudget = OwnershipMask.MaxFramePixels;
        var supportMask = OwnershipMask.Parse(support.RootElement, new Size(800, 800), ref supportBudget,
            expectedBounds: new Rectangle(2, 3, 4, 3), property: "styleSupport");
        Require(supportMask?.ReadLabels()?.SequenceEqual(inkLabels) == true && supportBudget == 1_048_564
            && supportMask.Shift(0, 1).ReadLabels()?.SequenceEqual(inkLabels) == true,
            "Detector support retains bounded labels across a verified shift without consuming them.");
        using var invalidSupport = JsonDocument.Parse(valid.RootElement.GetRawText().Replace("\"ownership\"", "\"styleSupport\""));
        Require(OwnershipMask.Parse(invalidSupport.RootElement, new Size(800, 800), ref supportBudget, property: "styleSupport") is null
            && OwnershipMask.Parse(support.RootElement, new Size(800, 800), ref supportBudget,
                expectedBounds: new Rectangle(20, 30, 4, 3), property: "styleSupport") is null,
            "Detector support rejects other layer labels and unrelated geometry.");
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
        var compact = new byte[800 * 200];
        for (int y = 0; y < 200; y++) for (int x = 0; x < 800; x++) compact[y * 800 + x] = (byte)(x % 6);
        byte[] titlePng = Png(compact, 800, 200);
        using var title = ScaledRegion(titlePng, 3200, 800, 4);
        budget = OwnershipMask.MaxFramePixels;
        var decode = System.Diagnostics.Stopwatch.StartNew();
        var titleMask = OwnershipMask.Parse(title.RootElement, new Size(3840, 2160), ref budget);
        Require(titleMask is { Scale: 4, LabelWidth: 800 } && budget == 888_576,
            "A 4K title charges exactly 160000 decoded pixels rather than its 2560000 native pixels.");
        var titleLabels = titleMask!.TakeLabels()!;
        Require(titleLabels.Length == 160_000, "Native-coordinate reads retain only the capped categorical plane.");
        long total = 0;
        for (int y = 0; y < 800; y++) for (int x = 0; x < 3200; x++) total += titleMask.LabelAt(titleLabels, x, y);
        decode.Stop();
        Require(total == 6_387_200 && titleMask.LabelAt(titleLabels, 3, 3) == 0 && titleMask.LabelAt(titleLabels, 4, 3) == 1
            && titleMask.LabelAt(titleLabels, 3199, 799) == 1,
            "Scaled labels expand as categorical four-pixel blocks, including the last native pixel.");
        Require(decode.ElapsedMilliseconds < 300, $"4K title decode and native reads must finish within 300 ms; got {decode.Elapsed.TotalMilliseconds:F1} ms.");
        var scaledAgain = OwnershipMask.Parse(title.RootElement, new Size(3840, 2160), ref budget);
        Require(titleMask.Equals(scaledAgain) && titleMask.GetHashCode() == scaledAgain!.GetHashCode()
            && titleMask.Shift(0, 40).Scale == 4
            && !titleMask.Equals(new OwnershipMask(titleMask.Bounds, compact, scale: 1)),
            "Mask scale has value equality and follows scroll shifts even after label consumption.");
        foreach (object? scale in new object?[] { null, 0, -1, 1, 3, 5, 4.5, "4", true, int.MaxValue })
        {
            using var invalidScale = ScaledRegion(titlePng, 3200, 800, scale);
            int before = budget;
            Require(OwnershipMask.Parse(invalidScale.RootElement, new Size(3840, 2160), ref budget) is null && budget == before,
                "Missing, malformed, insufficient and excessive scales must be rejected before decoding or charging pixels.");
        }
        using var inconsistent = ScaledRegion(Png(new byte[799 * 200], 799, 200), 3200, 800, 4);
        Require(OwnershipMask.Parse(inconsistent.RootElement, new Size(3840, 2160), ref budget) is null,
            "Scale metadata cannot excuse PNG dimensions that disagree with the established native bounds.");
        var oddLabels = new byte[257 * 256]; oddLabels[0] = 3; oddLabels[^1] = 5;
        using var odd = ScaledRegion(Png(oddLabels, 257, 256), 513, 512, 2);
        var oddMask = OwnershipMask.Parse(odd.RootElement, new Size(800, 800), ref budget);
        var oddDecoded = oddMask?.TakeLabels();
        Require(oddMask is { Scale: 2 } && oddDecoded?.Length == 65_792
            && oddMask.LabelAt(oddDecoded, 1, 1) == 3 && oddMask.LabelAt(oddDecoded, 512, 511) == 5,
            "Ceiling dimensions preserve odd native edges without interpolating protected label 5.");
        var bannerBounds = new Rectangle(1720, 605, 763, 106);
        var bannerCore = new Rectangle(1730, 615, 743, 86);
        var bannerEvidence = new Rectangle(1558, 443, 1087, 430);
        var bannerLabels = new byte[382 * 53]; bannerLabels[0] = 1; bannerLabels[^1] = 5;
        JsonDocument Banner(byte[] bytes, int scale) => JsonDocument.Parse(JsonSerializer.Serialize(new {
            letteringBounds = new[] { 1720, 605, 763, 106 },
            ownership = new { png = Convert.ToBase64String(bytes), scale }
        }));
        using var banner = Banner(Png(bannerLabels, 382, 53), 2);
        int bannerBudget = OwnershipMask.MaxFramePixels;
        var bannerMask = OwnershipMask.Parse(banner.RootElement, new Size(3840, 2160), ref bannerBudget,
            expectedBounds: bannerBounds, sourceBounds: bannerCore, sourceEvidenceBounds: bannerEvidence);
        var bannerDecoded = bannerMask?.TakeLabels();
        Require(bannerMask is { Scale: 2, LabelWidth: 382 } && bannerBudget == 1_028_330
            && bannerDecoded is { Length: 20_246 } && bannerMask.LabelAt(bannerDecoded, 762, 105) == 5,
            "An S1-shaped 763x106 lettering plane accepts scale 2 when its inflated 1218x561 source crop needs it.");
        using var tooFine = Banner(Png(new byte[763 * 106], 763, 106), 1);
        using var tooCoarse = Banner(Png(new byte[255 * 36], 255, 36), 3);
        foreach (var bad in new[] { tooFine, tooCoarse })
        {
            int before = bannerBudget;
            Require(OwnershipMask.Parse(bad.RootElement, new Size(3840, 2160), ref bannerBudget,
                expectedBounds: bannerBounds, sourceBounds: bannerCore, sourceEvidenceBounds: bannerEvidence) is null
                && bannerBudget == before, "The crop's least sufficient scale is mandatory before allocating a plane.");
        }
        int limited = 20_245;
        Require(OwnershipMask.Parse(banner.RootElement, new Size(3840, 2160), ref limited,
            expectedBounds: bannerBounds, sourceBounds: bannerCore, sourceEvidenceBounds: bannerEvidence) is null
            && limited == 20_245, "Evidence-based sampling cannot bypass the frame budget.");
        Require(OwnershipMask.Parse(banner.RootElement, new Size(3840, 2160), ref bannerBudget,
            expectedBounds: bannerBounds, sourceBounds: bannerCore,
            sourceEvidenceBounds: new Rectangle(0, 0, 100, 100)) is null,
            "An unrelated source rectangle cannot justify a coarse mask.");
        Require(OwnershipMask.Parse(banner.RootElement, new Size(3840, 2160), ref bannerBudget,
            expectedBounds: bannerBounds, sourceBounds: bannerCore) is null,
            "A coarse mask is rejected when its actual source crop does not require it.");
        Console.WriteLine($"PASS: 4K title decode/read {decode.Elapsed.TotalMilliseconds:F1} ms / 300 ms; 160000 decoded pixels, scale 4, checksum 6387200.");
        CheckScaledTitleMeasurement();
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var pixels = Enumerable.Repeat((byte)255, 200 * 100 * 4).ToArray();
            var frame = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, pixels, 200 * 4);
            frame.Freeze();
            var measuredRegions = new[] { new TextRegion("source", new Rectangle(20, 20, 120, 40),
                TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.IndependentDetection,
                MembershipConfidence: PassageMembershipConfidence.Confirmed) };
            var prepared = overlay.PrepareStyleEvidenceAsync(frame, measuredRegions, true, default).GetAwaiter().GetResult();
            Require(overlay.StyleAnalysisCount == 1 && overlay.StyleAnalysisThreadId != Environment.CurrentManagedThreadId,
                "Style measurement must run on a worker thread before dispatcher rendering.");
            overlay.RenderPrepared(new Rectangle(0, 0, 200, 100), measuredRegions, new[] { "Test" },
                SubtitleStyle.Overlay, prepared, frame: frame);
            Require(overlay.StyleAnalysisCount == 1,
                "Rendering prepared evidence must perform zero additional measurements.");
            var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
            var stale = overlay.PrepareCaptionStylesAsync(frame, measuredRegions, new[] { "Old" }, prepared,
                profile, default).GetAwaiter().GetResult();
            stale = stale with { Profiles = new[] { stale.Profiles[0] with { Foreground = Colors.Magenta } } };
            var preparationGate = typeof(SubtitleOverlay).GetField("stylePreparation",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(overlay)!;
            using var preparing = new System.Threading.ManualResetEventSlim();
            using var unblock = new System.Threading.ManualResetEventSlim();
            var locked = System.Threading.Tasks.Task.Run(() => {
                lock (preparationGate) { preparing.Set(); unblock.Wait(TimeSpan.FromSeconds(2)); }
            });
            preparing.Wait();
            var renderWatch = System.Diagnostics.Stopwatch.StartNew();
            try { overlay.RenderPrepared(new Rectangle(0, 0, 200, 100), measuredRegions, new[] { "Test" },
                SubtitleStyle.Overlay, prepared, frame: frame, captionStyle: profile, preparedCaptions: stale); }
            finally { renderWatch.Stop(); unblock.Set(); locked.GetAwaiter().GetResult(); }
            Require(renderWatch.ElapsedMilliseconds < 500,
                "A mismatched target must render without waiting for dispatcher-side style preparation.");
            var text = ((System.Windows.Controls.Canvas)overlay.Content).Children
                .OfType<System.Windows.Controls.Border>().Select(border => border.Child)
                .OfType<System.Windows.Controls.TextBlock>().Single();
            Require(text.Text == "Test" && ((SolidColorBrush)text.Foreground).Color == Colors.Black,
                "A prepared style for Old cannot paint Test magenta; rendering uses the selected style while preparing the actual target.");
            var generationField = typeof(SubtitleOverlay).GetField("renderGeneration",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            long Generation() => (long)generationField.GetValue(overlay)!;
            void PumpUntil(Func<bool> done)
            {
                var pump = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                var watch = System.Diagnostics.Stopwatch.StartNew();
                timer.Tick += (_, _) => { if (done() || watch.ElapsedMilliseconds >= 2000) { timer.Stop(); pump.Continue = false; } };
                timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(pump);
            }
            overlay.ConfirmRender();
            long initial = Generation();
            PumpUntil(() => Generation() != initial);
            Require(Generation() != initial && typeof(SubtitleOverlay).GetField("rollbackChildren",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(overlay) is null,
                "A completed deferred render must commit its rollback snapshot.");
            using var rejectedEntered = new System.Threading.ManualResetEventSlim();
            using var rejectedRelease = new System.Threading.ManualResetEventSlim();
            var rejectedPreparation = System.Threading.Tasks.Task.Run(() => {
                lock (preparationGate) { rejectedEntered.Set(); rejectedRelease.Wait(); }
            });
            rejectedEntered.Wait();
            try
            {
                overlay.RenderPrepared(new Rectangle(0, 0, 200, 100), measuredRegions, new[] { "Rejected" },
                    SubtitleStyle.Overlay, prepared, frame: frame, captionStyle: profile, preparedCaptions: stale);
                overlay.RestorePrevious();
            }
            finally { rejectedRelease.Set(); rejectedPreparation.GetAwaiter().GetResult(); }
            long restored = Generation();
            PumpUntil(() => Generation() != restored);
            Require(Generation() == restored && ((System.Windows.Controls.Canvas)overlay.Content).Children
                .OfType<System.Windows.Controls.Border>().Select(border => border.Child)
                .OfType<System.Windows.Controls.TextBlock>().Single().Text == "Test",
                "Rollback invalidates pending preparation so a rejected caption cannot reappear.");
            var joined = new[] {
                new TextRegion("one", new Rectangle(10, 20, 80, 40), "joined", 0, 2,
                    SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed),
                new TextRegion("two", new Rectangle(110, 20, 80, 40), "joined", 1, 2,
                    SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed)
            };
            var source = new CanonicalSourcePassage(System.Collections.Immutable.ImmutableArray.Create("one", "two"), "test");
            var passage = new CanonicalPassageResult(new CanonicalTranslation(source, "ja", "en", "test", "test", "none", "stop", "First Second"),
                System.Collections.Immutable.ImmutableArray.Create(0, 1), System.Collections.Immutable.ImmutableArray.Create(0, 1), "joined",
                BlockTexts: System.Collections.Immutable.ImmutableArray.Create("First", "Second"));
            var emptyTargets = new[] { "", "" };
            var joinedEvidence = new SourceStyleEvidence?[2];
            var staleJoined = overlay.PrepareCaptionStylesAsync(frame, joined, emptyTargets, joinedEvidence,
                profile, default).GetAwaiter().GetResult();
            staleJoined = staleJoined with { Profiles = staleJoined.Profiles.Select(item => item with { Foreground = Colors.Magenta }).ToArray() };
            overlay.RenderPrepared(new Rectangle(0, 0, 200, 100), joined, emptyTargets,
                SubtitleStyle.Overlay, joinedEvidence, frame: frame, allowMissingTranslations: true,
                captionStyle: profile, canonicalPassages: new[] { passage }, preparedCaptions: staleJoined);
            var joinedText = ((System.Windows.Controls.Canvas)overlay.Content).Children
                .OfType<System.Windows.Controls.Border>().Select(border => border.Child)
                .OfType<System.Windows.Controls.TextBlock>().OrderBy(item => item.Text).ToArray();
            Require(joinedText.Select(item => item.Text).SequenceEqual(new[] { "First", "Second" })
                && joinedText.All(item => ((SolidColorBrush)item.Foreground).Color == Colors.Black),
                "The two canonical members must render First and Second in black, never the empty-target magenta styles.");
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
        var closedOverlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var gate = typeof(SubtitleOverlay).GetField("stylePreparation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(closedOverlay)!;
        using var started = new System.Threading.ManualResetEventSlim();
        using var releaseClosed = new System.Threading.ManualResetEventSlim();
        var blocked = System.Threading.Tasks.Task.Run(() => { lock (gate) { started.Set(); releaseClosed.Wait(); } });
        started.Wait();
        closedOverlay.RenderPrepared(new Rectangle(0, 0, 200, 100),
            new[] { new TextRegion("source", new Rectangle(20, 20, 120, 40)) }, new[] { "test" },
            SubtitleStyle.Overlay, new SourceStyleEvidence?[1]);
        closedOverlay.Close();
        releaseClosed.Set(); blocked.GetAwaiter().GetResult();
        var closedPump = new System.Windows.Threading.DispatcherFrame();
        var closedTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        closedTimer.Tick += (_, _) => { closedTimer.Stop(); closedPump.Continue = false; };
        closedTimer.Start(); System.Windows.Threading.Dispatcher.PushFrame(closedPump);
        Console.WriteLine("PASS: check-ownership: PNG validation, per-region/frame bounds, transient labels, OCR and ContentRevision retained.");
    }

    private static void CheckScaledTitleMeasurement()
    {
        var pixels = new byte[3840 * 2160 * 4];
        for (int at = 0; at < pixels.Length; at += 4)
        { pixels[at] = 45; pixels[at + 1] = 80; pixels[at + 2] = 110; pixels[at + 3] = 255; }
        var labels = new byte[800 * 200];
        for (int glyph = 0; glyph < 3; glyph++)
        {
            int start = 80 + glyph * 240;
            for (int y = 35; y < 165; y++) for (int x = start - 16; x < start + 136; x++)
            {
                byte label = y >= 51 && y < 149 && x >= start && x < start + 120 ? (byte)1
                    : y >= 43 && y < 157 && x >= start - 8 && x < start + 128 ? (byte)2 : (byte)3;
                labels[y * 800 + x] = label;
                for (int dy = 0; dy < 4; dy++) for (int dx = 0; dx < 4; dx++)
                {
                    int at = ((200 + y * 4 + dy) * 3840 + 320 + x * 4 + dx) * 4;
                    pixels[at] = label == 1 ? (byte)230 : label == 2 ? (byte)10 : (byte)180;
                    pixels[at + 1] = label == 1 ? (byte)240 : label == 2 ? (byte)40 : (byte)220;
                    pixels[at + 2] = label == 1 ? (byte)250 : label == 2 ? (byte)210 : (byte)20;
                }
            }
        }
        var bounds = new Rectangle(320, 200, 3200, 800);
        var region = new TextRegion("日本語", bounds) { Ownership = new OwnershipMask(bounds, labels, scale: 4) };
        var cache = new SourceStyleCache(); cache.BeginFrame(new object());
        var measure = System.Diagnostics.Stopwatch.StartNew();
        var evidence = cache.Get(pixels, 3840, 2160, region, default);
        measure.Stop();
        Require(evidence.GlyphOwnership && evidence.SampleStride == 8 && cache.AnalyzedPixels == 55_900
            && evidence.Fill?.Stops[0] == System.Windows.Media.Color.FromRgb(250, 240, 230),
            "Scaled title labels must reach source measurement, retain the literal fill, and record their real sampling stride.");
        Require(measure.ElapsedMilliseconds < 3000, $"4K sampled style measurement must finish within 3000 ms; got {measure.Elapsed.TotalMilliseconds:F1} ms.");
        Console.WriteLine($"PASS: 4K title measured glyph fill #FAF0E6, stride 8, 55900 samples; {measure.Elapsed.TotalMilliseconds:F1} ms / 3000 ms.");
    }
}
