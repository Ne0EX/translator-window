using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Documents;
using System.Windows.Media;

namespace Translumo.Local;

// An explicit, checkable claim that SourceText corresponds to TargetText. Whole-passage translation yields no such claim by
// itself, so nothing here infers one; without a verified mapping the passage keeps one uniform style.
internal sealed record EmphasisSpan(string SourceText, string TargetText, int TargetStart, Color Foreground);

internal static class InlineEmphasis
{
    internal const string Unreproduced = "emphasis-unreproduced";

    // Returns the spans only when every one is provable against the unchanged texts; otherwise null (uniform fallback).
    internal static IReadOnlyList<EmphasisSpan>? Verify(string source, string canonical, IReadOnlyList<EmphasisSpan> spans)
    {
        if (spans.Count == 0) return null;
        var edges = StringInfo.ParseCombiningCharacters(canonical).Append(canonical.Length).ToHashSet();
        int previousEnd = 0;
        foreach (var span in spans)
        {
            int end = span.TargetStart + span.TargetText.Length;
            if (span.SourceText.Length == 0 || span.TargetText.Length == 0 || span.TargetStart < previousEnd || end > canonical.Length
                || string.CompareOrdinal(canonical, span.TargetStart, span.TargetText, 0, span.TargetText.Length) != 0
                || !edges.Contains(span.TargetStart) || !edges.Contains(end)
                || IsLeadingVowel(canonical, span.TargetStart - 1) || IsLeadingVowel(canonical, end - 1)
                // A repeated source phrase has no single counterpart.
                || source.IndexOf(span.SourceText, StringComparison.Ordinal) is var first && (first < 0
                    || source.IndexOf(span.SourceText, first + 1, StringComparison.Ordinal) >= 0)) return null;
            previousEnd = end;
        }
        return spans;
    }

    private static bool IsLeadingVowel(string text, int index) => index >= 0 && text[index] is 'เ' or 'แ' or 'โ' or 'ใ' or 'ไ';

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
