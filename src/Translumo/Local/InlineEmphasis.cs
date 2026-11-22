using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows.Media;

namespace Translumo.Local;

// An explicit, checkable claim that SourceText corresponds to TargetText. Whole-passage translation yields no such claim by
// itself, so nothing here infers one; without a verified mapping the passage keeps one uniform style.
internal sealed record EmphasisSpan(string SourceText, string TargetText, int TargetStart, Color Foreground);
internal sealed record SourceAccent(string SourceText, Color Foreground);

internal static class InlineEmphasis
{
    internal const string Unreproduced = "emphasis-unreproduced";

    internal static IReadOnlyList<EmphasisSpan>? FromTagged(string source, string canonical, string marked,
        IReadOnlyList<SourceAccent> accents, out string reason)
    {
        reason = "marker-invalid";
        // shortcut: identical tags cannot prove reordered identities; use numbered markers before supporting multiple accents.
        if (accents.Count != 1) return null;
        var plain = new StringBuilder(); var ranges = new List<(int Start, int Length)>();
        int cursor = 0;
        while (cursor < marked.Length)
        {
            int open = marked.IndexOf("<em>", cursor, StringComparison.Ordinal);
            if (open < 0) { plain.Append(marked.AsSpan(cursor)); break; }
            plain.Append(marked.AsSpan(cursor, open - cursor));
            int close = marked.IndexOf("</em>", open + 4, StringComparison.Ordinal);
            if (close < 0 || close == open + 4) return null;
            string inner = marked.Substring(open + 4, close - open - 4);
            if (inner.Contains('<') || inner.Contains('>')) return null;
            ranges.Add((plain.Length, inner.Length)); plain.Append(inner); cursor = close + 5;
        }
        if (ranges.Count != accents.Count || plain.ToString().Contains('<') || plain.ToString().Contains('>')) return null;
        var value = Lexical(plain.ToString()); var target = Lexical(canonical);
        if (value.Text.Length == 0 || value.Text != target.Text) { reason = "marker-changed-text"; return null; }
        var spans = new List<EmphasisSpan>();
        for (int i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            int first = value.Starts.FindIndex(at => at >= range.Start), last = value.Ends.FindLastIndex(at => at <= range.Start + range.Length);
            if (first < 0 || last < first) return null;
            int start = target.Starts[first], end = target.Ends[last];
            spans.Add(new EmphasisSpan(accents[i].SourceText, canonical.Substring(start, end - start), start, accents[i].Foreground));
        }
        var verified = Verify(source, canonical, spans);
        reason = verified is null ? "marker-word-boundary" : "sentence-markers";
        return verified;

        static (string Text, List<int> Starts, List<int> Ends) Lexical(string text)
        {
            var result = new StringBuilder(); var starts = new List<int>(); var ends = new List<int>();
            var elements = StringInfo.GetTextElementEnumerator(text);
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                foreach (char c in element.Normalize(NormalizationForm.FormKC))
                    if (char.IsLetterOrDigit(c) || char.IsSymbol(c) || char.IsSurrogate(c) || c == '-'
                        || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark
                        or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                    { result.Append(c); starts.Add(elements.ElementIndex); ends.Add(elements.ElementIndex + element.Length); }
            }
            return (result.ToString(), starts, ends);
        }
    }

    internal static async Task<(IReadOnlyList<EmphasisSpan>? Spans, string Reason)> MapTaggedAsync(string source,
        string canonical, IReadOnlyList<SourceAccent> accents, Func<string, CancellationToken, Task<string>> translate,
        CancellationToken token)
    {
        if (accents.Count != 1 || source.Contains('<') || source.Contains('>')) return (null, "marker-source-ambiguous");
        var ordered = accents.Select(accent => (Accent: accent, Start: source.IndexOf(accent.SourceText, StringComparison.Ordinal)))
            .OrderBy(item => item.Start).ToArray();
        int end = 0; var marked = new StringBuilder();
        foreach (var item in ordered)
        {
            if (item.Accent.SourceText.Length == 0 || item.Start < end
                || source.IndexOf(item.Accent.SourceText, item.Start + 1, StringComparison.Ordinal) >= 0)
                return (null, "marker-source-ambiguous");
            marked.Append(source.AsSpan(end, item.Start - end)); marked.Append("<em>").Append(item.Accent.SourceText).Append("</em>");
            end = item.Start + item.Accent.SourceText.Length;
        }
        marked.Append(source.AsSpan(end));
        string reply = await translate(marked.ToString(), token).ConfigureAwait(false);
        var spans = FromTagged(source, canonical, reply, ordered.Select(item => item.Accent).ToArray(), out string reason);
        return (spans, reason);
    }

    internal static async Task<IReadOnlyList<EmphasisSpan>?> MapAsync(string source, string canonical,
        IReadOnlyList<SourceAccent>? accents, Func<string, CancellationToken, Task<string>> translate, CancellationToken token)
    {
        if (accents is null || accents.Count == 0 || accents.Count > 4) return null;
        var found = new List<EmphasisSpan>();
        foreach (var accent in accents)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(accent.SourceText)) continue;
            int sourceStart = source.IndexOf(accent.SourceText, StringComparison.Ordinal);
            if (sourceStart < 0 || source.IndexOf(accent.SourceText, sourceStart + 1, StringComparison.Ordinal) >= 0) continue;
            string translated = (await translate(accent.SourceText, token).ConfigureAwait(false)).Trim();
            if (translated.Length == 0) continue;
            var match = Locate(canonical, translated);
            if (match is not { } location) continue;
            var span = new EmphasisSpan(accent.SourceText, canonical.Substring(location.Start, location.Length), location.Start, accent.Foreground);
            if (Verify(source, canonical, new[] { span }) is not null) found.Add(span);
        }
        var ordered = found.OrderBy(span => span.TargetStart).ToArray();
        return Verify(source, canonical, ordered);
    }

    private static (int Start, int Length)? Locate(string text, string phrase)
    {
        int exact = text.IndexOf(phrase, StringComparison.Ordinal);
        if (exact >= 0)
            return text.IndexOf(phrase, exact + 1, StringComparison.Ordinal) < 0 ? (exact, phrase.Length) : null;
        var normalized = new StringBuilder();
        var starts = new List<int>();
        var ends = new List<int>();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            int start = elements.ElementIndex;
            string element = elements.GetTextElement();
            string value = element.Normalize(NormalizationForm.FormKC);
            foreach (char c in value)
                if (!char.IsWhiteSpace(c)) { normalized.Append(c); starts.Add(start); ends.Add(start + element.Length); }
        }
        string needle = new string(phrase.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (needle.Length == 0) return null;
        string haystack = normalized.ToString();
        int at = haystack.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0 || haystack.IndexOf(needle, at + 1, StringComparison.Ordinal) >= 0) return null;
        return (starts[at], ends[at + needle.Length - 1] - starts[at]);
    }

    // Returns the spans only when every one is provable against the unchanged texts; otherwise null (uniform fallback).
    internal static IReadOnlyList<EmphasisSpan>? Verify(string source, string canonical, IReadOnlyList<EmphasisSpan> spans)
    {
        if (spans.Count == 0 || spans.Count > 4) return null;
        var edges = StringInfo.ParseCombiningCharacters(canonical).Append(canonical.Length).ToHashSet();
        var words = WordEdges(canonical);
        if (words is null) return null;
        int previousEnd = 0;
        foreach (var span in spans)
        {
            if (span.TargetStart < 0 || span.TargetStart > canonical.Length - span.TargetText.Length) return null;
            int end = span.TargetStart + span.TargetText.Length;
            if (span.SourceText.Length == 0 || span.TargetText.Length == 0 || span.TargetStart < previousEnd || end > canonical.Length
                || string.CompareOrdinal(canonical, span.TargetStart, span.TargetText, 0, span.TargetText.Length) != 0
                || !edges.Contains(span.TargetStart) || !edges.Contains(end)
                || !words.Contains(span.TargetStart) || !words.Contains(end)
                || IsLeadingVowel(canonical, span.TargetStart - 1) || IsLeadingVowel(canonical, end - 1)
                // A repeated source phrase has no single counterpart.
                || source.IndexOf(span.SourceText, StringComparison.Ordinal) is var first && (first < 0
                    || source.IndexOf(span.SourceText, first + 1, StringComparison.Ordinal) >= 0)) return null;
            previousEnd = end;
        }
        return spans;
    }

    private static bool IsLeadingVowel(string text, int index) => index >= 0 && text[index] is 'เ' or 'แ' or 'โ' or 'ใ' or 'ไ';

    // Use the same ICU Thai dictionary as caption wrapping; absent proof keeps uniform paint.
    private static HashSet<int>? WordEdges(string text)
    {
        // Canonical spacing can split a word; retain original offsets after dictionary segmentation.
        var offsets = Enumerable.Range(0, text.Length).Where(i => !char.IsWhiteSpace(text[i])).ToArray();
        string value = new string(offsets.Select(i => text[i]).ToArray());
        nint iterator = 0;
        var pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
        try
        {
            int status = 0;
            iterator = IcuBreakOpen(1, "th", pinned.AddrOfPinnedObject(), value.Length, ref status);
            if (iterator == 0 || status > 0) return null;
            var edges = new HashSet<int>();
            int previous = IcuBreakFirst(iterator);
            for (int end; (end = IcuBreakNext(iterator)) != -1; previous = end)
            {
                if (previous < 0 || end <= previous || end > value.Length) return null;
                if (IcuBreakRuleStatus(iterator) >= 100) { edges.Add(offsets[previous]); edges.Add(offsets[end - 1] + 1); }
            }
            return edges;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally { if (iterator != 0) IcuBreakClose(iterator); pinned.Free(); }
    }

    [DllImport("icu.dll", EntryPoint = "ubrk_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint IcuBreakOpen(int type, [MarshalAs(UnmanagedType.LPStr)] string locale,
        nint text, int textLength, ref int status);
    [DllImport("icu.dll", EntryPoint = "ubrk_first", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakFirst(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_next", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakNext(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_getRuleStatus", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakRuleStatus(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void IcuBreakClose(nint iterator);

    // Layout may insert line breaks into the canonical text but must not change it; any other difference proves nothing.
    internal static TextEffectCollection? Effects(string displayed, string canonical, IReadOnlyList<EmphasisSpan> verified)
    {
        var map = new int[canonical.Length + 1];
        int shown = 0;
        for (int i = 0; i < canonical.Length; i++)
        {
            while (shown < displayed.Length && displayed[shown] != canonical[i] && displayed[shown] is '\n' or '\r') shown++;
            if (shown >= displayed.Length || displayed[shown] != canonical[i]) return null;
            map[i] = shown++;
        }
        map[canonical.Length] = shown;
        var effects = new TextEffectCollection();
        foreach (var span in verified)
        {
            var brush = new SolidColorBrush(span.Foreground); brush.Freeze();
            int start = map[span.TargetStart], end = map[span.TargetStart + span.TargetText.Length - 1] + 1;
            effects.Add(new TextEffect { PositionStart = start, PositionCount = end - start, Foreground = brush });
        }
        effects.Freeze();
        return effects;
    }
}
