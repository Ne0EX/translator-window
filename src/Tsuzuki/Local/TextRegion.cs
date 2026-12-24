using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tsuzuki.Local;

public enum SourceCompleteness { Unknown, Complete, Incomplete }
public enum PassageMembershipEvidence { Unknown, IndependentDetection, ObservedContainerConnection, SourceAnnotation, NativeParagraph, SharedLettering }
public enum PassageMembershipConfidence { Unknown, Confirmed }

internal enum PatchFailure { Disabled, WeightsMissing, LoadFailed, NotProduced, InferenceFailed, Rejected, ArtUnavailable, DeadlineExceeded }
internal enum SourceTextDisposition { None, LatinKept, LatinMixed }
internal sealed record TitleSubstitution(string From, string To, double Score, double BeamScore, string Source);
internal sealed record SourceTextLine(string Text, Rectangle Bounds, bool Vertical);
internal sealed record ScriptEvidence(string OriginalText, string JapaneseRead, string LatinRead, string Decision);

internal static class SourceScriptCrossCheck
{
    internal static Bitmap CropPixels(byte[] pixels, int width, int height, Rectangle bounds, float dpiX, float dpiY)
    {
        if (width <= 0 || height <= 0 || pixels.LongLength != (long)width * height * 4
            || bounds.Width <= 0 || bounds.Height <= 0 || !new Rectangle(0,0,width,height).Contains(bounds))
            throw new ArgumentException("Script crop must be inside the packed source frame.", nameof(bounds));
        var crop = new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format32bppArgb);
        try
        {
            crop.SetResolution(dpiX,dpiY);
            var data=crop.LockBits(new Rectangle(Point.Empty,bounds.Size),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
            try { for(int y=0;y<bounds.Height;y++) Marshal.Copy(pixels,((bounds.Y+y)*width+bounds.X)*4,
                data.Scan0+y*data.Stride,bounds.Width*4); }
            finally { crop.UnlockBits(data); }
            return crop;
        }
        catch { crop.Dispose(); throw; }
    }

    internal static Rectangle TrimPlainBorder(byte[] pixels, int width, int height, int padding)
    {
        var full = new Rectangle(0,0,width,height);
        if (width <= 0 || height <= 0 || padding < 0 || pixels.LongLength != (long)width * height * 4) return full;
        bool Ground(int at) => pixels[at*4] == pixels[0] && pixels[at*4+1] == pixels[1]
            && pixels[at*4+2] == pixels[2] && pixels[at*4+3] == pixels[3];
        if (!Ground(width-1) || !Ground((height-1)*width) || !Ground(width*height-1)) return full;
        int left=width,right=-1,top=height,bottom=-1;
        for(int y=0;y<height;y++) for(int x=0;x<width;x++)
            if(!Ground(y*width+x)) {left=Math.Min(left,x);right=Math.Max(right,x);top=Math.Min(top,y);bottom=Math.Max(bottom,y);}
        if(right<left || left<padding || top<padding || right+padding>=width || bottom+padding>=height) return full;
        return Rectangle.FromLTRB(left-padding,top-padding,right+padding+1,bottom+padding+1);
    }

    internal static bool PossibleLatin(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 262144
            || pixels.LongLength != (long)width * height * 4) return false;
        var gray = new byte[width * height]; var histogram = new int[256];
        long total = 0;
        for (int i = 0; i < gray.Length; i++)
        {
            int value = (77 * pixels[i * 4 + 2] + 150 * pixels[i * 4 + 1] + 29 * pixels[i * 4]) >> 8;
            gray[i] = (byte)value; histogram[value]++; total += value;
        }
        long weight = 0, sum = 0; double best = 0; int threshold = 0;
        for (int i = 0; i < 255; i++)
        {
            weight += histogram[i]; sum += (long)i * histogram[i];
            if (weight == 0 || weight == gray.Length) continue;
            double gap = sum / (double)weight - (total - sum) / (double)(gray.Length - weight);
            double score = weight * (double)(gray.Length - weight) * gap * gap;
            if (score > best) { best = score; threshold = i; }
        }
        if (best == 0) return false;
        var visited = new bool[gray.Length]; var queue = new int[gray.Length];
        foreach (bool dark in new[] { true, false })
        {
            Array.Clear(visited); var glyphs = new List<(int Width, int Height)>();
            bool Ink(int i) => (gray[i] <= threshold) == dark;
            for (int start = 0; start < gray.Length; start++)
            {
                if (visited[start] || !Ink(start)) continue;
                int head = 0, tail = 1, left = width, right = 0, top = height, bottom = 0;
                queue[0] = start; visited[start] = true;
                while (head < tail)
                {
                    int at = queue[head++], x = at % width, y = at / width;
                    left = Math.Min(left,x); right = Math.Max(right,x); top = Math.Min(top,y); bottom = Math.Max(bottom,y);
                    for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                        int next = ny * width + nx;
                        if (!visited[next] && Ink(next)) { visited[next] = true; queue[tail++] = next; }
                    }
                }
                if (left > 0 && top > 0 && right < width - 1 && bottom < height - 1 && bottom - top >= 2 && tail >= 4)
                    glyphs.Add((right-left+1,bottom-top+1));
            }
            if (glyphs.Count < 4) continue;
            double scale = glyphs.Select(g => g.Height).Order().ElementAt(glyphs.Count / 2);
            var repeated = glyphs.Where(g => g.Height >= scale / 1.8 && g.Height <= scale * 1.8).ToArray();
            // Half-em Latin shapes versus square CJK cells: the midpoint is a cost trigger, never script proof.
            // A mixed-script row may have only one Latin word; presence, not a majority, warrants checking.
            if (repeated.Count(g => g.Width * 4 <= g.Height * 3) >= 4)
                return true;
        }
        return false;
    }

    internal static bool NeedsLatinWitness(IReadOnlyList<TextRegion> japanese, IReadOnlyList<TextRegion> latin)
        => latin.Any(line => line.Text.Count(char.IsLetter) >= 4)
            && japanese.Where(line => line.Text.Any(c => char.IsLetter(c)
                && c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff'))
                .All(line => line.Text.Length == 1 && latin.Any(other => other.Bounds.Contains(line.Bounds)));

    internal static IReadOnlyList<TextRegion> Apply(TextRegion original, IReadOnlyList<TextRegion> japanese,
        IReadOnlyList<TextRegion> latin)
    {
        static string Letters(string value)
        {
            var words = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // A leading single-letter icon is not evidence about the following word's script.
            if (words.Length>1 && words[0].Length==1 && words[1].Count(char.IsLetter)>=4) words=words[1..];
            return new(string.Concat(words).Where(c => c is >= 'a' and <= 'z').ToArray());
        }
        static bool HasJapanese(string value) => value.Any(c => char.IsLetter(c)
            && c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff');
        static int Distance(string a, string b)
        {
            int[] row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
            {
                var next = new int[b.Length + 1]; next[0] = i;
                for (int j = 1; j <= b.Length; j++) next[j] = Math.Min(Math.Min(next[j - 1] + 1, row[j] + 1), row[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                row = next;
            }
            return row[^1];
        }
        static bool Agrees(string a, string b) => a.Length is >= 4 and <= 512 && b.Length is >= 4 and <= 512
            && (Distance(a,b)*8<=Math.Max(a.Length,b.Length) || a.StartsWith(b,StringComparison.Ordinal) || b.StartsWith(a,StringComparison.Ordinal));
        var agreed = latin.Where(line => {
            string a = Letters(line.Text);
            if (a.Length < 4 || HasJapanese(line.Text)) return false;
            var peers = japanese.Where(other => other.Bounds.IntersectsWith(line.Bounds)).ToArray();
            string b = Letters(string.Concat(peers.Select(other => other.Text)));
            // Reuse the independent-reading allowance: at most one edited letter in eight.
            return Agrees(a,b);
        }).ToArray();
        if (agreed.Length == 0) return new[] { original };
        var native = japanese.Where(line => HasJapanese(line.Text)).ToArray();
        var symbols = native.Where(line => line.Text.Length == 1).ToArray();
        if (symbols.Any(line => !agreed.Any(other => other.Bounds.Contains(line.Bounds)))) return new[] { original };
        native = native.Except(symbols).ToArray();
        var proof = new ScriptEvidence(original.Text, string.Join(" | ", japanese.Select(line => line.Text)),
            string.Join(" | ", agreed.Select(line => line.Text)), native.Length == 0 ? "latin-agreement" : "mixed-script-lines");
        if (native.Length == 0)
        {
            string all = Letters(string.Concat(japanese.Select(line => line.Text)));
            string confirmed = Letters(string.Concat(agreed.Select(line => line.Text)));
            if (!Agrees(all,confirmed)) return new[] { original };
            return new[] { original with { Text = string.Join(" ", agreed.Select(line => line.Text)),
                Disposition = SourceTextDisposition.LatinKept, ScriptEvidence = proof, AccentLines = null } };
        }
        var children = native.Concat(agreed).OrderBy(line => line.Bounds.Top).ThenBy(line => line.Bounds.Left).ToArray();
        if (children.Length > 16) return new[] { original };
        return children.Select(line => {
            var bounds = line.Bounds; bounds.Offset(original.Bounds.Location);
            var local = new Rectangle(Point.Empty, bounds.Size);
            return new TextRegion(line.Text, bounds, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed) {
                Cover = RegionCover.Single(new CoverPart(local, local, new PatchState.NotNeeded())),
                Disposition = TextRegion.ClassifySourceText(line.Text, "ja"), ScriptEvidence = proof };
        }).ToArray();
    }
}

/// <summary>Whether the worker rebuilt the art under one piece of lettering. Pending exists only during progress; a final
/// reply ends every needed patch Delivered (ArtKey proves the source pixels) or Missing with its reason.</summary>
internal abstract record PatchState
{
    private protected PatchState() { }
    internal sealed record NotNeeded : PatchState;
    internal sealed record Pending : PatchState;
    internal sealed record Delivered(string ArtKey) : PatchState;
    internal sealed record Missing(PatchFailure Reason, string? Detail = null) : PatchState;
}

/// <summary>Core is the detected box; Lettering the outline-inclusive box the worker tested. Both are relative to the
/// owning region's Bounds origin, so a scrolled region carries its cover unchanged.</summary>
internal sealed record CleaningInfo(string MaskKind, int TileCount, string? Fallback);
internal sealed record CoverPart(Rectangle Core, Rectangle Lettering, PatchState Patch,
    string? CleaningMaskRef = null, CleaningInfo? Cleaning = null);

internal sealed record RegionCover(IReadOnlyList<CoverPart> Parts)
{
    // Native OCR, fixtures and workers that do not report patch needs.
    internal static RegionCover Unassessed { get; } = new(Array.Empty<CoverPart>());

    internal static RegionCover Single(CoverPart part) => new(new[] { part });

    internal static RegionCover Merge(RegionCover first, Rectangle firstBounds, RegionCover second, Rectangle secondBounds,
        Rectangle merged) => new(Rebase(first, firstBounds, merged).Concat(Rebase(second, secondBounds, merged)).ToArray());

    private static IEnumerable<CoverPart> Rebase(RegionCover cover, Rectangle from, Rectangle to)
    {
        int dx = from.X - to.X, dy = from.Y - to.Y;
        Rectangle Shift(Rectangle box) => new(box.X + dx, box.Y + dy, box.Width, box.Height);
        return cover.Parts.Select(part => part with { Core = Shift(part.Core), Lettering = Shift(part.Lettering) });
    }

    public bool Equals(RegionCover? other) => other is not null && Parts.SequenceEqual(other.Parts);
    public override int GetHashCode() => Parts.Aggregate(Parts.Count, (hash, part) => HashCode.Combine(hash, part));
}

public sealed record TextRegion(string Text, Rectangle Bounds,
    string? PassageId = null, int PassageOrder = 0, int PassageCount = 1,
    SourceCompleteness TextCompleteness = SourceCompleteness.Unknown,
    SourceCompleteness ContainerCompleteness = SourceCompleteness.Unknown,
    PassageMembershipEvidence MembershipEvidence = PassageMembershipEvidence.Unknown,
    PassageMembershipConfidence MembershipConfidence = PassageMembershipConfidence.Unknown,
    string? SourceAssociationId = null, Rectangle? SourceEvidenceBounds = null)
{
    internal TitleSubstitution? TitleSubstitution { get; init; }
    // The original stays: the reading is too unsure (UNSURE_READING in local-ocr/worker.py), or the second look failed.
    internal bool TitleUnreadable { get; init; }
    internal bool SecondLookFailed { get; init; }
    internal double? RecognitionScore { get; init; }
    // Bounds are relative to the region, so verified scroll reuse retains the line geometry.
    internal SourceTextLine[]? AccentLines { get; init; }
    internal ScriptEvidence? ScriptEvidence { get; init; }
    // Only verified source movement may retain an already complete passage outside the view.
    internal string? VerifiedPassageContext { get; init; }
    internal bool StripOnly { get; init; }
    // Not part of ContentRevision: a patch arriving never retranslates.
    internal RegionCover Cover { get; init; } = RegionCover.Unassessed;
    internal OwnershipMask? Ownership { get; init; }
    internal OwnershipMask? StyleSupport { get; init; }
    internal string? OwnershipReason { get; init; }
    internal SourceTextDisposition Disposition { get; init; }
    internal bool KeepOriginal => TitleUnreadable || Disposition == SourceTextDisposition.LatinKept;
    internal string KeptReason => Disposition == SourceTextDisposition.LatinKept ? "latin-kept" : SecondLookFailed ? "title-unreadable" : "unsure-reading";
    internal string? LatinDisposition => Disposition switch {
        SourceTextDisposition.LatinKept => "latin-kept", SourceTextDisposition.LatinMixed => "latin-mixed", _ => null
    };
    internal string MaskKind
    {
        get
        {
            bool cleaned = false, glyph = false;
            foreach (var part in Cover.Parts)
                if (part.Cleaning is { } final)
                { if (final.MaskKind == "seg") return "seg"; glyph |= final.MaskKind == "glyph"; cleaned = true; }
            return cleaned ? glyph ? "glyph" : "rect" : Ownership?.HasLabels == true ? Ownership.Kind : "rect";
        }
    }
    public string ContentRevision => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        $"{Text}\0{(PassageId is null ? "independent" : "group")}\0{PassageOrder}\0{PassageCount}\0{TextCompleteness}\0{ContainerCompleteness}\0{MembershipEvidence}\0{MembershipConfidence}\0{SourceAssociationId}\0{TitleUnreadable}\0{TitleSubstitution?.To}")));

    internal static bool IsJapanese(string language) => language.Equals("ja", StringComparison.OrdinalIgnoreCase)
        || language.StartsWith("ja-", StringComparison.OrdinalIgnoreCase);

    internal static SourceTextDisposition ClassifySourceText(string text, string language)
    {
        if (!IsJapanese(language) || string.IsNullOrWhiteSpace(text)) return SourceTextDisposition.None;
        bool pauseMarksOnly = true;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            // Explicit pause marks plus fullwidth, halfwidth, small and vertical presentation equivalents.
            if (rune.Value is '.' or '…' or '・' or '･' or '·' or '。' or '．' or '﹒' or '｡' or '︒' or '︙') continue;
            pauseMarksOnly = false;
            break;
        }
        // Reuse the ASCII "..." kept-source path: preserve marks verbatim, with no caption or erase.
        if (pauseMarksOnly) return SourceTextDisposition.LatinKept;
        int japanese = 0, characters = 0;
        bool latin = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            characters++;
            int value = rune.Value;
            if (value != 0x301C && (value is >= 0x3000 and <= 0x30FF or >= 0x31F0 and <= 0x31FF
                or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
                or >= 0xFF61 and <= 0xFF9F or >= 0x1B000 and <= 0x1B16F
                or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x323AF)) japanese++;
            else if (Rune.IsLetter(rune) && (value is >= 0x0041 and <= 0x024F
                or >= 0x1E00 and <= 0x1EFF or >= 0xFF21 and <= 0xFF5A)) latin = true;
        }
        if (japanese > 0 && System.Text.RegularExpressions.Regex.IsMatch(text, @"\d[\p{P}\p{S}]\d"))
            return latin ? SourceTextDisposition.LatinMixed : SourceTextDisposition.None;
        if (japanese == 0 || japanese <= 2 && japanese * 5 < characters)
            return SourceTextDisposition.LatinKept;
        return latin ? SourceTextDisposition.LatinMixed : SourceTextDisposition.None;
    }

    // Keep indices and bounds: kept source remains an obstacle for every neighboring caption and cover.
    internal static IReadOnlyList<TextRegion> ClassifySourceText(IReadOnlyList<TextRegion> regions, string language)
    {
        TextRegion[]? classified = null;
        for (int i = 0; i < regions.Count; i++)
        {
            var disposition = ClassifySourceText(regions[i].Text, language);
            if (regions[i].Disposition == disposition) continue;
            classified ??= regions.ToArray();
            classified[i] = regions[i] with { Disposition = disposition };
        }
        IReadOnlyList<TextRegion> result = classified ?? regions;
        if (!IsJapanese(language) || !result.Any(region => region.KeepOriginal && region.PassageId is not null)) return result;
        foreach (var group in result.Select((region, index) => (Region: region, Index: index))
                     .Where(item => item.Region.PassageId is not null).GroupBy(item => item.Region.PassageId))
        {
            var blocks = group.OrderBy(item => item.Region.PassageOrder).ToArray();
            // A balloon that is held back whole stays one, for the second look.
            if (!blocks.Any(item => item.Region.KeepOriginal) || blocks.All(item => item.Region.TitleUnreadable)
                || blocks.Length != blocks[0].Region.PassageCount
                || !blocks.Select(item => item.Region.PassageOrder).SequenceEqual(Enumerable.Range(0, blocks.Length))
                || blocks.Any(item => item.Region.TextCompleteness != SourceCompleteness.Complete
                    || string.IsNullOrWhiteSpace(item.Region.Text)
                    || item.Region.MembershipConfidence != PassageMembershipConfidence.Confirmed
                    || item.Region.MembershipEvidence is not (PassageMembershipEvidence.ObservedContainerConnection or PassageMembershipEvidence.SourceAnnotation))) continue;
            classified ??= regions.ToArray();
            int remaining = blocks.Count(item => !item.Region.KeepOriginal), order = 0;
            foreach (var item in blocks)
            {
                bool independent = item.Region.KeepOriginal || remaining == 1;
                classified[item.Index] = item.Region with {
                    PassageId = independent ? null : item.Region.PassageId,
                    PassageOrder = independent ? 0 : order++, PassageCount = independent ? 1 : remaining,
                    MembershipEvidence = independent ? PassageMembershipEvidence.IndependentDetection : item.Region.MembershipEvidence,
                    VerifiedPassageContext = null
                };
            }
        }
        return classified ?? result;
    }

    internal static void ValidatePassages(IReadOnlyList<TextRegion> regions)
    {
        foreach (var region in regions)
            if (region.PassageCount is < 1 or > 16 || region.PassageOrder < 0
                || region.PassageOrder >= region.PassageCount
                || region.PassageId is null && (region.PassageOrder != 0 || region.PassageCount != 1)
                || region.PassageId is not null && (string.IsNullOrWhiteSpace(region.PassageId) || region.PassageId.Length > 128)
                || !Enum.IsDefined(region.TextCompleteness) || !Enum.IsDefined(region.ContainerCompleteness)
                || !Enum.IsDefined(region.MembershipEvidence) || !Enum.IsDefined(region.MembershipConfidence)
                || region.SourceAssociationId is not null && (string.IsNullOrWhiteSpace(region.SourceAssociationId) || region.SourceAssociationId.Length > 128)
                || region.SourceEvidenceBounds is { } proof && (proof.Width <= 0 || proof.Height <= 0))
                throw new InvalidOperationException("Invalid passage membership or source evidence.");
        foreach (var group in regions.Where(region => region.PassageId is not null).GroupBy(region => region.PassageId))
            if (group.Select(region => region.PassageCount).Distinct().Count() != 1
                || group.Select(region => region.PassageOrder).Distinct().Count() != group.Count()
                || group.Count() > group.First().PassageCount)
                throw new InvalidOperationException("Inconsistent passage membership.");
    }

    public static bool[] TranslationReady(IReadOnlyList<TextRegion> regions)
    {
        ValidatePassages(regions);
        var ready = regions.Select(region => region.PassageId is null
            && region.TextCompleteness == SourceCompleteness.Complete
            && region.MembershipConfidence == PassageMembershipConfidence.Confirmed
            && region.MembershipEvidence is PassageMembershipEvidence.IndependentDetection or PassageMembershipEvidence.SourceAnnotation or PassageMembershipEvidence.NativeParagraph
            && !string.IsNullOrWhiteSpace(region.Text)).ToArray();
        foreach (var group in regions.Select((region, index) => (Region: region, Index: index))
                     .Where(item => item.Region.PassageId is not null).GroupBy(item => item.Region.PassageId))
        {
            var blocks = group.OrderBy(item => item.Region.PassageOrder).ToArray();
            bool usable = blocks.All(item => item.Region.TextCompleteness == SourceCompleteness.Complete
                && !string.IsNullOrWhiteSpace(item.Region.Text)
                && item.Region.MembershipConfidence == PassageMembershipConfidence.Confirmed
                && item.Region.MembershipEvidence is PassageMembershipEvidence.ObservedContainerConnection or PassageMembershipEvidence.SourceAnnotation or PassageMembershipEvidence.SharedLettering);
            bool complete = blocks.Length == blocks[0].Region.PassageCount
                && blocks.Select(item => item.Region.PassageOrder).SequenceEqual(Enumerable.Range(0, blocks.Length));
            bool verified = blocks.All(item => !string.IsNullOrWhiteSpace(item.Region.VerifiedPassageContext))
                && blocks.Select(item => item.Region.VerifiedPassageContext).Distinct(StringComparer.Ordinal).Count() == 1;
            foreach (var item in blocks) ready[item.Index] = usable && (complete || verified);
        }
        for (int i = 0; i < regions.Count; i++)
            if (regions[i].KeepOriginal) ready[i] = false;
        return ready;
    }

    internal static TextRegion[] RetainVerifiedAssociations(IReadOnlyList<TextRegion> regions, IReadOnlyList<TextRegion> known)
        => regions.Select(region => {
            var matches = known.Where(item => item.Bounds == region.Bounds && item.ContentRevision == region.ContentRevision).Take(2).ToArray();
            return matches.Length == 1 && matches[0].VerifiedPassageContext is { } context
                ? region with { VerifiedPassageContext = context } : region with { VerifiedPassageContext = null };
        }).ToArray();

    public static string[] Contexts(IReadOnlyList<TextRegion> regions)
    {
        bool[] ready = TranslationReady(regions);
        var contexts = new string[regions.Count];
        Array.Fill(contexts, string.Empty);
        foreach (var group in regions.Select((region, index) => (Region: region, Index: index))
                     .Where(item => item.Region.PassageId is not null).GroupBy(item => item.Region.PassageId, StringComparer.Ordinal))
        {
            var blocks = group.OrderBy(item => item.Region.PassageOrder).ToArray();
            if (!blocks.All(item => ready[item.Index])) continue;
            string passage = blocks[0].Region.VerifiedPassageContext
                ?? string.Join("\n", blocks.Select(item => $"[{item.Region.PassageOrder + 1}] {item.Region.Text}"));
            foreach (var item in blocks)
                contexts[item.Index] = $"Current block: {item.Region.PassageOrder + 1}\n{passage}";
        }
        return contexts;
    }
}

internal sealed record OcrRegionProof(Rectangle CropBounds, byte[] Hash);

public enum CaptureMode { SelectedArea, Window, Screen }

public sealed record WindowTarget(nint Handle, string Title)
{
    public override string ToString() => Title;
}

public sealed record OcrLanguage(string LanguageTag, string DisplayName)
{
    public override string ToString() => DisplayName;
}

internal static class ScrollAlignment
{
    internal const int ComicCropPadding = 8;

    internal static bool TryEstimateVerticalShift(Bitmap previous, Bitmap current, out int shift)
    {
        shift = 0;
        if (previous.Size != current.Size) return false;
        var oldData = previous.LockBits(new Rectangle(0, 0, previous.Width, previous.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var newData = current.LockBits(new Rectangle(0, 0, current.Width, current.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var (top, bottom) = FixedBands(oldData, newData, previous.Height);
            var points = new List<(int X, int Y, byte Luma)>();
            int sampleStep = Math.Max(4, (int)Math.Ceiling(Math.Max(previous.Width, previous.Height) / 320.0));
            for (int y = Math.Max(2, top + 1); y < Math.Min(previous.Height - 2, bottom - 1); y += sampleStep)
                for (int x = 2; x < previous.Width - 2; x += sampleStep)
                {
                    byte center = Luma(oldData, x, y);
                    int contrast = Math.Abs(center - Luma(oldData, x - 1, y))
                        + Math.Abs(center - Luma(oldData, x + 1, y))
                        + Math.Abs(center - Luma(oldData, x, y - 1))
                        + Math.Abs(center - Luma(oldData, x, y + 1));
                    if (contrast >= 70) points.Add((x, y, center));
                }
            if (points.Count > 1024)
            {
                int stride = (int)Math.Ceiling(points.Count / 1024.0);
                var sampled = new List<(int X, int Y, byte Luma)>(1024);
                for (int i = 0; i < points.Count; i += stride) sampled.Add(points[i]);
                points = sampled;
            }
            if (points.Count < 24) return false;

            int best = 0;
            double bestScore = 0, runnerUpScore = 0;
            // Fixed browser chrome is excluded; up to 3/4 of the scrolling band keeps a quarter of it overlapping.
            int maxShift = (bottom - top) * 3 / 4;
            for (int dy = -maxShift; dy <= maxShift; dy++)
            {
                if (Math.Abs(dy) < 4) continue;
                int matches = 0, compared = 0;
                foreach (var point in points)
                {
                    int y = point.Y + dy;
                    if (y < top || y >= bottom) continue;
                    compared++;
                    if (Math.Abs(point.Luma - Luma(newData, point.X, y)) <= 20)
                        matches++;
                }
                if (compared < Math.Max(24, points.Count * 0.3)) continue;
                double score = matches / (double)compared;
                if (score > bestScore)
                {
                    if (Math.Abs(dy - best) > 4) runnerUpScore = bestScore;
                    bestScore = score;
                    best = dy;
                }
                else if (score > runnerUpScore && Math.Abs(dy - best) > 4) runnerUpScore = score;
            }
            if (bestScore < 0.9 || bestScore - runnerUpScore < 0.08)
                return false;
            shift = best;
            return true;
        }
        finally
        {
            previous.UnlockBits(oldData);
            current.UnlockBits(newData);
        }
    }

    // Rows byte-identical at the same position, scanned inward from the top and bottom: the non-scrolling chrome.
    private static (int Top, int Bottom) FixedBands(BitmapData a, BitmapData b, int height)
    {
        int rowBytes = Math.Abs(a.Stride) < Math.Abs(b.Stride) ? Math.Abs(a.Stride) : Math.Abs(b.Stride);
        var rowA = new byte[rowBytes];
        var rowB = new byte[rowBytes];
        bool Same(int y)
        {
            Marshal.Copy(IntPtr.Add(a.Scan0, y * a.Stride), rowA, 0, rowBytes);
            Marshal.Copy(IntPtr.Add(b.Scan0, y * b.Stride), rowB, 0, rowBytes);
            return rowA.AsSpan().SequenceEqual(rowB);
        }
        int top = 0, bottom = height;
        while (top < height && Same(top)) top++;
        while (bottom > top && Same(bottom - 1)) bottom--;
        return (top, bottom);
    }

    internal static (int Top, int Bottom)? ScrolledFixedBands(Bitmap previous, Bitmap current)
    {
        if (ReferenceEquals(previous, current) || !TryEstimateVerticalShift(previous, current, out _)) return null;
        var image = new Rectangle(0, 0, current.Width, current.Height);
        var oldData = previous.LockBits(image, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var newData = current.LockBits(image, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bands = FixedBands(oldData, newData, current.Height);
            return bands.Top == 0 && bands.Bottom == current.Height ? null : bands;
        }
        finally { previous.UnlockBits(oldData); current.UnlockBits(newData); }
    }

    internal sealed class ChromeEvidence
    {
        private (int Top, int Bottom)? _bands;
        private byte[]? _pixels;
        private Size _size;

        // A cancelled pass may still be here when the next one starts.
        [MethodImpl(MethodImplOptions.Synchronized)]
        internal (int Top, int Bottom)? Resolve(Bitmap current, Bitmap? previous)
        {
            if (_bands is { } held && current.Size == _size
                && BandPixels(current, held).AsSpan().SequenceEqual(_pixels)) return held;
            _bands = previous is null ? null : ScrolledFixedBands(previous, current);
            _pixels = _bands is { } found ? BandPixels(current, found) : null;
            _size = current.Size;
            return _bands;
        }

        private static byte[] BandPixels(Bitmap image, (int Top, int Bottom) bands)
        {
            int rowBytes = checked(image.Width * 4);
            var result = new byte[checked(rowBytes * (bands.Top + image.Height - bands.Bottom))];
            var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                int offset = 0;
                for (int y = 0; y < image.Height; y++)
                {
                    if (y >= bands.Top && y < bands.Bottom) continue;
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), result, offset, rowBytes);
                    offset += rowBytes;
                }
                return result;
            }
            finally { image.UnlockBits(data); }
        }
    }

    internal static bool RegionsMatchAfterShift(Bitmap previous, Bitmap current,
        IReadOnlyList<TextRegion> regions, int shift)
        => TryMatchRegionsAfterShift(previous, current, regions, shift, out _, out _);

    internal static bool TryMatchRegionsAfterShift(Bitmap previous, Bitmap current,
        IReadOnlyList<TextRegion> regions, int shift, out TextRegion[] retained, out int[] indices)
    {
        retained = Array.Empty<TextRegion>();
        indices = Array.Empty<int>();
        if (previous.Size != current.Size || regions.Count == 0) return false;
        var image = new Rectangle(0, 0, current.Width, current.Height);
        var keptRegions = new List<TextRegion>();
        var keptIndices = new List<int>();
        var visibleIndices = new HashSet<int>();
        int top = 0, bottom = current.Height;
        if (shift != 0)
        {
            var oldData = previous.LockBits(image, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var newData = current.LockBits(image, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { (top, bottom) = FixedBands(oldData, newData, current.Height); }
            finally { previous.UnlockBits(oldData); current.UnlockBits(newData); }
        }
        for (int i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            var oldBounds = region.Bounds;
            var newBounds = oldBounds;
            newBounds.Offset(0, shift);
            if (newBounds.IntersectsWith(Rectangle.FromLTRB(0, top, image.Right, bottom))) visibleIndices.Add(i);
            if (oldBounds.Width <= 0 || oldBounds.Height <= 0 || !image.Contains(oldBounds)) return false;
            if (!image.Contains(newBounds)) continue;
            // The lettering may fit while its observed container or a sibling lobe is cut by the capture.
            var evidence = Rectangle.Union(oldBounds, region.SourceEvidenceBounds ?? oldBounds);
            var oldCrop = Rectangle.Inflate(evidence, ComicCropPadding, ComicCropPadding);
            var newCrop = oldCrop;
            newCrop.Offset(0, shift);
            if (region.TextCompleteness == SourceCompleteness.Incomplete
                || region.ContainerCompleteness == SourceCompleteness.Incomplete
                || oldCrop.Left <= 0 || oldCrop.Right >= image.Right
                || oldCrop.Top <= top || oldCrop.Bottom >= bottom || newCrop.Top <= top || newCrop.Bottom >= bottom) continue;
            if (!RegionHash(previous, oldBounds).AsSpan().SequenceEqual(RegionHash(current, newBounds)))
                return false;
            Rectangle? evidenceBounds = region.SourceEvidenceBounds;
            if (evidenceBounds is { } proof) { proof.Offset(0, shift); evidenceBounds = proof; }
            keptRegions.Add(region with { Bounds = newBounds, SourceEvidenceBounds = evidenceBounds,
                Ownership = shift == 0 ? region.Ownership : region.Ownership?.Shift(0, shift),
                StyleSupport = shift == 0 ? region.StyleSupport : region.StyleSupport?.Shift(0, shift) });
            keptIndices.Add(i);
        }
        var accepted = keptIndices.ToHashSet();
        foreach (var group in regions.Select((region, index) => (region, index)).GroupBy(item =>
                     (item.region.PassageId, Evidence: item.region.PassageId is null ? item.region.SourceEvidenceBounds : null,
                         Single: item.region.PassageId is null && item.region.SourceEvidenceBounds is null ? item.index : -1)))
            // Fully departed lobes keep their verified passage context; a partly visible rejected lobe vetoes the group.
            if (group.Any(item => visibleIndices.Contains(item.index) && !accepted.Contains(item.index)))
                foreach (var item in group) accepted.Remove(item.index);
        for (int i = keptIndices.Count - 1; i >= 0; i--)
            if (!accepted.Contains(keptIndices[i])) { keptRegions.RemoveAt(i); keptIndices.RemoveAt(i); }
        if (keptRegions.Count == 0) return false;
        retained = keptRegions.ToArray();
        indices = keptIndices.ToArray();
        return true;
    }

    internal static OcrRegionProof[] FingerprintOcrInputs(Bitmap bitmap, IReadOnlyList<TextRegion> regions)
        => FingerprintOcrInputs(bitmap.Size, area => RegionHash(bitmap, area), regions);

    internal static OcrRegionProof[] FingerprintOcrInputs(Size image, Func<Rectangle, byte[]> hash, IReadOnlyList<TextRegion> regions)
        => regions.Select(region => FingerprintOcrInput(image, hash, region)).ToArray();

    internal static OcrRegionProof[] ShiftOcrProofs(Bitmap previous, Bitmap current,
        IReadOnlyList<TextRegion> previousRegions, IReadOnlyList<OcrRegionProof> previousProofs,
        IReadOnlyList<int> retainedIndices, IReadOnlyList<TextRegion> retainedRegions)
    {
        if (retainedIndices.Count != retainedRegions.Count) return Array.Empty<OcrRegionProof>();
        var proofs = new OcrRegionProof[retainedRegions.Count];
        for (int i = 0; i < retainedRegions.Count; i++)
        {
            var currentProof = FingerprintOcrInput(current, retainedRegions[i]);
            int sourceIndex = retainedIndices[i];
            if ((uint)sourceIndex >= (uint)previousRegions.Count || (uint)sourceIndex >= (uint)previousProofs.Count
                || previousProofs[sourceIndex].Hash.Length == 0)
            {
                proofs[i] = currentProof with { Hash = Array.Empty<byte>() };
                continue;
            }
            var expectedPrevious = FingerprintOcrInput(previous, previousRegions[sourceIndex]);
            var oldProof = previousProofs[sourceIndex];
            var previousVisible = currentProof.CropBounds;
            previousVisible.Offset(previousRegions[sourceIndex].Bounds.X - retainedRegions[i].Bounds.X,
                previousRegions[sourceIndex].Bounds.Y - retainedRegions[i].Bounds.Y);
            bool verified = oldProof.CropBounds == expectedPrevious.CropBounds
                && oldProof.Hash.AsSpan().SequenceEqual(expectedPrevious.Hash)
                && oldProof.CropBounds.Contains(previousVisible)
                && RegionHash(previous, previousVisible).AsSpan().SequenceEqual(currentProof.Hash);
            proofs[i] = verified ? currentProof : currentProof with { Hash = Array.Empty<byte>() };
        }
        return proofs;
    }

    internal static TextRegion[] ValidateOcrProofs(Bitmap bitmap, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<OcrRegionProof> proofs)
        => ValidateOcrProofs(bitmap.Size, area => RegionHash(bitmap, area), regions, proofs);

    internal static TextRegion[] ValidateOcrProofs(Size image, Func<Rectangle, byte[]> hash, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<OcrRegionProof> proofs)
    {
        if (regions.Count != proofs.Count) return Array.Empty<TextRegion>();
        var valid = new List<TextRegion>();
        for (int i = 0; i < regions.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(regions[i].Text) || proofs[i].Hash.Length == 0) continue;
            var current = FingerprintOcrInput(image, hash, regions[i]);
            if (proofs[i].CropBounds == current.CropBounds
                && proofs[i].Hash.AsSpan().SequenceEqual(current.Hash)) valid.Add(regions[i]);
        }
        return valid.ToArray();
    }

    private static OcrRegionProof FingerprintOcrInput(Bitmap bitmap, TextRegion region)
        => FingerprintOcrInput(bitmap.Size, area => RegionHash(bitmap, area), region);

    private static OcrRegionProof FingerprintOcrInput(Size image, Func<Rectangle, byte[]> hash, TextRegion region)
    {
        var crop = Rectangle.Intersect(new Rectangle(Point.Empty, image), Rectangle.Inflate(region.SourceEvidenceBounds ?? region.Bounds, ComicCropPadding, ComicCropPadding));
        return crop.Width > 0 && crop.Height > 0
            ? new(crop, hash(crop))
            : new(crop, Array.Empty<byte>());
    }

    private static byte Luma(BitmapData data, int x, int y)
    {
        int offset = checked(y * data.Stride + x * 4);
        int pixel = Marshal.ReadInt32(IntPtr.Add(data.Scan0, offset));
        int blue = pixel & 255, green = (pixel >> 8) & 255, red = (pixel >> 16) & 255;
        return (byte)((red * 77 + green * 150 + blue * 29) >> 8);
    }

    private static byte[] RegionHash(Bitmap bitmap, Rectangle bounds)
    {
        var data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[bounds.Width * bounds.Height * 4];
            for (int y = 0; y < bounds.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes, y * bounds.Width * 4, bounds.Width * 4);
            return SHA256.HashData(bytes);
        }
        finally { bitmap.UnlockBits(data); }
    }
}
