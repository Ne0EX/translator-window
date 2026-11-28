using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Translumo.Local;

if (args.Length != 1) throw new ArgumentException("Pass the local Python executable path.");
string worker = Path.Combine(Path.GetTempPath(), "translator-check-" + Guid.NewGuid() + ".py");
try
{
    File.WriteAllText(worker, """
import json, os, sys, time, hashlib
sys.stdin.reconfigure(encoding="utf-8")
sys.stdout.reconfigure(encoding="utf-8")
for line in sys.stdin:
    request = json.loads(line)
    texts = request["texts"]
    translations = [f'{text}|{os.getpid()}' for text in texts]
    if request.get('canonical'):
        with open(__file__ + '.calls', 'a', encoding='utf-8') as log:
            log.write(json.dumps(request) + '\n')
        proofs = []
        for blocks, scope in zip(request['blocks'], request['scopes']):
            value = ''.join(f'{len(text.encode("utf-8"))}:{text}' for text in [scope, *blocks])
            proofs.append({'sourceRevision': hashlib.sha256(value.encode('utf-8')).hexdigest().upper(),
                'configurationIdentity': 'A' * 64, 'promptRevision': 'canonical-passage-v5',
                'glossaryIdentity': 'vocab-0123abcd', 'finishReason': 'stop',
                'mangaMode': request['source'].endswith(('-comic', '-vert')),
                'promptTokens': 40, 'outputTokenLimit': 128, 'contextTokenLimit': 2048,
                'timing': {'queueMs': 2, 'httpMs': 10, 'promptMs': 3, 'predictedMs': 5, 'attempts': 1}})
        if texts == ['canon-error']:
            print(json.dumps({'error': 'forced canonical failure'}), flush=True)
            continue
        if texts == ['canon-limit']: proofs[0]['finishReason'] = 'length'
        if texts == ['canon-bad-proof']: proofs[0]['sourceRevision'] = 'B' * 64
        if texts == ['canon-bad-glossary']: proofs[0]['glossaryIdentity'] = 'vocab-0123abcg'
        if texts == ['canon-short-glossary']: proofs[0]['glossaryIdentity'] = 'vocab-123abcd'
        if texts == ['canon-old-glossary']: proofs[0]['glossaryIdentity'] = 'unidic-names-v1+vocab-0123abcd'
        if texts == ['canon-bad-timing']: proofs[0]['timing']['queueMs'] = -1
        if texts == ['canon-oversized-timing']: proofs[0]['timing']['httpMs'] = 360_001
        if texts == ['canon-inconsistent-timing']:
            proofs[0]['timing'].update(promptMs=180_000, predictedMs=1)
        for index in reversed(range(len(texts))):
            item = {'index': index, 'translation': translations[index], 'canonical': proofs[index]}
            print(json.dumps(item), flush=True)
            if texts == ['canon-duplicate']: print(json.dumps(item), flush=True)
            if index == len(texts) - 1 and texts[0].startswith('canon-page-'): time.sleep(0.4)
        if texts == ['canon-slow']: time.sleep(0.4)
        if len(texts) == 1 and texts[0].startswith('canon-cancel-'): time.sleep(0.4)
        if texts == ['canon-cancel-error']:
            print(json.dumps({'error': 'forced canceled canonical failure'}), flush=True)
            continue
        if texts == ['canon-cancel-bad-proof']: proofs[0]['sourceRevision'] = 'B' * 64
        if texts == ['canon-mismatch']: translations[0] = 'wrong final'
        print(json.dumps({'translations': translations, 'canonical': proofs,
            'activeConfigurationIdentity': 'invalid' if texts == ['canon-cancel-bad-active'] else 'A' * 64,
            'parallelism': 4}), flush=True)
        if texts == ['canon-exit']: break
        continue
    progress = request.get("progress", False)
    if texts == ["progress-a", "progress-b", "progress-c"] and progress:
        print(json.dumps({"index": 2, "translation": translations[2]}), flush=True)
        print(json.dumps({"index": 0, "translation": translations[0]}), flush=True)
        time.sleep(0.35)
        print(json.dumps({"index": 1, "translation": translations[1]}), flush=True)
    elif texts == ["wait-a", "wait-b"] and progress:
        print(json.dumps({"index": 1, "translation": translations[1]}), flush=True)
        time.sleep(0.5)
    elif texts == ["callback-error"] and progress:
        print(json.dumps({"index": 0, "translation": translations[0]}), flush=True)
        time.sleep(0.25)
    elif texts == ["duplicate"] and progress:
        print(json.dumps({"index": 0, "translation": translations[0]}), flush=True)
        print(json.dumps({"index": 0, "translation": translations[0]}), flush=True)
    elif texts == ["mismatch"] and progress:
        print(json.dumps({"index": 0, "translation": "wrong"}), flush=True)
    elif texts == ["worker-error"]:
        print(json.dumps({"error": "forced error"}), flush=True)
        continue
    elif texts == ["output-limit"]:
        print(json.dumps({"error": "Translation reached its output limit", "errorCode": "output_limit"}), flush=True)
        continue
    elif texts == ["legacy-final"]:
        print(json.dumps({"translations": translations}), flush=True)
        continue
    print(json.dumps({"translations": translations, "parallelism": 4}), flush=True)
""");
    using var translator = new LocalTranslator(args[0], worker, Path.GetTempPath());
    string[] empty = await translator.TranslateAsync(Array.Empty<string>(), "ja", "th", default);
    if (empty.Length != 0 || translator.Parallelism != 4) throw new Exception("Empty prewarm capability mismatch.");

    string? legacyProgress = null;
    string[] legacy = await translator.TranslateProgressiveAsync(new[] { "legacy-final" }, "ja", "th", (_, value) =>
    {
        legacyProgress = value;
        return Task.CompletedTask;
    }, default);
    if (legacyProgress != legacy[0] || translator.Parallelism != 1)
        throw new Exception("A legacy final-only response did not synthesize progress with serial capability.");
    empty = await translator.TranslateAsync(Array.Empty<string>(), "ja", "th", default);
    if (empty.Length != 0 || translator.Parallelism != 4) throw new Exception("Native capability did not recover after legacy output.");

    var progressOrder = new List<int>();
    var firstProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<string[]> progressive = translator.TranslateProgressiveAsync(
        new[] { "progress-a", "progress-b", "progress-c" }, "ja", "th", (index, _) =>
        {
            lock (progressOrder) progressOrder.Add(index);
            firstProgress.TrySetResult();
            return Task.CompletedTask;
        }, default);
    await firstProgress.Task.WaitAsync(TimeSpan.FromSeconds(2));
    if (progressive.IsCompleted) throw new Exception("Progress was not visible before the final response.");
    string[] first = await progressive;
    int workerPid = int.Parse(first[0].Split('|')[1]);
    lock (progressOrder)
        if (!progressOrder.SequenceEqual(new[] { 2, 0, 1 }))
            throw new Exception("Out-of-order progress was not delivered by requested index.");

    try {
        await translator.TranslateAsync(new[] { "output-limit" }, "ja", "th", default);
        throw new Exception("Output limit was accepted as a complete translation.");
    } catch (LocalTranslator.OutputLimitException) { }
    string recovered = (await translator.TranslateAsync(new[] { "recovered" }, "ja", "th", default))[0];
    int recoveredPid = int.Parse(recovered.Split('|')[1]);
    if (recoveredPid == workerPid) throw new Exception("Output-limit request state was not reset.");
    workerPid = recoveredPid;
    Console.WriteLine("PASS: typed output-limit rejection and fresh-worker recovery.");

    string? canceledProgress = null;
    using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
    {
        try
        {
            await translator.TranslateProgressiveAsync(new[] { "wait-a", "wait-b" }, "ja", "th", (_, value) =>
            {
                canceledProgress = value;
                return Task.CompletedTask;
            }, cancellation.Token);
            throw new Exception("Cancellation did not interrupt the progressive caller.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    string[] next = await translator.TranslateAsync(new[] { "next response" }, "ja", "th", timeout.Token);
    if (canceledProgress != $"wait-b|{workerPid}" || next[0] != $"next response|{workerPid}")
        throw new Exception("Canceled progress was not drained or the warm worker was restarted.");

    var callbackTimer = Stopwatch.StartNew();
    try
    {
        await translator.TranslateProgressiveAsync(new[] { "callback-error" }, "ja", "th", (_, _) =>
            Task.FromException(new CallbackFailure()), default);
        throw new Exception("Progress callback failure was swallowed.");
    }
    catch (CallbackFailure) { }
    if (callbackTimer.ElapsedMilliseconds < 200)
        throw new Exception("Callback failure escaped before the final response was drained.");
    string callbackRecovery = (await translator.TranslateAsync(new[] { "after callback" }, "ja", "th", default))[0];
    if (callbackRecovery != $"after callback|{workerPid}")
        throw new Exception("A callback failure restarted a valid warm worker.");

    await ExpectInvalid(() => translator.TranslateProgressiveAsync(new[] { "duplicate" }, "ja", "th",
        (_, _) => Task.CompletedTask, default), "duplicate progress");
    string restarted = (await translator.TranslateAsync(new[] { "after duplicate" }, "ja", "th", default))[0];
    int restartedPid = int.Parse(restarted.Split('|')[1]);
    if (restartedPid == workerPid) throw new Exception("Malformed progress did not restart the worker.");

    await ExpectInvalid(() => translator.TranslateProgressiveAsync(new[] { "mismatch" }, "ja", "th",
        (_, _) => Task.CompletedTask, default), "mismatched final response");
    string afterMismatch = (await translator.TranslateAsync(new[] { "after mismatch" }, "ja", "th", default))[0];
    int finalPid = int.Parse(afterMismatch.Split('|')[1]);
    if (finalPid == restartedPid) throw new Exception("A final/progress mismatch did not restart the worker.");

    await ExpectInvalid(() => translator.TranslateAsync(new[] { "worker-error" }, "ja", "th", default), "worker error");
    string afterError = (await translator.TranslateAsync(new[] { "after error" }, "ja", "th", default))[0];
    int afterErrorPid = int.Parse(afterError.Split('|')[1]);
    if (afterErrorPid == finalPid) throw new Exception("A worker error did not restart the worker.");
    finalPid = afterErrorPid;
    using var workerProcess = Process.GetProcessById(finalPid);
    translator.Dispose();
    if (!workerProcess.WaitForExit(5000)) throw new Exception("Dispose did not stop the translation worker.");
    await CanonicalChecks.Run(args[0], worker);
    Console.WriteLine("PASS: progressive ordering, final validation, cancel/drain reuse, callback drain, protocol restart, and disposal.");
}
finally { File.Delete(worker); File.Delete(worker + ".calls"); }

static async Task ExpectInvalid(Func<Task<string[]>> action, string behavior)
{
    try { await action(); throw new Exception($"Invalid {behavior} was accepted."); }
    catch (InvalidOperationException) { }
}

sealed class CallbackFailure : Exception { }
