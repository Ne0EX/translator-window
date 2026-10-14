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
    private const string CanonicalPromptRevision = "canonical-passage-v3";
    private const string BlockContextRevision = "block-with-passage-context-v1";
    // Connected passages keep their per-block meaning across geometry, zoom and association changes, like canonical text.
    private readonly Dictionary<string, (CanonicalTranslation Translation, ImmutableArray<string> Blocks)> _connectedCache = new(StringComparer.Ordinal);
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
    { _canonicalCache.Clear(); _canonicalOrder.Clear(); _canonicalBytes = 0; _canonicalConfiguration = null; _connectedCache.Clear(); }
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
        internal int Waiters;
        internal CanonicalBatch? Batch;
    }
    private sealed record CanonicalCached(CanonicalTranslation Value, int Bytes, LinkedListNode<string> Position);
    private static string BaseLanguage(string value) => value.Split('-', 2)[0].ToLowerInvariant();
    private string CanonicalKey(CanonicalSourcePassage passage, string source, string target)
        => JsonSerializer.Serialize(new { passage.SourceRevision, source = BaseLanguage(source), target = BaseLanguage(target),
            comic = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase),
            model = _modelPath, worker = _workerPath, python = _pythonPath,
            device = Environment.GetEnvironmentVariable("LOCAL_TRANSLATOR_DEVICE") ?? "auto",
            promptRevision = CanonicalPromptRevision, glossary = "source-derived-names", series = Series?.Invoke() });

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
        => (await TranslateCanonicalBatchAsync(new[] { passage }, source, target, token).ConfigureAwait(false))[0];

    internal async Task<ImmutableArray<CanonicalPassageResult>> TranslatePassagesAsync(IReadOnlyList<TextRegion> regions,
        string source, string target, CancellationToken token,
        Func<CanonicalPassageResult, Task>? progress = null, IReadOnlyList<CanonicalPassageResult>? retained = null)
    {
        var all = CanonicalPassages.Bind(regions, retained);
        var result = ImmutableArray.CreateBuilder<CanonicalPassageResult>(all.Length);
        var bindings = new List<CanonicalPassageBinding>();
        var connected = new List<CanonicalPassageBinding>();
        foreach (var binding in all)
        {
            if (CanonicalPassages.Reuse(binding, retained, source, target) is not { } reused)
            {
                (binding.Source.Blocks.Length > 1 ? connected : bindings).Add(binding);
                continue;
            }
            result.Add(reused);
            if (progress is not null) await progress(reused).ConfigureAwait(false);
        }
        var known = new Dictionary<CanonicalPassageBinding, (CanonicalTranslation Translation, ImmutableArray<string> Blocks)>();
        lock (_canonicalLock)
            foreach (var binding in connected)
                if (_connectedCache.TryGetValue(CanonicalKey(binding.Source, source, target) + BlockContextRevision, out var hit)) known[binding] = hit;
        foreach (var (binding, hit) in known)
        {
            var value = new CanonicalPassageResult(hit.Translation, binding.RegionIndices, binding.SourceOrders, binding.AssociationId,
                BlockTexts: hit.Blocks);
            result.Add(value);
            if (progress is not null) await progress(value).ConfigureAwait(false);
        }
        connected.RemoveAll(known.ContainsKey);
        if (connected.Count != 0)
        {
            // Connected bubbles: the passage is translated once, one source line per lobe, so its meaning stays whole.
            // When the model keeps one line per lobe, each lobe takes its own line, as a letterer would set it.
            var whole = new Dictionary<CanonicalPassageBinding, CanonicalTranslation>();
            for (int offset = 0; offset < connected.Count; offset += 4)
            {
                var batch = connected.Skip(offset).Take(4).ToArray();
                var values = await TranslateCanonicalBatchAsync(batch.Select(binding => binding.Source).ToArray(), source, target, token).ConfigureAwait(false);
                for (int index = 0; index < batch.Length; index++) whole[batch[index]] = values[index];
            }
            void Publish(CanonicalPassageBinding binding, CanonicalTranslation translation, ImmutableArray<string> own)
            {
                lock (_canonicalLock)
                {
                    if (_connectedCache.Count >= _canonicalEntryLimit) _connectedCache.Clear();
                    _connectedCache[CanonicalKey(binding.Source, source, target) + BlockContextRevision] = (translation, own);
                }
                result.Add(new CanonicalPassageResult(translation, binding.RegionIndices, binding.SourceOrders, binding.AssociationId,
                    BlockTexts: own));
            }
            var unsplit = new List<CanonicalPassageBinding>();
            foreach (var binding in connected)
            {
                var lines = whole[binding].Text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToImmutableArray();
                if (lines.Length == binding.Source.Blocks.Length && !Repeats(lines)) Publish(binding, whole[binding], lines);
                else unsplit.Add(binding);
            }
            if (unsplit.Count != 0)
            {
                // Otherwise each lobe is translated on its own with the passage as context; if that repeats a neighbor's
                // meaning, the whole translation is distributed across the lobes at natural breaks instead.
                var blocks = unsplit.SelectMany(binding => binding.Source.Blocks.Select(block => (Text: block,
                    Context: string.Join(CanonicalSourcePassage.Separator, binding.Source.Blocks)))).ToArray();
                var texts = await TranslateAsync(blocks.Select(block => block.Text).ToArray(), source, target, token,
                    blocks.Select(block => block.Context).ToArray()).ConfigureAwait(false);
                int next = 0;
                foreach (var binding in unsplit)
                {
                    token.ThrowIfCancellationRequested();
                    var own = texts.Skip(next).Take(binding.Source.Blocks.Length).Select(text => text.Trim()).ToImmutableArray();
                    next += binding.Source.Blocks.Length;
                    if (Repeats(own))
                    {
                        result.Add(new CanonicalPassageResult(whole[binding], binding.RegionIndices, binding.SourceOrders, binding.AssociationId));
                        continue;
                    }
                    Publish(binding, new CanonicalTranslation(binding.Source, BaseLanguage(source), BaseLanguage(target),
                        BlockContextRevision, BlockContextRevision, "none", "stop", string.Join(CanonicalSourcePassage.Separator, own),
                        source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase)), own);
                }
            }
            if (progress is not null)
                foreach (var value in result.Where(item => connected.Any(binding => binding.RegionIndices[0] == item.RegionIndices[0])).ToArray())
                    await progress(value).ConfigureAwait(false);
        }
        for (int offset = 0; offset < bindings.Count;)
        {
            int count = Math.Min(Math.Clamp(Parallelism, 1, 4), bindings.Count - offset);
            var batch = bindings.Skip(offset).Take(count).ToArray();
            var values = await TranslateCanonicalBatchAsync(batch.Select(binding => binding.Source).ToArray(), source, target, token).ConfigureAwait(false);
            for (int index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                var binding = batch[index];
                var value = new CanonicalPassageResult(values[index], binding.RegionIndices, binding.SourceOrders, binding.AssociationId);
                result.Add(value);
                if (progress is not null) await progress(value).ConfigureAwait(false);
            }
            offset += count;
        }
        // Results follow the view's passage order regardless of which were reused or translated.
        var position = all.Select((binding, at) => (binding.RegionIndices[0], at)).ToDictionary(item => item.Item1, item => item.at);
        return result.OrderBy(item => position.GetValueOrDefault(item.RegionIndices[0], int.MaxValue)).ToImmutableArray();
    }

    private async Task<ImmutableArray<CanonicalTranslation>> TranslateCanonicalBatchAsync(IReadOnlyList<CanonicalSourcePassage> passages,
        string source, string target, CancellationToken token)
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
            lock (_canonicalLock) retiring = passages.Select(passage => CanonicalKey(passage, source, target))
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
            var needed = passages.Select(passage => (Source: passage, Key: CanonicalKey(passage, source, target)))
                .DistinctBy(item => item.Key).Where(item => !_canonicalPending.ContainsKey(item.Key)
                    && (_canonicalConfiguration is null || !_canonicalCache.ContainsKey(item.Key + _canonicalConfiguration))).ToArray();
            int requiredBytes = needed.Sum(item => RetentionAllowance(item.Source.SourceText, item.Key));
            if (_canonicalPending.Count + needed.Length > CanonicalPendingLimit || _canonicalPendingBytes + requiredBytes > CanonicalPendingByteLimit)
                throw new InvalidOperationException("Complete passage requests exceed the bounded inflight source budget.");
            foreach (var passage in passages)
            {
                string key = CanonicalKey(passage, source, target);
                if (_canonicalConfiguration is not null && _canonicalCache.TryGetValue(key + _canonicalConfiguration, out var cached))
                {
                    _canonicalOrder.Remove(cached.Position); _canonicalOrder.AddLast(cached.Position);
                    var hit = new CanonicalWork { Key = key, Source = passage, SourceBytes = 0, Waiters = 1 };
                    hit.Completion.SetResult(cached.Value); work.Add(hit); continue;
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
        if (batch.Work.Count != 0) _ = RunCanonicalBatchAsync(batch, source, target);
        else batch.Cancellation.Dispose();
        bool canceled = false;
        try
        {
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

    private async Task RunCanonicalBatchAsync(CanonicalBatch batch, string source, string target)
    {
        try
        {
            var inputs = batch.Work.Select(item => item.Source).ToArray();
            var reply = await TranslateRequestAsync(inputs.Select(input => input.SourceText).ToArray(), source, target,
                null, batch.Cancellation.Token, null, inputs).ConfigureAwait(false);
            if (reply.CanonicalProofs is null || reply.CanonicalProofs.Length != inputs.Length || !Digest(reply.ActiveConfigurationIdentity)) throw InvalidResponse();
            var values = inputs.Select((input, index) => CanonicalValue(input, source, target, reply.Translations[index], reply.CanonicalProofs[index])).ToArray();
            lock (_canonicalLock)
            {
                _canonicalConfiguration = reply.ActiveConfigurationIdentity;
                batch.Complete = true;
                for (int index = 0; index < batch.Work.Count; index++)
                {
                    var item = batch.Work[index];
                    _canonicalPending.Remove(item.Key); _canonicalPendingBytes -= item.SourceBytes;
                    if (item.Waiters > 0 && !batch.Cancellation.IsCancellationRequested) RememberCanonical(item.Key, values[index]);
                    item.Completion.TrySetResult(values[index]);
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
                    item.Completion.TrySetException(error);
                }
            }
        }
        finally { batch.Cancellation.Dispose(); }
    }
    // Two lobes carrying the same clause: a long run of one lobe's text appears again in another.
    internal static bool Repeats(IReadOnlyList<string> texts)
    {
        for (int a = 0; a < texts.Count; a++)
            for (int b = a + 1; b < texts.Count; b++)
            {
                string first = texts[a], second = texts[b];
                int shorter = Math.Min(first.Length, second.Length);
                if (shorter < 6) continue;
                int run = Math.Max(6, shorter * 3 / 5);
                for (int at = 0; at + run <= first.Length; at++)
                    if (second.Contains(first.Substring(at, run), StringComparison.Ordinal)) return true;
            }
        return false;
    }
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static CanonicalTranslation CanonicalValue(CanonicalSourcePassage passage, string source, string target, string text, JsonElement proof)
    {
        string Field(string name) => proof.ValueKind == JsonValueKind.Object && proof.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw InvalidResponse();
        string configuration = Field("configurationIdentity"), glossary = Field("glossaryIdentity");
        if (Field("sourceRevision") != passage.SourceRevision || !Digest(configuration)
            || Field("promptRevision") != CanonicalPromptRevision || glossary != "none" && !glossary.StartsWith("unidic-names-v1+", StringComparison.Ordinal) || glossary.Length > 64
            || Field("finishReason") != "stop" || string.IsNullOrWhiteSpace(text) || text.Length > 16000) throw InvalidResponse();
        int Number(string name) => proof.TryGetProperty(name, out var value) && value.TryGetInt32(out int number) ? number : throw InvalidResponse();
        bool manga = source.EndsWith("-comic", StringComparison.OrdinalIgnoreCase) || source.EndsWith("-vert", StringComparison.OrdinalIgnoreCase);
        if (!proof.TryGetProperty("mangaMode", out var mode) || mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || mode.GetBoolean() != manga) throw InvalidResponse();
        int prompt = Number("promptTokens"), output = Number("outputTokenLimit"), context = Number("contextTokenLimit");
        if (prompt < 1 || output is < 1 or > 512 || context != 2048 || prompt + output > context) throw InvalidResponse();
        return new(passage, BaseLanguage(source), BaseLanguage(target), configuration, CanonicalPromptRevision, glossary, "stop", text,
            manga, prompt, output, context);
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
