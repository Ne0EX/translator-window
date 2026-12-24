using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Tsuzuki.Local;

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
    internal static ImmutableArray<CanonicalTextSpan>[] Propose(string canonical, int blocks, CancellationToken token, IReadOnlyList<string>? protectedUnits = null,
        IReadOnlyList<string>? lobes = null)
    {
        // With the lobes' source text, the Thai is one utterance to share out: word breaks are allowed, and each lobe
        // takes about its source share of the text.
        bool words = lobes is not null;
        if (lobes is not null && lobes.Count != blocks) throw new ArgumentException("One source text per lobe is required.");
        double total = lobes?.Sum(lobe => Math.Max(1, lobe.Count(char.IsLetter))) ?? blocks;
        var shares = Enumerable.Range(0, blocks).Select(index => lobes is null ? 1.0 / blocks : Math.Max(1, lobes[index].Count(char.IsLetter)) / total).ToArray();
        if (blocks < 1 || blocks > 16 || string.IsNullOrWhiteSpace(canonical))
            throw new ArgumentException("Canonical text and one to sixteen visual blocks are required.");
        var graphemes = StringInfo.ParseCombiningCharacters(canonical).ToHashSet();
        // ICU glues punctuation or a space to the next Thai word (~~~…ไม่, …·… แล้ว); a pause there is a boundary of its own.
        var tokens = SubtitleOverlay.ThaiWords(canonical, protectedUnits)
            .SelectMany(word => System.Text.RegularExpressions.Regex.Split(word, @"(?<=[\p{P}\p{S}\s])(?=\p{L})")).ToArray();
        if (string.Concat(tokens) != canonical) throw new InvalidOperationException("Thai segmentation changed canonical text.");
        int position = 0;
        var cuts = new List<(int Position, int Rank)>();
        var leaning = new List<(int Position, int At)>();   // Word breaks where no phrase ends.
        bool speaks = lobes?.All(lobe => lobe.Any(char.IsLetter)) == true;
        var reports = new HashSet<int>();
        for (int at = 0; at < tokens.Length - 1; at++)
        {
            position += tokens[at].Length;
            // A lobe that speaks never takes marks alone (…, ...!), so such a cut does not count as one.
            if (!graphemes.Contains(position) || BoundUnit(canonical, position)
                || speaks && !(canonical[..position].Any(char.IsLetter) && canonical[position..].Any(char.IsLetter))) continue;
            string previous = canonical[..position].TrimEnd();
            // The model keeps source line breaks between lobes, so a break it emitted is the strongest boundary.
            int rank = canonical[(previous.Length)..position].Contains('\n') ? -1
                : previous.Length > 0 && ".!?;。！？…".Contains(previous[^1]) ? 0
                : char.IsWhiteSpace(canonical[position - 1]) ? 1 : 2;
            // A phrase of nothing but linking words opens the next lobe, it does not close this one; a lobe may still say just that.
            if (words && rank >= 0 && SubtitleLayout.EndsOnOpener(previous)) { leaning.Add((position, at)); continue; }
            string following = canonical[position..].TrimStart();
            bool Opens(params string[] starts) => starts.Any(start => following.StartsWith(start, StringComparison.Ordinal));
            // Without a pause, แล้ว closes the words before it when a mark or another clause follows it (ใช่แล้ว นั่น,
            // อีกต่อไปแล้วฉัน): that clause starts after it. Before a verb it means "then" and opens one.
            bool closes = rank > 1 && Opens("แล้ว") && (following.Length == 4 || !char.IsLetter(following[4])
                || new[] { "นั้น", "นั่น", "นี้", "ดังนั้น", "แต่", "ฉัน", "ผม" }.Any(next => following[4..].StartsWith(next, StringComparison.Ordinal)));
            bool clause = Opens("แต่", "เพราะ", "ดังนั้น", "จึง", "เมื่อ", "ถ้า", "หรือ", "และ", "เอาล่ะ") || !closes && Opens("แล้ว")
                || rank > 1 && previous.EndsWith("แล้ว", StringComparison.Ordinal) && Opens("นั่น", "ฉัน", "ผม");
            // จริง ๆ แล้ว (actually) is one expression, and ถึงอย่างนั้น (even so) opens what follows, with or without a space.
            if (words && (Opens("แล้ว") && new[] { "จริง", "จริงๆ", "จริง ๆ" }.Any(end => previous.EndsWith(end, StringComparison.Ordinal))
                || previous.EndsWith("ถึงอย่างนั้น", StringComparison.Ordinal))) { leaning.Add((position, at)); continue; }
            // What is said after ว่า (that, whether) may open the next lobe; กว่า (than) and แต่ว่า (but) lean on the words that follow.
            if (tokens[at].TrimEnd() is var word && word.EndsWith("ว่า", StringComparison.Ordinal) && !word.EndsWith("กว่า", StringComparison.Ordinal)
                && !new[] { "เหมือน", "แน่นอน", "แต่", "เพราะ", "แม้", "หาก", "กับ", "หรือ", "ไม่" }
                    .Any(link => previous.EndsWith(link + "ว่า", StringComparison.Ordinal))) reports.Add(position);
            // Thai separates phrases and clauses with spaces, so a space is a natural boundary like a clause start; a space
            // that opens a clause is as strong as punctuation.
            // One utterance split across lobes may also break between words, never off a particle or a linking word.
            if (rank == 1 && clause) cuts.Add((position, 0));
            else if (rank < 2 || clause) cuts.Add((position, Math.Min(rank, 1)));
            // ICU breaks unknown names into one- or two-letter fragments (ซา|รา|เมะ); a cut beside one is a last resort.
            // A possessive binds to the noun before it, so it never opens a lobe (ความรักของซาราเมะ).
            else if (words && SubtitleLayout.BreakPenalty(tokens, at) < 1 && tokens[at + 1] is not ("ของ" or "แห่ง"))
                cuts.Add((position, SubtitleLayout.Fragment(tokens[at]) || SubtitleLayout.Fragment(tokens[at + 1]) ? 3 : 2));
            else if (words) leaning.Add((position, at));
        }
        // Lobes that got no phrase would show no Thai at all, so a short utterance also parts between two whole words
        // that lean together, beside a particle or a linking word.
        if (cuts.Count < blocks - 1)
        {
            var tiers = ThaiWordSegmenter.Tiers(canonical);
            cuts.AddRange(leaning.Where(cut => (tiers is null || tiers[cut.Position] == ThaiWordSegmenter.LongBoundary)
                && SubtitleLayout.Leans(tokens[cut.At], tokens[cut.At + 1])).Select(cut => (cut.Position, 3)));
        }
        // Every lobe is a box of its own, so even one word over two lobes parts (คุ|มะ), where its spelling shows a syllable.
        if (words && cuts.Count < blocks - 1)
        {
            // A protected name stays whole unless it is all that is said.
            bool InName(int at) => protectedUnits?.Any(unit => canonical.Count(char.IsLetter) > unit.Count(char.IsLetter)
                && canonical.IndexOf(unit, Math.Max(0, at - unit.Length + 1), StringComparison.Ordinal) is >= 0 and var from && from < at) == true;
            for (int at = 1; at < canonical.Length; at++)
                if (graphemes.Contains(at) && SubtitleLayout.NewSyllable(canonical, at) && !BoundUnit(canonical, at) && !InName(at)
                    && !cuts.Any(cut => cut.Position == at)) cuts.Add((at, 3));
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
        // Without lobes: the fewest weak boundaries first, then the most even pieces.
        if (lobes is null)
            return results.OrderBy(spans => spans.Skip(1).Sum(span => rankAt[span.Start]))
                .ThenBy(spans => spans.Max(span => span.Length) - spans.Min(span => span.Length)).ToArray();
        // One utterance shared across lobes: each cut costs by its kind (the model's punctuation and spaces mark its pauses,
        // even after a short interjection like อ้อ; a bare word break is a last resort), plus how far each piece is from its
        // lobe's share at half weight (Thai and Japanese lengths only roughly agree), so a long lobe never gets a scrap
        // because a pause came early. A lobe that speaks words never takes
        // a piece without Thai letters (a leading "…" cut off on its own).
        double Cost(int cut) => rankAt[cut] switch { <= 0 => 0, 1 => .1, 2 => reports.Contains(cut) ? .3 : .8, _ => 1.5 };
        // A lobe with less than half its share got a scrap and pays, unless the model set those words off: by punctuation, or an opening by a space (อ้อ ).
        double Scrap(ImmutableArray<CanonicalTextSpan> spans) => spans.Select((span, index) => Closed(span.Start)
            && (Closed(span.Start + span.Length) || index == 0 && char.IsWhiteSpace(canonical[span.Length - 1])) ? 0
            : Math.Max(0, 1 - 2 * span.Length / (shares[index] * canonical.Length))).Sum();
        bool Closed(int cut) => cut == 0 || cut == canonical.Length || ".!?;。！？…\n".Contains(canonical[..cut].TrimEnd(' ').LastOrDefault());
        return results.OrderBy(spans => spans.Where((span, index) => lobes[index].Any(char.IsLetter)
                && !span.Slice(canonical).Any(char.IsLetter)).Any())
            .ThenBy(spans => spans.Skip(1).Sum(span => Cost(span.Start)) + Scrap(spans)
                + .5 * spans.Select((span, index) => Math.Abs(span.Length - shares[index] * canonical.Length)).Sum() / canonical.Length)
            .ToArray();
    }

    // A connected passage arrives as one whole translation; each lobe gets its share as its own phrase, so it is placed
    // like any balloon. Without a usable break the passage keeps the measured group distribution.
    internal static CanonicalPassageResult Lobes(CanonicalPassageResult passage, CancellationToken token = default)
    {
        var source = passage.Translation.Source.Blocks;
        if (source.Length < 2 || !passage.BlockTexts.IsDefault || string.IsNullOrWhiteSpace(passage.Translation.Text)) return passage;
        // A model that wrote one line per balloon already chose where each lobe's phrase ends; its lines are the split.
        var lines = passage.Translation.Text.Trim().Split('\n').Select(LayoutText).ToArray();
        if (lines.Length == source.Length && lines.All(line => line.Length > 0)) return passage with { BlockTexts = ImmutableArray.Create(lines) };
        // A lobe of only dots (……, ・・) keeps its dots; the Thai is shared among the lobes that speak words.
        var spoken = Enumerable.Range(0, source.Length).Where(index => source[index].Any(char.IsLetter)).ToArray();
        if (spoken.Length == 0) return passage;
        // Its own marks (~~~…), with source dots written as one ellipsis; the model usually repeats them at the edge of
        // the Thai, where they are taken off so they are not shown twice.
        static string Marks(string block)
        {
            string marks = System.Text.RegularExpressions.Regex.Replace(block.Trim(), @"[.・･·…]+", "…");
            return marks.Length == 0 ? "…" : marks;
        }
        var texts = source.Select(Marks).ToArray();
        string spokenText = passage.Translation.Text.Trim();
        for (int index = 0; index < spoken[0]; index++)
        {
            string mark = texts[index], core = mark.Replace("…", "");
            if (spokenText.StartsWith(mark, StringComparison.Ordinal)) spokenText = spokenText[mark.Length..].TrimStart();
            else if (core.Length > 0 && spokenText.StartsWith(core, StringComparison.Ordinal))
                spokenText = spokenText[core.Length..].TrimStart('…', '.', ' ');
        }
        if (string.IsNullOrWhiteSpace(spokenText)) spokenText = passage.Translation.Text.Trim();
        if (spoken.Length == 1) texts[spoken[0]] = LayoutText(spokenText);
        else
        {
            var spans = Propose(spokenText, spoken.Length, token,
                passage.ProtectedTargetUnits.IsDefault ? null : passage.ProtectedTargetUnits, spoken.Select(index => source[index]).ToArray()).FirstOrDefault();
            if (spans.IsDefault) return passage;
            for (int at = 0; at < spoken.Length; at++) texts[spoken[at]] = LayoutText(spans[at].Slice(spokenText));
        }
        return passage with { BlockTexts = ImmutableArray.CreateRange(texts) };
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
        out int measured, CanonicalDistribution? previous = null, IReadOnlyList<string>? protectedUnits = null,
        Func<T, bool>? preferred = null, Func<T[], T[], bool>? worth = null) where T : class
    {
        accepted = null; measured = 0;
        // A connected passage is one utterance translated whole, so a balanced word break beats one lobe holding it all.
        var proposals = Propose(canonical.Text, canonical.Source.Blocks.Length, token, protectedUnits, canonical.Source.Blocks);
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
            }, token, preferred, worth);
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
