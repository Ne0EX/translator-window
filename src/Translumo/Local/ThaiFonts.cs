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
    internal static readonly ThaiFace[] Faces = LoadFaces();
    internal static readonly double BodyWeight = LoadBodyWeight();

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

    private static ThaiFace[] LoadFaces()
    {
        string path = Path.Combine(BundleDirectory, "manifest.json");
        if (!File.Exists(path)) return Array.Empty<ThaiFace>();
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var faces = new List<ThaiFace>();
        foreach (var face in document.RootElement.GetProperty("faces").EnumerateArray())
        {
            if (face.GetProperty("measuredVector").ValueKind == JsonValueKind.Null) continue;
            var vector = face.GetProperty("measuredVector").Deserialize<FaceVector>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            faces.Add(new(face.GetProperty("file").GetString()!, face.GetProperty("family").GetString()!,
                face.GetProperty("weight").GetInt32(), face.GetProperty("sha256").GetString()!, vector!,
                face.GetProperty("allowedRoles").EnumerateArray().Select(role => Enum.Parse<LetteringRole>(role.GetString()!)).ToArray(),
                face.GetProperty("minimumPixelSize").GetDouble(), face.GetProperty("markHeightPerEm").GetDouble()));
        }
        return faces.ToArray();
    }

    private static double LoadBodyWeight()
    {
        string path = Path.Combine(BundleDirectory, "manifest.json");
        if (!File.Exists(path)) return 0;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("bodyWeight", out var weight) ? weight.GetDouble() : 0;
    }
}
