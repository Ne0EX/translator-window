using System;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Translumo.Local;

// Semantic source excludes coordinates, source-proof locators, zoom and caption styling.
public sealed record CanonicalSourcePassage(ImmutableArray<string> Blocks, string Scope)
{
    public const string Separator = "\n";
    public string SourceText => string.Join(Separator, Blocks);
    public string SourceRevision => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Scope, Blocks })));
    internal void Validate()
    {
        if (Blocks.IsDefaultOrEmpty || Blocks.Length > 16 || string.IsNullOrWhiteSpace(Scope) || Scope.Length > 64)
            throw new ArgumentException("Invalid canonical passage scope or source blocks.");
        foreach (string block in Blocks)
            if (string.IsNullOrWhiteSpace(block) || block.Length > 4000)
                throw new ArgumentException("Canonical passage requires unchanged, complete, bounded source blocks.");
        if (SourceText.Length > 4000) throw new ArgumentException("The complete source passage exceeds the explicit input character limit.");
    }
}

// 'stop' is transport/completion evidence, not a semantic correctness verdict.
public sealed record CanonicalTranslation(CanonicalSourcePassage Source, string SourceLanguage,
    string TargetLanguage, string ConfigurationIdentity, string PromptRevision,
    string GlossaryIdentity, string FinishReason, string Text);

// Geometry-dependent distribution is a separate consumer. Both arrays are in source order;
// SourceOrders retain original block positions when verified scroll retains a subset.
public sealed record CanonicalPassageResult(CanonicalTranslation Translation,
    ImmutableArray<int> RegionIndices, ImmutableArray<int> SourceOrders, string? AssociationId);
