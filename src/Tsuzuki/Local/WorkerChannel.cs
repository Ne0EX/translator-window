using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Tsuzuki.Local;

/// <summary>One worker process and its open requests, in protocol 2 (docs/plans/pipeline/run-structure.md, sections 4.7 and 4.11).
/// Every request has its own id and its own end, so a cancel or an error costs nothing else. The process starts with the first
/// request. A process that is lost is started again after a pause and gets what it still owes, and a request that "failed" is sent
/// again, the second time to a new process. Its caller only waits longer, and sees by the run of a reply that they begin anew.</summary>
internal sealed class WorkerChannel(string source, string title, Func<ProcessStartInfo> launch) : IDisposable
{
    /// <summary>What the worker says about a request: "progress", and "result" as the last one. The run counts how often the request has
    /// been sent: what an earlier run said is void.</summary>
    internal readonly record struct Reply(string Kind, JsonElement Body, int Run);

    internal sealed class Worker(Process process, SafeHandle tree, Task<string> errors)
    {
        internal readonly Process Process = process;
        internal readonly SafeHandle Tree = tree;   // the process and all it started
        internal readonly CancellationTokenSource Over = new();
        internal readonly Task<string> Errors = errors;
        internal readonly Channel<(string Line, Request? Request)> Lines = Channel.CreateUnbounded<(string, Request?)>();
        internal readonly Dictionary<long, Request> Open = new();   // under the channel's lock, as all that follows
        internal Task Ended = Task.CompletedTask;
        internal string? Fault;
        internal bool Given, Dismissed, Blamed;   // given up; by our own wish; for one request that is known
        internal TimeSpan? Pause;   // before the next process; none when it was lost once too often
        internal string[] Slow = [];
        internal long Heard = Stopwatch.GetTimestamp();   // its last word, or its first work after a rest
        internal bool Spoken;
    }

    /// <summary>One request on its way. Disposing it before its end cancels it.</summary>
    internal sealed class Request(WorkerChannel channel, long id, string line, IDisposable? owned, CancellationToken token) : IDisposable
    {
        private readonly Channel<Reply> replies = Channel.CreateUnbounded<Reply>();
        private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration watch;

        internal long Id => id;
        internal string Line => line;
        internal Worker? Worker { get; set; }   // null while it waits for a process
        internal int Runs { get; set; }
        internal int Losses { get; set; }
        internal int Failures { get; set; }
        internal EventLog.Scope? Scope { get; } = EventLog.Context;
        internal bool Canceled { get; set; }
        /// <summary>Completes when the line has left for the worker.</summary>
        internal Task Sent => sent.Task;
        /// <summary>The replies in order. They end after the result, or throw what the request failed with. A caller whose token is
        /// cancelled gets nothing more, whatever the worker still says.</summary>
        internal IAsyncEnumerable<Reply> Replies => replies.Reader.ReadAllAsync(token);

        /// <summary>The caller cannot use what the worker said: the process is given up, and this request with it.</summary>
        internal void Break(string reason) => channel.Break(this, reason);
        public void Dispose() => channel.Cancel(this);

        internal void Watch() => watch = token.UnsafeRegister(_ => Dispose(), null);
        internal void Left() => sent.TrySetResult();
        internal void Hand(Reply reply) => replies.Writer.TryWrite(reply);
        /// <summary>The caller's end: a cancelled caller does not wait for the worker.</summary>
        internal void Close(Exception? error)
        {
            watch.Unregister();
            replies.Writer.TryComplete(error);
            if (error is null or WorkerException) sent.TrySetResult();   // an answer can be faster than the note that the line has left
            else if (sent.TrySetException(error)) _ = sent.Task.Exception;   // seen, also when nobody waits for it
        }
        /// <summary>The worker's end. Only now may what the request lent it go: a mapped frame is opened by name, and Windows
        /// would hand the worker a new one full of zeros.</summary>
        internal void End(Exception? error) { Close(error); owned?.Dispose(); }
    }

    private readonly object changing = new();
    private readonly List<Request> waiting = new();
    private readonly Queue<long> losses = new();
    private Worker? current;
    private bool disposed, resting;

    /// <summary>How long a cancelled request may stay open before the worker counts as hung. A model that is being loaded
    /// cannot be interrupted, and ending the worker would make the next page pay for the load again.</summary>
    internal TimeSpan CancelLimit { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a worker with open requests may say nothing before it counts as hung, and how long before its first word,
    /// while it loads its models.</summary>
    internal TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan FirstWord { get; init; } = TimeSpan.FromSeconds(150);
    /// <summary>The pauses before a lost worker is started again. One loss more within five minutes, and it is given up.</summary>
    internal TimeSpan[] Pauses { get; set; } = { TimeSpan.FromSeconds(.5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8) };
    /// <summary>The process is gone or given up: what was learned from it no longer holds. True when it will be started again.</summary>
    internal Action<bool>? Lost { get; init; }
    internal bool Running { get { lock (changing) return current is { Process.HasExited: false }; } }
    /// <summary>What the worker does the slow way because the fast one failed, in its own fixed words and by its last result. A new
    /// process may have the fast way again.</summary>
    internal string[] Slow { get { lock (changing) return current?.Slow ?? []; } }

    /// <summary>Sends a request; lines leave in the order of the calls. <paramref name="owned"/> belongs to the channel from here on
    /// and is disposed when the worker is done with it.</summary>
    internal Request Send(long id, JsonObject body, CancellationToken token, IDisposable? owned = null)
    {
        Request request;
        try
        {
            token.ThrowIfCancellationRequested();
            body["v"] = 2; body["id"] = id;
            // The worker repeats these on its timing lines, so its work can be matched to the page that asked for it.
            if (EventLog.Context is { } scope) { body["gen"] = scope.Gen; body["pass"] = scope.Pass; }
            request = new Request(this, id, body.ToJsonString(), owned, token);
            lock (changing)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                waiting.Add(request);
                try { Deliver(); }
                catch { waiting.Remove(request); throw; }
            }
        }
        catch { owned?.Dispose(); throw; }
        request.Watch();   // outside the lock: a token cancelled meanwhile calls back at once
        return request;
    }

    // Under the lock: hands what waits to the process, in order. Not to one that is ending; its reading loop comes back here.
    private void Deliver()
    {
        if (resting || waiting.Count == 0 || current is { Process.HasExited: true }) return;
        current ??= Start();
        if (current.Open.Count == 0) current.Heard = Stopwatch.GetTimestamp();
        // What was open at a loss goes one at a time, so that a second loss has one to blame.
        while (waiting.Count > 0 && (current.Open.Count == 0 || waiting[0].Losses == 0 && current.Open.Values.All(open => open.Losses == 0)))
        {
            var request = waiting[0];
            waiting.RemoveAt(0);
            request.Worker = current;
            request.Runs++;
            current.Open.Add(request.Id, request);
            current.Lines.Writer.TryWrite((request.Line, request));
        }
    }

    /// <summary>Lets the worker end by itself: closes its input and gives it <paramref name="limit"/>. Nothing can be sent afterwards.</summary>
    internal async Task CloseAsync(TimeSpan limit)
    {
        Worker? worker;
        lock (changing) { disposed = true; worker = current; if (worker is not null) { worker.Dismissed = true; worker.Lines.Writer.TryComplete(); } }
        if (worker is not null) await Task.WhenAny(worker.Ended, Task.Delay(limit)).ConfigureAwait(false);
        Dispose();
    }

    /// <summary>Ends the worker, and with it what it has open. The next request starts a new one.</summary>
    internal void Reset()
    {
        Worker? worker;
        lock (changing) { worker = current; if (worker is not null) worker.Dismissed = true; }
        if (worker is not null) Stop(worker, null);
    }

    public void Dispose()
    {
        Request[] left;
        lock (changing) { disposed = true; left = waiting.ToArray(); waiting.Clear(); }
        Reset();
        foreach (var request in left) request.End(Gone("stopped", ""));
    }

    private WorkerException Gone(string code, string said) => new(code, $"{title} stopped. {said[^Math.Min(said.Length, 1000)..]}");

    private Worker Start()
    {
        Process process;
        try { process = Process.Start(launch()) ?? throw new InvalidOperationException("No process."); }
        // A missing file keeps its own words: they name what to install.
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException and not FileNotFoundException)
        { throw new WorkerException("lost", $"{title} could not be started. {error.Message}"); }
        SafeHandle tree;
        try { tree = ChildProcessJob.Add(process); }
        catch { process.Kill(); throw; }
        Worker worker;
        using (ExecutionContext.SuppressFlow())   // the loops outlive the pass that sends the first request
        {
            worker = new Worker(process, tree, EventLog.ForwardAsync(source, process.StandardError));
            _ = Task.Run(() => WriteAsync(worker));
            worker.Ended = Task.Run(() => ReadAsync(worker));
            _ = Task.Run(() => WatchAsync(worker));
        }
        EventLog.Write("app", source + ".worker-start", new { processId = process.Id });
        return worker;
    }

    private async Task WriteAsync(Worker worker)
    {
        try
        {
            var input = worker.Process.StandardInput;
            await foreach (var (line, request) in worker.Lines.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await input.WriteLineAsync(line).ConfigureAwait(false);
                await input.FlushAsync().ConfigureAwait(false);
                request?.Left();
            }
            input.Close();
        }
        // The pipe is broken: the worker is ending, and the reading loop tells every open request.
        catch (Exception error) when (error is IOException or InvalidOperationException) { Stop(worker, null); }
    }

    private async Task ReadAsync(Worker worker)
    {
        string? fault = null;
        try
        {
            // A process that hangs in a driver keeps its output open when it is ended.
            while (await worker.Process.StandardOutput.ReadLineAsync().WaitAsync(worker.Over.Token).ConfigureAwait(false) is { } line) Route(worker, line);
        }
        catch (OperationCanceledException) { }
        catch (Exception unread) { fault = unread.Message; }
        Stop(worker, fault);
        // Limited: a program the worker started may keep its error pipe open.
        await Task.WhenAny(Task.WhenAll(worker.Process.WaitForExitAsync(), worker.Errors), Task.Delay(2000)).ConfigureAwait(false);
        worker.Process.Dispose();
        string said = worker.Fault ?? (worker.Errors.IsCompletedSuccessfully ? worker.Errors.Result : "");
        Request[] over;
        bool forGood;
        lock (changing)
        {
            var open = worker.Open.Values.OrderBy(request => request.Id).ToArray();
            worker.Open.Clear();
            forGood = !worker.Dismissed && worker.Pause is null;
            // What was at work at two losses may be what ends the worker: it is not sent a third time. A worker takes its lines in order,
            // four at most at once, so what waits behind them is not to blame.
            over = open.Where((request, place) => worker.Dismissed || forGood || request.Canceled
                || !worker.Blamed && place < 4 && ++request.Losses > 1).ToArray();
            waiting.AddRange(open.Except(over).OrderBy(request => request.Losses));   // whoever may be to blame comes last
            if (forGood || disposed) { over = over.Concat(waiting).ToArray(); waiting.Clear(); }
        }
        var error = Gone(forGood ? "lost" : "stopped", said);
        if (!worker.Dismissed) EventLog.WriteFault("worker", error);
        foreach (var request in over) request.End(error);
        await Task.Delay(worker.Pause ?? TimeSpan.Zero).ConfigureAwait(false);
        lock (changing)
        {
            if (worker.Pause is not null) resting = false;   // a dismissed one may end while the next one is lost and rests
            over = Array.Empty<Request>();
            try { if (!disposed) Deliver(); }
            catch (Exception failure)
            {
                EventLog.WriteFault("worker", failure);
                error = failure as WorkerException ?? Gone("lost", failure.Message);
                over = waiting.ToArray();
                waiting.Clear();
            }
        }
        foreach (var request in over) request.End(error);
    }

    // A worker that has work and says nothing is hung. What takes how long is its own affair, as long as it answers something.
    private async Task WatchAsync(Worker worker)
    {
        long looked = Stopwatch.GetTimestamp();
        for (bool told = false; ; await Task.Delay(500).ConfigureAwait(false))
        {
            TimeSpan silent = TimeSpan.Zero, limit;
            int open;
            lock (changing)
            {
                if (worker.Given) return;
                // The computer slept: the clock went on, the worker did not.
                if (Stopwatch.GetElapsedTime(looked) > TimeSpan.FromSeconds(3)) worker.Heard = Stopwatch.GetTimestamp();
                looked = Stopwatch.GetTimestamp();
                open = worker.Open.Count;
                if (open > 0) silent = Stopwatch.GetElapsedTime(worker.Heard);
                limit = worker.Spoken ? Silence : FirstWord;
            }
            if (silent < TimeSpan.FromSeconds(10)) told = false;
            else if (!told) { told = true; EventLog.Write("app", source + ".stall", new { open }, silent.TotalMilliseconds, level: EventLog.Level.Warn); }
            if (silent > limit) Stop(worker, $"It said nothing for {silent.TotalSeconds:F0} s.");
        }
    }

    private void Route(Worker worker, string line)
    {
        var body = JsonSerializer.Deserialize<JsonElement>(line);
        string? Text(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        string? kind = Text("ev");
        if (kind is not ("progress" or "result" or "error" or "canceled") || !body.TryGetProperty("id", out var number) || !number.TryGetInt64(out long id))
            throw new InvalidDataException("It sent a line that is not a reply.");
        var error = kind == "error" ? new WorkerException(Text("code") ?? "failed", $"{title}: {Text("message") ?? "unknown error"}")
            : kind == "canceled" ? new WorkerException("canceled", $"{title} dropped the request.") : null;
        Request? request;
        bool again = false;
        int run = 0;
        lock (changing)
        {
            worker.Heard = Stopwatch.GetTimestamp();
            worker.Spoken |= kind is "progress" or "result";   // a cancel is answered also while the models load
            if (kind == "result")
                worker.Slow = body.TryGetProperty("slow", out var slow) ? slow.EnumerateArray().Select(name => name.GetString()!).ToArray() : [];
            if (worker.Open.TryGetValue(id, out request)) run = request.Runs;
            if (request is not null && kind != "progress")
            {
                // A failure that may pass: once more to the same process, and then, with all it has open, to a new one.
                again = error is { Code: "failed" } && !request.Canceled && !worker.Dismissed && ++request.Failures < 3;
                if (!again) { worker.Open.Remove(id); if (worker == current) Deliver(); }
                else if (request.Failures == 1) { request.Runs++; worker.Lines.Writer.TryWrite((request.Line, null)); }
            }
        }
        if (request is null) throw new InvalidDataException($"It answered request {id}, which is not open. {Text("message")}");
        if (again) EventLog.WriteFault("transient", error!, id: id, scope: request.Scope);
        if (again && request.Failures == 2) Stop(worker, $"It failed twice on one request. {error!.Message}", blamed: true);
        if (again) return;
        if (kind is "progress" or "result") request.Hand(new(kind, body, run));
        if (kind != "progress") request.End(error);
    }

    private void Cancel(Request request)
    {
        bool unsent;
        lock (changing)
        {
            unsent = waiting.Remove(request);
            if (!unsent && (request.Canceled || request.Worker?.Open.ContainsKey(request.Id) != true)) return;   // told already, or ended
            request.Canceled = true;
            if (!unsent) request.Worker!.Lines.Writer.TryWrite(($$"""{"v":2,"op":"cancel","ids":[{{request.Id}}]}""", null));
        }
        EventLog.Write("app", source + ".cancel", id: request.Id, scope: request.Scope);
        if (unsent) request.End(new OperationCanceledException());
        else { request.Close(new OperationCanceledException()); _ = EndOverdueAsync(request, request.Worker!); }
    }

    private async Task EndOverdueAsync(Request request, Worker worker)
    {
        for (bool loading = true; loading;)
        {
            await Task.Delay(CancelLimit).ConfigureAwait(false);
            lock (changing)
            {
                if (!worker.Open.ContainsKey(request.Id)) return;
                loading = !worker.Spoken && !worker.Given;   // it may read its input only once it has loaded, and that has a limit of its own
            }
        }
        Stop(worker, "It did not stop a canceled request.", blamed: true);
    }

    private void Break(Request request, string reason)
    {
        Worker? worker;
        lock (changing) { request.Canceled = true; worker = request.Worker; }
        request.Close(Gone("stopped", reason));
        if (worker is not null) Stop(worker, reason, blamed: true);
    }

    // Gives a worker up: no further request goes to it, and its reading loop decides on the open ones once the process is gone.
    private void Stop(Worker worker, string? reason, bool blamed = false)
    {
        bool first;
        lock (changing)
        {
            worker.Fault ??= reason;
            first = !worker.Given;
            if (first)
            {
                (worker.Given, worker.Blamed) = (true, blamed);
                if (!worker.Dismissed) worker.Pause = NextPause();
                (current, resting) = (null, worker.Pause is not null);
                worker.Lines.Writer.TryComplete();
            }
        }
        if (first) Lost?.Invoke(worker.Pause is not null);
        worker.Tree.Dispose();
        worker.Over.CancelAfter(2000);
    }

    // Under the lock. None after the last pause; whoever comes later starts a new count.
    private TimeSpan? NextPause()
    {
        long now = Stopwatch.GetTimestamp();
        losses.Enqueue(now);
        while (Stopwatch.GetElapsedTime(losses.Peek(), now) > TimeSpan.FromMinutes(5)) losses.Dequeue();
        if (losses.Count <= Pauses.Length) return Pauses[losses.Count - 1];
        losses.Clear();
        return null;
    }
}
