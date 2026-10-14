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
    private static (string Tag, Regex Match)[]? profiles;

    internal static string? Resolve(string? title, string seriesFile)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        profiles ??= Load(seriesFile);
        return profiles.FirstOrDefault(profile => profile.Match.IsMatch(title)).Tag;
    }

    private static (string, Regex)[] Load(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var result = new List<(string, Regex)>();
            foreach (var profile in document.RootElement.EnumerateArray())
                if (profile.TryGetProperty("tag", out var tag) && profile.TryGetProperty("match", out var match)
                    && tag.GetString() is { Length: > 0 } name && match.GetString() is { Length: > 0 } pattern)
                    result.Add((name, new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))));
            return result.ToArray();
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            return Array.Empty<(string, Regex)>();
        }
    }
}
