using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Translumo.Local;

internal static class CanonicalChecks
{
    internal static async Task Run(string python, string worker)
    {
        RecoveredTitleReuseChecks.Run();
        string model = Path.Combine(Path.GetTempPath(), "canonical-model-" + Guid.NewGuid());
        Directory.CreateDirectory(model);
        string asset = Path.Combine(model, "fixture.gguf");
        File.WriteAllText(asset, "fake model: never loaded");
        try
        {
            using var translator = new LocalTranslator(python, worker, model);
            var stageTrace = new ConcurrentQueue<(string Stage, JsonElement Detail)>();
            translator.StageTrace = (stage, detail) => stageTrace.Enqueue((stage, JsonSerializer.SerializeToElement(detail)));
            CanonicalSourcePassage Source(params string[] blocks) => new(blocks.ToImmutableArray(), blocks.Length == 1 ? "independent" : "joined:" + blocks.Length);
            Task<CanonicalTranslation> Translate(CanonicalSourcePassage passage, CancellationToken token = default)
                => translator.TranslateCanonicalAsync(passage, "ja-comic", "th", token);
            int Calls() => File.Exists(worker + ".calls") ? File.ReadLines(worker + ".calls").Count() : 0;
            var passage = Source(" first unchanged ", "second");
            int calls = Calls();
            var first = await Translate(passage);
            var same = await Translate(Source(" first unchanged ", "second"));
            Require(Calls() == calls + 1 && ReferenceEquals(first, same), "Identical immutable semantic source did not reuse canonical text");
            var firstTrace = stageTrace.ToArray();
            Require(firstTrace.Select(item => item.Stage).SequenceEqual(new[] {
                    "translation-request-enqueued", "translation-request-dispatched", "translation-passage-received", "translation-request-complete" })
                && firstTrace.Select(item => item.Detail.GetProperty("requestId").GetInt64()).Distinct().Count() == 1
                && firstTrace[1].Detail.GetProperty("queueMilliseconds").GetDouble() >= 0
                && firstTrace[2].Detail.GetProperty("sourceRevision").GetString() == passage.SourceRevision
                && firstTrace[2].Detail.GetProperty("nativeTiming").GetProperty("queueMs").GetDouble() == 2
                && firstTrace[2].Detail.GetProperty("nativeTiming").GetProperty("predictedMs").GetDouble() == 5,
                "Translation trace lost request identity, validated passage/native timings, or fabricated a cache-hit request");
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
            var requests = File.ReadLines(worker + ".calls").Skip(calls).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                Require(requests.Select(request => request.RootElement.GetProperty("suppressSheet")[0].GetBoolean()).SequenceEqual(new[] { false, true, true }),
                    "Title and accent requests must suppress sheet terminology");
            }
            finally { foreach (var request in requests) request.Dispose(); }
            calls = Calls();
            await Translate(Source("page title") with { VerifiedTitle = "page title" });
            using (var request = JsonDocument.Parse(File.ReadLines(worker + ".calls").Last()))
                Require(Calls() == calls + 1 && request.RootElement.GetProperty("suppressSheet")[0].GetBoolean(),
                    "Page-verified titles must suppress sheet terminology without a window series");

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
            calls = Calls();
            using (var canceled = new CancellationTokenSource())
            {
                var one = Translate(Source("canon-slow"), canceled.Token);
                var two = Translate(Source("canon-slow"));
                await Task.Delay(100); canceled.Cancel();
                await Canceled(one);
                await two;
                Require(Calls() == calls + 1, "One canceled waiter duplicated/canceled a shared live job");
            }
            translator.ConfigureCanonicalCache(128, 2 * 1024 * 1024);
            calls = Calls();
            using (var canceled = new CancellationTokenSource(100)) await Canceled(Translate(Source("canon-slow"), canceled.Token));
            await Translate(Source("canon-slow"));
            Require(Calls() == calls + 2 && translator.CanonicalCacheState.Inflight == 0, "Canceled generation was cached or left an orphaned job");

            translator.ConfigureCanonicalCache(128, 2 * 1024 * 1024);
            calls = Calls();
            int canceledPublications = 0;
            string? canceledPid = null;
            using (var canceled = new CancellationTokenSource())
                await Canceled(translator.TranslatePassagesAsync(Enumerable.Range(0, 17)
                    .Select(index => Region("canon-page-" + index, null, 0, 1, index * 50)).ToArray(),
                    "ja-comic", "th", canceled.Token, passage => {
                        canceledPublications++;
                        canceledPid = passage.Translation.Text.Split('|').Last();
                        canceled.Cancel();
                        return Task.CompletedTask;
                    }));
            var afterPage = await Translate(Source("after-page-cancel"));
            Require(Calls() == calls + 2 && canceledPublications == 1
                && afterPage.Text == "after-page-cancel|" + canceledPid
                && translator.CanonicalCacheState.Inflight == 0 && translator.CanonicalCacheState.Entries == 1,
                "Page cancellation restarted the warm worker, submitted a later batch, published late progress, or cached canceled work");

            foreach (string failure in new[] { "canon-cancel-bad-active", "canon-cancel-bad-proof", "canon-cancel-error" })
            {
                translator.ConfigureCanonicalCache(128, 2 * 1024 * 1024);
                calls = Calls();
                int publications = 0;
                using (var canceled = new CancellationTokenSource())
                    await Canceled(translator.TranslatePassagesAsync(new[] { Region(failure, null, 0, 1, 0) },
                        "ja-comic", "th", canceled.Token, passage => {
                            publications++;
                            canceledPid = passage.Translation.Text.Split('|').Last();
                            canceled.Cancel();
                            return Task.CompletedTask;
                        }));
                await Invalid(async () => { await Translate(Source("must-not-dispatch")); });
                Require(Calls() == calls + 1 && publications == 1
                    && translator.CanonicalCacheState.Entries == 0 && translator.CanonicalCacheState.Inflight == 0,
                    "Cancellation hid malformed drained output or dispatched the next request before validation");
                var recovered = await Translate(Source("after-" + failure));
                Require(recovered.Text.Split('|').Last() != canceledPid,
                    "Malformed drained output failed to retire its invalid worker");
            }
            foreach (string failure in new[] { "canon-error", "canon-duplicate", "canon-mismatch", "canon-bad-proof", "canon-limit", "canon-bad-glossary", "canon-short-glossary", "canon-old-glossary", "canon-bad-timing", "canon-oversized-timing", "canon-inconsistent-timing" })
            {
                int publications = 0;
                await Invalid(async () => { await translator.TranslatePassagesAsync(new[] { Region(failure, null, 0, 1, 0) }, "ja-comic", "th", default,
                    _ => { publications++; return Task.CompletedTask; }); });
                // A passage whose own proof validated is shown on arrival; a later transport fault still fails and caches nothing.
                bool lateFault = failure is "canon-duplicate" or "canon-mismatch";
                Require(publications <= (lateFault ? 1 : 0) && translator.CanonicalCacheState.Entries == 0 && translator.CanonicalCacheState.Inflight == 0, "Malformed/limit output published or cached");
            }
            var watch = System.Diagnostics.Stopwatch.StartNew(); long publishedAt = -1;
            await translator.TranslatePassagesAsync(new[] { Region("canon-slow", null, 0, 1, 0) }, "ja-comic", "th", default,
                _ => { publishedAt = watch.ElapsedMilliseconds; return Task.CompletedTask; });
            Require(publishedAt >= 0 && watch.ElapsedMilliseconds - publishedAt >= 250, "A finished passage waited for the rest of its request");
            await Translate(Source("runtime-change")); calls = Calls();
            File.AppendAllText(asset, "changed asset"); await Translate(Source("runtime-change"));
            Require(Calls() == calls + 1, "Changed model asset reused stale worker/cache");
            File.AppendAllText(worker, "\n# changed worker revision\n"); calls = Calls(); await Translate(Source("runtime-change"));
            Require(Calls() == calls + 1, "Changed prompt/worker revision reused stale cache");
            await Translate(Source("canon-exit")); await Task.Delay(100); calls = Calls(); await Translate(Source("canon-exit"));
            Require(Calls() == calls + 1, "Exited worker retained stale configuration cache");
            Console.WriteLine("PASS: canonical ordered 2/3-block jobs, neighbor isolation, immutable geometry/subset reuse, semantic/runtime invalidation, byte/count eviction, concurrent dedup, warm cancellation/drain without later batches, canceled final validation, malformed/limit rejection, process liveness.");
        }
        finally { File.Delete(asset); Directory.Delete(model); }
    }
    private static void Require(bool valid, string message) { if (!valid) throw new Exception(message); }
    private static async Task Invalid(Func<Task> action)
    { try { await action(); throw new Exception("Invalid canonical reply accepted"); } catch (InvalidOperationException) { } }
    private static async Task Canceled(Task action)
    { try { await action; throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { } }
}
