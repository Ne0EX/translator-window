using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;

namespace Translumo.Local;

internal static class ThaiFonts
{
    internal static readonly string BundleDirectory = Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts", "Thai");
    private static readonly Dictionary<string, (string Name, string[] Files)> Bundled = Load();

    internal static bool IsBundled(string name) => Bundled.ContainsKey(name);

    internal static FontFamily Family(string name)
        => Bundled.TryGetValue(name, out var face)
            ? new FontFamily(new Uri(Path.GetDirectoryName(face.Files[0]) + Path.DirectorySeparatorChar), "./#" + face.Name)
            : new FontFamily(name);

    internal static bool IsBundleGlyph(string name, GlyphTypeface glyph)
        => Bundled.TryGetValue(name, out var face) && glyph.FontUri.IsFile
            && face.Files.Contains(Path.GetFullPath(glyph.FontUri.LocalPath), StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, (string Name, string[] Files)> Load()
    {
        string manifest = Path.Combine(BundleDirectory, "manifest.json");
        if (!File.Exists(manifest)) return new(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        return document.RootElement.GetProperty("faces").EnumerateArray()
            .GroupBy(face => face.GetProperty("family").GetString()!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (group.Key, group.Select(face =>
                Path.GetFullPath(Path.Combine(BundleDirectory, face.GetProperty("file").GetString()!))).ToArray()),
                StringComparer.OrdinalIgnoreCase);
    }
}
