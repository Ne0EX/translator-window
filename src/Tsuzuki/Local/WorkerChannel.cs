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

/// <summary>A worker's own word that one request failed. The code is "output_limit", "invalid" (asking again gives the same
/// answer), "protocol", "canceled" or "failed".</summary>
internal sealed class WorkerException(string code, string message) : InvalidOperationException(message)
{
    internal string Code => code;
}

/// <summary>One worker process and its open requests, in protocol 2 (docs/plans/pipeline/run-structure.md, section 4.7). Every
/// request has its own id and its own end, so a cancel or an error costs nothing else. The process starts with the first
/// request, and again with the next one after it was lost.</summary>
internal sealed class WorkerChannel(string source, string title, Func<ProcessStartInfo> launch) : IDisposable
{
    /// <summary>What the worker says about a request: "progress", and "result" as the last one.</summary>
    internal readonly record struct Reply(string Kind, JsonElement Body);

    internal sealed class Worker(Process process, SafeHandle tree, Task<string> errors)
    {
        internal readonly Process Process = process;
        internal readonly SafeHandle Tree = tree;   // the process and all it started
        internal readonly CancellationTokenSource Over = new();
        internal readonly Task<string> Errors = errors;
        internal readonly Channel<(string Line, Request? Request)> Lines = Channel.CreateUnbounded<(string, Request?)>();
        internal readonly Dictionary<long, Request> Open = new();   // under the channel's lock
        internal Task Ended = Task.CompletedTask;
        internal string? Fault;
        internal bool Lost;
    }

    /// <summary>One request on its way. Disposing it before its end cancels it.</summary>
    internal sealed class Request(WorkerChannel channel, Worker worker, long id, IDisposable? owned, CancellationToken token) : IDisposable
    {
        private readonly Channel<Reply> replies = Channel.CreateUnbounded<Reply>();
        private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration watch;

        internal long Id => id;
        internal Worker Worker => worker;
        internal EventLog.Scope? Scope { get; } = EventLog.Context;
        internal bool Canceled { get; set; }
        /// <summary>Completes when the line has left for the worker.</summary>
        internal Task Sent => sent.Task;
        /// <summary>The replies in order. They end after the result, or throw what the request failed with. A caller whose token is
        /// cancelled gets nothing more, whatever the worker still says.</summary>
        internal IAsyncEnumerable<Reply> Replies => replies.Reader.ReadAllAsync(token);

        /// <summary>The caller cannot use what the worker said: the process and everything it still has open are given up.</summary>
        internal void Break(string reason) => channel.Stop(worker, reason);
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
    private Worker? current;
    private bool disposed;

    /// <summary>How long a cancelled request may stay open before the worker counts as hung. A model that is being loaded
    /// cannot be interrupted, and ending the worker would make the next page pay for the load again.</summary>
    internal TimeSpan CancelLimit { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The process is gone or given up: what was learned from it no longer holds.</summary>
    internal Action? Lost { get; init; }
    internal bool Running { get { lock (changing) return current is { Process.HasExited: false }; } }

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
            string line = body.ToJsonString();
            lock (changing)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (current is null or { Process.HasExited: true }) current = Start();
                request = new Request(this, current, id, owned, token);
                current.Open.Add(id, request);
                current.Lines.Writer.TryWrite((line, request));
            }
        }
        catch { owned?.Dispose(); throw; }
        request.Watch();   // outside the lock: a token cancelled meanwhile calls back at once
        return request;
    }

    /// <summary>Lets the worker end by itself: closes its input and gives it <paramref name="limit"/>. Nothing can be sent afterwards.</summary>
    internal async Task CloseAsync(TimeSpan limit)
    {
        Worker? worker;
        lock (changing) { disposed = true; worker = current; worker?.Lines.Writer.TryComplete(); }
        if (worker is null) return;
        await Task.WhenAny(worker.Ended, Task.Delay(limit)).ConfigureAwait(false);
        Stop(worker, null);
    }

    /// <summary>Ends the worker. The next request starts a new one.</summary>
    internal void Reset()
    {
        Worker? worker;
        lock (changing) worker = current;
        if (worker is not null) Stop(worker, null);
    }

    public void Dispose()
    {
        lock (changing) disposed = true;
        Reset();
    }

    private Worker Start()
    {
        var process = Process.Start(launch()) ?? throw new InvalidOperationException($"{title} could not be started.");
        SafeHandle tree;
        try { tree = ChildProcessJob.Add(process); }
        catch { process.Kill(); throw; }
        Worker worker;
        using (ExecutionContext.SuppressFlow())   // the loops outlive the pass that sends the first request
        {
            worker = new Worker(process, tree, EventLog.ForwardAsync(source, process.StandardError));
            _ = Task.Run(() => WriteAsync(worker));
            worker.Ended = Task.Run(() => ReadAsync(worker));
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
        catch (Exception error) { fault = error.Message; }
        Stop(worker, fault);
        // Limited: a program the worker started may keep its error pipe open.
        await Task.WhenAny(Task.WhenAll(worker.Process.WaitForExitAsync(), worker.Errors), Task.Delay(2000)).ConfigureAwait(false);
        string said = worker.Fault ?? (worker.Errors.IsCompletedSuccessfully ? worker.Errors.Result : "");
        Request[] open;
        lock (changing) { open = worker.Open.Values.ToArray(); worker.Open.Clear(); }
        foreach (var request in open) request.End(new InvalidOperationException($"{title} stopped. {said[^Math.Min(said.Length, 1000)..]}"));
        worker.Process.Dispose();
    }

    private void Route(Worker worker, string line)
    {
        var body = JsonSerializer.Deserialize<JsonElement>(line);
        string? Text(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        string? kind = Text("ev");
        if (kind is not ("progress" or "result" or "error" or "canceled") || !body.TryGetProperty("id", out var number) || !number.TryGetInt64(out long id))
            throw new InvalidDataException("It sent a line that is not a reply.");
        Request? request;
        lock (changing)
        {
            worker.Open.TryGetValue(id, out request);
            if (kind != "progress") worker.Open.Remove(id);
        }
        if (request is null) throw new InvalidDataException($"It answered request {id}, which is not open. {Text("message")}");
        if (kind is "progress" or "result") request.Hand(new(kind, body));
        if (kind == "progress") return;
        request.End(kind == "result" ? null : kind == "error" ? new WorkerException(Text("code") ?? "failed", $"{title}: {Text("message") ?? "unknown error"}")
            : new WorkerException("canceled", $"{title} dropped the request."));
    }

    private void Cancel(Request request)
    {
        lock (changing)
        {
            if (request.Canceled || !request.Worker.Open.ContainsKey(request.Id)) return;   // told already, or ended
            request.Canceled = true;
            request.Worker.Lines.Writer.TryWrite(($$"""{"v":2,"op":"cancel","ids":[{{request.Id}}]}""", null));
        }
        EventLog.Write("app", source + ".cancel", id: request.Id, scope: request.Scope);
        request.Close(new OperationCanceledException());
        _ = EndOverdueAsync(request);
    }

    private async Task EndOverdueAsync(Request request)
    {
        await Task.Delay(CancelLimit).ConfigureAwait(false);
        lock (changing) if (!request.Worker.Open.ContainsKey(request.Id)) return;
        Stop(request.Worker, "It did not stop a canceled request.");
    }

    // Gives a worker up: no further request goes to it, and its reading loop ends the open ones once the process is gone.
    private void Stop(Worker worker, string? reason)
    {
        bool first;
        lock (changing)
        {
            worker.Fault ??= reason;
            first = !worker.Lost;
            worker.Lost = true;
            if (current == worker) current = null;
            worker.Lines.Writer.TryComplete();
        }
        if (first) Lost?.Invoke();
        worker.Tree.Dispose();
        worker.Over.CancelAfter(2000);
    }
}
