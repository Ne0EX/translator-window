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
        foreach (var (view, ids) in new[] {
            (7, new[] { "5", "6" }), (15, new[] { "2", "3", "4", "5", "6" }),
            (14, new[] { "5" }), (16, new[] { "16", "17", "18", "21" }) })
        {
            string directory = Path.Combine(view == 16 ? candidate : baseline, $"trial-{view + 1:00}");
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, $"view-{view:00}.json")));
            var root = json.RootElement;
            var saved = root.GetProperty("captions").Deserialize<SceneItem[]>(_jsonOptions)!;
            var regions = root.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!
                // OCR's saved-source control proves that the independent narration owns this residual.
                .Where(region => view != 16 || region.Id != "19").Select(region => region with {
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
            var observed = TextRegion.ClassifySourceText(regions.Select(region => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
                region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
                region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing) {
                Cover = new RegionCover((region.CoverParts ?? []).Select(part => new CoverPart(part.Core.Drawing,
                    part.Lettering.Drawing, part.PatchState == "NotNeeded" ? (PatchState)new PatchState.NotNeeded()
                        : new PatchState.Missing(PatchFailure.ArtUnavailable))).ToArray())
            }).ToArray(), "ja-comic").ToArray();
            var fixture = new ReplayCase($"split-v{view:00}", "saved-split-regression", frame.PixelWidth, frame.PixelHeight,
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
                Require(Letters(caption.Text!) == Letters(region.Translation), fixture.Id + ": preserve the complete published Thai.");
                Require((region.SourceEvidenceBounds ?? region.Bounds).Drawing.IntersectsWith(caption.Bounds.Drawing)
                    && !result.Items.Any(item => item.Kind == "association-badge" && item.RegionId == caption.RegionId),
                    fixture.Id + ": translate in place, without a margin substitute.");
                Require(!captions.Any(other => other != caption && other.Bounds.Drawing.IntersectsWith(caption.Bounds.Drawing)),
                    fixture.Id + ": restored passage captions must not overlap.");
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
            Console.WriteLine($"PASS saved split v{view:00}: complete local captions, passage boundaries and no overlap.");
        }
    }
}
