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
        translator.Channel.Pauses = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 99).ToArray();   // it loses many workers here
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
            await Fails(Ask("die"), "stopped", "Local translation stopped.");
            go.Set();
            var value = await kept;
            Require(translator.Parallelism == 1 && translator.CanonicalCacheState.Entries == 0, "A lost worker still names its slots or fills the cache");
            Require(Pid(await Ask("kept")) != Pid(value), "A job whose worker is gone wrote the cache");
        }

        long[] Ids() => worker.Requests().Skip(calls).Select(line => line.GetProperty("id").GetInt64()).ToArray();
        // A lost worker is started again and gets what it still owes, in order and under the same ids. The callers only wait longer.
        calls = worker.Calls();
        var owed = Ask("hold owed");
        await Sent(calls + 1, "the request that the worker owes");
        var once = Ask("die once");
        var joined = Ask("hold owed");
        await Sent(calls + 3, "the first request again, alone");
        worker.Free("hold owed");
        var paid = await owed;
        first = await once;
        Require(Pid(paid) == Pid(first) && ReferenceEquals(paid, await joined) && worker.Asked().Skip(calls).SequenceEqual(["hold owed", "die once", "hold owed", "die once"])
            && Ids() is [var a, var b, var c, var d] && a == c && b == d, "A lost worker's requests did not go to the next one");

        // A failure that may pass is tried again: in the same process, then in a new one. The third costs the passage, and nobody else's.
        calls = worker.Calls();
        Require(Pid(await Ask("error once")) == Pid(first) && worker.Calls() == calls + 2, "A failure that passed cost the worker");
        calls = worker.Calls();
        translating = Page(["hold near 1", "error", "hold near 2"]);
        await Sent(calls + 7, "the third try, in a new worker");
        await Fails(Ask("error"), "failed", "Local translation: forced failure");
        worker.Free("hold near 1", "hold near 2");
        values = await translating;
        first = await Ask("first");
        Require(values.Select(value => value.Translation.Source.SourceText).SequenceEqual(["hold near 1", "hold near 2"]) && values.All(value => Pid(value.Translation) == Pid(first))
            && worker.Asked().Skip(calls).SequenceEqual(["hold near 1", "error", "hold near 2", "error", "hold near 1", "error", "hold near 2", "first"])
            && Ids().Distinct().Count() == 4, "A failure that lasted did not end after three tries, or cost another passage");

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

        // A passage that cannot be translated costs itself: the page goes on, the worker stays, and nobody asks for it again.
        calls = worker.Calls(); cancels = worker.Canceled().Length;
        translating = Page(["hold beside 1", "limit", "hold beside 2"]);
        await Sent(calls + 3, "a page with a passage that is too long");
        await Fails(Ask("limit"), "output_limit", "Local translation: Translation reached its output limit");
        worker.Free("hold beside 1", "hold beside 2");
        values = await translating;
        Require(values.Select(value => value.Translation.Source.SourceText).SequenceEqual(["hold beside 1", "hold beside 2"])
            && worker.Calls() == calls + 3 && worker.Canceled().Length == cancels && translator.CanonicalCacheState.Inflight == 0,
            "A passage that is too long cost another one, or was asked for again");
        Require(Pid(await Ask("after the limit")) == Pid(first) && ReferenceEquals(first, await Ask("first")) && translator.Parallelism == 4,
            "A failure that names one request cost the worker or its cache");

        // The caller's own failure ends its page. What is there stays, and so does the worker.
        calls = worker.Calls(); cancels = worker.Canceled().Length;
        await Fails<CallbackFailure>(Page(["hold callback 1", "plain", "hold callback 2"], _ => throw new CallbackFailure()), "");
        Require(translator.CanonicalCacheState.Inflight == 0, "The failed page left jobs behind");
        await ScriptedWorker.Until(() => worker.Canceled().Length == cancels + 2, "the cancel of the page's other requests");
        await Ask("plain");
        Require(worker.Calls() == calls + 3, "A passage that arrived was not kept because its page failed later");

        // What is open at two losses is what ends the worker, because after the first one passages go one at a time. It is given up.
        calls = worker.Calls();
        var open = Ask("hold open");
        await Sent(calls + 1, "a request to be open when the worker dies");
        var deadly = Ask("die always");
        await Sent(calls + 3, "the other request again, alone");
        worker.Free("hold open");
        await Fails(deadly, "stopped", "Local translation stopped.");
        Require(Pid(await open) != Pid(first), "A passage paid for another one that ends the worker");
        Require(translator.CanonicalCacheState is { Entries: 0, Inflight: 0 } && translator.Parallelism == 1 && worker.Calls() == calls + 4,
            "A dead worker left its cache, jobs or slots");
        var next = await Ask("first");
        Require(Pid(next) != Pid(first) && translator.Parallelism == 4, "The next call did not start a new worker");

        // What was on its way when a file of the translator changed is no passage's fault either: it is asked again.
        calls = worker.Calls();
        open = Ask("hold changed");
        await Sent(calls + 1, "a request to be open when a file changes");
        File.SetLastWriteTimeUtc(worker.FilePath, DateTime.UtcNow.AddMinutes(1));
        next = await Ask("first");
        await Fails(open, "stopped", "Local translation stopped.");
        open = Ask("hold changed");
        await Sent(calls + 3, "the same request again");
        worker.Free("hold changed");
        Require(Pid(await open) == Pid(next), "A passage was refused because the app changed its worker");

        // A worker that will not stay is no passage's fault: the page fails, and the session with it.
        using (var tired = worker.Translator(model))
        {
            var told = new List<bool>();
            tired.Lost = told.Add;
            tired.Channel.Pauses = [];
            await Fails(tired.TranslatePassagesAsync([new TextRegion("die at once", new Rectangle(0, 10, 40, 80), null, 0, 1, SourceCompleteness.Complete,
                SourceCompleteness.Complete, PassageMembershipEvidence.IndependentDetection, PassageMembershipConfidence.Confirmed)], "ja-comic", "th", default),
                "lost", "Local translation stopped.");
            Require(told.SequenceEqual([false]), "Nobody was told that the worker is gone for good");
        }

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
        await Fails(open, "stopped", "Local translation stopped.");
        await Fails<ObjectDisposedException>(Ask("first"), "");
        Console.WriteLine("PASS: passage jobs: warm-up and slots, reading/arrival/result order, one arrival at a time, shared jobs, leaving and asking again, "
            + "nothing cached from canceled jobs or lost workers, 64 places, a lost worker's debts paid by the next, failures that pass, last or end a page, missing runtime, disposal.");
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
    private static async Task<T> Fails<T>(Task action, string message) where T : Exception
    {
        Exception? met = null;
        try { await action.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception error) { met = error; }
        if (met?.GetType() != typeof(T) || !met.Message.Contains(message)) throw new Exception($"Expected {typeof(T).Name} \"{message}\", met {met}");
        return (T)met;
    }
    private static async Task Fails(Task action, string code, string message)
    { var error = await Fails<WorkerException>(action, message); Require(error.Code == code, $"\"{message}\" has the code {error.Code}, not {code}"); }
}
