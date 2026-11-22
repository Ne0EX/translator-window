using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Translumo.Local;

public sealed partial class LocalTranslator
{
    private const string CanonicalPromptRevision = "canonical-passage-v5";
    private readonly object _canonicalLock = new();
    private readonly Dictionary<string, CanonicalWork> _canonicalPending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CanonicalCached> _canonicalCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _canonicalOrder = new();
    private string? _canonicalConfiguration;
    private int _canonicalBytes, _canonicalPendingBytes;
    private int _canonicalEntryLimit = 128, _canonicalByteLimit = 2 * 1024 * 1024;
    private const int CanonicalPendingLimit = 64, CanonicalPendingByteLimit = 1024 * 1024;
    internal (int Entries, int AccountedRetentionBytes, int Inflight, int AccountedInflightBytes) CanonicalCacheState
    { get { lock (_canonicalLock) return (_canonicalCache.Count, _canonicalBytes, _canonicalPending.Count, _canonicalPendingBytes); } }
    internal void ConfigureCanonicalCache(int entries, int bytes)
    {
        if (entries < 1 || bytes < 1) throw new ArgumentOutOfRangeException();
        lock (_canonicalLock)
        {
            if (_canonicalPending.Count != 0) throw new InvalidOperationException("Cannot change a running canonical cache budget.");
            _canonicalEntryLimit = entries; _canonicalByteLimit = bytes; ClearCanonicalCache();
        }
    }
    // Conservative UTF16/text + bounded entry allowance; not a measured managed heap.
    private static int RetentionAllowance(string text, string key)
        => checked(2 * (Encoding.UTF8.GetByteCount(text) + Encoding.UTF8.GetByteCount(key)) + 2048);
    private void ClearCanonicalCache()
    { _canonicalCache.Clear(); _canonicalOrder.Clear(); _canonicalBytes = 0; _canonicalConfiguration = null; }
    private void InvalidateCanonicalCache() { lock (_canonicalLock) ClearCanonicalCache(); }
    private sealed class CanonicalBatch
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly List<CanonicalWork> Work = new();
        internal bool Complete;
    }
    private sealed class CanonicalWork
    {
        internal required string Key;
        internal required CanonicalSourcePassage Source;
        internal required int SourceBytes;
        internal readonly TaskCompletionSource<CanonicalTranslation> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Set when this passage's own validated progress arrives, before the rest of its request finishes.
        internal readonly TaskCompletionSource<CanonicalTranslation> Staged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
        internal CanonicalBatch? Batch;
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

    private void CheckCanonicalRuntime()
    {
        lock (_processLock)
            if (_process is null || _process.HasExited || _workerLaunchIdentity != RuntimeLaunchIdentity()) StopWorker();
    }

    public async Task<CanonicalTranslation> TranslateCanonicalAsync(CanonicalSourcePassage passage,
        string source, string target, CancellationToken token)
        => (await TranslateCanonicalBatchAsync(new[] { passage }, source, target, token, null).ConfigureAwait(false))[0];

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
        var bindings = new List<CanonicalPassageBinding>();
        foreach (var binding in all)
        {
            if (CanonicalPassages.Reuse(binding, retained, source, target, EffectiveSeries(binding)) is not { } reused)
            {
                // Connected bubbles are one utterance and are translated whole like any passage; the overlay splits
                // the Thai across the lobes in reading order (ความรักของซาราเมะ / ไม่หวานเลย).
                bindings.Add(binding);
                continue;
            }
            result.Add(reused);
            if (progress is not null) await progress(reused).ConfigureAwait(false);
        }
        // One request per group lets the worker refill its slots as passages finish, and each passage is published as it
        // arrives instead of waiting for the slowest of its group. Groups stay well under the shared inflight limit.
        foreach (var group in bindings.GroupBy(EffectiveSeries))
        foreach (var batch in group.Chunk(CanonicalPendingLimit / 4))
            await TranslateCanonicalBatchAsync(batch.Select(binding => binding.Source).ToArray(), source, target, token, group.Key, async (index, translation) =>
            {
                token.ThrowIfCancellationRequested();
                var binding = batch[index];
                var value = new CanonicalPassageResult(translation, binding.RegionIndices, binding.SourceOrders, binding.AssociationId);
                result.Add(value);
                if (progress is not null) await progress(value).ConfigureAwait(false);
            }).ConfigureAwait(false);
        // Results follow the view's passage order regardless of which were reused or translated.
        var position = all.Select((binding, at) => (binding.RegionIndices[0], at)).ToDictionary(item => item.Item1, item => item.at);
        return result.OrderBy(item => position.GetValueOrDefault(item.RegionIndices[0], int.MaxValue)).ToImmutableArray();
    }

    private async Task<ImmutableArray<CanonicalTranslation>> TranslateCanonicalBatchAsync(IReadOnlyList<CanonicalSourcePassage> passages,
        string source, string target, CancellationToken token, string? series, Func<int, CanonicalTranslation, Task>? staged = null)
    {
        ArgumentNullException.ThrowIfNull(passages);
        ArgumentException.ThrowIfNullOrWhiteSpace(source); ArgumentException.ThrowIfNullOrWhiteSpace(target);
        token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(_disposed, this);
        CheckCanonicalRuntime();
        if (passages.Count > 64) throw new ArgumentException("At most 64 complete passage jobs may be submitted together.");
        foreach (var passage in passages) { ArgumentNullException.ThrowIfNull(passage); passage.Validate(); }
        while (true)
        {
            Task[] retiring;
            lock (_canonicalLock) retiring = passages.Select(passage => CanonicalKey(passage, source, target, series))
                .Where(key => _canonicalPending.TryGetValue(key, out var item) && item.Batch!.Cancellation.IsCancellationRequested)
                .Select(key => (Task)_canonicalPending[key].Completion.Task).Distinct().ToArray();
            if (retiring.Length == 0) break;
            try { await Task.WhenAll(retiring).WaitAsync(token).ConfigureAwait(false); }
            catch when (!token.IsCancellationRequested) { }
            token.ThrowIfCancellationRequested();
        }
        var batch = new CanonicalBatch();
        var work = new List<CanonicalWork>(passages.Count);
        lock (_canonicalLock)
        {
            // Admission precedes mutation, so over-budget requests leave no orphaned inflight jobs.
            var needed = passages.Select(passage => (Source: passage, Key: CanonicalKey(passage, source, target, series)))
                .DistinctBy(item => item.Key).Where(item => !_canonicalPending.ContainsKey(item.Key)
                    && (_canonicalConfiguration is null || !_canonicalCache.ContainsKey(item.Key + _canonicalConfiguration))).ToArray();
            int requiredBytes = needed.Sum(item => RetentionAllowance(item.Source.SourceText, item.Key));
            if (_canonicalPending.Count + needed.Length > CanonicalPendingLimit || _canonicalPendingBytes + requiredBytes > CanonicalPendingByteLimit)
                throw new InvalidOperationException("Complete passage requests exceed the bounded inflight source budget.");
            foreach (var passage in passages)
            {
                string key = CanonicalKey(passage, source, target, series);
                if (_canonicalConfiguration is not null && _canonicalCache.TryGetValue(key + _canonicalConfiguration, out var cached))
                {
                    _canonicalOrder.Remove(cached.Position); _canonicalOrder.AddLast(cached.Position);
                    var hit = new CanonicalWork { Key = key, Source = passage, SourceBytes = 0, Waiters = 1 };
                    hit.Completion.SetResult(cached.Value); hit.Staged.SetResult(cached.Value); work.Add(hit); continue;
                }
                if (_canonicalConfiguration is not null && ReuseExactTitle(passage, _canonicalCache.Values.Select(item => item.Value),
                        source, target, _canonicalConfiguration, series) is { } title)
                {
                    var hit = new CanonicalWork { Key = key, Source = passage, SourceBytes = 0, Waiters = 1 };
                    hit.Completion.SetResult(title); hit.Staged.SetResult(title); work.Add(hit); continue;
                }
                if (!_canonicalPending.TryGetValue(key, out var pending))
                {
                    pending = new CanonicalWork { Key = key, Source = passage,
                        SourceBytes = RetentionAllowance(passage.SourceText, key), Batch = batch };
                    _canonicalPending.Add(key, pending); _canonicalPendingBytes += pending.SourceBytes; batch.Work.Add(pending);
                }
                pending.Waiters++; work.Add(pending);
            }
        }
        if (batch.Work.Count != 0) _ = RunCanonicalBatchAsync(batch, source, target, series);
        else batch.Cancellation.Dispose();
        bool canceled = false;
        try
        {
            if (staged is not null)
            {
                var waiting = work.Select((item, index) => (item.Staged.Task, index)).ToList();
                while (waiting.Count != 0)
                {
                    var done = await Task.WhenAny(waiting.Select(entry => entry.Task)).WaitAsync(token).ConfigureAwait(false);
                    int at = waiting.FindIndex(entry => entry.Task == done);
                    int index = waiting[at].index; waiting.RemoveAt(at);
                    await staged(index, await done.ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
            // The whole request must still finish and validate; a late failure ends the session as before.
            var values = await Task.WhenAll(work.Select(item => item.Completion.Task)).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); return values.ToImmutableArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled = true; throw; }
        finally
        {
            lock (_canonicalLock)
                foreach (var item in work)
                {
                    item.Waiters--;
                    if (canceled && item.Waiters == 0)
                    {
                        foreach (var key in _canonicalCache.Keys.Where(key => key.StartsWith(item.Key, StringComparison.Ordinal)).ToArray()) RemoveCanonicalCache(key);
                        if (item.Batch is { Complete: false } owner && owner.Work.All(entry => entry.Waiters == 0)) owner.Cancellation.Cancel();
                    }
                }
        }
    }

    private async Task RunCanonicalBatchAsync(CanonicalBatch batch, string source, string target, string? series)
    {
        try
        {
            var inputs = batch.Work.Select(item => item.Source).ToArray();
            var reply = await TranslateRequestAsync(inputs.Select(input => input.SourceText).ToArray(), source, target,
                null, batch.Cancellation.Token, null, inputs, (index, text, proof) =>
                    batch.Work[index].Staged.TrySetResult(CanonicalValue(inputs[index], source, target, text, proof, series)), series).ConfigureAwait(false);
            if (reply.CanonicalProofs is null || reply.CanonicalProofs.Length != inputs.Length || !Digest(reply.ActiveConfigurationIdentity)) throw InvalidResponse();
            // Keep the instance already shown on arrival, so later reuse returns the very translation on screen.
            var values = inputs.Select((input, index) => batch.Work[index].Staged.Task.IsCompletedSuccessfully ? batch.Work[index].Staged.Task.Result
                : CanonicalValue(input, source, target, reply.Translations[index], reply.CanonicalProofs[index], series)).ToArray();
            lock (_canonicalLock)
            {
                _canonicalConfiguration = reply.ActiveConfigurationIdentity;
                batch.Complete = true;
                for (int index = 0; index < batch.Work.Count; index++)
                {
                    var item = batch.Work[index];
                    _canonicalPending.Remove(item.Key); _canonicalPendingBytes -= item.SourceBytes;
                    if (item.Waiters > 0 && !batch.Cancellation.IsCancellationRequested) RememberCanonical(item.Key, values[index]);
                    item.Completion.TrySetResult(values[index]); item.Staged.TrySetResult(values[index]);
                }
            }
        }
        catch (Exception error)
        {
            InvalidateCanonicalCache();
            lock (_canonicalLock)
            {
                batch.Complete = true;
                foreach (var item in batch.Work)
                {
                    _canonicalPending.Remove(item.Key); _canonicalPendingBytes -= item.SourceBytes;
                    item.Completion.TrySetException(error); item.Staged.TrySetException(error);
                }
            }
        }
        finally { batch.Cancellation.Dispose(); }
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
