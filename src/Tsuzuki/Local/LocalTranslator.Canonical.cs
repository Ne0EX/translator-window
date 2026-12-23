using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuki.Local;

public sealed partial class LocalTranslator
{
    private const string CanonicalPromptRevision = "canonical-passage-v5";
    private const int CanonicalPendingLimit = 64;
    // Guards the fields below, those of each job, and what is known of the running worker. The channel starts a worker under its
    // own lock and takes this one inside, so nothing here may call the channel while it holds this one.
    private readonly object _canonicalLock = new();
    private readonly Dictionary<string, CanonicalWork> _canonicalPending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CanonicalCached> _canonicalCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _canonicalOrder = new();
    // Passages this worker cannot translate. Every look at the page asks for them again and gets the same answer at once.
    private readonly Dictionary<string, WorkerException> _canonicalFailed = new(StringComparer.Ordinal);
    // Every pending job holds one place until it leaves the map.
    private readonly SemaphoreSlim _canonicalPlaces = new(CanonicalPendingLimit, CanonicalPendingLimit);
    private string? _canonicalConfiguration;
    private int _canonicalBytes;
    private int _canonicalEntryLimit = 128, _canonicalByteLimit = 2 * 1024 * 1024;
    internal (int Entries, int AccountedRetentionBytes, int Inflight) CanonicalCacheState
    { get { lock (_canonicalLock) return (_canonicalCache.Count, _canonicalBytes, _canonicalPending.Count); } }
    internal void ConfigureCanonicalCache(int entries, int bytes)
    {
        if (entries < 1 || bytes < 1) throw new ArgumentOutOfRangeException();
        lock (_canonicalLock)
        {
            if (_canonicalPending.Count != 0) throw new InvalidOperationException("Cannot change a running canonical cache budget.");
            _canonicalEntryLimit = entries; _canonicalByteLimit = bytes; ClearCanonicalCache();
        }
    }
    private void ClearCanonicalCache()
    { _canonicalCache.Clear(); _canonicalOrder.Clear(); _canonicalBytes = 0; _canonicalConfiguration = null; }
    // One passage on its way through the worker, for every caller that asks for it meanwhile.
    private sealed class CanonicalWork
    {
        internal required string Key;
        internal required CanonicalSourcePassage Passage;
        internal required string Source, Target;
        internal required string? Series;
        internal readonly TaskCompletionSource<CanonicalTranslation> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal WorkerChannel.Request? Request;
        internal int Waiters = 1;
    }
    private sealed record CanonicalCached(CanonicalTranslation Value, int Bytes, LinkedListNode<string> Position);
    internal static CanonicalTranslation? ReuseExactTitle(CanonicalSourcePassage passage, IEnumerable<CanonicalTranslation> candidates,
        string source, string target, string configuration, string? series)
    {
        if (passage.VerifiedTitle is null || passage.NoSheet) return null;
        static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));
        string title = Normalize(passage.VerifiedTitle);
        var matches = candidates.Where(value => value.SourceLanguage == BaseLanguage(source) && value.TargetLanguage == BaseLanguage(target)
            && value.ConfigurationIdentity == configuration && value.PromptRevision == CanonicalPromptRevision && value.Series == series
            && (value.Source.NoSheet || value.Source.VerifiedTitle is not null)
            && value.MangaMode == (source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase))
            && Normalize(string.Concat(value.Source.Blocks)) == title).DistinctBy(value => value.Text).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] with { Source = passage } : null;
    }
    private static string BaseLanguage(string value) => value.Split('-', 2)[0].ToLowerInvariant();
    private string CanonicalKey(CanonicalSourcePassage passage, string source, string target, string? series)
        => JsonSerializer.Serialize(new { passage.SourceRevision, passage.VerifiedTitle, passage.NoSheet, source = BaseLanguage(source), target = BaseLanguage(target),
            comic = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase),
            model = _modelPath, worker = _workerPath, python = _pythonPath,
            device = Environment.GetEnvironmentVariable("LOCAL_TRANSLATOR_DEVICE") ?? "auto",
            promptRevision = CanonicalPromptRevision, glossary = "general-terms", series });

    private string RuntimeLaunchIdentity()
    {
        var paths = new List<string> { _pythonPath, _workerPath, Path.Combine(Path.GetDirectoryName(_workerPath)!, "native_server.py"),
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_workerPath)!, "../.tools/llama-server/llama-server.exe")) };
        if (Directory.Exists(_modelPath)) paths.AddRange(Directory.GetFiles(_modelPath, "*.gguf").Order(StringComparer.Ordinal));
        string compatibility = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_pythonPath)!, "../Lib/site-packages/llama_cpp"));
        if (Directory.Exists(compatibility)) paths.AddRange(Directory.GetFiles(compatibility, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".py", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal));
        return JsonSerializer.Serialize(new { device = Environment.GetEnvironmentVariable("LOCAL_TRANSLATOR_DEVICE") ?? "auto",
            files = paths.Select(path => new FileInfo(path)).Select(file => new { file.FullName,
                length = file.Exists ? file.Length : -1, modified = file.Exists ? file.LastWriteTimeUtc.Ticks : 0 }).ToArray() });
    }

    // Files changed since the start mean a new worker and an empty cache. Only one caller ends the old worker: when the next one
    // comes, the new worker may be running already.
    private void CheckCanonicalRuntime()
    {
        string now = RuntimeLaunchIdentity();
        lock (_canonicalLock)
        {
            if (_workerLaunchIdentity is null || _workerLaunchIdentity == now) return;
            _workerLaunchIdentity = null;
        }
        Channel.Reset();
    }

    public async Task<CanonicalTranslation> TranslateCanonicalAsync(CanonicalSourcePassage passage,
        string source, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckCanonicalRuntime();
        return await ResultAsync(await JoinAsync(null, passage, source, target, null, token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    internal bool SeriesMatches(CanonicalSourcePassage passage, string? retainedSeries)
    {
        return retainedSeries is null;
    }

    internal async Task<ImmutableArray<CanonicalPassageResult>> TranslatePassagesAsync(IReadOnlyList<TextRegion> regions,
        string source, string target, CancellationToken token,
        Func<CanonicalPassageResult, Task>? progress = null, IReadOnlyList<CanonicalPassageResult>? retained = null)
    {
        var all = CanonicalPassages.Bind(regions, retained).ToImmutableArray();
        string? EffectiveSeries(CanonicalPassageBinding binding) => null;
        var result = ImmutableArray.CreateBuilder<CanonicalPassageResult>(all.Length);
        var needed = new List<CanonicalPassageBinding>();
        foreach (var binding in all)
        {
            if (CanonicalPassages.Reuse(binding, retained, source, target, EffectiveSeries(binding)) is not { } reused)
            {
                // Connected bubbles are one utterance and are translated whole like any passage; the overlay splits
                // the Thai across the lobes in reading order (ความรักของซาราเมะ / ไม่หวานเลย).
                needed.Add(binding);
                continue;
            }
            result.Add(reused);
            if (progress is not null) await progress(reused).ConfigureAwait(false);
        }
        if (needed.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            CheckCanonicalRuntime();
            using var rest = CancellationTokenSource.CreateLinkedTokenSource(token);
            async Task<CanonicalPassageResult> ArriveAsync(CanonicalPassageBinding binding, Task<CanonicalWork> sent)
                => new(await ResultAsync(await sent.ConfigureAwait(false), rest.Token).ConfigureAwait(false),
                    binding.RegionIndices, binding.SourceOrders, binding.AssociationId);
            var open = new List<Task<CanonicalPassageResult>>(needed.Count);
            Task<CanonicalWork>? last = null;
            foreach (var binding in needed)
            {
                var sent = JoinAsync(last, binding.Source, source, target, EffectiveSeries(binding), rest.Token);
                // One that is there at once has waited for nobody, so the next one still waits for the one before it.
                if (!sent.IsCompletedSuccessfully) last = sent;
                open.Add(ArriveAsync(binding, sent));
            }
            try
            {
                await foreach (var arrived in Task.WhenEach(open).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    CanonicalPassageResult value;
                    try { value = await arrived.ConfigureAwait(false); }
                    catch (WorkerException error) when (WorkerException.Cost(error) == Fault.Item) { continue; }   // on record where it failed
                    result.Add(value);
                    if (progress is not null) await progress(value).ConfigureAwait(false);
                }
            }
            finally
            {
                // The first failure that is not a passage's own ends the call. None of the others waits for the worker once it is canceled.
                rest.Cancel();
                await Task.WhenAll((IEnumerable<Task>)open).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        // Results follow the view's passage order regardless of which were reused or translated.
        var position = all.Select((binding, at) => (binding.RegionIndices[0], at)).ToDictionary(item => item.Item1, item => item.at);
        return result.OrderBy(item => position.GetValueOrDefault(item.RegionIndices[0], int.MaxValue)).ToImmutableArray();
    }

    /// <summary>Lets no more than this many jobs be on their way until the result is disposed.</summary>
    internal IDisposable Limit(int jobs)
    {
        int taken = 0;
        while (taken < CanonicalPendingLimit - jobs && _canonicalPlaces.Wait(0)) taken++;
        return new TakenPlaces(_canonicalPlaces, taken);
    }

    private sealed class TakenPlaces(SemaphoreSlim places, int count) : IDisposable
    {
        public void Dispose() { if (Interlocked.Exchange(ref count, 0) is int given and > 0) places.Release(given); }
    }

    // The job of a passage. One that is known or on its way is there at once: a list is cancelled as soon as a newer one has asked,
    // and what the newer one has not joined by then is called back. A new one waits for the call before it, so that lines leave in
    // reading order also when all places are taken.
    private async Task<CanonicalWork> JoinAsync(Task? before, CanonicalSourcePassage passage, string source, string target, string? series,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source); ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(passage); passage.Validate();
        long queuedAt = Stopwatch.GetTimestamp();
        var job = new CanonicalWork { Key = CanonicalKey(passage, source, target, series), Passage = passage, Source = source, Target = target, Series = series };
        lock (_canonicalLock) if (Found() is { } early) return early;
        if (before is not null) await before.ConfigureAwait(false);
        await _canonicalPlaces.WaitAsync(token).ConfigureAwait(false);
        // A canceled page frees its places at once, and one of them can still reach its own waiting passage.
        if (token.IsCancellationRequested) { _canonicalPlaces.Release(); throw new OperationCanceledException(token); }
        lock (_canonicalLock)
        {
            if (Found() is { } found) { _canonicalPlaces.Release(); return found; }
            _canonicalPending.Add(job.Key, job);
        }
        _ = RunAsync(job, queuedAt);
        return job;

        // Under the lock. Null when the passage has to be sent.
        CanonicalWork? Found()
        {
            if (KnownCanonical(job) is { } known) { job.Completion.SetResult(known); return job; }
            if (_canonicalFailed.TryGetValue(job.Key, out var failed)) { job.Completion.SetException(failed); return job; }
            if (!_canonicalPending.TryGetValue(job.Key, out var pending)) return null;
            pending.Waiters++;
            return pending;
        }
    }

    private async Task RunAsync(CanonicalWork job, long queuedAt)
    {
        try
        {
            var value = (await RequestAsync(job, queuedAt, default).ConfigureAwait(false))!;
            lock (_canonicalLock)
                if (Forget(job) && job.Request!.Worker is { Given: false })
                {
                    _canonicalConfiguration = value.ConfigurationIdentity;
                    RememberCanonical(job.Key, value);
                }
            job.Completion.SetResult(value);
        }
        catch (Exception error)
        {
            lock (_canonicalLock)
                if (Forget(job) && error is WorkerException failure && WorkerException.Cost(failure) == Fault.Item && job.Request?.Worker is not { Dismissed: true })
                {
                    if (_canonicalFailed.Count == 64) _canonicalFailed.Clear();
                    _canonicalFailed[job.Key] = failure;
                    EventLog.WriteFault("item", failure, id: job.Request?.Id, scope: job.Request?.Scope);
                }
            job.Completion.SetException(error);
            _ = job.Completion.Task.Exception;   // seen, also when every caller has left
        }
    }

    // One caller's wait. The last one to leave an open job cancels it, and the same passage asked again gets a new one.
    private async Task<CanonicalTranslation> ResultAsync(CanonicalWork job, CancellationToken token)
    {
        try { return await job.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            bool abandoned;
            lock (_canonicalLock) abandoned = --job.Waiters == 0 && Forget(job);
            if (abandoned) job.Request!.Dispose();
        }
    }

    // Under the lock. False when the job has left the map before.
    private bool Forget(CanonicalWork job)
    {
        if (_canonicalPending.GetValueOrDefault(job.Key) != job) return false;
        _canonicalPending.Remove(job.Key);
        _canonicalPlaces.Release();
        return true;
    }

    // Under the lock.
    private CanonicalTranslation? KnownCanonical(CanonicalWork job)
    {
        if (_canonicalConfiguration is null) return null;
        if (!_canonicalCache.TryGetValue(job.Key + _canonicalConfiguration, out var cached))
            return ReuseExactTitle(job.Passage, _canonicalCache.Values.Select(item => item.Value), job.Source, job.Target, _canonicalConfiguration, job.Series);
        _canonicalOrder.Remove(cached.Position); _canonicalOrder.AddLast(cached.Position);
        return cached.Value;
    }
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static CanonicalTranslation CanonicalValue(CanonicalSourcePassage passage, string source, string target, string text, JsonElement proof, string? series)
    {
        string Field(string name) => proof.ValueKind == JsonValueKind.Object && proof.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw InvalidResponse();
        string configuration = Field("configurationIdentity"), glossary = Field("glossaryIdentity");
        if (Field("sourceRevision") != passage.SourceRevision || !Digest(configuration)
            || Field("promptRevision") != CanonicalPromptRevision || glossary != "none" && !(glossary.Length == 14 && glossary.StartsWith("vocab-", StringComparison.Ordinal) && glossary[6..].All(Uri.IsHexDigit))
            || Field("finishReason") != "stop" || string.IsNullOrWhiteSpace(text) || text.Length > 16000) throw InvalidResponse();
        int Number(string name) => proof.TryGetProperty(name, out var value) && value.TryGetInt32(out int number) ? number : throw InvalidResponse();
        bool manga = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase);
        if (!proof.TryGetProperty("mangaMode", out var mode) || mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || mode.GetBoolean() != manga) throw InvalidResponse();
        int prompt = Number("promptTokens"), output = Number("outputTokenLimit"), context = Number("contextTokenLimit");
        if (prompt < 1 || output is < 1 or > 512 || context != 2048 || prompt + output > context) throw InvalidResponse();
        return new(passage, BaseLanguage(source), BaseLanguage(target), configuration, CanonicalPromptRevision, glossary, "stop", text,
            manga, prompt, output, context) { Series = series };
    }
    private void RemoveCanonicalCache(string key)
    {
        if (!_canonicalCache.Remove(key, out var old)) return;
        _canonicalOrder.Remove(old.Position); _canonicalBytes -= old.Bytes;
    }
    private void RememberCanonical(string semanticKey, CanonicalTranslation value)
    {
        string key = semanticKey + value.ConfigurationIdentity;
        int bytes = checked(2 * (Encoding.UTF8.GetByteCount(key) + JsonSerializer.SerializeToUtf8Bytes(value).Length) + 2048);
        RemoveCanonicalCache(key);
        if (bytes > _canonicalByteLimit) return;
        while (_canonicalCache.Count >= _canonicalEntryLimit || _canonicalBytes + bytes > _canonicalByteLimit) RemoveCanonicalCache(_canonicalOrder.First!.Value);
        var position = _canonicalOrder.AddLast(key); _canonicalCache.Add(key, new(value, bytes, position)); _canonicalBytes += bytes;
    }
}
