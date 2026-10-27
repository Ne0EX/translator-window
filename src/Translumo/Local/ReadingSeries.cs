using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Translumo.Local;

internal static class ReadingSeries
{
    internal static IReadOnlyList<string> TitleCandidates(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return Array.Empty<string>();
        return Regex.Split(windowTitle, @"[\uFF5C|\-\u2013\u2014:\uFF1A/]")
            .Select(value => value.Trim()).Where(value => value.Length is >= 2 and <= 24)
            .Distinct(StringComparer.Ordinal).Take(8).ToArray();
    }
}
