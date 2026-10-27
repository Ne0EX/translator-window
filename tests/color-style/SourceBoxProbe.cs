using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

// Diagnostic only: every saved recognized region, without labels, translated text or rendered pixels.
internal static class SourceBoxProbe
{
    internal static void Run(string folder)
    {
        foreach (string path in Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string sourcePath = Path.ChangeExtension(path, ".captured-view.png");
            if (!File.Exists(sourcePath)) continue;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var saved = document.RootElement;
            if (!saved.TryGetProperty("regions", out var savedRegions)) continue;
            var image = BitmapDecoder.Create(new Uri(Path.GetFullPath(sourcePath)), BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad).Frames[0];
            var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
            var pixels = new byte[checked(width * height * 4)]; bitmap.CopyPixels(pixels, width * 4, 0);
            var regions = savedRegions.EnumerateArray().Select(region => new TextRegion(
                region.GetProperty("recognizedText").GetString() ?? "", Box(region.GetProperty("bounds")),
                SourceEvidenceBounds: region.TryGetProperty("sourceEvidenceBounds", out var context) && context.ValueKind == JsonValueKind.Array
                    ? Box(context) : null)).ToArray();
            var ids = savedRegions.EnumerateArray().Select(region => region.GetProperty("id").GetString()).ToArray();
            var broadCache = new SourceStyleCache(); broadCache.BeginFrame(image);
            int geometryPixels = 0;
            var broad = new SourceStyleEvidence?[regions.Length];
            var own = new SourceStyleEvidence?[regions.Length];
            var broadMs = new double[regions.Length]; var ownMs = new double[regions.Length];
            for (int i = 0; i < regions.Length; i++)
            {
                var timer = Stopwatch.StartNew();
                broad[i] = broadCache.Get(pixels, width, height, regions[i], CancellationToken.None);
                broadMs[i] = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                var geometry = SourceStyleCache.MeasureRegionGeometry(pixels, width, height, regions[i].Bounds,
                    regions[i].SourceEvidenceBounds ?? regions[i].Bounds, SourceStyleCache.MaxFramePixels - geometryPixels);
                own[i] = geometry.Evidence;
                geometryPixels += geometry.SampledPixels;
                ownMs[i] = timer.Elapsed.TotalMilliseconds;
            }
            var absentCues = new bool[regions.Length];
            var broadRoles = SourceStyleCache.ForPage(broad, regions, absentCues, absentCues, height);
            var ownRoles = SourceStyleCache.ForPage(own, regions, absentCues, absentCues, height);
            var rows = new List<object>(regions.Length);
            for (int i = 0; i < regions.Length; i++)
                rows.Add(new { id = ids[i], recognizedText = regions[i].Text,
                    bounds = Values(regions[i].Bounds), sourceEvidenceBounds = regions[i].SourceEvidenceBounds is { } context ? Values(context) : null,
                    broad = Snapshot(broadRoles[i]!), own = Snapshot(ownRoles[i]!), broadMs = broadMs[i], ownMs = ownMs[i] });
            Console.WriteLine(JsonSerializer.Serialize(new { diagnosticsPath = Path.GetFullPath(path),
                sourcePath = Path.GetFullPath(sourcePath), sourceSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourcePath))),
                note = "No band/container cues; both paths retain the existing region/frame budgets. Probe timings include cold code and are not a timing gate.",
                width, height, broadAnalyzedPixels = broadCache.AnalyzedPixels, ownAnalyzedPixels = geometryPixels,
                broadAnalysisCount = broadCache.AnalysisCount, regions = rows }));
        }
    }

    private static object Snapshot(SourceStyleEvidence value) => new {
        value.LetterHeight, value.ScaleIsEstimate, scaleConfidence = value.ScaleConfidence.ToString(), value.SampleStride,
        role = value.Role?.ToString(), value.RoleCue, value.Footprint, value.Vertical, value.RotationDeg,
        foreground = value.Foreground?.ToString(), value.NormalizedStroke, value.UnknownReasons
    };
    private static Rectangle Box(JsonElement value) => new(value[0].GetInt32(), value[1].GetInt32(), value[2].GetInt32(), value[3].GetInt32());
    private static int[] Values(Rectangle value) => new[] { value.X, value.Y, value.Width, value.Height };
}
