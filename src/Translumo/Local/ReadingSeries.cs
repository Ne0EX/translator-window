using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Translumo.Local;

// Identifies which manga a reading session is on from the captured window's title (a reader site names the series in its
// tab title), so translation can use that series' names and term sheet from local-model/series.json.
internal static class ReadingSeries
{
    private static (string Tag, string Pattern, Regex Match)[]? profiles;

    internal static string? Resolve(string? title, string seriesFile)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        profiles ??= Load(seriesFile);
        return profiles.FirstOrDefault(profile => profile.Match.IsMatch(title)).Tag;
    }

    internal static string? ResolveVerifiedTitle(string title, string seriesFile)
    {
        profiles ??= Load(seriesFile);
        var matches = profiles.Where(profile => profile.Match.IsMatch(title)).ToArray();
        return matches.Length == 1 && matches[0].Pattern == title && Regex.Escape(title) == title ? matches[0].Tag : null;
    }

    internal static IReadOnlyList<string> TitleCandidates(string? windowTitle, string seriesFile)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return Array.Empty<string>();
        profiles ??= Load(seriesFile);
        var candidates = Regex.Split(windowTitle, @"[｜|\-–—:：/]")
            .Select(value => value.Trim()).Where(value => value.Length is >= 2 and <= 24);
        var matchingTitles = profiles.Where(profile => profile.Match.IsMatch(windowTitle)
            && Regex.Escape(profile.Pattern) == profile.Pattern).Select(profile => profile.Pattern);
        return candidates.Concat(matchingTitles).Distinct(StringComparer.Ordinal).Take(8).ToArray();
    }

    private static (string, string, Regex)[] Load(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var result = new List<(string, string, Regex)>();
            foreach (var profile in document.RootElement.EnumerateArray())
                if (profile.TryGetProperty("tag", out var tag) && profile.TryGetProperty("match", out var match)
                    && tag.GetString() is { Length: > 0 } name && match.GetString() is { Length: > 0 } pattern)
                    result.Add((name, pattern, new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))));
            return result.ToArray();
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            return Array.Empty<(string, string, Regex)>();
        }
    }
}
