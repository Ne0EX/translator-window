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
        static int Boundary(string text, string left)
        {
            var tokens = SubtitleOverlay.ThaiWords(text);
            int end = 0;
            for (int at = 0; at < tokens.Length - 1; at++)
            {
                end += tokens[at].Length;
                if (end == left.Length) return at;
            }
            return -1;
        }
        foreach (var (text, left) in new[] {
            ("งานนั้น ฉันจะเป็นคนทำเองค่ะ", "งานนั้น ฉันจะ"),
            ("แต่ถ้าเดินไป", "แต่ถ้า"), ("ก็คงจะเดินไป", "ก็คงจะ"), ("ก็จะเดินไป", "ก็จะ"),
            ("ต่างๆ ก็คงจะดีนะ", "ต่างๆ ก็"), ("ฉันก็สามารถเดินได้", "ฉันก็") })
        {
            var tokens = SubtitleOverlay.ThaiWords(text);
            int at = Boundary(text, left);
            Require(at >= 0 && SubtitleLayout.BreakPenalty(tokens, at) >= .2,
                $"Actual tokens retain opener cost: {string.Join('|', tokens)}.");
        }
        Require(Boundary("หนึ่งเท่านั้น", "หนึ่ง") >= 0 && Boundary("1 ข้อความ", "1 ") >= 0,
            "A unit prefix inside another word must not swallow the preceding boundary.");
        foreach (var (text, unit) in new[] { ("20 เท่า", "20 เท่า"), ("50 เท่าเลยทีเดียว", "50 เท่า"),
            ("1 จุด", "1 จุด"), ("2 สัปดาห์", "2 สัปดาห์"), ("2 ชั้น", "2 ชั้น") })
            Require(SubtitleOverlay.ThaiWords(text).Any(word => word.StartsWith(unit, StringComparison.Ordinal)),
                $"A complete number and unit stay together: {text}.");
        const string phrase = "จะแต่งงานหรือไม่?";
        var displayTokens = SubtitleOverlay.ThaiWords(phrase);
        var displayCosts = SubtitleOverlay.DisplayBreakCosts(phrase, displayTokens);
        Require(displayCosts.SequenceEqual(Enumerable.Range(0, displayTokens.Length - 1)
                .Select(at => SubtitleLayout.BreakPenalty(displayTokens, at)))
            && SubtitleOverlay.DisplayBreakCosts("โอฮายโย!!", SubtitleOverlay.ThaiWords("โอฮายโย!!")).All(cost => cost == 0),
            "Display fitting receives actual boundary costs, except the recognized syllable stack.");
        var displayStyle = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, "Kanit", CaptionWeight.Bold,
            "#000000", CaptionEffect.None), Array.Empty<string>()) with { AutoStyling = true };
        var displayBox = new System.Windows.Rect(0, 0, 102, 186);
        var displayFit = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40, Footprint: displayBox,
            Role: LetteringRole.Banner, Vertical: false), displayStyle, phrase, displayBox, 18, 1, displayTokens, default,
            boundaryCosts: displayCosts)!;
        Require(displayFit.Fits && !displayFit.Text.StartsWith("จะ\n", StringComparison.Ordinal),
            "Actual token costs prevent a larger display fit from stranding the opener.");
        // A caption that is one morpheme stacks between its syllables only, whatever punctuation follows it.
        static int[] Inner(string text, int letters)
        {
            var words = SubtitleOverlay.ThaiWords(text);
            return words.Select((_, i) => words.Take(i).Sum(word => word.Length)).Where(at => at > 0 && at < letters).ToArray();
        }
        Require(Inner("โอฮายโย", 7).SequenceEqual(Inner("โอฮายโย!!", 7)) && Inner("โอฮายโย", 7).Length > 0
            && Inner("โอฮายโย", 7).All(at => at is 2 or 5), "One-morpheme captions must stack on syllables, alike with or without punctuation.");
        Require(Inner("โบชากิจิชา", 10).Length > 0, "A one-morpheme sound must be able to stack instead of shrinking onto one line.");
        Require(SubtitleOverlay.ThaiWords("ยายาาาา!!").All(word => word[0] != 'า'), "No line may open on a vowel that cannot start a syllable.");
        foreach (string text in new[] { "คันท์คู!?", "ฮัมม์!?", "เขาไปจันทร์บุรี", "นักวิทยาศาสตร์คนนั้น", "มาสเตอร์ของฉัน" })
            Require(SubtitleOverlay.ThaiWords(text).All(word => !word.StartsWith("์") && !(word.Length > 1 && word[1] == '์')
                    && !(word.Length > 2 && word[0] is >= 'ก' and <= 'ฮ' && word[1] is >= 'ก' and <= 'ฮ' && word[2] == '์')),
                $"A silenced consonant or cluster must not open a line: {string.Join('|', SubtitleOverlay.ThaiWords(text))}.");
    }
}
