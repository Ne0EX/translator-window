using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuki.Local;

public sealed partial class LocalTranslator : IDisposable
{
    public sealed class OutputLimitException(string message) : InvalidOperationException(message);

    private const string WorkerTitle = "Local translation worker";
    // Of all translators together: new settings replace the translator, and an id names one request of the whole log.
    private static long _requestSequence;
    private readonly string _pythonPath;
    private readonly string _workerPath;
    private readonly string _modelPath;
    private readonly WorkerChannel _channel;
    private int _parallelism = 1;
    private string? _workerLaunchIdentity;

    public LocalTranslator(string pythonPath, string workerPath, string modelPath)
    {
        _pythonPath = Path.GetFullPath(pythonPath);
        _workerPath = Path.GetFullPath(workerPath);
        _modelPath = Path.GetFullPath(modelPath);
        _channel = new WorkerChannel("llm", WorkerTitle, LaunchWorker) { Lost = ForgetWorker };
    }

    /// <summary>How many passages the running worker translates at once, by its last reply.</summary>
    internal int Parallelism { get { lock (_canonicalLock) return _parallelism; } }

    /// <summary>Starts the worker and loads its model, before the first passage needs them.</summary>
    public Task StartAsync(CancellationToken token) => RequestAsync(null, Stopwatch.GetTimestamp(), token);

    // One request, from the first note of it to its checked result. Without a job it only starts the worker.
    private async Task<CanonicalTranslation?> RequestAsync(CanonicalWork? job, long queuedAt, CancellationToken token)
    {
        int count = job is null ? 0 : 1;
        var stageTrace = EventLog.Context?.Requests;
        long requestId = Interlocked.Increment(ref _requestSequence), admittedAt = Stopwatch.GetTimestamp();
        TraceStage(stageTrace, "translation-request-enqueued", requestId, new { requestId, count, canonical = job is not null });
        try
        {
            using var request = _channel.Send(requestId, job is null ? new JsonObject { ["op"] = "start" } : JsonSerializer.SerializeToNode(new {
                op = "translate", text = job.Passage.SourceText, blocks = job.Passage.Blocks, scope = job.Passage.Scope, source = job.Source,
                target = job.Target, suppressSheet = SuppressSheet(job.Passage) })!.AsObject(), token);
            if (job is not null) lock (_canonicalLock) job.Request = request;
            // Noted also when the request was canceled before its line left, because the line still leaves. The replies tell the rest.
            await request.Sent.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            long dispatchedAt = Stopwatch.GetTimestamp();
            TraceStage(stageTrace, "translation-request-dispatched", requestId, new { requestId, count,
                queueMilliseconds = Stopwatch.GetElapsedTime(queuedAt, admittedAt).TotalMilliseconds,
                preparationMilliseconds = Stopwatch.GetElapsedTime(admittedAt, dispatchedAt).TotalMilliseconds });
            if (job is not null)
                EventLog.Write("app", "llm.passages", (Func<object?>)(() => new { passages = new[] {
                    new { revision = job.Passage.SourceRevision, noSheet = SuppressSheet(job.Passage), accent = job.Passage.NoSheet } } }), id: requestId);
            CanonicalTranslation? value = null;
            await foreach (var (kind, reply) in request.Replies.ConfigureAwait(false))
                try
                {
                    if (kind != "result" || !reply.TryGetProperty("parallelism", out var slots) || !slots.TryGetInt32(out int parallelism)
                        || parallelism is not (1 or 4)) throw InvalidResponse();
                    if (job is not null)
                    {
                        if (!reply.TryGetProperty("translation", out var text) || text.ValueKind != JsonValueKind.String
                            || !reply.TryGetProperty("canonical", out var proof) || proof.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                        var timing = ReadNativeTiming(proof);
                        value = CanonicalValue(job.Passage, job.Source, job.Target, text.GetString()!, proof, job.Series);
                        TraceStage(stageTrace, "translation-passage-received", requestId, new { requestId, index = 0,
                            sourceRevision = job.Passage.SourceRevision, nativeTiming = timing,
                            elapsedMilliseconds = Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds, canceled = request.Canceled });
                    }
                    lock (_canonicalLock) if (!request.Worker.Lost) _parallelism = parallelism;
                }
                catch (InvalidOperationException error) { request.Break(error.Message); throw; }
            TraceStage(stageTrace, "translation-request-complete", requestId, new { requestId, count,
                elapsedMilliseconds = Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds });
            return value;
        }
        catch (OperationCanceledException)
        {
            TraceStage(stageTrace, "translation-request-canceled", requestId, new { requestId,
                elapsedMilliseconds = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds });
            throw;
        }
        catch (WorkerException error)
        {
            string message = "Local translation" + error.Message[WorkerTitle.Length..];
            throw error.Code == "output_limit" ? new OutputLimitException(message) : new InvalidOperationException(message);
        }
    }

    private static bool SuppressSheet(CanonicalSourcePassage passage) => passage.NoSheet || passage.VerifiedTitle is not null;

    private static InvalidOperationException InvalidResponse()
        => new("Local translation worker returned an invalid response.");

    private static void TraceStage(Action<string, object?>? trace, string stage, long requestId, object detail)
    {
        EventLog.Write("app", stage.Replace("translation-", "llm."), detail, id: requestId);
        try { trace?.Invoke(stage, detail); }
        catch (Exception error) { Debug.WriteLine("Translation stage trace failed: " + error.Message); }
    }

    private static object? ReadNativeTiming(JsonElement proof)
    {
        if (!proof.TryGetProperty("timing", out var timing)) return null;
        if (timing.ValueKind != JsonValueKind.Object || timing.EnumerateObject().Count() != 5
            || !timing.TryGetProperty("attempts", out var attempts) || !attempts.TryGetInt32(out int count)
            || count is < 1 or > 2) throw InvalidResponse();
        double? Milliseconds(string field, bool nullable = false, int jobs = 1)
        {
            if (!timing.TryGetProperty(field, out var value)) throw InvalidResponse();
            if (nullable && value.ValueKind == JsonValueKind.Null) return null;
            // At most two 180-second HTTP attempts per job, and a job waits in the worker for at most 64 others.
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number)
                || !double.IsFinite(number) || number < 0 || number > jobs * 2 * 180_000d) throw InvalidResponse();
            return number;
        }
        double? prompt = Milliseconds("promptMs", true), predicted = Milliseconds("predictedMs", true);
        if (prompt > count * 180_000d || predicted > count * 180_000d || prompt + predicted > count * 180_000d)
            throw InvalidResponse();
        return new { queueMs = Milliseconds("queueMs", jobs: 64)!.Value, httpMs = Milliseconds("httpMs")!.Value,
            promptMs = prompt, predictedMs = predicted, attempts = count };
    }

    // The channel calls this under its own lock.
    private ProcessStartInfo LaunchWorker()
    {
        if (!File.Exists(_pythonPath) || !File.Exists(_workerPath))
            throw new FileNotFoundException("Local translation runtime is missing. Run local-model/setup.ps1 first.");
        // Taken before the start: a file that changes while the worker reads it counts as changed.
        string identity = RuntimeLaunchIdentity();
        lock (_canonicalLock) _workerLaunchIdentity = identity;
        var info = new ProcessStartInfo(_pythonPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(_workerPath)!
        };
        info.ArgumentList.Add("-u");
        info.ArgumentList.Add(_workerPath);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(_modelPath);
        info.Environment["HF_HUB_OFFLINE"] = "1";
        info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment[EventLog.Switch] = EventLog.WorkerSwitch;
        return info;
    }

    private void ForgetWorker()
    {
        lock (_canonicalLock) { ClearCanonicalCache(); _parallelism = 1; }
    }

    public void Dispose() => _channel.Dispose();
}
