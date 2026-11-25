using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    // Private saved pixels and published Thai; no OCR, translation, patch inference or semantic redistribution.
    private static void CheckSplitSources(string[] args, string candidate)
    {
        string baseline = Value(args, "--split-baseline") ?? throw new ArgumentException("--split-baseline is required.");
        foreach (var (view, expectedIds) in new[] {
            (7, new[] { "5", "6" }), (15, new[] { "2", "3", "4", "5", "6" }),
            (14, new[] { "5" }), (16, new[] { "16", "17", "18", "20" }),
            (5, new[] { "8" }), (8, new[] { "13", "25", "30", "33" }),
            (23, new[] { "16" }), (17, new[] { "3", "4", "5" }) })
        foreach (string export in view is 5 or 8 or 23 ? new[] { baseline, candidate }
            : new[] { view == 16 ? candidate : baseline })
        {
            string directory = Path.Combine(export, $"trial-{view + 1:00}");
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, $"view-{view:00}.json")));
            var root = json.RootElement;
            var saved = root.GetProperty("captions").Deserialize<SceneItem[]>(_jsonOptions)!;
            var original = root.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!;
            bool oldResidual = view == 16 && original.Any(region => region.Id == "19" && region.Bounds == new Box(2765, 273, 138, 476));
            var ids = oldResidual ? new[] { "16", "17", "18", "21" } : expectedIds;
            var regions = original
                // OCR's saved-source control proves that the independent narration owns this residual.
                .Where(region => !oldResidual || region.Id != "19")
                .Select(region => region with {
                    Translation = TextRegion.ClassifySourceText(region.RecognizedText, "ja-comic") == SourceTextDisposition.LatinKept ? ""
                        : string.IsNullOrWhiteSpace(region.Translation)
                        ? CaptionText(saved.SingleOrDefault(item => item.Kind == "caption" && item.RegionId == region.Id)?.Text)
                            .Replace("\r", "").Replace("\n", "") : region.Translation
                }).ToArray();
            var decoded = new FormatConvertedBitmap(new BitmapImage(new Uri(Path.GetFullPath(Path.Combine(directory,
                root.GetProperty("capturedViewEvidence").GetString()!)))), PixelFormats.Bgra32, null, 0);
            var frame = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, 96, 96, PixelFormats.Bgra32,
                null, Pixels(decoded), decoded.PixelWidth * 4);
            frame.Freeze();
            using var bitmap = new Drawing.Bitmap(Path.GetFullPath(Path.Combine(directory,
                root.GetProperty("capturedViewEvidence").GetString()!)));
            string cleaningPath = Path.Combine(directory, $"view-{view:00}.cleaning-worker.json");
            using var cleaning = File.Exists(cleaningPath) ? JsonDocument.Parse(File.ReadAllText(cleaningPath)) : null;
            InpaintedArt.Clear();
            PatchState Patch(RegionFixture region, CoverPartFixture part)
            {
                if (part.PatchState == "NotNeeded") return new PatchState.NotNeeded();
                if (part.PatchState == "Delivered" && cleaning is not null)
                    foreach (var item in cleaning.RootElement.GetProperty("regions").EnumerateArray())
                        if (item.TryGetProperty("cleaningMaskRef", out var mask) && mask.GetString() == part.CleaningMaskRef
                            && item.TryGetProperty("inpaint", out var patch))
                        {
                            var lettering = part.Lettering.Drawing;
                            lettering.Offset(region.Bounds.Drawing.Location);
                            var accepted = InpaintedArt.Accept(bitmap, lettering, patch);
                            Require(accepted is PatchState.Delivered, "The saved patch must validate against its source pixels.");
                            return accepted;
                        }
                return new PatchState.Missing(PatchFailure.ArtUnavailable);
            }
            var observed = TextRegion.ClassifySourceText(regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
                region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
                region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing) {
                Cover = new RegionCover((region.CoverParts ?? []).Select(part => new CoverPart(part.Core.Drawing,
                    part.Lettering.Drawing, Patch(region, part))).ToArray())
            }).ToArray(), "ja-comic").ToArray();
            var fixture = new ReplayCase($"split-v{view:00}-{(export == baseline ? "baseline" : "candidate")}", "saved-split-regression", frame.PixelWidth, frame.PixelHeight,
                96, 1, "ja-comic", "th", "local-capture", regions, [], [], [], AutoStyle: true);
            var result = Replay(fixture, frame, observedRegions: observed);
            if (Value(args, "--diagnostics") is { } diagnostics)
                WriteDiagnostics(diagnostics, fixture, frame, result, "saved-split-regression");
            var captions = result.Items.Where(item => item.Kind == "caption" && ids.Contains(item.RegionId)).ToArray();
            Require(captions.Length == ids.Length, fixture.Id + ": every restored block must receive a caption.");
            foreach (var caption in captions)
            {
                var region = regions.Single(region => region.Id == caption.RegionId);
                string Letters(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
                Require(Letters(CaptionText(caption.Text)) == Letters(region.Translation), fixture.Id + ": preserve the complete published Thai.");
                Require((region.SourceEvidenceBounds ?? region.Bounds).Drawing.IntersectsWith(caption.Bounds.Drawing)
                    && !result.Items.Any(item => item.Kind == "association-badge" && item.RegionId == caption.RegionId),
                    fixture.Id + ": translate in place, without a margin substitute.");
                Require(!captions.Any(other => other != caption && other.Bounds.Drawing.IntersectsWith(caption.Bounds.Drawing)),
                    fixture.Id + ": restored passage captions must not overlap.");
                if (view == 8 && region.Id == "13" && export == baseline)
                    Require(caption.FontSize >= 17 && region.Bounds.Drawing.Contains(
                        caption.Bounds.Drawing.Left + caption.Bounds.Drawing.Width / 2,
                        caption.Bounds.Drawing.Top + caption.Bounds.Drawing.Height / 2),
                        fixture.Id + ": V9's fixed chart text must retain its source position and 17px size.");
                if (region.PassageCount > 1)
                {
                    var siblings = regions.Where(other => other.PassageId == region.PassageId).Select(other => other.Bounds.Drawing).ToArray();
                    var lobe = SubtitleLayout.ContainerArea(region.Bounds.Drawing, region.SourceEvidenceBounds!.Drawing, siblings);
                    var bounds = caption.Bounds.Drawing;
                    Require(lobe.Contains(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)
                        && !siblings.Any(other => other != region.Bounds.Drawing && other.IntersectsWith(bounds)),
                        fixture.Id + ": each caption must stay anchored to its lobe and clear sibling lettering.");
                }
            }
            if (view == 16)
            {
                var lower = captions.Single(item => item.RegionId == "18");
                var source = regions.Single(region => region.Id == "18").Bounds.Drawing;
                Require(ReadablePlacement.OnPaper(Pixels(frame), frame.PixelWidth, frame.PixelHeight, source, out int paper, out var interior)
                    && interior.Contains(lower.Bounds.Drawing)
                    && ReadablePlacement.PaperEdge(Pixels(frame), frame.PixelWidth, frame.PixelHeight, lower.Bounds.Drawing, source, paper),
                    "The actual lower-poem Thai must fit inside its paper, without painting the outline or adjacent artwork.");
                Require(lower.FontSize <= captions.Where(item => item.RegionId is "16" or "17").Max(item => item.FontSize),
                    "The constrained lower lobe must not become an oversized headline.");
            }
            if (view == 17)
            {
                var sourcePixels = Pixels(frame);
                var renderedPixels = Pixels(result.Rendered);
                for (int y = 866; y < 898; y++)
                {
                    int offset = (y * frame.PixelWidth + 2640) * 4;
                    Require(sourcePixels.AsSpan(offset, 20 * 4).SequenceEqual(renderedPixels.AsSpan(offset, 20 * 4)),
                        "The restored third block must preserve the upper notch between its lobes.");
                }
            }
            Console.WriteLine($"PASS {fixture.Id}: complete local captions, passage boundaries and no overlap.");
        }
    }
}
