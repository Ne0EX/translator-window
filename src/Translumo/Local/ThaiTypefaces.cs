using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

internal enum ThaiTypefaceCategory { Regular, Formal, Rounded, Handwritten, Heavy }
internal enum CaptionHierarchy { Body, Title, Shout, Aside }

internal static class ThaiTypefaces
{
    // Stacked tone marks above vowels, digits, Latin, punctuation: all must come from the chosen face itself.
    internal const string CoverageSample = "ก็ก่ำ กิ้ กี๊ กึ๋ กื๋ กุ่ กู้ กั๋ ก์ ฤๅ ๆฯ ๑๒๓๔๕๖๗๘๙๐ 0123456789 ABCabc .,!?:;…“”‘’()-~฿";

    private static readonly (string Family, FontWeight Weight)[] Regular =
        { ("Leelawadee UI", FontWeights.Normal), ("Tahoma", FontWeights.Normal), ("Microsoft Sans Serif", FontWeights.Normal), ("Leelawadee", FontWeights.Normal) };

    private static readonly Dictionary<ThaiTypefaceCategory, (string Family, FontWeight Weight)[]> Candidates = new()
    {
        [ThaiTypefaceCategory.Regular] = Regular,
        [ThaiTypefaceCategory.Formal] = new[] { ("Angsana New", FontWeights.Normal), ("Cordia New", FontWeights.Normal) },
        [ThaiTypefaceCategory.Rounded] = new[] { ("Mitr", FontWeights.Normal), ("Kodchasan", FontWeights.Normal) },
        [ThaiTypefaceCategory.Handwritten] = new[] { ("Sriracha", FontWeights.Normal), ("Itim", FontWeights.Normal), ("Mali", FontWeights.Normal) },
        [ThaiTypefaceCategory.Heavy] = new[] { ("Leelawadee UI", FontWeights.Bold), ("Tahoma", FontWeights.Bold) }
    };

    internal static bool Covers(string family, FontWeight weight, string text)
    {
        var glyphs = Glyphs(family, weight);
        return glyphs is not null && text.EnumerateRunes().All(rune => rune.Value <= 0x20 || glyphs.ContainsKey(rune.Value));
    }

    // Installed faces do not change while reading; renders ask for the same maps repeatedly.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, FontWeight), IDictionary<int, ushort>?> GlyphMaps = new();

    private static IDictionary<int, ushort>? Glyphs(string family, FontWeight weight)
        => GlyphMaps.GetOrAdd((family, weight), key => LoadGlyphs(key.Item1, key.Item2));

    private static IDictionary<int, ushort>? LoadGlyphs(string family, FontWeight weight)
    {
        try
        {
            if (!new Typeface(ThaiFonts.Family(family), FontStyles.Normal, weight, FontStretches.Normal).TryGetGlyphTypeface(out var glyph))
                return null;
            if (ThaiFonts.IsBundled(family)) return ThaiFonts.IsBundleGlyph(family, glyph) ? glyph.CharacterToGlyphMap : null;
            // WPF silently substitutes a default face for unknown families; that is not coverage for the requested one.
            return glyph.FamilyNames.Values.Any(name => family.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(family, StringComparison.OrdinalIgnoreCase)) ? glyph.CharacterToGlyphMap : null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.IOException) { return null; }
    }

    // Returns the category's verified face, else the readable default, else any installed face that covers the text.
    internal static (string Family, FontWeight Weight, bool Matched) Pick(ThaiTypefaceCategory category,
        IEnumerable<string> installed, string? targetText = null, Func<string, FontWeight, string, bool>? covers = null)
    {
        covers ??= Covers;
        var families = installed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string text = CoverageSample + targetText;
        foreach (var (candidates, matched) in new[] { (Candidates[category], true), (Regular, false) })
            foreach (var (family, weight) in candidates)
                if ((ThaiFonts.IsBundled(family) || families.Contains(family)) && covers(family, weight, text))
                    return (family, weight, matched && category != ThaiTypefaceCategory.Regular);
        var any = families.Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault(family => covers(family, FontWeights.Normal, text));
        return (any ?? "Leelawadee UI", FontWeights.Normal, false);
    }
}
