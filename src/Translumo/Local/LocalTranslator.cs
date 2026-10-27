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

namespace Translumo.Local;

public sealed partial class LocalTranslator : IDisposable
{
    private readonly string _pythonPath;
    private readonly string _workerPath;
    private readonly string _modelPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _processLock = new();
    private Process? _process;
    private Task<string>? _standardError;
    private Task<TranslationReply>? _pendingResponse;
    private int _parallelism = 1;
    private string? _workerLaunchIdentity;
    private bool _disposed;

    public LocalTranslator(string pythonPath, string workerPath, string modelPath)
    {
        _pythonPath = Path.GetFullPath(pythonPath);
        _workerPath = Path.GetFullPath(workerPath);
        _modelPath = Path.GetFullPath(modelPath);
    }

    internal int Parallelism => Volatile.Read(ref _parallelism);
    // The reading session's series tag (see ReadingSeries), read for each request; null outside a known series.
    public Func<string?>? Series { get; set; }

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
            Process process = StartWorker();
            string? series = canonical is null ? Series?.Invoke() : canonicalSeries;
            string request = canonical is not null
                ? JsonSerializer.Serialize(new { texts, source, target, canonical = true, cache = false, progress = true,
                    blocks = canonical.Select(passage => passage.Blocks).ToArray(), scopes = canonical.Select(passage => passage.Scope).ToArray(), series })
                : progress is null ? JsonSerializer.Serialize(new { texts, source, target, contexts, series })
                : JsonSerializer.Serialize(new { texts, source, target, contexts, progress = true, series });
            await process.StandardInput.WriteLineAsync(request).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            var responseTask = ReadResponseAsync(process, texts.Count, progress, token, canonical is not null, passageReady);
            _pendingResponse = responseTask;
            var response = await responseTask.WaitAsync(token).ConfigureAwait(false);
            if (ReferenceEquals(_pendingResponse, responseTask)) _pendingResponse = null;
            if (canonical is not null)
            {
                if (response.CanonicalProofs is null || response.CanonicalProofs.Length != canonical.Count
                    || !Digest(response.ActiveConfigurationIdentity)) throw InvalidResponse();
                for (int index = 0; index < canonical.Count; index++)
                    _ = CanonicalValue(canonical[index], source, target, response.Translations[index], response.CanonicalProofs[index], series);
            }
            responseComplete = true;
            token.ThrowIfCancellationRequested();
            if (response.CallbackError is not null)
                ExceptionDispatchInfo.Capture(response.CallbackError).Throw();
            return response;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (canonical is not null) StopWorker();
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
        Action<int, string, JsonElement>? passageReady = null)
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
                // Each passage is shown once its own proof validates; caching still waits for the final reply.
                passageReady?.Invoke(responseIndex, translation, progressProofs[responseIndex]!.Value);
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
            _process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the local translation worker.");
            ChildProcessJob.Add(_process);
            _workerLaunchIdentity = RuntimeLaunchIdentity();
            _standardError = _process.StandardError.ReadToEndAsync();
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
