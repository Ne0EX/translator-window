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
    private static readonly (Dictionary<string, (string Name, string[] Files)> Bundled, ThaiFace[] Faces, double BodyWeight, double? Factor, double[]? Bins) Manifest = Load();
    private static readonly Dictionary<string, (string Name, string[] Files)> Bundled = Manifest.Bundled;
    internal static readonly ThaiFace[] Faces = Manifest.Faces;
    internal static readonly double BodyWeight = Manifest.BodyWeight;
    internal static readonly double? CrossScriptFactor = Manifest.Factor;
    internal static WeightClass? ClassifyWeight(double strokeEm)
    {
        if (Manifest.Bins is not { Length: 4 } bins) return null;
        return strokeEm < bins[0] ? WeightClass.Thin : strokeEm < bins[1] ? WeightClass.Light
            : strokeEm < bins[2] ? WeightClass.Regular : strokeEm < bins[3] ? WeightClass.Bold : WeightClass.Black;
    }

    internal static bool IsBundled(string name) => Bundled.ContainsKey(name);

    internal static FontFamily Family(string name)
        => Bundled.TryGetValue(name, out var face)
            ? new FontFamily(new Uri(Path.GetDirectoryName(face.Files[0]) + Path.DirectorySeparatorChar), "./#" + face.Name)
            : new FontFamily(name);

    internal static bool IsBundleGlyph(string name, GlyphTypeface glyph)
        => Bundled.TryGetValue(name, out var face) && glyph.FontUri.IsFile
            && face.Files.Contains(Path.GetFullPath(glyph.FontUri.LocalPath), StringComparer.OrdinalIgnoreCase);

    private static (Dictionary<string, (string Name, string[] Files)>, ThaiFace[], double, double?, double[]?) Load()
    {
        string manifest = Path.Combine(BundleDirectory, "manifest.json");
        if (!File.Exists(manifest)) return (new(StringComparer.OrdinalIgnoreCase), Array.Empty<ThaiFace>(), 0, null, null);
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        var entries = document.RootElement.GetProperty("faces").EnumerateArray().ToArray();
        var bundled = entries.GroupBy(face => face.GetProperty("family").GetString()!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (group.Key, group.Select(face =>
                Path.GetFullPath(Path.Combine(BundleDirectory, face.GetProperty("file").GetString()!))).ToArray()),
                StringComparer.OrdinalIgnoreCase);
        var faces = new List<ThaiFace>();
        foreach (var face in entries)
        {
            if (face.GetProperty("measuredVector").ValueKind == JsonValueKind.Null) continue;
            var vector = face.GetProperty("measuredVector").Deserialize<FaceVector>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            faces.Add(new(face.GetProperty("file").GetString()!, face.GetProperty("family").GetString()!,
                face.GetProperty("weight").GetInt32(), face.GetProperty("sha256").GetString()!, vector!,
                face.GetProperty("allowedRoles").EnumerateArray().Select(role => Enum.Parse<LetteringRole>(role.GetString()!)).ToArray(),
                face.GetProperty("minimumPixelSize").GetDouble(), face.GetProperty("markHeightPerEm").GetDouble(),
                face.TryGetProperty("strokeEm", out var stroke) && stroke.ValueKind == JsonValueKind.Number ? stroke.GetDouble() : null));
        }
        double body = document.RootElement.TryGetProperty("bodyWeight", out var weight) ? weight.GetDouble() : 0;
        double? factor = null; double[]? bins = null;
        if (document.RootElement.TryGetProperty("weightCalibration", out var calibration))
        {
            factor = calibration.GetProperty("crossScriptFactor").GetDouble();
            bins = new[] { "thinBelow", "lightRegular", "regularBold", "blackAbove" }.Select(name => calibration.GetProperty(name).GetDouble()).ToArray();
        }
        return (bundled, faces.ToArray(), body, factor, bins);
    }
}
