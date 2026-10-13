using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Translumo.Local;

internal readonly record struct CanonicalTextSpan(int Start, int Length)
{
    internal string Slice(string canonical) => canonical.Substring(Start, Length);
}

// Offsets describe immutable canonical text; they never contain per-lobe retranslations.
internal sealed record CanonicalDistribution(CanonicalTranslation Translation, ImmutableArray<CanonicalTextSpan> Spans)
{
    internal void Validate()
    {
        int end = 0;
        foreach (var span in Spans)
        {
            if (span.Start != end || span.Length <= 0 || span.Length > Translation.Text.Length - end)
                throw new InvalidOperationException("Canonical distribution must have contiguous nonempty spans.");
            end += span.Length;
        }
        if (Spans.IsDefaultOrEmpty || end != Translation.Text.Length
            || string.Concat(Spans.Select(span => span.Slice(Translation.Text))) != Translation.Text)
            throw new InvalidOperationException("Canonical distribution must preserve every canonical UTF-16 character.");
    }
}

internal static class ThaiPassageDistribution
{
    internal const int MaximumMeasuredDistributions = 64;

    // ICU opportunities are legal layout proposals. Clause/phrase naturalness and names
    // still require independent Thai review; this helper cannot establish semantic quality.
    internal static ImmutableArray<CanonicalTextSpan>[] Propose(string canonical, int blocks, CancellationToken token, IReadOnlyList<string>? protectedUnits = null)
    {
        if (blocks < 1 || blocks > 16 || string.IsNullOrWhiteSpace(canonical))
            throw new ArgumentException("Canonical text and one to sixteen visual blocks are required.");
        var graphemes = StringInfo.ParseCombiningCharacters(canonical).ToHashSet();
        var words = SubtitleOverlay.ThaiWords(canonical, protectedUnits);
        if (string.Concat(words) != canonical) throw new InvalidOperationException("Thai segmentation changed canonical text.");
        int position = 0;
        var cuts = new List<(int Position, int Rank)>();
        foreach (string word in words.Take(words.Length - 1))
        {
            position += word.Length;
            if (!graphemes.Contains(position) || BoundUnit(canonical, position)) continue;
            string previous = canonical[..position].TrimEnd();
            // The model keeps source line breaks between lobes, so a break it emitted is the strongest boundary.
            int rank = canonical[(previous.Length)..position].Contains('\n') ? -1
                : previous.Length > 0 && ".!?;。！？…".Contains(previous[^1]) ? 0
                : char.IsWhiteSpace(canonical[position - 1]) ? 1 : 2;
            string following = canonical[position..].TrimStart();
            bool clause = new[] { "แต่", "เพราะ", "ดังนั้น", "แล้ว", "จึง", "เมื่อ", "ถ้า" }
                .Any(start => following.StartsWith(start, StringComparison.Ordinal));
            // Thai separates phrases and clauses with spaces, so a space is a natural boundary like a clause start.
            if (rank < 2 || clause) cuts.Add((position, Math.Min(rank, 1)));
        }
        var ranked = cuts.OrderBy(cut => cut.Rank).ThenBy(cut => cut.Position).ToArray();
        var results = new List<ImmutableArray<CanonicalTextSpan>>();
        var chosen = new List<int>();
        void Search(int after)
        {
            token.ThrowIfCancellationRequested();
            if (results.Count == MaximumMeasuredDistributions) return;
            if (chosen.Count == blocks - 1)
            {
                int start = 0;
                var spans = ImmutableArray.CreateBuilder<CanonicalTextSpan>(blocks);
                foreach (int end in chosen.Append(canonical.Length))
                { spans.Add(new(start, end - start)); start = end; }
                results.Add(spans.MoveToImmutable());
                return;
            }
            foreach (var cut in ranked)
            {
                if (cut.Position <= after || cuts.Count(next => next.Position > cut.Position) < blocks - chosen.Count - 2) continue;
                chosen.Add(cut.Position); Search(cut.Position); chosen.RemoveAt(chosen.Count - 1);
                if (results.Count == MaximumMeasuredDistributions) return;
            }
        }
        if (cuts.Count < blocks - 1) return Array.Empty<ImmutableArray<CanonicalTextSpan>>();
        Search(0);
        var rankAt = cuts.ToDictionary(cut => cut.Position, cut => cut.Rank);
        return results.OrderBy(spans => spans.Skip(1).Sum(span => rankAt[span.Start]))
            .ThenBy(spans => spans.Max(span => span.Length) - spans.Min(span => span.Length)).ToArray();
    }

    // Defined layout separator: whitespace around a model line break displays as one space; spans stay exact.
    internal static string LayoutText(string value)
        => System.Text.RegularExpressions.Regex.Replace(value, @"[ \t]*\r?\n\s*", " ").Trim();

    private static bool BoundUnit(string text, int at)
    {
        // Preserve contiguous numeric/Latin identifiers and common negation+verb starts.
        // Thai proper-name and wider grammatical protection is an explicit review limit.
        bool Identifier(char value) => char.IsDigit(value) || value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
        if (Identifier(text[at - 1]) && Identifier(text[at])) return true;
        if (char.IsDigit(text[at - 1]) && text[at] is '.' or ',' or '/' or ':' or '-'
            || char.IsDigit(text[at]) && text[at - 1] is '.' or ',' or '/' or ':' or '-') return true;
        string prefix = text[..at].TrimEnd();
        return new[] { "ไม่", "ไม่ได้", "อย่า", "ห้าม", "มิ" }.Any(unit => prefix.EndsWith(unit, StringComparison.Ordinal));
    }

    internal static T[]? Fit<T>(CanonicalTranslation canonical, IReadOnlyList<int> indices, double baseline,
        Func<int, string, double, T?> fit, CancellationToken token, out CanonicalDistribution? accepted,
        out int measured, CanonicalDistribution? previous = null, IReadOnlyList<string>? protectedUnits = null) where T : class
    {
        accepted = null; measured = 0;
        var proposals = Propose(canonical.Text, canonical.Source.Blocks.Length, token, protectedUnits);
        if (previous is not null && previous.Translation == canonical)
        {
            previous.Validate();
            proposals = new[] { previous.Spans }.Concat(proposals.Where(spans => !spans.SequenceEqual(previous.Spans))).ToArray();
        }
        // The caller supplies complete source-order indices. Verified subsets reuse cached
        // spans through a separate per-view mapping, never repartition into fewer blocks.
        if (indices.Count != canonical.Source.Blocks.Length) return null;
        foreach (var spans in proposals)
        {
            int count = measured;
            var plan = SubtitleLayout.PlanGroup(indices, baseline, (index, size) => {
                token.ThrowIfCancellationRequested();
                int order = indices.IndexOf(index);
                if (order == 0 && ++count > MaximumMeasuredDistributions) return null;
                if (count > MaximumMeasuredDistributions) return null;
                return fit(index, LayoutText(spans[order].Slice(canonical.Text)), size);
            }, token);
            measured = Math.Min(count, MaximumMeasuredDistributions);
            if (plan is not null)
            {
                accepted = new(canonical, spans); accepted.Validate();
                return plan;
            }
            if (count >= MaximumMeasuredDistributions) break;
        }
        return null;
    }

    private static int IndexOf(this IReadOnlyList<int> indices, int value)
    {
        for (int index = 0; index < indices.Count; index++) if (indices[index] == value) return index;
        throw new ArgumentException("A distribution callback has an unknown visual block.");
    }
}
