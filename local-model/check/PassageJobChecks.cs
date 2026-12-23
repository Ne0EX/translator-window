using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuki.Local;
using Process = System.Diagnostics.Process;

// One worker with many open requests: their order, who shares one, who may leave, how many there are, and what a failure costs.
internal static class PassageJobChecks
{
    private sealed class CallbackFailure : Exception { }

    internal static async Task Run(ScriptedWorker worker)
    {
        string model = Path.GetTempPath();
        using var translator = worker.Translator(model);
        Task<CanonicalTranslation> Ask(string text, CancellationToken token = default)
            => translator.TranslateCanonicalAsync(new(ImmutableArray.Create(text), "independent"), "ja-comic", "th", token);
        Task<ImmutableArray<CanonicalPassageResult>> Page(string[] texts, Func<string, Task>? progress = null, CancellationToken token = default)
            => translator.TranslatePassagesAsync(texts.Select((text, index) => new TextRegion(text, new Rectangle(index * 50, 10, 40, 80), null, 0, 1,
                SourceCompleteness.Complete, SourceCompleteness.Complete, PassageMembershipEvidence.IndependentDetection,
                PassageMembershipConfidence.Confirmed)).ToArray(), "ja-comic", "th", token,
                progress is null ? null : passage => progress(passage.Translation.Source.SourceText));
        static string Pid(CanonicalTranslation value) => value.Text.Split('|')[1];
        static long Request(CanonicalTranslation value) => long.Parse(value.Text.Split('|')[2]);
        Task Sent(int count, string what) => ScriptedWorker.Until(() => worker.Calls() >= count, what);

        Require(translator.Parallelism == 1, "A worker that has not said anything has one slot");
        await translator.StartAsync(default);
        Require(translator.Parallelism == 4 && worker.Calls() == 0, "The warm-up did not learn the worker's slots, or asked for a text");
        var first = await Ask("first");

        // Each answer is freed by the arrival before it, so the order is the worker's and nobody waits for the slowest.
        string[] page = ["hold a", "hold b", "hold c"];
        var shown = new List<string>();
        int calls = worker.Calls();
        var translating = Page(page, text => {
            shown.Add(text);
            if (shown.Count < page.Length) worker.Free(page[^(shown.Count + 1)]);
            return Task.CompletedTask;
        });
        await Sent(calls + 3, "the page's requests");
        worker.Free(page[^1]);
        var values = await translating;
        Require(shown.SequenceEqual(page.Reverse()) && values.Select(value => value.Translation.Source.SourceText).SequenceEqual(page)
            && worker.Asked().Skip(calls).SequenceEqual(page), "Requests leave in reading order, arrivals are shown in the worker's order, results follow the page");
        Require(values.All(value => value.Translation.Text.StartsWith(value.Translation.Source.SourceText + "|")), "A reply reached another passage");

        page = ["hold d", "hold e", "hold f", "hold g"];
        int inside = 0; bool overlapped = false;
        translating = Page(page, async _ => {
            overlapped |= Interlocked.Increment(ref inside) != 1;
            await Task.Delay(30);
            Interlocked.Decrement(ref inside);
        });
        await Sent(calls + 7, "the second page's requests");
        worker.Free(page);
        await translating;
        Require(!overlapped, "Two arrivals were handed over at the same time");

        using (var leaving = new CancellationTokenSource())
        {
            int handed = 0, entries = translator.CanonicalCacheState.Entries;
            await Canceled(Page(["here", "here too"], async _ => {
                handed++;
                await ScriptedWorker.Until(() => translator.CanonicalCacheState.Entries == entries + 2, "both translations");
                await Task.Delay(50);
                leaving.Cancel();
            }, leaving.Token));
            Require(handed == 1, "A caller that left while one arrival was shown got the next one");
        }

        calls = worker.Calls();
        int cancels = worker.Canceled().Length;
        using (var leaving = new CancellationTokenSource())
        {
            var one = Ask("hold shared", leaving.Token);
            var two = Ask("hold shared");
            await Sent(calls + 1, "the shared request");
            leaving.Cancel();
            await Canceled(one);
            worker.Free("hold shared");
            var value = await two;
            Require(ReferenceEquals(value, await Ask("hold shared")) && worker.Calls() == calls + 1 && worker.Canceled().Length == cancels,
                "One of two callers left, and the job was asked for again or canceled");
        }

        calls = worker.Calls();
        using (var leaving = new CancellationTokenSource())
        {
            var gone = Ask("deaf passage", leaving.Token);
            await Sent(calls + 1, "the request that is left");
            leaving.Cancel();
            await Canceled(gone);
            Require(translator.CanonicalCacheState.Inflight == 0, "The last caller left, and its job is still in the way");
            var again = Ask("deaf passage");
            await Sent(calls + 2, "the same passage again, beside the old request");
            long[] requests = worker.Requests().Skip(calls).Select(line => line.GetProperty("id").GetInt64()).ToArray();
            await ScriptedWorker.Until(() => worker.Canceled().Skip(cancels).SequenceEqual(requests[..1]), "the cancel of the old request");
            worker.Free("deaf passage");
            var value = await again;
            worker.Free("deaf passage");   // the old one, which nobody waits for
            Require(Pid(await Ask("after the old answer")) == Pid(first) && Request(value) == requests[1]
                && ReferenceEquals(value, await Ask("deaf passage")), "The answer to a canceled request took part");
        }

        // Stops a request at one of its stages, so that something else can happen first.
        async Task<Task<CanonicalTranslation>> Held(string text, string at, ManualResetEventSlim go, CancellationToken token = default)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventLog.BeginPass(0, (stage, _) => { if (stage == at) { reached.SetResult(); go.Wait(); } });
            var asked = Task.Run(() => Ask(text, token));
            await reached.Task;
            return asked;
        }
        // The answer is here and checked when the last caller leaves, or when another answer costs the worker its trust.
        using (var go = new ManualResetEventSlim())
        using (var leaving = new CancellationTokenSource())
        {
            var late = await Held("late", "translation-passage-received", go, leaving.Token);
            leaving.Cancel();
            await Canceled(late);
            go.Set();
            await Task.Delay(100);
            calls = worker.Calls();
            await Ask("late");
            Require(worker.Calls() == calls + 1, "A canceled job wrote the cache");
        }
        using (var go = new ManualResetEventSlim())
        {
            var kept = await Held("kept", "translation-passage-received", go);
            await Fails<InvalidOperationException>(Ask("bad-source"), "invalid response");
            go.Set();
            var value = await kept;
            Require(translator.Parallelism == 1 && translator.CanonicalCacheState.Entries == 0, "A lost worker still names its slots or fills the cache");
            Require(Pid(await Ask("kept")) != Pid(value), "A job whose worker is gone wrote the cache");
        }

        // The broken worker's other request is over, even if nobody has told its callers yet.
        using (var go = new ManualResetEventSlim())
        {
            calls = worker.Calls();
            var doomed = await Held("deaf doomed", "translation-request-dispatched", go);
            await Sent(calls + 1, "the request that the worker takes along");
            await Fails<InvalidOperationException>(Ask("bad-source"), "invalid response");
            var retried = Ask("deaf doomed");
            await Sent(calls + 3, "the same passage in the next worker, not in a request that can only fail");
            go.Set();
            await Fails<InvalidOperationException>(doomed, "Local translation worker stopped.");
            worker.Free("deaf doomed");
            first = await Ask("first");
            Require(Pid(await retried) == Pid(first), "The next worker did not answer the passage asked again");
        }

        // 64 places. A canceled page sends nothing more, also when a place that it frees reaches its own waiting passage.
        string[] many = Enumerable.Range(0, 70).Select(index => $"hold {index:00}").ToArray();
        calls = worker.Calls(); cancels = worker.Canceled().Length;
        using (var leaving = new CancellationTokenSource())
        {
            translating = Page(many, _ => throw new Exception("A canceled page got a translation."), leaving.Token);
            await Sent(calls + 64, "64 requests");
            BeforeThePool(leaving.Cancel);
            await Canceled(translating);
            Require(translator.CanonicalCacheState.Inflight == 0, "A canceled page left jobs behind");
            Require(Pid(await Ask("after the page")) == Pid(first), "A canceled page cost the worker");
            int sent = worker.Calls() - calls - 1, taken = worker.Canceled().Length - cancels;
            Require(sent == 64 && taken == 64, $"A canceled page sent {sent} requests and {taken} cancels, not 64 of each");
        }

        // The same page again: more passages wait, in reading order, and so does another caller. None is refused.
        calls = worker.Calls();
        translating = Page(many);
        await Sent(calls + 64, "64 requests again");
        var behind = Ask("hold behind");
        using (var leaving = new CancellationTokenSource())
        {
            var gone = Ask("hold nobody", leaving.Token);
            leaving.Cancel();
            await Canceled(gone);   // at once, although no place is free
        }
        await Task.Delay(150);
        Require(worker.Calls() == calls + 64 && translator.CanonicalCacheState.Inflight == 64 && !behind.IsCompleted, "The 64 places do not hold");
        worker.Free(many[..64]);
        await Sent(calls + 71, "the passages that waited for a place");
        worker.Free([.. many[64..], "hold behind"]);
        values = await translating;
        await behind;
        Require(values.Select(value => value.Translation.Source.SourceText).SequenceEqual(many)
            && worker.Asked().Skip(calls).Where(text => text != "hold behind").SequenceEqual(many), "Passages beyond the 64th lost their order");

        // One failure ends the page. What is there stays, and so does the worker.
        async Task FailedPage<T>(string failing, string message, Func<string, Task>? progress = null) where T : Exception
        {
            calls = worker.Calls(); cancels = worker.Canceled().Length;
            await Fails<T>(Page([$"hold {failing} 1", failing, $"hold {failing} 2"], progress), message);
            Require(translator.CanonicalCacheState.Inflight == 0, "The failed page left jobs behind");
            await ScriptedWorker.Until(() => worker.Canceled().Length == cancels + 2, "the cancel of the page's other requests");
            Require(Pid(await Ask("after " + failing)) == Pid(first) && ReferenceEquals(first, await Ask("first")) && translator.Parallelism == 4
                && worker.Calls() == calls + 4, "A failure that names one request cost the worker or its cache");
        }
        await FailedPage<LocalTranslator.OutputLimitException>("limit", "Local translation: Translation reached its output limit", _ => throw new Exception("A failed page got a translation."));
        await FailedPage<InvalidOperationException>("error", "Local translation: forced failure");
        await FailedPage<CallbackFailure>("plain", "", _ => throw new CallbackFailure());
        calls = worker.Calls();
        await Ask("plain");
        Require(worker.Calls() == calls, "A passage that arrived was not kept because its page failed later");

        var open = Ask("hold open");
        await Sent(calls + 1, "a request to be open when the worker dies");
        await Fails<InvalidOperationException>(Ask("die"), "Local translation worker stopped.");
        await Fails<InvalidOperationException>(open, "Local translation worker stopped.");
        Require(translator.CanonicalCacheState is { Entries: 0, Inflight: 0 } && translator.Parallelism == 1, "A dead worker left its cache, jobs or slots");
        var next = await Ask("first");
        Require(Pid(next) != Pid(first) && translator.Parallelism == 4, "The next call did not start a new worker");

        using (var missing = new LocalTranslator(worker.FilePath + ".missing", worker.FilePath, model))
        {
            await Fails<FileNotFoundException>(missing.StartAsync(default), "Run local-model/setup.ps1 first.");
            await Fails<FileNotFoundException>(missing.TranslateCanonicalAsync(new(ImmutableArray.Create("first"), "independent"), "ja-comic", "th", default), "Run local-model/setup.ps1 first.");
            Require(missing.CanonicalCacheState.Inflight == 0, "A worker that cannot start left a job behind");
        }

        calls = worker.Calls();
        open = Ask("hold to the end");
        await Sent(calls + 1, "a request to be open at the end");
        using var process = Process.GetProcessById(int.Parse(Pid(next)));
        translator.Dispose();
        Require(process.WaitForExit(5000), "Dispose did not stop the worker");
        await Fails<InvalidOperationException>(open, "Local translation worker stopped.");
        await Fails<ObjectDisposedException>(Ask("first"), "");
        Console.WriteLine("PASS: passage jobs: warm-up and slots, reading/arrival/result order, one arrival at a time, shared jobs, leaving and asking again, "
            + "nothing cached from canceled jobs or lost workers, 64 places, output limit/worker error/callback failure on a live worker, worker death, missing runtime, disposal.");
    }

    private static void Require(bool valid, string message) { if (!valid) throw new Exception(message); }
    // Runs this while every pool thread is taken, so that what it leaves to the pool comes after it.
    private static void BeforeThePool(Action action)
    {
        var go = new ManualResetEventSlim();   // not disposed: a late thread may still wait on it
        int queued = 0, started = 0;
        do
        {
            queued++;
            ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Increment(ref started); go.Wait(); }, null);
        } while (SpinWait.SpinUntil(() => Volatile.Read(ref started) == queued, 50));
        try { action(); }
        finally { go.Set(); }
    }
    private static async Task Canceled(Task action)
    { try { await action.WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { } }
    private static async Task Fails<T>(Task action, string message) where T : Exception
    {
        Exception? met = null;
        try { await action.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception error) { met = error; }
        if (met?.GetType() != typeof(T) || !met.Message.Contains(message)) throw new Exception($"Expected {typeof(T).Name} \"{message}\", met {met}");
    }
}
