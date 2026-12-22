using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuki.Local;

public sealed partial class LocalTranslator : IDisposable
{
    public sealed class OutputLimitException(string message) : InvalidOperationException(message);

    private readonly string _pythonPath;
    private readonly string _workerPath;
    private readonly string _modelPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _processLock = new();
    private Process? _process;
    private Task<string>? _standardError;
    private Task<TranslationReply>? _pendingResponse;
    private int _parallelism = 1;
    private long _requestSequence;
    private string? _workerLaunchIdentity;
    private bool _disposed;

    public LocalTranslator(string pythonPath, string workerPath, string modelPath)
    {
        _pythonPath = Path.GetFullPath(pythonPath);
        _workerPath = Path.GetFullPath(workerPath);
        _modelPath = Path.GetFullPath(modelPath);
    }

    internal int Parallelism => Volatile.Read(ref _parallelism);
    internal Action<string, object?>? StageTrace { get; set; }
    public Task<string[]> TranslateAsync(IReadOnlyList<string> texts, string source, string target, CancellationToken token,
        IReadOnlyList<string>? contexts = null)
        => TranslateAsync(texts, source, target, null, token, contexts);

    internal Task<string[]> TranslateProgressiveAsync(IReadOnlyList<string> texts, string source, string target,
        Func<int, string, Task> progress, CancellationToken token, IReadOnlyList<string>? contexts = null)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return TranslateAsync(texts, source, target, progress, token, contexts);
    }

    private async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, string source, string target,
        Func<int, string, Task>? progress, CancellationToken token, IReadOnlyList<string>? contexts)
        => (await TranslateRequestAsync(texts, source, target, progress, token, contexts).ConfigureAwait(false)).Translations;

    private async Task<TranslationReply> TranslateRequestAsync(IReadOnlyList<string> texts, string source, string target,
        Func<int, string, Task>? progress, CancellationToken token, IReadOnlyList<string>? contexts,
        IReadOnlyList<CanonicalSourcePassage>? canonical = null, Action<int, string, JsonElement>? passageReady = null,
        string? canonicalSeries = null)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (contexts is not null && (contexts.Count != texts.Count
            || contexts.Any(context => context is null || context.Length > 16000)))
            throw new ArgumentException("Each translation needs one bounded passage context.", nameof(contexts));
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (canonical is null && texts.Any(text => !string.IsNullOrWhiteSpace(text))) InvalidateCanonicalCache();
        var stageTrace = StageTrace;
        long requestId = Interlocked.Increment(ref _requestSequence), queuedAt = Stopwatch.GetTimestamp();
        TraceStage(stageTrace, "translation-request-enqueued", requestId, new { requestId, count = texts.Count, canonical = canonical is not null });
        await _gate.WaitAsync(token).ConfigureAwait(false);
        bool responseComplete = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Keep the JSON-lines protocol aligned: a canceled caller leaves its remaining replies to drain.
            if (_pendingResponse is not null)
            {
                var abandoned = _pendingResponse;
                await abandoned.WaitAsync(token).ConfigureAwait(false);
                if (ReferenceEquals(_pendingResponse, abandoned)) _pendingResponse = null;
            }
            token.ThrowIfCancellationRequested();
            long admittedAt = Stopwatch.GetTimestamp();
            Process process = StartWorker();
            string? series = canonicalSeries;
            static bool SuppressSheet(CanonicalSourcePassage passage) => passage.NoSheet || passage.VerifiedTitle is not null;
            // The worker repeats these on its timing lines, so its work can be matched to the page that asked for it.
            var owner = EventLog.Context;
            int gen = owner?.Gen ?? 0, pass = owner?.Pass ?? 0;
            string request = canonical is not null
                ? JsonSerializer.Serialize(new { id = requestId, gen, pass, texts, source, target, canonical = true, cache = false, progress = true,
                    blocks = canonical.Select(passage => passage.Blocks).ToArray(), scopes = canonical.Select(passage => passage.Scope).ToArray(),
                    suppressSheet = canonical.Select(SuppressSheet).ToArray() })
                : progress is null ? JsonSerializer.Serialize(new { id = requestId, gen, pass, texts, source, target, contexts })
                : JsonSerializer.Serialize(new { id = requestId, gen, pass, texts, source, target, contexts, progress = true });
            await process.StandardInput.WriteLineAsync(request).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            long dispatchedAt = Stopwatch.GetTimestamp();
            TraceStage(stageTrace, "translation-request-dispatched", requestId, new { requestId, count = texts.Count,
                queueMilliseconds = Stopwatch.GetElapsedTime(queuedAt, admittedAt).TotalMilliseconds,
                preparationMilliseconds = Stopwatch.GetElapsedTime(admittedAt, dispatchedAt).TotalMilliseconds });
            if (canonical is not null)
                EventLog.Write("app", "llm.passages", (Func<object?>)(() => new { passages = canonical.Select(passage =>
                    new { revision = passage.SourceRevision, noSheet = SuppressSheet(passage), accent = passage.NoSheet }).ToArray() }), id: requestId);
            // Validation belongs to the drain too: cancellation must not hide a malformed final proof.
            async Task<TranslationReply> ReadValidatedResponseAsync()
            {
                var reply = await ReadResponseAsync(process, texts.Count, progress, token, canonical is not null, passageReady,
                    requestId, dispatchedAt, stageTrace).ConfigureAwait(false);
                if (canonical is not null)
                {
                    if (reply.CanonicalProofs is null || reply.CanonicalProofs.Length != canonical.Count
                        || !Digest(reply.ActiveConfigurationIdentity)) throw InvalidResponse();
                    for (int index = 0; index < canonical.Count; index++)
                    {
                        _ = ReadNativeTiming(reply.CanonicalProofs[index]);
                        _ = CanonicalValue(canonical[index], source, target, reply.Translations[index], reply.CanonicalProofs[index], series);
                    }
                }
                TraceStage(stageTrace, "translation-request-complete", requestId, new { requestId, count = texts.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds });
                return reply;
            }
            var responseTask = ReadValidatedResponseAsync();
            _pendingResponse = responseTask;
            var response = await responseTask.WaitAsync(token).ConfigureAwait(false);
            if (ReferenceEquals(_pendingResponse, responseTask)) _pendingResponse = null;
            responseComplete = true;
            token.ThrowIfCancellationRequested();
            if (response.CallbackError is not null)
                ExceptionDispatchInfo.Capture(response.CallbackError).Throw();
            return response;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            TraceStage(stageTrace, "translation-request-canceled", requestId, new { requestId,
                elapsedMilliseconds = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds });
            throw;
        }
        catch when (responseComplete) { throw; }
        catch
        {
            StopWorker();
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<TranslationReply> ReadResponseAsync(Process process, int count,
        Func<int, string, Task>? progress, CancellationToken callerToken, bool canonical = false,
        Action<int, string, JsonElement>? passageReady = null, long requestId = 0, long dispatchedAt = 0,
        Action<string, object?>? stageTrace = null)
    {
        var received = new string?[count];
        var seen = new bool[count];
        var progressProofs = canonical ? new JsonElement?[count] : null;
        Exception? callbackError = null;
        while (true)
        {
            string? response = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            if (response is null) throw await WorkerStoppedAsync().ConfigureAwait(false);
            using var reply = JsonDocument.Parse(response);
            var root = reply.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw InvalidResponse();
            if (root.TryGetProperty("error", out var error))
            {
                string? detail = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                if (detail is not null && root.TryGetProperty("errorCode", out var code)
                    && code.ValueKind == JsonValueKind.String && code.GetString() == "output_limit")
                    throw new OutputLimitException("Local translation: " + detail);
                throw new InvalidOperationException("Local translation: " + (detail ?? "unknown worker error"));
            }
            if (root.TryGetProperty("translations", out var final))
            {
                string[]? translations = final.Deserialize<string[]>();
                int parallelism = 1;
                if (translations is null || translations.Length != count
                    || Array.Exists(translations, text => text is null)
                    || root.TryGetProperty("parallelism", out var capability)
                    && (!capability.TryGetInt32(out parallelism) || parallelism is not (1 or 4)))
                    throw InvalidResponse();
                for (int index = 0; index < count; index++)
                    if (seen[index] && !string.Equals(received[index], translations[index], StringComparison.Ordinal))
                        throw new InvalidOperationException("Local translation worker final response did not match its progress.");
                JsonElement[]? proofs = null;
                string? activeConfiguration = null;
                if (canonical)
                {
                    if (!root.TryGetProperty("canonical", out var proofArray) || proofArray.ValueKind != JsonValueKind.Array
                        || proofArray.GetArrayLength() != count || !root.TryGetProperty("activeConfigurationIdentity", out var active)
                        || active.ValueKind != JsonValueKind.String) throw InvalidResponse();
                    proofs = proofArray.EnumerateArray().Select(proof => proof.Clone()).ToArray();
                    activeConfiguration = active.GetString();
                    for (int index = 0; index < count; index++)
                        if (progressProofs![index] is { } staged && staged.GetRawText() != proofs[index].GetRawText())
                            throw new InvalidOperationException("Canonical completion provenance did not match its staged progress.");
                }
                Volatile.Write(ref _parallelism, parallelism);
                if (progress is not null && callbackError is null)
                {
                    for (int index = 0; index < count; index++)
                    {
                        if (callerToken.IsCancellationRequested) break;
                        if (seen[index]) continue;
                        try { await progress(index, translations[index]).ConfigureAwait(false); }
                        catch (Exception errorFromCallback) { callbackError = errorFromCallback; break; }
                    }
                }
                return new TranslationReply(translations, callbackError, proofs, activeConfiguration);
            }
            if (!canonical && progress is null || !root.TryGetProperty("index", out var indexElement)
                || !indexElement.TryGetInt32(out int responseIndex) || responseIndex < 0 || responseIndex >= count
                || !root.TryGetProperty("translation", out var translationElement)
                || translationElement.ValueKind != JsonValueKind.String)
                throw InvalidResponse();
            string? translation = translationElement.GetString();
            if (translation is null || seen[responseIndex])
                throw new InvalidOperationException(seen[responseIndex]
                    ? "Local translation worker returned duplicate progress."
                    : "Local translation worker returned an invalid response.");
            seen[responseIndex] = true;
            received[responseIndex] = translation;
            if (canonical)
            {
                if (!root.TryGetProperty("canonical", out var proof) || proof.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                progressProofs![responseIndex] = proof.Clone();
                var timing = ReadNativeTiming(proof);
                // Each passage is shown once its own proof validates; caching still waits for the final reply.
                passageReady?.Invoke(responseIndex, translation, progressProofs[responseIndex]!.Value);
                TraceStage(stageTrace, "translation-passage-received", requestId, new { requestId, index = responseIndex,
                    sourceRevision = proof.GetProperty("sourceRevision").GetString(), nativeTiming = timing,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds,
                    canceled = callerToken.IsCancellationRequested });
                continue;
            }
            if (callbackError is null && !callerToken.IsCancellationRequested)
            {
                try { await progress!(responseIndex, translation).ConfigureAwait(false); }
                catch (Exception errorFromCallback) { callbackError = errorFromCallback; }
            }
        }
    }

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
            // At most two 180-second HTTP attempts per job; a bounded request contains at most 64 jobs.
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

    private async Task<InvalidOperationException> WorkerStoppedAsync()
    {
        string detail = await _standardError!.ConfigureAwait(false);
        return new InvalidOperationException("Local translation worker stopped. " + detail[..Math.Min(detail.Length, 1000)]);
    }

    private Process StartWorker()
    {
        lock (_processLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process != null && !_process.HasExited) return _process;
            _process?.Dispose();
            if (!File.Exists(_pythonPath) || !File.Exists(_workerPath))
                throw new FileNotFoundException("Local translation runtime is missing. Run local-model/setup.ps1 first.");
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
            _process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the local translation worker.");
            ChildProcessJob.Add(_process);
            _workerLaunchIdentity = RuntimeLaunchIdentity();
            _standardError = EventLog.ForwardAsync("llm", _process.StandardError);
            EventLog.Write("app", "llm.worker-start", new { processId = _process.Id });
            return _process;
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    private void StopWorker()
    {
        InvalidateCanonicalCache();
        lock (_processLock)
        {
            if (_pendingResponse is { } abandoned)
                _ = abandoned.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            if (_process == null)
            {
                _pendingResponse = null;
                return;
            }
            Kill(_process);
            _process.Dispose();
            _process = null;
            _workerLaunchIdentity = null;
            _pendingResponse = null;
            Volatile.Write(ref _parallelism, 1);
        }
    }

    public void Dispose()
    {
        lock (_processLock) _disposed = true;
        StopWorker();
    }

    private sealed record TranslationReply(string[] Translations, Exception? CallbackError,
        JsonElement[]? CanonicalProofs = null, string? ActiveConfigurationIdentity = null);
}
