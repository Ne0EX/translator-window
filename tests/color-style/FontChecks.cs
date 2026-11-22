using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static class ThaiFontChecks
{
    private static readonly string[] Probes = {
        "กขฃคฅฆงจฉชซฌญฎฏฐฑฒณดตถทธนบปผฝพฟภมยรลวศษสหฬอฮ",
        "อะอาอิอีอึอือุอูเอแอโอใอไออำฤฦๅ",
        "ก็ก่ำ กิ้ กี๊ กึ๋ กื๋ กุ่ กู้ กั๋ ก์",
        "ๆฯ ่ ้ ๊ ๋ ์ ํ ๎ ฿ .,!?:;…“”‘’()-~",
        "๐๑๒๓๔๕๖๗๘๙ 0123456789",
        "Ryu Hidari ABCabc"
    };

    internal static void Run()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(ThaiFonts.BundleDirectory, "manifest.json")));
        var root = document.RootElement;
        var faces = root.GetProperty("faces").EnumerateArray().ToArray();
        var notices = root.GetProperty("notices").EnumerateArray().ToArray();
        Require(faces.Length == 21 && notices.Length == 6, "The bundle must contain 21 static faces and six OFL notices.");
        Require(faces.Select(face => face.GetProperty("family").GetString()).Distinct().Order().SequenceEqual(
            new[] { "Chakra Petch", "Fahkwang", "Kanit", "Mitr", "Sriracha", "Trirong" }), "All six families must be bundled.");
        Require(root.GetProperty("source").GetProperty("commit").GetString() == "e7db6ca603fd4862010383ff17ffd6cc4ffac1c0",
            "The font bundle must retain its pinned source revision.");
        Require(Directory.GetFiles(ThaiFonts.BundleDirectory, "*.ttf", SearchOption.AllDirectories).Length == 21
            && Directory.GetFiles(ThaiFonts.BundleDirectory, "OFL.txt", SearchOption.AllDirectories).Length == 6,
            "The copied output must contain every face and notice.");
        foreach (var file in faces.Concat(notices))
        {
            string path = Path.Combine(ThaiFonts.BundleDirectory, file.GetProperty("file").GetString()!);
            byte[] bytes = File.ReadAllBytes(path);
            Require(bytes.Length == file.GetProperty("byteLength").GetInt32()
                && Convert.ToHexString(SHA256.HashData(bytes)).Equals(file.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase),
                $"The byte length and SHA-256 must match for {path}.");
        }
        foreach (var face in faces)
        {
            string family = face.GetProperty("family").GetString()!;
            string path = Path.GetFullPath(Path.Combine(ThaiFonts.BundleDirectory, face.GetProperty("file").GetString()!));
            var weight = FontWeight.FromOpenTypeWeight(face.GetProperty("weight").GetInt32());
            var typeface = new Typeface(ThaiFonts.Family(family), FontStyles.Normal, weight, FontStretches.Normal);
            Require(typeface.TryGetGlyphTypeface(out var glyph) && ThaiFonts.IsBundleGlyph(family, glyph)
                && Path.GetFullPath(glyph.FontUri.LocalPath).Equals(path, StringComparison.OrdinalIgnoreCase)
                && glyph.Weight.ToOpenTypeWeight() == weight.ToOpenTypeWeight(),
                $"{family} {weight} must load its exact bundle file, not an installed substitute.");
            foreach (string probe in Probes)
            {
                Require(ThaiTypefaces.Covers(family, weight, probe), $"{family} {weight} must cover the probe: {probe}");
                foreach (int size in new[] { 48, 96 })
                {
                    var text = new FormattedText(probe, CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                        typeface, size, Brushes.Black, 1);
                    Require(!text.BuildGeometry(new Point()).Bounds.IsEmpty, $"{family} {weight} must shape the probe at {size}px.");
                }
            }
        }
        string substitute = Path.Combine(Path.GetTempPath(), "t19-font-substitute-" + Guid.NewGuid().ToString("N") + ".ttf");
        try
        {
            File.Copy(Path.Combine(ThaiFonts.BundleDirectory, "Kanit", "Kanit-Regular.ttf"), substitute);
            var glyph = new GlyphTypeface(new Uri(substitute));
            Require(glyph.FamilyNames.Values.Contains("Kanit") && !ThaiFonts.IsBundleGlyph("Kanit", glyph),
                "A same-name, byte-identical face outside the bundle must be rejected.");
        }
        finally { File.Delete(substitute); }
        Require(ThaiFonts.Family("Leelawadee UI").Source == "Leelawadee UI" && !ThaiFonts.IsBundled("Leelawadee UI"),
            "Unbundled family resolution must keep the system face.");
        Require(ThaiTypefaces.Pick(ThaiTypefaceCategory.Rounded, Array.Empty<string>()) is { Family: "Mitr", Matched: true }
            && ThaiTypefaces.Pick(ThaiTypefaceCategory.Handwritten, Array.Empty<string>()) is { Family: "Sriracha", Matched: true },
            "Bundled category faces must work without installed copies.");
        Require(CaptionStyles.Resolve(new CaptionStyleOptions(Typeface: "Kanit"), Array.Empty<string>()).Typeface == "Kanit",
            "An explicit bundled family must survive settings resolution without an installed copy.");
        Console.WriteLine("PASS check-fonts: 21 TTFs, six OFL notices; SHA-256, bundle FontUri, six probes and substitute rejection.");
        Console.WriteLine($"Bundled families installed in Windows: {Fonts.SystemFontFamilies.Count(family => ThaiFonts.IsBundled(family.Source))}.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
