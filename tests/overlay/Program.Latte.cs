using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Translumo.Local;

internal static partial class Program
{
    // The C# port of LATTE matches the Python runtime (0.1.2) token for token on real graded captions and edge cases, and
    // its tiers stop the graded word splits while leaving ordinary word boundaries free.
    private static void CheckLatte()
    {
        Require(ThaiWordSegmenter.Available, $"LATTE assets and ONNX Runtime must load beside the check: {ThaiWordSegmenter.LoadFailure}");
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "latte-fixture.json")));
        int rows = 0;
        foreach (var row in fixture.RootElement.EnumerateArray())
        {
            string text = row.GetProperty("text").GetString()!;
            foreach (string unit in ThaiWordSegmenter.Units)
            {
                var expected = row.GetProperty(unit).EnumerateArray().Select(token => token.GetString()!).ToArray();
                var actual = ThaiWordSegmenter.Tokens(text, unit) ?? [];
                Require(actual.SequenceEqual(expected),
                    $"LATTE {unit} '{text}': expected {string.Join('|', expected)}, got {string.Join('|', actual)}.");
            }
            rows++;
        }
        Require(rows > 400, $"LATTE fixture is too small ({rows} rows).");
        static double Cost(string text, string left) => ThaiWordSegmenter.BreakCost(text, left.Length);
        Require(Cost("ถ้าเป็นคนน่ารักก็ดี", "ถ้าเป็นคนน่า") >= .9 && Cost("ไม่ได้เขียนต่อเนื่องกัน", "ไม่ได้เขียนต่อ") >= .5
            && Cost("ที่มันคาสเทลลาเหรอ", "ที่มันคาส") >= .9, "Graded word splits must cost a break.");
        Require(Cost("ถ้าเป็นคนน่ารักก็ดี", "ถ้าเป็นคนน่ารัก") == 0 && Cost("เรื่องในอดีตก็เช่นกัน", "เรื่องในอดีต") == 0,
            "Ordinary word boundaries must stay free.");
        Require(SubtitleOverlay.ThaiWords("ที่มันคาสเทลลาเหรอ").All(word => word != "คาส"), "A loanword must not be cut inside a morpheme.");
    }
}
