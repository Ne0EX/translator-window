using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static class AccentMappingChecks
{
    internal static async Task Run()
    {
        const string source = "まだ君を見上げてる";
        const string target = "ยังคงมองขึ้นไปหาคุณอยู่";
        var regions = new[] { new TextRegion(source, new Rectangle(0, 0, 100, 100)) };
        var evidence = new SourceStyleEvidence(Accents: new[] {
            new SourceAccent("君", Colors.DeepPink), new SourceAccent("上", Colors.Purple)
        });
        var profile = new CaptionStyleProfile(CaptionRole.Auto, "Kanit", FontWeights.Normal,
            Colors.Black, CaptionEffect.None, Colors.White, new CaptionStyleOptions(CaptionRole.Auto));
        var prepared = new PreparedCaptionStyles(new[] { evidence }, new[] { profile }, new[] { "title" },
            new[] { CaptionHierarchy.Title }, new[] { target });
        var input = new CanonicalSourcePassage(ImmutableArray.Create(source), "independent");
        var passage = new CanonicalPassageResult(new CanonicalTranslation(input, "ja", "th", "test", "test", "none", "stop", target),
            ImmutableArray.Create(0), ImmutableArray.Create(0), null);
        var requested = new List<string>();
        var translator = new LocalTranslator { AccentTranslation = text => {
            if (!text.NoSheet) throw new InvalidOperationException("Accent translation must bypass the vocabulary sheet.");
            requested.Add(text.SourceText);
            return text.SourceText == "君" ? "คุณ" : "ด้านบน";
        }};
        var result = await LiveTranslationSession.MapPreparedEmphasisAsync(prepared, regions, new[] { passage },
            translator, "ja", "th", CancellationToken.None);
        var span = result.Emphasis?[0]?.SingleOrDefault();
        Require(span is { SourceText: "君", TargetText: "คุณ" } && span.Foreground == Colors.DeepPink
            && span.TargetStart == target.IndexOf("คุณ", StringComparison.Ordinal)
            && requested.SequenceEqual(new[] { "君", "上" }),
            "Only the independently translated span present in the unchanged canonical title may be coloured.");

        requested.Clear();
        var explicitProfile = profile with { Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#000000") };
        var explicitResult = await LiveTranslationSession.MapPreparedEmphasisAsync(prepared with { Profiles = new[] { explicitProfile } },
            regions, new[] { passage }, translator, "ja", "th", CancellationToken.None);
        var mismatch = await LiveTranslationSession.MapPreparedEmphasisAsync(prepared with { Targets = new[] { target + "!" } },
            regions, new[] { passage }, translator, "ja", "th", CancellationToken.None);
        Require(explicitResult.Emphasis?[0] is null && mismatch.Emphasis?[0] is null && requested.Count == 0,
            "Explicit colour and a changed target must both abstain without translating spans.");
        Console.WriteLine("PASS: accent mapping uses no-sheet translations, preserves canonical text, and honours colour and target guards.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
