using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Tsuzuki.Local;

// Semantic source excludes coordinates, source-proof locators, zoom and caption styling.
public sealed record CanonicalSourcePassage(ImmutableArray<string> Blocks, string Scope)
{
    internal string? VerifiedTitle { get; init; }
    internal bool NoSheet { get; init; }
    public const string Separator = "\n";
    public string SourceText => string.Join(Separator, Blocks);
    public string SourceRevision
    {
        get
        {
            var value = new StringBuilder().Append(Encoding.UTF8.GetByteCount(Scope)).Append(':').Append(Scope);
            foreach (var block in Blocks) value.Append(Encoding.UTF8.GetByteCount(block)).Append(':').Append(block);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
        }
    }
    internal void Validate()
    {
        if (Blocks.IsDefaultOrEmpty || Blocks.Length > 16 || string.IsNullOrWhiteSpace(Scope) || Scope.Length > 64)
            throw new ArgumentException("Invalid canonical passage scope or source blocks.");
        foreach (string block in Blocks)
            if (string.IsNullOrWhiteSpace(block) || block.Length > 4000)
                throw new ArgumentException("Canonical passage requires unchanged, complete, bounded source blocks.");
        if (SourceText.Length > 4000) throw new ArgumentException("The complete source passage exceeds the explicit input character limit.");
    }
    // ImmutableArray equality is by reference; identical source must compare equal for reuse and cache keys.
    public bool Equals(CanonicalSourcePassage? other) => other is not null && Scope == other.Scope && VerifiedTitle == other.VerifiedTitle && NoSheet == other.NoSheet
        && Blocks.AsSpan().SequenceEqual(other.Blocks.AsSpan());
    public override int GetHashCode() => HashCode.Combine(Scope, SourceText, VerifiedTitle, NoSheet);
}

// 'stop' is transport/completion evidence, not a semantic correctness verdict.
public sealed record CanonicalTranslation(CanonicalSourcePassage Source, string SourceLanguage,
    string TargetLanguage, string ConfigurationIdentity, string PromptRevision,
    string GlossaryIdentity, string FinishReason, string Text, bool MangaMode = false,
    int PromptTokens = 0, int OutputTokenLimit = 0, int ContextTokenLimit = 0)
{
    internal string? Series { get; init; }
}

// Geometry-dependent distribution is a separate consumer. Both arrays are in source order;
// SourceOrders retain original block positions when verified scroll retains a subset.
// BlockTexts, when present, holds one Thai phrase per source block (in source order), each translated with the whole
// passage as context, so every bubble of a connected group carries its own clause instead of a split of one sentence.
public sealed record CanonicalPassageResult(CanonicalTranslation Translation,
    ImmutableArray<int> RegionIndices, ImmutableArray<int> SourceOrders, string? AssociationId,
    ImmutableArray<string> ProtectedTargetUnits = default, string? LayoutEvidenceIdentity = null,
    ImmutableArray<string> BlockTexts = default)
{
    public bool Equals(CanonicalPassageResult? other) => other is not null && Translation == other.Translation
        && AssociationId == other.AssociationId && LayoutEvidenceIdentity == other.LayoutEvidenceIdentity
        && RegionIndices.AsSpan().SequenceEqual(other.RegionIndices.AsSpan())
        && SourceOrders.AsSpan().SequenceEqual(other.SourceOrders.AsSpan())
        && ProtectedTargetUnits.IsDefault == other.ProtectedTargetUnits.IsDefault
        && ProtectedTargetUnits.AsSpan().SequenceEqual(other.ProtectedTargetUnits.AsSpan())
        && BlockTexts.IsDefault == other.BlockTexts.IsDefault && BlockTexts.AsSpan().SequenceEqual(other.BlockTexts.AsSpan());
    public override int GetHashCode() => HashCode.Combine(Translation, AssociationId, RegionIndices.Length);
}

internal sealed record CanonicalPassageBinding(CanonicalSourcePassage Source,
    ImmutableArray<int> RegionIndices, ImmutableArray<int> SourceOrders, string? AssociationId);

internal static class CanonicalPassages
{
    // Verified rescans re-bind a retained translation to its current view indices instead of asking the worker again. A worker that
    // was started again has forgotten it, and could word it differently.
    internal static CanonicalPassageResult? Reuse(CanonicalPassageBinding binding, IReadOnlyList<CanonicalPassageResult>? retained,
        string source, string target, string? series = null)
    {
        // A translation names its languages without the reading mode: "ja" for "ja-comic".
        static bool Same(string one, string other) => one.Split('-', 2)[0].Equals(other.Split('-', 2)[0], StringComparison.OrdinalIgnoreCase);
        return retained?.Where(item => item.Translation.Source == binding.Source && item.AssociationId == binding.AssociationId
                && Same(item.Translation.SourceLanguage, source) && Same(item.Translation.TargetLanguage, target))
            .Where(item => item.Translation.Series == series)
            .Select(item => item with { RegionIndices = binding.RegionIndices, SourceOrders = binding.SourceOrders })
            .FirstOrDefault();
    }

    internal static ImmutableArray<CanonicalPassageBinding> Bind(IReadOnlyList<TextRegion> regions,
        IReadOnlyList<CanonicalPassageResult>? retained = null)
    {
        bool[] ready = TextRegion.TranslationReady(regions);
        var result = ImmutableArray.CreateBuilder<CanonicalPassageBinding>();
        foreach (var group in regions.Select((region, index) => (Region: region, Index: index))
                     .GroupBy(item => item.Region.PassageId ?? $"independent:{item.Index}", StringComparer.Ordinal))
        {
            var blocks = group.OrderBy(item => item.Region.PassageOrder).ToArray();
            if (!blocks.All(item => ready[item.Index])) continue;
            int count = blocks[0].Region.PassageCount;
            CanonicalSourcePassage? source = null;
            if (blocks.Length == count && blocks.Select(item => item.Region.PassageOrder).SequenceEqual(Enumerable.Range(0, count)))
                source = new CanonicalSourcePassage(blocks.Select(item => item.Region.Text).ToImmutableArray(), count == 1 ? "independent" : $"joined:{count}")
                { VerifiedTitle = blocks.All(item => item.Region.TitleSubstitution?.Source == "glyph-components")
                    ? string.Concat(blocks.Select(item => item.Region.Text))
                    : count == 1 && blocks[0].Region.TitleSubstitution?.To == blocks[0].Region.Text ? blocks[0].Region.Text : null };
            else if (retained is not null && blocks[0].Region.VerifiedPassageContext is { } context)
            {
                var known = retained.Where(item => item.AssociationId == blocks[0].Region.PassageId
                    && item.Translation.Source.Blocks.Length == count
                    && string.Join("\n", item.Translation.Source.Blocks.Select((text, order) => $"[{order + 1}] {text}")) == context
                    && blocks.All(block => item.Translation.Source.Blocks[block.Region.PassageOrder] == block.Region.Text)).Take(2).ToArray();
                if (known.Length == 1) source = known[0].Translation.Source;
            }
            if (source is null) continue; // No parsing or guessed reconstruction of an unseen continuation.
            source.Validate();
            result.Add(new(source, blocks.Select(item => item.Index).ToImmutableArray(),
                blocks.Select(item => item.Region.PassageOrder).ToImmutableArray(), blocks[0].Region.PassageId));
        }
        return result.ToImmutable();
    }
}
