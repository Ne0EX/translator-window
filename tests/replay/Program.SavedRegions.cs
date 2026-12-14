using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static TextRegion[] RestoreSavedRegions(RegionFixture[] regions, Drawing.Bitmap bitmap,
        string sourceLanguage, JsonElement? cleaning, JsonElement? styleSupport = null)
    {
        // The app's replay saves each region's style-support plane (not its ownership mask) beside the view.
        var supports = new OwnershipMask?[regions.Length];
        foreach (var item in styleSupport?.EnumerateArray() ?? Enumerable.Empty<JsonElement>())
        {
            int[] box = item.GetProperty("bounds").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            var bounds = new Drawing.Rectangle(box[0], box[1], box[2], box[3]);
            int scale = item.GetProperty("scale").GetInt32();
            byte[] labels = item.GetProperty("labels").GetBytesFromBase64();
            Require(scale >= 1 && labels.Length == ((bounds.Width - 1) / scale + 1) * ((bounds.Height - 1) / scale + 1),
                "A saved style-support plane must match its bounds and scale.");
            var vertical = item.GetProperty("vertical");
            var rotation = item.GetProperty("rotationDeg");
            supports[item.GetProperty("index").GetInt32()] = new OwnershipMask(bounds, labels,
                vertical.ValueKind is JsonValueKind.True or JsonValueKind.False ? vertical.GetBoolean() : null,
                rotation.ValueKind == JsonValueKind.Number ? rotation.GetDouble() : null, scale);
        }
        PatchState Patch(RegionFixture region, CoverPartFixture part)
        {
            switch (part.PatchState)
            {
                case "NotNeeded": return new PatchState.NotNeeded();
                case "Missing": return new PatchState.Missing(Enum.Parse<PatchFailure>(part.Failure!));
                case "Pending" when TextRegion.ClassifySourceText(region.RecognizedText, sourceLanguage) == SourceTextDisposition.LatinKept:
                    return new PatchState.Pending();
                case "Delivered":
                    if (cleaning is null) return new PatchState.Missing(PatchFailure.ArtUnavailable);
                    var core = part.Core.Drawing; core.Offset(region.Bounds.Drawing.Location);
                    var lettering = part.Lettering.Drawing; lettering.Offset(region.Bounds.Drawing.Location);
                    var matches = cleaning.Value.GetProperty("regions").EnumerateArray().Where(item =>
                        item.GetProperty("x").GetInt32() == core.X && item.GetProperty("y").GetInt32() == core.Y
                        && item.GetProperty("width").GetInt32() == core.Width && item.GetProperty("height").GetInt32() == core.Height
                        && item.GetProperty("text").GetString() == region.RecognizedText
                        && (part.CleaningMaskRef is null || item.TryGetProperty("cleaningMaskRef", out var mask)
                            && mask.GetString() == part.CleaningMaskRef)).ToArray();
                    Require(matches.Length == 1 && matches[0].TryGetProperty("inpaint", out _),
                        "A delivered saved part must match exactly one worker patch by core, text and mask reference.");
                    var row = matches[0];
                    Require(row.GetProperty("letteringBounds").EnumerateArray().Select(value => value.GetInt32())
                        .SequenceEqual(new[] { lettering.X, lettering.Y, lettering.Width, lettering.Height }),
                        "Saved patch lettering geometry must match the published cover.");
                    var accepted = InpaintedArt.Accept(bitmap, lettering, row.GetProperty("inpaint"),
                        row.TryGetProperty("cleaning", out var metadata) ? metadata : null, part.CleaningMaskRef);
                    Require(accepted is PatchState.Delivered, "The saved patch must validate against its source pixels.");
                    return accepted;
                default: throw new InvalidDataException("A saved final view must have completed patch states except kept Latin parts.");
            }
        }
        return TextRegion.ClassifySourceText(regions.Select((region, index) => new TextRegion(region.RecognizedText, region.Bounds.Drawing,
            region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness, region.ContainerCompleteness,
            region.MembershipEvidence, region.MembershipConfidence, region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing) {
            Cover = new RegionCover((region.CoverParts ?? []).Select(part => new CoverPart(part.Core.Drawing,
                part.Lettering.Drawing, Patch(region, part), part.CleaningMaskRef, part.Cleaning)).ToArray()),
            TitleUnreadable = region.TitleUnreadable, TitleSubstitution = region.TitleSubstitution,
            RecognitionScore = region.RecognitionScore, ScriptEvidence = region.ScriptEvidence, StyleSupport = supports[index],
            AccentLines = region.AccentLines?.Select(line => new SourceTextLine(line.Text, line.Bounds.Drawing, line.Vertical)).ToArray()
        }).ToArray(), sourceLanguage).ToArray();
    }
}
