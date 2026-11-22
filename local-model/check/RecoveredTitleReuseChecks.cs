using System.Collections.Immutable;
using Translumo.Local;
internal static class RecoveredTitleReuseChecks
{
    internal static void Run()
    {
        static void Require(bool value, string message) { if (!value) throw new System.Exception(message); }
        var original = new CanonicalSourcePassage(ImmutableArray.Create("AB CD"), "independent") { VerifiedTitle = "AB CD" };
        var grouped = new CanonicalSourcePassage(ImmutableArray.Create("AB", "CD"), "joined:2") { VerifiedTitle = "ABCD" };
        var revision = (string)typeof(LocalTranslator).GetField("CanonicalPromptRevision",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        var saved = new CanonicalTranslation(original, "ja", "en", "runtime", revision,
            "general-terms", "stop", "model output", MangaMode: true);
        Require(LocalTranslator.ReuseExactTitle(grouped, new[] { saved }, "ja-comic", "en", "runtime", null)?.Text == saved.Text,
            "Exact normalized title reuses the model output across source line boundaries.");
        Require(LocalTranslator.ReuseExactTitle(grouped, new[] { saved, saved with { Text = "different model output" } },
            "ja-comic", "en", "runtime", null) is null, "Ambiguous title translations must abstain.");
        Require(LocalTranslator.ReuseExactTitle(grouped, new[] { saved }, "ja-comic", "en", "changed-runtime", null) is null,
            "Title reuse must retain configuration provenance.");
    }
}
