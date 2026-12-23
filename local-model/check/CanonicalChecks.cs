using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Tsuzuki.Local;

internal static class CanonicalChecks
{
    internal static async Task Run(ScriptedWorker worker)
    {
        RecoveredTitleReuseChecks.Run();
        string model = Path.Combine(Path.GetTempPath(), "canonical-model-" + Guid.NewGuid());
        Directory.CreateDirectory(model);
        string asset = Path.Combine(model, "fixture.gguf");
        File.WriteAllText(asset, "fake model: never loaded");
        try
        {
            using var translator = worker.Translator(model);
            var stageTrace = new ConcurrentQueue<(string Stage, JsonElement Detail)>();
            EventLog.BeginPass(0, (stage, detail) => stageTrace.Enqueue((stage, JsonSerializer.SerializeToElement(detail))));
            CanonicalSourcePassage Source(params string[] blocks) => new(blocks.ToImmutableArray(), blocks.Length == 1 ? "independent" : "joined:" + blocks.Length);
            Task<CanonicalTranslation> Translate(CanonicalSourcePassage passage) => translator.TranslateCanonicalAsync(passage, "ja-comic", "th", default);
            int Calls() => worker.Calls();
            var passage = Source(" first unchanged ", "second");
            int calls = Calls();
            var first = await Translate(passage);
            var same = await Translate(Source(" first unchanged ", "second"));
            Require(Calls() == calls + 1 && ReferenceEquals(first, same), "Identical immutable semantic source did not reuse canonical text");
            var firstTrace = stageTrace.ToArray();
            Require(firstTrace.Select(item => item.Stage).SequenceEqual(new[] {
                    "translation-request-enqueued", "translation-request-dispatched", "translation-passage-received", "translation-request-complete" })
                && firstTrace.Select(item => item.Detail.GetProperty("requestId").GetInt64()).Distinct().Count() == 1
                && firstTrace.Where(item => item.Stage != "translation-passage-received").All(item => item.Detail.GetProperty("count").GetInt32() == 1)
                && firstTrace[2].Detail.GetProperty("index").GetInt32() == 0
                && firstTrace[1].Detail.GetProperty("queueMilliseconds").GetDouble() >= 0
                && firstTrace[2].Detail.GetProperty("sourceRevision").GetString() == passage.SourceRevision
                && firstTrace[2].Detail.GetProperty("nativeTiming").GetProperty("queueMs").GetDouble() == 2
                && firstTrace[2].Detail.GetProperty("nativeTiming").GetProperty("predictedMs").GetDouble() == 5,
                "Translation trace lost request identity, validated passage/native timings, or fabricated a cache-hit request");
            stageTrace.Clear();
            await translator.StartAsync(default);
            Require(stageTrace.Select(item => item.Stage).SequenceEqual(new[] {
                    "translation-request-enqueued", "translation-request-dispatched", "translation-request-complete" })
                && stageTrace.All(item => item.Detail.GetProperty("count").GetInt32() == 0), "A warm-up on record counts as a passage");
            Require(first.Source.SourceText == " first unchanged \nsecond" && first.FinishReason == "stop"
                && first.ConfigurationIdentity.Length == 64 && first.GlossaryIdentity == "vocab-0123abcd"
                && first.PromptTokens + first.OutputTokenLimit <= first.ContextTokenLimit, "Provenance/source/capacity lost");
            await Translate(Source("second", " first unchanged "));
            await Translate(Source(" first corrected ", "second"));
            await translator.TranslateCanonicalAsync(passage with { Scope = "other" }, "ja-comic", "th", default);
            await translator.TranslateCanonicalAsync(passage, "en", "th", default);
            await translator.TranslateCanonicalAsync(passage, "ja-comic", "ko", default);
            Require(Calls() == calls + 6, "Source/order/scope/language changes reused stale meaning");

            calls = Calls();
            var label = Source("same source");
            await Translate(label);
            await Translate(label with { VerifiedTitle = "same source" });
            await Translate(label with { NoSheet = true });
            await Translate(label with { NoSheet = true });
            Require(Calls() == calls + 3, "Title and accent requests must not reuse sheet-influenced translations");
            bool[] Sheets() => worker.Requests().Skip(calls).Select(request => request.GetProperty("suppressSheet").GetBoolean()).ToArray();
            Require(Sheets().SequenceEqual(new[] { false, true, true }), "Title and accent requests must suppress sheet terminology");
            calls = Calls();
            await Translate(Source("page title") with { VerifiedTitle = "page title" });
            Require(Sheets().SequenceEqual(new[] { true }), "Page-verified titles must suppress sheet terminology without a window series");

            TextRegion Region(string text, string? group, int order, int count, int x) => new(text, new Rectangle(x, 10, 40, 80), group, order, count,
                SourceCompleteness.Complete, SourceCompleteness.Complete,
                group is null ? PassageMembershipEvidence.IndependentDetection : PassageMembershipEvidence.SourceAnnotation,
                PassageMembershipConfidence.Confirmed);
            var regions = new[] { Region("three", "group", 2, 3, 200), Region("one", "group", 0, 3, 0), Region("two", "group", 1, 3, 100), Region("neighbor", null, 0, 1, 300) };
            calls = Calls();
            var results = await translator.TranslatePassagesAsync(regions, "ja-comic", "th", default);
            Require(results.Length == 2 && results[0].Translation.Source.SourceText == "one\ntwo\nthree"
                && results[0].RegionIndices.SequenceEqual(new[] { 1, 2, 0 }) && results[1].Translation.Source.SourceText == "neighbor", "Passage/neighbor job boundary changed ordered raw source");
            int firstView = Calls();
            var moved = regions.Select(region => region with { Bounds = new Rectangle(region.Bounds.X + 50, 20, 80, 160), PassageId = region.PassageId is null ? null : "new-view" }).ToArray();
            var reused = await translator.TranslatePassagesAsync(moved, "ja-comic", "th", default);
            // Connected bubbles are one utterance translated whole (the overlay splits it across the lobes); geometry, zoom
            // or association-locator changes reuse it without asking the worker again.
            Require(firstView > calls && Calls() == firstView && ReferenceEquals(results[0].Translation, reused[0].Translation)
                && results[0].BlockTexts.IsDefault, "Geometry/zoom/association locator changed semantic job");
            var clipped = new[] { regions[2] with { VerifiedPassageContext = "[1] one\n[2] two\n[3] three" } };
            var subset = await translator.TranslatePassagesAsync(clipped, "ja-comic", "th", default, retained: results);
            Require(subset.Length == 1 && subset[0].SourceOrders.SequenceEqual(new[] { 1 }) && ReferenceEquals(subset[0].Translation, results[0].Translation), "Verified subset regenerated/reallocated full source");
            Require((await translator.TranslatePassagesAsync(new[] { regions[2] with { VerifiedPassageContext = null } }, "ja-comic", "th", default)).Length == 0, "Unseen continuation was guessed");

            translator.ConfigureCanonicalCache(1, 100_000);
            calls = Calls();
            await Translate(Source("eviction-a")); await Translate(Source("eviction-b")); await Translate(Source("eviction-a"));
            Require(Calls() == calls + 3 && translator.CanonicalCacheState.Entries == 1, "Count-bounded eviction did not regenerate equivalent source");
            translator.ConfigureCanonicalCache(2, 128);
            calls = Calls(); await Translate(Source("oversized-entry")); await Translate(Source("oversized-entry"));
            Require(Calls() == calls + 2 && translator.CanonicalCacheState.AccountedRetentionBytes == 0, "Oversized output entered byte-bounded cache");
            translator.ConfigureCanonicalCache(128, 2 * 1024 * 1024);
            await Translate(Source("long-queue"));   // the worker queues, so a job may wait longer than one job can take
            foreach (string fault in new[] { "bad-source", "bad-configuration", "bad-finish", "bad-glossary", "short-glossary", "old-glossary", "bad-text",
                         "bad-queue", "bad-http", "bad-sum", "bad-attempts", "bad-parallelism", "bad-event" })
            {
                var kept = await Translate(Source("kept"));
                int publications = 0, entries = translator.CanonicalCacheState.Entries;
                calls = Calls();
                var found = await translator.TranslatePassagesAsync(new[] { Region(fault, null, 0, 1, 0) }, "ja-comic", "th", default,
                    _ => { publications++; return Task.CompletedTask; });
                await Invalid(() => Translate(Source(fault)));
                Require(found.Length == 0 && publications == 0 && Calls() == calls + 1 && translator.CanonicalCacheState is { Inflight: 0 } state && state.Entries == entries,
                    "Malformed output was published, cached or asked for again: " + fault);
                Require(ReferenceEquals(kept, await Translate(Source("kept"))) && (await Translate(Source("beside " + fault))).Text.Split('|')[1] == kept.Text.Split('|')[1],
                    "Malformed output cost another passage: " + fault);
            }
            await Translate(Source("kept")); await Translate(Source("other-configuration")); calls = Calls(); await Translate(Source("kept"));
            Require(Calls() == calls + 1, "A worker that changed its configuration reused what the one before had made");
            await Translate(Source("runtime-change")); calls = Calls();
            File.AppendAllText(asset, "changed asset"); await Translate(Source("runtime-change"));
            Require(Calls() == calls + 1, "Changed model asset reused stale worker/cache");
            File.AppendAllText(worker.FilePath, "\n# changed worker revision\n"); calls = Calls(); await Translate(Source("runtime-change"));
            Require(Calls() == calls + 1, "Changed prompt/worker revision reused stale cache");
            int ending = int.Parse((await Translate(Source("exit"))).Text.Split('|')[1]);   // it answers with its process id and ends
            try { using var process = System.Diagnostics.Process.GetProcessById(ending); await process.WaitForExitAsync(); } catch (ArgumentException) { }
            calls = Calls(); await Translate(Source("exit"));
            Require(Calls() == calls + 1, "Exited worker retained stale configuration cache");
            Console.WriteLine("PASS: canonical ordered 2/3-block jobs, neighbor isolation, immutable geometry/subset reuse, semantic/runtime invalidation, byte/count eviction, malformed output rejection, process liveness.");
        }
        finally { File.Delete(asset); Directory.Delete(model); }
    }
    private static void Require(bool valid, string message) { if (!valid) throw new Exception(message); }
    private static async Task Invalid(Func<Task> action)
    { try { await action(); throw new Exception("Invalid canonical reply accepted"); } catch (InvalidOperationException) { } }
}
