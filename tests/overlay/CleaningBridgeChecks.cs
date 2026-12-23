using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

internal static partial class Program
{
    private static void CheckCleaningBridge()
    {
        InpaintedArt.SelfCheck();
        using var page = new Bitmap(40, 30, PixelFormat.Format32bppArgb);
        using (var canvas = Graphics.FromImage(page)) canvas.Clear(System.Drawing.Color.FromArgb(40, 80, 120));
        using var art = new Bitmap(14, 12, PixelFormat.Format32bppArgb);
        using (var canvas = Graphics.FromImage(art)) canvas.Clear(System.Drawing.Color.FromArgb(50, 90, 130));
        using var stream = new MemoryStream(); art.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 8, y = 6, png = Convert.ToBase64String(stream.ToArray()) }));
        string mask = new('a', 64), reference = new('b', 64);
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { maskKind = "glyph", tileCount = 1,
            fallback = (string?)null, contextBounds = new[] { 0, 0, 40, 30 }, maskSha256 = mask, version = "check-v1" }));
        var lettering = new Rectangle(9, 7, 12, 10);
        InpaintedArt.Clear();
        var delivered = InpaintedArt.Accept(page, lettering, payload.RootElement, metadata.RootElement, reference) as PatchState.Delivered;
        Require(delivered is not null, "A validated glyph context patch must be accepted.");
        var bytes = new byte[40 * 30 * 4];
        var data = page.LockBits(new Rectangle(0, 0, 40, 30), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(data.Scan0, bytes, 0, bytes.Length); } finally { page.UnlockBits(data); }
        Require(InpaintedArt.Find(delivered!.ArtKey, bytes, 40, 30, lettering) is not null, "The original context must retrieve its patch.");
        bytes[(2 * 40 + 2) * 4] ^= 1; // Outside both lettering and delivered patch, inside model context.
        Require(InpaintedArt.Find(delivered.ArtKey, bytes, 40, 30, lettering) is null, "Changed context outside lettering must reject the patch.");
        bytes[(2 * 40 + 2) * 4] ^= 1;
        var frame = BitmapSource.Create(40, 30, 96, 96, PixelFormats.Bgra32, null, bytes, 40 * 4); frame.Freeze();
        var part = new CoverPart(new Rectangle(0, 0, 12, 10), new Rectangle(0, 0, 12, 10), delivered,
            reference, new CleaningInfo("glyph", 1, null));
        var region = new TextRegion("日本語", lettering) { Cover = RegionCover.Single(part) };
        Require(region == region with { Cover = RegionCover.Single(part with { Cleaning = new CleaningInfo("glyph", 1, null) }) },
            "Cleaning evidence must preserve record value equality.");
        var ownership = new OwnershipMask(lettering, new byte[120]);
        var rectangle = region with { Ownership = ownership, Cover = RegionCover.Single(part with {
            Cleaning = new CleaningInfo("rect", 0, "tile-budget") }) };
        Require(rectangle.MaskKind == "rect" && region.MaskKind == "glyph"
            && (region with { Ownership = ownership, Cover = RegionCover.Unassessed }).MaskKind == "glyph",
            "Final rect cleaning overrides transient glyph ownership; final glyph evidence survives absent ownership.");
        var measuredGlyph = new SourceStyleEvidence(GlyphOwnership: true);
        using var segMetadata = JsonDocument.Parse(metadata.RootElement.GetRawText().Replace("\"maskKind\":\"glyph\"", "\"maskKind\":\"seg\""));
        var seg = region with { Ownership = null, Cover = RegionCover.Single(part with { Cleaning = new CleaningInfo("seg", 1, null) }) };
        Require(InpaintedArt.ReadCleaningInfo(segMetadata.RootElement) == new CleaningInfo("seg", 1, null)
            && InpaintedArt.Accept(page, lettering, payload.RootElement, segMetadata.RootElement, reference) is PatchState.Delivered
            && seg.MaskKind == "seg" && SubtitleOverlay.FinalMaskKind(seg, measuredGlyph) == "seg",
            "A seg patch is accepted and reported without ownership, even when style measurement has glyph evidence.");
        var mixed = seg with { Cover = new RegionCover(new[] { part, part with { Cleaning = new CleaningInfo("seg", 1, null) } }) };
        Require(mixed.MaskKind == "seg", "A later seg patch must not be hidden by an earlier legacy glyph patch.");
        Require(SubtitleOverlay.FinalMaskKind(rectangle, measuredGlyph) == "rect"
            && SubtitleOverlay.FinalMaskKind(region, null) == "glyph"
            && SubtitleOverlay.FinalMaskKind(region with { Cover = RegionCover.Unassessed }, measuredGlyph) == "glyph"
            && SubtitleOverlay.FinalMaskKind(region with { Cover = RegionCover.Unassessed }, null) == "rect",
            "Final rect overrides measured glyph; absent final cleaning preserves prepared glyph evidence and literal rect absence.");
        var inkOwnership = new OwnershipMask(lettering, new byte[120], kind: "ink");
        var inkRegion = region with { Ownership = inkOwnership, Cover = RegionCover.Unassessed };
        Require(inkRegion.MaskKind == "ink" && SubtitleOverlay.FinalMaskKind(inkRegion, null) == "ink",
            "An unconsumed ink plane is not reported as glyph ownership.");
        inkOwnership.TakeLabels();
        Require(inkRegion.MaskKind == "rect" && SubtitleOverlay.FinalMaskKind(inkRegion, new SourceStyleEvidence()) == "ink"
            && SubtitleOverlay.FinalMaskKind(rectangle with { Ownership = inkOwnership }, new SourceStyleEvidence()) == "rect",
            "Measured ink survives label consumption in diagnostics, while final cleaning remains authoritative.");
        Require(rectangle.ContentRevision == region.ContentRevision,
            "Cleaning arrival and fallback provenance never change translation content revision.");
        Require(InpaintedArt.Find(delivered.ArtKey, bytes, 40, 30, lettering, frame) is null,
            "Dispatcher lookup must not hash an unprepared frame.");
        Require(InpaintedArt.PreparedRevision(frame) == 0, "A fresh frozen frame has no cleaning proof revision.");
        Task.Run(() => InpaintedArt.Prepare(frame, new[] { region }, CancellationToken.None)).GetAwaiter().GetResult();
        var prepared = InpaintedArt.Find(delivered.ArtKey, bytes, 40, 30, lettering, frame);
        Require(prepared is not null && InpaintedArt.PreparedRevision(frame) == 1,
            "Worker-prepared frozen context must support the constant-time UI lookup.");
        Require(prepared!.Value.Image.IsFrozen && prepared.Value.Image.PixelWidth == 14
            && prepared.Value.Image.PixelHeight == 12
            && ReferenceEquals(prepared.Value.Image, InpaintedArt.Find(delivered.ArtKey, bytes, 40, 30, lettering, frame)!.Value.Image),
            "Dispatcher lookups reuse one frozen14x12 image instead of copying its pixels again.");
        var imagePixel = new byte[4];
        prepared.Value.Image.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), imagePixel, 4, 0);
        Require(imagePixel[0] == 130 && imagePixel[1] == 90 && imagePixel[2] == 50 && imagePixel[3] == 255,
            "The frozen drawing image retains the literal BGRA patch pixels.");
        using var otherMask = JsonDocument.Parse(metadata.RootElement.GetRawText().Replace(mask, new string('c', 64)));
        var other = InpaintedArt.Accept(page, lettering, payload.RootElement, otherMask.RootElement, reference) as PatchState.Delivered;
        Require(other is not null && other.ArtKey != delivered.ArtKey, "Different final masks must have different patch cache keys.");
        using var otherVersion = JsonDocument.Parse(metadata.RootElement.GetRawText().Replace("check-v1", "check-v2"));
        other = InpaintedArt.Accept(page, lettering, payload.RootElement, otherVersion.RootElement, reference) as PatchState.Delivered;
        Require(other is not null && other.ArtKey != delivered.ArtKey, "Different model/preprocessing versions must have different keys.");
        using var invalid = JsonDocument.Parse(metadata.RootElement.GetRawText().Replace("\"tileCount\":1", "\"tileCount\":5"));
        Require(InpaintedArt.Accept(page, lettering, payload.RootElement, invalid.RootElement, reference)
            is PatchState.Missing { Reason: PatchFailure.Rejected }, "An excessive tile count must reject only that patch.");
        long stored = InpaintedArt.CachedBytes;
        Require(stored == 3 * 14 * 12 * 4 * 2 && stored <= InpaintedArt.MaximumCacheBytes
            && InpaintedArt.MaximumCacheBytes == 134_217_728,
            "Three14x12 patches retain exactly4032 bytes across managed and frozen image stores under128MiB.");
        InpaintedArt.Accept(page, lettering, payload.RootElement, metadata.RootElement, reference);
        Require(InpaintedArt.CachedBytes == stored, "Replacing the same patch key must not double-count retained bytes.");

        byte[] validPng = stream.ToArray();
        void Rejected(byte[] bytes, string reason)
        {
            using var broken = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 8, y = 6, png = Convert.ToBase64String(bytes) }));
            Require(InpaintedArt.Accept(page, lettering, broken.RootElement)
                is PatchState.Missing { Reason: PatchFailure.Rejected, Detail: var detail } && detail == reason,
                $"A malformed PNG must reject before decoding with literal reason {reason}.");
            Require(InpaintedArt.CachedBytes == stored, "Rejected image metadata must not store or displace valid patches.");
        }
        Rejected(new byte[32], "png-header");
        var badSignature = (byte[])validPng.Clone(); badSignature[0] = 0; Rejected(badSignature, "png-header");
        var badIhdr = (byte[])validPng.Clone(); BinaryPrimitives.WriteUInt32BigEndian(badIhdr.AsSpan(8, 4), 14); Rejected(badIhdr, "png-header");
        var oversized = (byte[])validPng.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(16, 4), 2001);
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(20, 4), 2000);
        Rejected(oversized, "size"); // 4,002,000 pixels in a tiny payload; must never reach GDI+.
        var zero = (byte[])validPng.Clone(); BinaryPrimitives.WriteUInt32BigEndian(zero.AsSpan(20, 4), 0); Rejected(zero, "size");
        var enormous = (byte[])validPng.Clone(); BinaryPrimitives.WriteUInt32BigEndian(enormous.AsSpan(16, 4), uint.MaxValue); Rejected(enormous, "size");
        using (var tooLong = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 8, y = 6,
            png = new string('A', InpaintedArt.MaximumPngCharacters + 4) })))
            Require(InpaintedArt.Accept(page, lettering, tooLong.RootElement)
                is PatchState.Missing { Reason: PatchFailure.Rejected, Detail: "encoded-size" },
                "An oversized base64 payload is rejected before its binary allocation or image decoding.");
        InpaintedArt.Clear();
        Require(InpaintedArt.CachedBytes == 0, "Clearing a session resets retained patch bytes and prepared proofs.");
        CheckLatePatchStyle();
        CheckDeliveredBandPaint();
        CheckPlateReconstructionKept();
        CheckAccentRoleGuard();
        CheckUnverifiedDisplayGround();
        CheckAdjacentPatchProtection();
        CheckCleaningPreparationTiming();
        CheckCleaningPreparationBudget();
        Console.WriteLine("PASS: cleaning context, mask/version identity, worker preparation and value equality.");
    }

    private static void CheckAccentRoleGuard()
    {
        const int width = 240, height = 240;
        var cleanPixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var pixels = (byte[])cleanPixels.Clone();
        var regions = new[] {
            new TextRegion("ABCD", new Rectangle(20, 20, 180, 60)),
            new TextRegion("ABCD", new Rectangle(20, 110, 160, 32)),
            new TextRegion("body", new Rectangle(20, 155, 160, 32)),
            new TextRegion("body", new Rectangle(20, 200, 160, 32)) };
        for (int row = 0; row < regions.Length; row++)
        {
            var bounds = regions[row].Bounds;
            int glyphHeight = row == 0 ? 48 : 20;
            for (int glyph = 0; glyph < 4; glyph++)
                for (int y = 0; y < glyphHeight; y++) for (int x = 0; x < 20; x++)
                {
                    if (x >= 6 && x < 14 && (y < glyphHeight / 2 - 3 || y >= glyphHeight / 2 + 3)) continue;
                    var color = row < 2 && glyph == 1 ? Colors.HotPink : Colors.Black;
                    int at = ((bounds.Y + 6 + y) * width + bounds.X + 6 + glyph * 40 + x) * 4;
                    pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R;
                }
        }
        var geometry = regions.Select(region => (SourceStyleEvidence?)SourceStyleCache.MeasureRegionGeometry(
            pixels, width, height, region.Bounds, region.Bounds).Evidence).ToArray();
        Require(geometry[0]?.LetterHeight == 48 && geometry.Skip(1).All(value => value?.LetterHeight == 20),
            "The title and body controls have literal source glyph heights of 48px and 20px.");
        var roles = SourceStyleCache.ForPage(geometry, regions, new bool[4], new bool[4], height);
        Require(roles[0]?.Role == LetteringRole.Title && roles[1]?.Role == LetteringRole.Body,
            "Independent source geometry qualifies a title and a body control before optional accent paint.");
        for (int row = 0; row < 2; row++)
        {
            var accents = SourceStyleMeasurements.MeasureAccents(pixels, width, height, regions[row].Bounds,
                "ABCD", false, Colors.Black, clean: cleanPixels);
            Require(accents.Length == 1 && accents[0].SourceText == "B" && accents[0].Foreground == Colors.HotPink,
                "Both source rows contain the same qualified, changed B accent before the role guard.");
        }
        using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var bits = page.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length); } finally { page.UnlockBits(bits); }
        using var clean = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var canvas = Graphics.FromImage(clean)) canvas.Clear(System.Drawing.Color.White);
        using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
        for (int row = 0; row < 2; row++)
        {
            var bounds = regions[row].Bounds;
            var delivered = InpaintedArt.Accept(page, bounds, payload.RootElement);
            Require(delivered is PatchState.Delivered, "Each accent control has a validated clean patch.");
            var support = new byte[bounds.Width * bounds.Height];
            for (int y = 0; y < bounds.Height; y++) for (int x = 0; x < bounds.Width; x++)
                if (pixels[((bounds.Y + y) * width + bounds.X + x) * 4 + 1] < 255) support[y * bounds.Width + x] = 1;
            var local = new Rectangle(0, 0, bounds.Width, bounds.Height);
            regions[row] = regions[row] with { Cover = RegionCover.Single(new CoverPart(local, local, delivered)),
                StyleSupport = new OwnershipMask(bounds, support, vertical: false),
                AccentLines = new[] { new SourceTextLine("ABCD", local, false) } };
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var result = overlay.PrepareCaptionStylesAsync(frame, regions, new[] { "title", "body", "", "" },
                new SourceStyleEvidence?[4], profile, default).GetAwaiter().GetResult();
            Require(result.Evidence[0] is { Role: LetteringRole.Title, Accents.Length: 1 } title && title.Accents[0].SourceText == "B"
                && title.Accents[0].Foreground == Colors.HotPink
                && result.Evidence[1] is { Accents.Length: 1 } body && body.Accents[0].SourceText == "B"
                && body.Accents[0].Foreground == Colors.HotPink && result.Hierarchies[1] == CaptionHierarchy.Body,
                "Qualified changed glyphs supply accents in both titles and body dialogue without changing hierarchy.");
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }

    // A title on textured art whose delivered patch is faithful under the lettering but a pale wash around it: the
    // margin gate rejects it, no closed container or flat eraser ground exists, yet paint and accents remain measurable.
    private static void CheckUnverifiedDisplayGround()
    {
        const int width = 320, height = 200;
        static System.Windows.Media.Color Art(int x, int y) => System.Windows.Media.Color.FromRgb(
            (byte)(40 + (x * 7 + y * 13) % 50), (byte)(120 + (x * 11) % 70), (byte)(60 + (y * 5) % 60));
        var bounds = new Rectangle(60, 60, 200, 80);
        var pixels = new byte[width * height * 4];
        var cleanPixels = new byte[pixels.Length];
        var pale = System.Windows.Media.Color.FromRgb(237, 210, 193);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var art = Art(x, y); var wash = bounds.Contains(x, y) ? art : pale;
                int at = (y * width + x) * 4;
                pixels[at] = art.B; pixels[at + 1] = art.G; pixels[at + 2] = art.R; pixels[at + 3] = 255;
                cleanPixels[at] = wash.B; cleanPixels[at + 1] = wash.G; cleanPixels[at + 2] = wash.R; cleanPixels[at + 3] = 255;
            }
        var support = new byte[bounds.Width * bounds.Height];
        for (int glyph = 0; glyph < 4; glyph++)
            for (int y = 0; y < 48; y++) for (int x = 0; x < 20; x++)
            {
                if (x >= 6 && x < 14 && (y < 21 || y >= 27)) continue;
                var color = glyph == 1 ? Colors.HotPink : Colors.Black;
                int px = bounds.X + 10 + glyph * 46 + x, py = bounds.Y + 16 + y, at = (py * width + px) * 4;
                pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R;
                support[(py - bounds.Y) * bounds.Width + px - bounds.X] = 1;
            }
        Bitmap Image(byte[] data)
        {
            var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var bits = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data, 0, bits.Scan0, data.Length); } finally { image.UnlockBits(bits); }
            return image;
        }
        using var page = Image(pixels);
        using var clean = Image(cleanPixels);
        using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
        var delivered = InpaintedArt.Accept(page, bounds, payload.RootElement);
        Require(delivered is PatchState.Delivered, "The wash-margin patch is accepted as delivered.");
        var local = new Rectangle(0, 0, bounds.Width, bounds.Height);
        var title = new TextRegion("ABCD", bounds) with { Cover = RegionCover.Single(new CoverPart(local, local, delivered)),
            StyleSupport = new OwnershipMask(bounds, support, vertical: false), AccentLines = new[] { new SourceTextLine("ABCD", local, false) } };
        var regions = new[] { title, new TextRegion("a", new Rectangle(0, 170, 10, 10)),
            new TextRegion("b", new Rectangle(20, 170, 10, 10)), new TextRegion("c", new Rectangle(40, 170, 10, 10)) };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 48, NormalizedStroke: .2, Vertical: false),
            new(LetterHeight: 20, NormalizedStroke: .1), new(LetterHeight: 20, NormalizedStroke: .1), new(LetterHeight: 20, NormalizedStroke: .1) };
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var result = overlay.PrepareCaptionStylesAsync(frame, regions, new[] { "title", "", "", "" }, evidence, profile, default)
                .GetAwaiter().GetResult();
            var measured = result.Evidence[0];
            Require(measured is { Role: LetteringRole.Title, Foreground: { } ink, Accents: [{ SourceText: "B" } accent] }
                && ink.R < 40 && ink.G < 40 && ink.B < 40 && accent.Foreground == Colors.HotPink
                && measured.UnknownReasons?.Contains("patch:ground-unverified") == true
                && measured.UnknownReasons?.Contains("patch:unavailable") != true
                && measured.WeightSource is null && measured.Outline is null,
                $"An unverified display ground keeps paint and accents but measures no weight or rim: {measured} "
                    + string.Join(',', measured?.UnknownReasons ?? Array.Empty<string>()));
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }

    private static void CheckLatePatchStyle()
    {
        const int width = 248, height = 128;
        using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var clean = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var ground = Graphics.FromImage(clean)) ground.Clear(System.Drawing.Color.FromArgb(125, 15, 100));
        using (var canvas = Graphics.FromImage(page))
        {
            canvas.DrawImageUnscaled(clean, 0, 0);
            for (int glyph = 0; glyph < 4; glyph++)
            {
                int x = 18 + glyph * 54;
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 32, 8, 48);
                canvas.FillRectangle(System.Drawing.Brushes.White, x + 16, 32, 8, 48);
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 52, 24, 8);
            }
        }
        var pixels = new byte[width * height * 4];
        var bits = page.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length); } finally { page.UnlockBits(bits); }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var bounds = new Rectangle(0, 0, width, height);
        var region = new TextRegion("ABCD", bounds);
        var footprint = new System.Windows.Rect(10, 25, 220, 60);
        var measuredGeometry = SourceStyleCache.MeasureRegionGeometry(pixels, width, height, bounds, bounds).Evidence;
        Require(measuredGeometry is { LetterHeight: 48, Footprint: { } sourceFootprint }
            && sourceFootprint == new System.Windows.Rect(18, 32, 186, 48) && sourceFootprint != footprint,
            "Source pixels independently establish the late-patch geometry, rather than supplied style dimensions.");
        var evidence = new SourceStyleEvidence?[] { new(Foreground: Colors.Black, Outline: Colors.Red,
            LetterHeight: 48, NormalizedStroke: .2, Footprint: footprint, Vertical: false, RotationDeg: 3, Contrast: 1.7),
            new(LetterHeight: 20, NormalizedStroke: .1), new(LetterHeight: 20, NormalizedStroke: .1),
            new(LetterHeight: 20, NormalizedStroke: .1) };
        var others = new[] { new TextRegion("a", new Rectangle(0, 110, 10, 10)),
            new TextRegion("b", new Rectangle(20, 110, 10, 10)), new TextRegion("c", new Rectangle(40, 110, 10, 10)) };
        var regions = new[] { region }.Concat(others).ToArray();
        var targets = new[] { "test", "", "", "" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var before = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(before.Profiles[0].Foreground == Colors.Black, "The initial match uses the available black evidence.");
            using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
            var delivered = InpaintedArt.Accept(page, bounds, payload.RootElement);
            Require(delivered is PatchState.Delivered, "The late clean patch is accepted.");
            var support = new byte[width * height];
            for (int i = 0; i < support.Length; i++) if (pixels[i * 4] == 255) support[i] = 1;
            var patched = region with { Cover = RegionCover.Single(new CoverPart(bounds, bounds, delivered)),
                StyleSupport = new OwnershipMask(bounds, support, vertical: true) };
            Require(patched.ContentRevision == region.ContentRevision, "Patch delivery preserves translation content revision.");
            var patchedRegions = new[] { patched }.Concat(others).ToArray();
            var after = overlay.PrepareCaptionStylesAsync(frame, patchedRegions, targets, evidence, profile, default,
                regions, before).GetAwaiter().GetResult();
            Require(InpaintedArt.PreparedRevision(frame) == 1
                && InpaintedArt.Find(((PatchState.Delivered)delivered).ArtKey, pixels, width, height, bounds, frame) is not null
                && after.Evidence[0] is { PatchEvidence: true, Fill.Stops.Length: 1 }
                && after.Profiles[0].Foreground == Colors.White,
                "A proven late patch adds white paint and rematches the cached and retained black style.");
            Require(before.Evidence[0] is { Role: LetteringRole.Title, Footprint: { } beforeFootprint }
                && beforeFootprint == measuredGeometry.Footprint && after.Evidence[0] is { Role: LetteringRole.Title, Footprint: { } afterFootprint,
                    LetterHeight: 48, Vertical: false, RotationDeg: 3 }
                && afterFootprint == beforeFootprint && after.Evidence[0]!.RoleCue == before.Evidence[0]!.RoleCue
                && before.Hierarchies[0] == CaptionHierarchy.Body && after.Hierarchies[0] == before.Hierarchies[0]
                && after.Profiles[0].DisplayFit?.Footprint == before.Profiles[0].DisplayFit?.Footprint,
                $"Patch evidence leaves role, footprint, other dimensions and hierarchy unchanged after colour changes: {after.Evidence[0]}.");
            // The support hint says vertical for this one-row title; weight retries the other axis like paint, so the
            // proven patch measures the uniform box strokes (contrast 1) instead of keeping the supplied 1.7.
            Require(after.Evidence[0] is { StrokeEm: not null, Contrast: 1 },
                $"A wrong axis hint does not hide the proven patch's weight and contrast: {after.Evidence[0]}.");
            // Optional style dimensions must not replace the independently fixed layout hierarchy.
            var altered = evidence.ToArray();
            altered[0] = after.Evidence[0]! with { Outline = null };
            Require(CaptionStyles.Hierarchies(altered)[0] == CaptionHierarchy.Shout,
                "Optional scale and stroke hints would suggest Shout if layout hierarchy were recomputed from style evidence.");
            CaptionStyles.ForPassages(profile, altered, new string?[4], targets, new[] { "Leelawadee UI" },
                out var hierarchyNotes, hierarchies: before.Hierarchies);
            Require(hierarchyNotes[0] == "body", "Matching retains the hierarchy decided before patch paint.");
            var band = after.Evidence[0]! with { Role = LetteringRole.Banner, RoleCue = "display-band",
                GlyphOwnership = false, Outlines = new[] { new Stroke(Colors.Pink, .1) },
                Effects = new[] { new Halo(Colors.White, 4, .5, 0, 0) } };
            var bandPaint = CaptionStyles.FromSource(profile, band).Paint;
            Require(bandPaint is { Inner.Color: var stroke, Glow.Color: var glow } && stroke == Colors.Pink && glow == Colors.White
                && CaptionStyles.FromSource(profile, band with { PatchEvidence = false }).Paint is null,
                "Qualified patch layers paint on display bands; the legacy band path remains unchanged without them.");
            var explicitStyle = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto,
                Foreground: "#112233", Effect: CaptionEffect.None), new[] { "Leelawadee UI" }) with { AutoStyling = true };
            Require(CaptionStyles.FromSource(explicitStyle, band).Paint is { Start: var start, Inner: null, Glow: null }
                && start == System.Windows.Media.Color.FromRgb(0x11, 0x22, 0x33), "Explicit colour and effect override patch layers.");
            var missing = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default,
                patchedRegions, after).GetAwaiter().GetResult();
            Require(missing.Evidence[0]?.PatchEvidence != true && missing.Profiles[0].Foreground == Colors.Black,
                "Without a patch, neither the match cache nor retained styles may reuse patch-derived white.");
            var changedPixels = (byte[])pixels.Clone(); changedPixels[0] ^= 1;
            var changed = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, changedPixels, width * 4);
            changed.Freeze();
            var stale = overlay.PrepareCaptionStylesAsync(changed, patchedRegions, targets, evidence, profile, default,
                patchedRegions, after).GetAwaiter().GetResult();
            Require(InpaintedArt.PreparedRevision(changed) == 1
                && InpaintedArt.Find(((PatchState.Delivered)delivered).ArtKey, changedPixels, width, height, bounds, changed) is null
                && stale.Evidence[0]?.PatchEvidence != true && stale.Evidence[0]?.UnknownReasons?.Contains("patch:unavailable") == true
                && stale.Profiles[0].Foreground == Colors.Black,
                "A failed context proof must not use either patch pixels or the retained patch style.");
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }

    private static void CheckAdjacentPatchProtection()
    {
        const int width = 248, height = 128;
        using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var clean = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var ground = Graphics.FromImage(clean)) ground.Clear(System.Drawing.Color.FromArgb(125, 15, 100));
        using (var canvas = Graphics.FromImage(page))
        {
            canvas.DrawImageUnscaled(clean, 0, 0);
            for (int glyph = 0; glyph < 4; glyph++)
            {
                int x = 18 + glyph * 54;
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 32, 8, 48);
                canvas.FillRectangle(System.Drawing.Brushes.White, x + 16, 32, 8, 48);
                canvas.FillRectangle(System.Drawing.Brushes.White, x, 52, 24, 8);
            }
            canvas.FillRectangle(System.Drawing.Brushes.Yellow, 13, 32, 5, 48);
        }
        var pixels = new byte[width * height * 4];
        var bits = page.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length); } finally { page.UnlockBits(bits); }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var lettering = new Rectangle(18, 25, 197, 62);
        var support = new byte[lettering.Width * lettering.Height];
        for (int y = 0; y < lettering.Height; y++) for (int x = 0; x < lettering.Width; x++)
            if (pixels[((y + lettering.Y) * width + x + lettering.X) * 4] == 255) support[y * lettering.Width + x] = 1;
        using var stream = new MemoryStream(); clean.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(stream.ToArray()) }));
        var delivered = InpaintedArt.Accept(page, lettering, payload.RootElement);
        Require(delivered is PatchState.Delivered, "The adjacent-text test patch is accepted.");
        var region = new TextRegion("ABCD", lettering) {
            Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, lettering.Width, lettering.Height),
                new Rectangle(0, 0, lettering.Width, lettering.Height), delivered)),
            StyleSupport = new OwnershipMask(lettering, support) };
        var neighbor = new TextRegion("neighbor", new Rectangle(13, 32, 5, 48));
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" }) with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var prepared = overlay.PrepareCaptionStylesAsync(frame, new[] { region, neighbor }, new[] { "test", "" },
                new SourceStyleEvidence?[] { new(Foreground: Colors.Black, LetterHeight: 48,
                    Footprint: new System.Windows.Rect(lettering.X, lettering.Y, lettering.Width, lettering.Height)), null },
                profile, default).GetAwaiter().GetResult();
            Require(prepared.Evidence[0] is { PatchEvidence: true, Foreground: var foreground, Footprint: { } footprint }
                && foreground == Colors.White && footprint.Left == lettering.Left,
                "A neighboring text region cannot contaminate patch colour or change the source footprint.");
        }
        finally { overlay.Clear(); overlay.Close(); InpaintedArt.Clear(); }
    }

    private static void CheckCleaningPreparationTiming()
    {
        const int width = 1024, height = 768;
        using var source = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(source)) graphics.Clear(System.Drawing.Color.FromArgb(40, 80, 120));
        using var patch = new Bitmap(128, 128, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(patch)) graphics.Clear(System.Drawing.Color.FromArgb(50, 90, 130));
        using var stream = new MemoryStream(); patch.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 96, y = 96, png = Convert.ToBase64String(stream.ToArray()) }));
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { maskKind = "glyph", tileCount = 1,
            contextBounds = new[] { 0, 0, width, height }, maskSha256 = new string('c', 64), version = "timing-v1" }));
        var lettering = new Rectangle(100, 100, 120, 120);
        var state = InpaintedArt.Accept(source, lettering, payload.RootElement, metadata.RootElement, new string('d', 64));
        Require(state is PatchState.Delivered, "The timing fixture has a valid bounded context patch.");
        var region = new TextRegion("日本語", lettering) { Cover = RegionCover.Single(new CoverPart(
            new Rectangle(0, 0, 120, 120), new Rectangle(0, 0, 120, 120), state, Cleaning: new("glyph", 1, null))) };
        var pixels = new byte[width * height * 4];
        var bits = source.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length); } finally { source.UnlockBits(bits); }
        BitmapSource Frame()
        {
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze(); return frame;
        }
        var original = Frame();
        var cold = Stopwatch.StartNew();
        var proof = Task.Run(() => InpaintedArt.Prepare(original, new[] { region }, default)).GetAwaiter().GetResult();
        cold.Stop();
        Require(proof.Contexts == 1 && proof.Pixels == 786_432 && proof.ThreadId != Environment.CurrentManagedThreadId
            && cold.ElapsedMilliseconds < 1500,
            $"One786432px context is prepared off dispatcher within1500ms; got {cold.Elapsed.TotalMilliseconds:F1}ms.");
        var reused = Stopwatch.StartNew();
        var warm = Task.Run(() => InpaintedArt.Prepare(original, new[] { region }, default)).GetAwaiter().GetResult();
        reused.Stop();
        Require(warm.Contexts == 0 && warm.Pixels == 0 && reused.ElapsedMilliseconds < 150,
            $"Reused immutable-frame proofs perform zero pixel work within150ms; got {reused.Elapsed.TotalMilliseconds:F1}ms.");
        pixels[0] ^= 1;
        var changed = Frame();
        var rejected = Task.Run(() => InpaintedArt.Prepare(changed, new[] { region }, default)).GetAwaiter().GetResult();
        var rejectedAgain = Task.Run(() => InpaintedArt.Prepare(changed, new[] { region }, default)).GetAwaiter().GetResult();
        Require(rejected.Contexts == 1 && rejected.Pixels == 786_432 && rejectedAgain.Contexts == 0
            && InpaintedArt.Find(((PatchState.Delivered)state).ArtKey, pixels, width, height, lettering, changed) is null,
            "A changed context is rejected once and its failed immutable proof prevents repeated hashing.");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel(); bool cancelled = false;
        try { InpaintedArt.Prepare(original, new[] { region }, cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Context preparation honors cancellation even when its frame was already proved.");
        Console.WriteLine($"cleaning-prepare: pixels={proof.Pixels} coldMs={cold.Elapsed.TotalMilliseconds:F1} reusedMs={reused.Elapsed.TotalMilliseconds:F1} reusedPixels={warm.Pixels}");
        InpaintedArt.Clear();
    }

    private static void CheckCleaningPreparationBudget()
    {
        using var patch = new Bitmap(2, 2, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(patch)) graphics.Clear(System.Drawing.Color.FromArgb(50, 90, 130));
        using var stream = new MemoryStream(); patch.Save(stream, ImageFormat.Png);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 100, y = 100, png = Convert.ToBase64String(stream.ToArray()) }));
        var lettering = new Rectangle(100, 100, 1, 1);
        TextRegion Accepted(Bitmap source, int contextX, int contextWidth, int contextHeight, int number)
        {
            using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { maskKind = "glyph", tileCount = 0,
                contextBounds = new[] { contextX, 0, contextWidth, contextHeight }, maskSha256 = new string('c', 64), version = "budget-v1" }));
            var state = InpaintedArt.Accept(source, lettering, payload.RootElement, metadata.RootElement, number.ToString("x64"));
            Require(state is PatchState.Delivered, "Every bounded context fixture patch is valid.");
            return new TextRegion("日本語", lettering) { Cover = RegionCover.Single(new CoverPart(
                new Rectangle(0, 0, 1, 1), new Rectangle(0, 0, 1, 1), state, Cleaning: new("glyph", 0, null))) };
        }
        (BitmapSource Frame, byte[] Pixels) Frame(Bitmap source)
        {
            var pixels = new byte[source.Width * source.Height * 4];
            var bits = source.LockBits(new Rectangle(0, 0, source.Width, source.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length); } finally { source.UnlockBits(bits); }
            var image = BitmapSource.Create(source.Width, source.Height, 96, 96, PixelFormats.Bgra32, null, pixels, source.Width * 4);
            image.Freeze(); return (image, pixels);
        }
        InpaintedArt.Clear();
        using (var source = new Bitmap(128, 128, PixelFormat.Format32bppArgb))
        {
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(System.Drawing.Color.FromArgb(40, 80, 120));
            var regions = new TextRegion[512];
            for (int index = 0; index < regions.Length; index++) regions[index] = Accepted(source, 0, 128, 128, index);
            var frame = Frame(source);
            var timer = Stopwatch.StartNew();
            var prepared = Task.Run(() => InpaintedArt.Prepare(frame.Frame, regions, default)).GetAwaiter().GetResult();
            timer.Stop();
            Require(prepared.Contexts == 1 && prepared.Pixels == 16_384 && prepared.Unproved == 0
                && prepared.ThreadId != Environment.CurrentManagedThreadId && timer.ElapsedMilliseconds < 1000,
                "All512 valid patches sharing a context hash exactly16384 pixels once off dispatcher within1000ms.");
            for (int index = 0; index < regions.Length; index++)
                Require(InpaintedArt.Find(((PatchState.Delivered)regions[index].Cover.Parts[0].Patch).ArtKey,
                    frame.Pixels, 128, 128, lettering, frame.Frame) is not null, "Every shared-context patch has its own valid proof.");
            Console.WriteLine($"cleaning-prepare-shared: patches=512 contexts={prepared.Contexts} pixels={prepared.Pixels} coldMs={timer.Elapsed.TotalMilliseconds:F1}");
        }
        InpaintedArt.Clear();
        using (var source = new Bitmap(2004, 2000, PixelFormat.Format32bppArgb))
        {
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(System.Drawing.Color.FromArgb(40, 80, 120));
            var regions = new TextRegion[5];
            for (int index = 0; index < regions.Length; index++) regions[index] = Accepted(source, index, 2000, 2000, index);
            var frame = Frame(source);
            var cold = Stopwatch.StartNew();
            var first = Task.Run(() => InpaintedArt.Prepare(frame.Frame, regions, default)).GetAwaiter().GetResult();
            cold.Stop();
            Require(InpaintedArt.MaximumPreparationPixels == 16_000_000 && first.Contexts == 4 && first.Pixels == 16_000_000
                && first.Unproved == 1 && first.ThreadId != Environment.CurrentManagedThreadId && cold.ElapsedMilliseconds < 1000,
                $"Five4MP contexts stop at16MP and report one unproved within1000ms; got {cold.Elapsed.TotalMilliseconds:F1}ms.");
            var pending = (PatchState.Delivered)regions[4].Cover.Parts[0].Patch;
            Require(InpaintedArt.Find(pending.ArtKey, frame.Pixels, 2004, 2000, lettering, frame.Frame) is null,
                "A context beyond the budget is not admitted to drawing before it is proved.");
            Require(InpaintedArt.PreparedRevision(frame.Frame) == 4,
                "The first four admitted proofs have literal revision4.");
            var second = Task.Run(() => InpaintedArt.Prepare(frame.Frame, regions, default)).GetAwaiter().GetResult();
            Require(second.Contexts == 1 && second.Pixels == 4_000_000 && second.Unproved == 0
                && InpaintedArt.PreparedRevision(frame.Frame) == 5
                && InpaintedArt.Find(pending.ArtKey, frame.Pixels, 2004, 2000, lettering, frame.Frame) is not null,
                "The next preparation resumes the remaining4MP without hashing the first16MP again.");
            var reused = Stopwatch.StartNew();
            var warm = Task.Run(() => InpaintedArt.Prepare(frame.Frame, regions, default)).GetAwaiter().GetResult();
            reused.Stop();
            Require(warm.Contexts == 0 && warm.Pixels == 0 && warm.Unproved == 0 && reused.ElapsedMilliseconds < 50,
                $"A fully proved frame reuses zero pixels within50ms; got {reused.Elapsed.TotalMilliseconds:F1}ms.");
            var liveFrame = Frame(source).Frame;
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                // The last region holds a caption with one coloured word, away from the art.
                regions = regions.Append(new TextRegion("日本語", new Rectangle(600, 600, 400, 300), TextCompleteness: SourceCompleteness.Complete,
                    MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
                var targets = Enumerable.Repeat("test", regions.Length - 1).Append("สวัสดีทุกคน").ToArray();
                var evidence = new SourceStyleEvidence?[regions.Length];
                var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
                var styles = overlay.PrepareCaptionStylesAsync(liveFrame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
                Require(styles.PendingInpaint && InpaintedArt.PreparedRevision(liveFrame) == 4,
                    "The first production preparation leaves the fifth context pending.");
                var accents = new System.Collections.Generic.IReadOnlyList<EmphasisSpan>?[regions.Length];
                accents[^1] = new[] { new EmphasisSpan("日本", "สวัสดี", 0, System.Windows.Media.Colors.DeepPink) };
                styles = styles with { Emphasis = accents };
                bool Coloured() => ((System.Windows.Controls.Canvas)overlay.Content).Children.OfType<System.Windows.Controls.Border>()
                    .Any(border => Equals(border.Tag, regions.Length - 1) && border.Child is System.Windows.Controls.TextBlock text
                        && text.TextEffects?.Any(effect => effect.Foreground is System.Windows.Media.SolidColorBrush { Color: var colour }
                            && colour == System.Windows.Media.Colors.DeepPink) == true);
                overlay.RenderPrepared(new Rectangle(0, 0, 2004, 2000), regions, targets, SubtitleStyle.Overlay,
                    evidence, frame: liveFrame, captionStyle: profile, preparedCaptions: styles);
                var generation = typeof(SubtitleOverlay).GetField("renderGeneration",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                long initialRender = (long)generation.GetValue(overlay)!;
                Require(Coloured(), "The first render draws the coloured word.");
                var deadline = Stopwatch.StartNew();
                while ((InpaintedArt.PreparedRevision(liveFrame) < 5 || (long)generation.GetValue(overlay)! == initialRender)
                    && deadline.ElapsedMilliseconds < 5000)
                {
                    var pump = new System.Windows.Threading.DispatcherFrame();
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                    timer.Tick += (_, _) => { timer.Stop(); pump.Continue = false; };
                    timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(pump);
                }
                Require(InpaintedArt.PreparedRevision(liveFrame) == 5 && (long)generation.GetValue(overlay)! > initialRender,
                    "Rendering a pending production preparation proves the remaining context and rerenders automatically.");
                Require(Coloured(), "The automatic rerender keeps the coloured word.");
            }
            finally { overlay.Clear(); overlay.Close(); }
            Console.WriteLine($"cleaning-prepare-budget: pixels={first.Pixels} unproved={first.Unproved} coldMs={cold.Elapsed.TotalMilliseconds:F1} resumedPixels={second.Pixels} reusedMs={reused.Elapsed.TotalMilliseconds:F1}");
        }
        InpaintedArt.Clear();
    }
}
