using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tsuzuki.Local;
using EventLog = Tsuzuki.Local.EventLog;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = Run(args);
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task Run(string[] args)
    {
        if (args.Contains("--chrome-only", StringComparer.Ordinal)) { CheckChromeTransport(); return; }
        bool visual = args.Contains("--visual", StringComparer.Ordinal);
        string root = Path.GetFullPath(args.FirstOrDefault(argument => argument != "--visual" && argument != "--inpaint-only"
            && argument != "--ocr-cancel-only") ?? ".");
        if (args.Contains("--ocr-cancel-only", StringComparer.Ordinal))
        {
            string focusedOutput = Path.Combine(root, "artifacts/unreadable-check");
            Directory.CreateDirectory(focusedOutput);
            await OcrCancellationChecks.Run(root, focusedOutput);
            return;
        }
        if (args.Contains("--inpaint-only", StringComparer.Ordinal))
        {
            string focusedOutput = Path.Combine(root, "artifacts/unreadable-check");
            Directory.CreateDirectory(focusedOutput);
            await CheckDeferredInpainting(root, focusedOutput);
            await OcrCancellationChecks.Run(root, focusedOutput);
            return;
        }
        CheckChromeTransport();
        var contentsFallback = typeof(SpatialOcr).GetMethod("ShouldTryVerticalComicColumns",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var detectorMix = new[] {
            new TextRegion("giant", new Rectangle(0, 0, 400, 300)),
            new TextRegion("small-1", new Rectangle(500, 20, 30, 80)),
            new TextRegion("small-2", new Rectangle(550, 20, 30, 80)),
            new TextRegion("small-3", new Rectangle(600, 20, 30, 80)),
            new TextRegion("small-4", new Rectangle(650, 20, 30, 80))
        };
        Require((bool)contentsFallback.Invoke(null, new object[] { detectorMix, new Size(1200, 900) })!,
            "A giant detector block plus small extras must still try the Japanese contents-column fallback.");
        string output = Path.Combine(root, "artifacts/unreadable-check");
        Directory.CreateDirectory(output);
        await CleaningTransportChecks.Run(root, output);
        await CheckLatinRecognition(root, output);
        await CheckDeferredInpainting(root, output);
        await OcrCancellationChecks.Run(root, output);
        string transportMarker = Path.Combine(output, "ui-returned.marker");
        File.Delete(transportMarker);
        const string knownText = "\"quoted\" + plus / slash";
        using var transportBitmap = new Bitmap(3840, 2088, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(transportBitmap)) graphics.Clear(Color.FromArgb(255, 17, 83, 201));
        var alphaPixels = new[] {
            Color.FromArgb(0, 31, 41, 59), Color.FromArgb(1, 61, 71, 89),
            Color.FromArgb(127, 97, 101, 103), Color.FromArgb(254, 107, 109, 127)
        };
        for (int index = 0; index < alphaPixels.Length; index++) transportBitmap.SetPixel(index, 0, alphaPixels[index]);
        string transportWorker = Path.Combine(output, "transport_worker.py");
        File.WriteAllText(transportWorker, $$"""
import json, mmap, os, sys
import cv2, numpy as np
marker = {{JsonSerializer.Serialize(transportMarker)}}
expected_text = {{JsonSerializer.Serialize(knownText)}}
count = 0
for line in sys.stdin:
    count += 1
    request = json.loads(line)
    frame = request['mapping']
    with mmap.mmap(-1, frame['length'], tagname=frame['name'], access=mmap.ACCESS_READ) as shared:
        bgra = np.ndarray((frame['height'], frame['width'], 4), dtype=np.uint8, buffer=shared,
                          strides=(frame['stride'], 4, 1))
        image = cv2.cvtColor(bgra, cv2.COLOR_BGRA2BGR)
    if count == 2:
        assert os.path.exists(marker), 'UI caller did not regain control before detector I/O'
        assert request['language'] == 'ja' and request['known'][0]['text'] == expected_text, request
        assert image.shape == (2088, 3840, 3), image.shape
        assert image[0, :4].tolist() == [[59,41,31],[89,71,61],[103,101,97],[127,109,107]], image[0, :4]
        assert np.all(image[:, 4:] == np.array([201, 83, 17], dtype=np.uint8))
    print(json.dumps({'id':request['id'], 'ev':'result', 'regions': [{'x':10,'y':10,'width':100,'height':40,
                                  'vertical':False,'text':'transport-ok'}]}), flush=True)
""");
        var recognizeFrame = typeof(SpatialOcr).GetMethod("RecognizeFrameAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (var transportOcr = new SpatialOcr(Path.Combine(root, "models/tessdata"),
            Path.Combine(root, ".venv/Scripts/python.exe"), transportWorker, transportWorker))
        {
            using var warm = new Bitmap(200, 100);
            await transportOcr.RecognizeAsync(warm, "ja-comic", CancellationToken.None);
            var known = new[] { new TextRegion(knownText, new Rectangle(20, 20, 80, 40)) };
            var returnTimer = Stopwatch.StartNew();
            var transportTask = (Task)recognizeFrame.Invoke(transportOcr,
                new object[] { transportBitmap, "ja-comic", CancellationToken.None, known })!;
            returnTimer.Stop();
            Require(!transportTask.IsCompleted && returnTimer.Elapsed < TimeSpan.FromMilliseconds(75),
                $"Mapped frame copying blocked the UI caller for {returnTimer.ElapsedMilliseconds} ms.");
            File.WriteAllText(transportMarker, "returned");
            await transportTask;
        }
        string worker = Path.Combine(output, "stub_worker.py");
        // Two detector blocks: one readable and one empty crop. No models/GPU/network.
        File.WriteAllText(worker, """
import hashlib, json, sys
independent = {'vertical':False, 'textCompleteness':'Complete', 'membershipEvidence':'IndependentDetection',
               'membershipConfidence':'Confirmed'}
for line in sys.stdin:
    request = json.loads(line)
    if 'mapping' in request:
        reply = {'id': request['id'], 'ev': 'result', 'regions': [dict(independent, x=25, y=25, width=250, height=75),
                             dict(independent, x=400, y=25, width=250, height=75)]}
    elif request.get('op') == 'translate':
        value = ''.join(f'{len(text.encode("utf-8"))}:{text}' for text in [request['scope'], *request['blocks']])
        reply = {'id': request['id'], 'ev': 'result', 'translation': 'translated text', 'parallelism': 1,
                 'canonical': {'sourceRevision': hashlib.sha256(value.encode('utf-8')).hexdigest().upper(),
                     'configurationIdentity': 'A' * 64, 'promptRevision': 'canonical-passage-v5',
                     'glossaryIdentity': 'none', 'finishReason': 'stop',
                     'mangaMode': request['source'].endswith(('-comic', '-vert')),
                     'promptTokens': 40, 'outputTokenLimit': 128, 'contextTokenLimit': 2048}}
    else: continue
    print(json.dumps(reply), flush=True)
""");
        string bridgeWorker = Path.Combine(output, "bridge_worker.py");
        string mappingLog = Path.Combine(output, "mapping-lifetime.txt");
        File.Delete(mappingLog);
        File.WriteAllText(bridgeWorker, $$"""
import json, mmap, os, sys, time
mapping_log = {{JsonSerializer.Serialize(mappingLog)}}
count = 0
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] != 'read': continue
    count += 1
    frame = request['mapping']
    with open(mapping_log, 'a', encoding='utf-8') as log:
        print(frame['name'], file=log, flush=True)
    if count == 2:
        time.sleep(0.5)
    if count == 4:
        time.sleep(5)
    with mmap.mmap(-1, frame['length'], tagname=frame['name'], access=mmap.ACCESS_READ) as shared:
        assert shared[0] == 149
    print(json.dumps({'id':request['id'], 'ev':'result', 'regions': [{'x':10,'y':10,'width':100,'height':40,
                                  'vertical':False,'text':f'{count}|{os.getpid()}|{frame["name"]}'}]}), flush=True)
""");
        using (var bridgeOcr = new SpatialOcr(Path.Combine(root, "models/tessdata"),
            Path.Combine(root, ".venv/Scripts/python.exe"), bridgeWorker, bridgeWorker))
        using (var bitmap = new Bitmap(200, 100))
        {
            bitmap.SetPixel(0, 0, Color.FromArgb(255, 47, 83, 149));
            var firstRegion = (await bridgeOcr.RecognizeAsync(bitmap, "en-comic", CancellationToken.None))[0];
            Require(firstRegion.Cover.Equals(RegionCover.Unassessed), "A worker that reports no patch needs leaves regions unassessed.");
            string first = firstRegion.Text;
            string[] firstParts = first.Split('|');
            int workerPid = int.Parse(firstParts[1]);
            await Until(() => !MappingExists(firstParts[2])); // Completed OCR lets its named mapping go.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            try
            {
                await bridgeOcr.RecognizeAsync(bitmap, "en-comic", cancellation.Token);
                throw new Exception("OCR cancellation did not interrupt the caller.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string next = (await bridgeOcr.RecognizeAsync(bitmap, "en-comic", timeout.Token))[0].Text;
            string[] nextParts = next.Split('|');
            Require(nextParts[0] == "3" && nextParts[1] == workerPid.ToString(),
                "Canceled OCR response was reused or the warm worker was restarted.");
            string[] endedMappings = File.ReadAllLines(mappingLog);
            Require(endedMappings.Length == 3, "Three requests must reach the worker.");
            await Until(() => endedMappings.All(name => !MappingExists(name))); // The canceled one too, once the worker is done with it.
            using var workerProcess = System.Diagnostics.Process.GetProcessById(workerPid);
            using var stopCancellation = new CancellationTokenSource();
            var stopped = bridgeOcr.RecognizeAsync(bitmap, "en-comic", stopCancellation.Token);
            await Until(() => File.Exists(mappingLog) && File.ReadAllLines(mappingLog).Length >= 4);
            string stoppedMapping = File.ReadAllLines(mappingLog)[3];
            Require(MappingExists(stoppedMapping), "In-flight OCR mapping closed before its worker response.");
            stopCancellation.Cancel();
            try { await stopped; throw new Exception("Stopped OCR did not cancel its caller."); }
            catch (OperationCanceledException) when (stopCancellation.IsCancellationRequested) { }
            Require(MappingExists(stoppedMapping), "A canceled OCR request took its mapping from a worker that may still open it.");
            bridgeOcr.Dispose();
            Require(workerProcess.WaitForExit(5000), "Dispose did not stop the OCR worker.");
            await Until(() => !MappingExists(stoppedMapping));
        }
        string progressWorker = Path.Combine(output, "progress_worker.py");
        File.WriteAllText(progressWorker, """
import base64, json, os, struct, sys, time, zlib
def mask_png():
    def chunk(kind, data):
        return struct.pack('>I',len(data))+kind+data+struct.pack('>I',zlib.crc32(kind+data))
    return base64.b64encode(b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',104,44,8,0,0,0,0))
        +chunk(b'IDAT',zlib.compress((b'\0'+bytes([1])*104)*44))+chunk(b'IEND',b'')).decode()
def say(ev, **body): print(json.dumps({'id':request['id'], 'ev':ev, **body}), flush=True)
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] != 'read': continue
    assert request.get('progress') is True
    mode = request.get('known', [{'text':'valid'}])[0]['text']
    pid = os.getpid()
    if mode == 'ambiguous':
        say('progress', detected=[], recognized=[])
        continue
    if mode == 'overflow':
        say('progress', detected=[{'x':2147483647,'y':0,'width':2,'height':2,'vertical':False}])
        continue
    if mode == 'error':
        say('error', code='failed', message='expected worker failure')
        continue
    header = {'x':10,'y':10,'width':100,'height':40,'vertical':False}
    if mode.startswith('ownership'):
        header.update(needsPatch=False, letteringBounds=[8,8,104,44])
        say('progress', detected=[header])
        recognized = {'index':0,'text':f'{mode}|{pid}', 'vertical':False,
            'letteringBounds':[7 if mode == 'ownership-wrong' else 8,8,104,44], 'ownership':{'png':mask_png()}}
        say('progress', recognized=[recognized])
        if mode == 'ownership-final-moved': header['letteringBounds'] = [7,8,104,44]
        say('result', regions=[dict(header,text=recognized['text'])], reused=0)
        continue
    if mode == 'next':
        reused = {'x':10,'y':10,'width':100,'height':40,'text':f'next|{pid}'}
        say('progress', detected=[reused])
        say('result', regions=[reused], reused=1)
        continue
    say('progress', detected=[header])
    text = f'{mode}|{pid}'
    if mode.startswith('unsure'):
        decision = {'recognitionScore':-.9, 'titleUnreadable':True}
        say('progress', recognized=[dict(decision, index=0, text=text)])
        if mode == 'unsure-dropped': del decision['titleUnreadable']
        say('result', regions=[dict(header, text=text, **decision)], reused=0)
        continue
    if mode == 'duplicate':
        say('progress', recognized=[{'index':0,'text':text},{'index':0,'text':text}])
        continue
    if mode != 'missing-progress':
        say('progress', recognized=[{'index':0,'text':text}])
    if mode == 'callback-error':
        assert json.loads(sys.stdin.readline()) == {'v':2, 'op':'cancel', 'ids':[request['id']]}
        say('canceled')
        continue
    if mode == 'valid':
        time.sleep(0.2)
    final_text = 'different' if mode == 'mismatch' else text
    say('result', regions=[dict(header, text=final_text)], reused=1 if mode == 'bad-reused' else 0)
""");
        var recognizeProgressive = typeof(SpatialOcr).GetMethod("RecognizeFrameProgressiveAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (var progressOcr = new SpatialOcr(Path.Combine(root, "models/tessdata"),
            Path.Combine(root, ".venv/Scripts/python.exe"), progressWorker, progressWorker, new ReadingSessionOptions(false, true)))
        using (var bitmap = new Bitmap(200, 100))
        {
            Task<(IReadOnlyList<TextRegion> Regions, bool HasOcrInputProof)> Start(string mode,
                CancellationToken token, Func<IReadOnlyList<TextRegion>, Task> callback)
                => (Task<(IReadOnlyList<TextRegion>, bool)>)recognizeProgressive.Invoke(progressOcr,
                    new object[] { bitmap, "en-comic", token,
                        new[] { new TextRegion(mode, new Rectangle(120, 10, 40, 30)) }, callback })!;

            var earlyProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var earlyTask = Start("valid", CancellationToken.None, regions =>
            {
                if (regions[0].Text.StartsWith("valid|", StringComparison.Ordinal)) earlyProgress.TrySetResult();
                return Task.CompletedTask;
            });
            await earlyProgress.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!earlyTask.IsCompleted, "Progressive OCR did not expose its recognized chunk before the final reply.");
            var earlyResult = await earlyTask;
            int workerPid = int.Parse(earlyResult.Regions[0].Text.Split('|')[1]);
            foreach (string mode in new[] { "ownership-valid", "ownership-wrong" })
            {
                OwnershipMask? progressiveMask = null;
                var result = await Start(mode, CancellationToken.None, regions => {
                    progressiveMask = regions[0].Ownership;
                    return Task.CompletedTask;
                });
                Require(result.Regions[0].Text == $"{mode}|{workerPid}",
                    "An optional ownership rejection must retain recognized text on the same worker.");
                Require(mode == "ownership-valid"
                    ? progressiveMask is { Bounds: { X: 8, Y: 8, Width: 104, Height: 44 } }
                        && result.Regions[0].MaskKind == "glyph"
                        && ReferenceEquals(progressiveMask, result.Regions[0].Ownership)
                    : progressiveMask is null && result.Regions[0].Ownership is null,
                    "Live progress must check established lettering bounds and retain a once-delivered mask through final publication.");
            }

            bool heldBack = false;
            var unsure = await Start("unsure", CancellationToken.None, regions => { heldBack |= regions[0].TitleUnreadable; return Task.CompletedTask; });
            Require(heldBack && unsure.Regions[0] is { TitleUnreadable: true, RecognitionScore: -.9, KeptReason: "unsure-reading" },
                "A reading that is held back must be so in its batch and in the final reply.");
            string limit = File.ReadLines(Path.Combine(root, "local-ocr/worker.py")).Single(line => line.StartsWith("UNSURE_READING = ", StringComparison.Ordinal));
            Require(double.Parse(limit.Split(' ')[^1], System.Globalization.CultureInfo.InvariantCulture) == TitleLettering.UnsureReading,
                "The reader and the app hold back at different limits.");

            // Neither a callback that fails nor an error of the worker costs more than its own request. The worker's error is
            // tried again, the last time by another process.
            foreach (var (mode, message) in new[] { ("callback-error", "expected callback failure"), ("error", "Local manga detector: expected worker failure") })
            {
                try
                {
                    await Start(mode, CancellationToken.None, _ => throw new InvalidOperationException("expected callback failure"))
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception($"OCR mode '{mode}' did not fail.");
                }
                catch (InvalidOperationException error) { Require(error.Message == message, $"OCR mode '{mode}' failed with another error: {error.Message}"); }
                string[] resumed = (await Start("next", CancellationToken.None, _ => Task.CompletedTask)).Regions[0].Text.Split('|');
                Require(resumed[0] == "next" && (int.Parse(resumed[1]) == workerPid) == (mode == "callback-error"),
                    $"OCR mode '{mode}' poisoned the next reply, or the wrong failure restarted the detector.");
                workerPid = int.Parse(resumed[1]);
            }

            foreach (string mode in new[] { "duplicate", "mismatch", "missing-progress", "bad-reused", "ambiguous", "overflow", "ownership-final-moved", "unsure-dropped" })
            {
                try
                {
                    await Start(mode, CancellationToken.None, _ => Task.CompletedTask);
                    throw new Exception($"Malformed progressive OCR mode '{mode}' was accepted.");
                }
                catch (InvalidOperationException) { }
                int replacedPid = int.Parse((await Start("next", CancellationToken.None, _ => Task.CompletedTask)).Regions[0].Text.Split('|')[1]);
                Require(replacedPid != workerPid, $"The worker that sent the malformed mode '{mode}' was asked again.");
                workerPid = replacedPid;
            }
        }
        string tessdata = Path.Combine(root, "models/tessdata"), python = Path.Combine(root, ".venv/Scripts/python.exe");
        string ShutdownWorker(string mode)
        {
            string path = Path.Combine(output, $"shutdown_{mode}_worker.py");
            File.Delete(path + ".pid");
            File.WriteAllText(path, $$$"""
import json, os, queue, sys, threading
mode = {{{JsonSerializer.Serialize(mode)}}}
with open(__file__ + '.pid', 'w') as pid: pid.write(str(os.getpid()))
lines, stop = queue.Queue(), threading.Event()
def read():
    for line in sys.stdin:
        request = json.loads(line)
        if request['op'] == 'read': lines.put(request); continue
        stop.set() # A cancel, or the unload that cancels everything before it.
        if request['op'] == 'unload': lines.put(request)
    lines.put(None)
threading.Thread(target=read, daemon=True).start()
def emit(ev, **body): print(json.dumps({'id':request['id'], 'ev':ev, **body}), flush=True)
ack = {'modelReleased': True, 'reservedBytesBefore': 1073741824, 'reservedBytesAfter': 402653184}
while (request := lines.get()) is not None:
    if request['op'] == 'read':
        emit('progress', detected=[{'x':10,'y':10,'width':100,'height':40,'vertical':False}])
        emit('progress', recognized=[{'index':0,'text':'shutdown-page'}])
        stop.wait()
        emit('canceled')
    elif mode == 'ok': emit('result', unloaded=ack)
    elif mode == 'other-id': request['id'] += 1; emit('result', unloaded=ack)
    elif mode == 'bool-ack': emit('result', unloaded=True)
    elif mode == 'error': emit('error', code='failed', message='expected unload failure')
    elif mode == 'taken-back': emit('progress', unloaded=ack); emit('error', code='failed', message='expected unload failure')
    elif mode == 'exit': sys.exit(0)
""");
            return path;
        }
        // Stop in the middle of a page: after the first recognized chunk the session shuts down, as a rule once the caller has canceled.
        async Task<(WorkerShutdown Shutdown, System.Diagnostics.Process Worker)> StopDuringPage(string mode, TimeSpan deadline, bool cancel = true)
        {
            string path = ShutdownWorker(mode);
            var stopping = new SpatialOcr(tessdata, python, path, path) { ShutdownDeadline = deadline };
            using var bitmap = new Bitmap(200, 100);
            using var cancellation = new CancellationTokenSource();
            var recognized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var page = stopping.RecognizeProgressiveAsync(bitmap, "en-comic", cancellation.Token, regions =>
            {
                if (regions[0].Text == "shutdown-page") recognized.TrySetResult();
                return Task.CompletedTask;
            });
            await recognized.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel)
            {
                cancellation.Cancel();
                try { await page; throw new Exception("The stopped page did not cancel its caller."); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
            var worker = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(path + ".pid")));
            _ = worker.Handle; // Keeps the exit code readable after the worker exits.
            var shutdown = stopping.DisposeAsync();
            try { await stopping.WarmAsync(CancellationToken.None); throw new Exception("A warm-up was written after shutdown began."); }
            catch (ObjectDisposedException) { }
            await shutdown;
            if (!cancel)
                try { await page.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A page went on after its reader was closed."); }
                catch (InvalidOperationException) { }
            return (stopping.Shutdown!, worker);
        }
        var (acknowledged, acknowledgedWorker) = await StopDuringPage("ok", TimeSpan.FromSeconds(10));
        Require(acknowledged is { Outcome: "unloaded", ModelReleased: true, ReservedBytesBefore: 1073741824,
            ReservedBytesAfter: 402653184, Failure: null } && acknowledged.Elapsed < TimeSpan.FromSeconds(10),
            $"The worker's acknowledgement after the abandoned page's final reply must stand: {acknowledged}.");
        Require(acknowledgedWorker.WaitForExit(5000) && acknowledgedWorker.ExitCode == 0,
            "An acknowledged worker must exit by itself once stdin closes.");
        var (running, runningWorker) = await StopDuringPage("ok", TimeSpan.FromSeconds(10), cancel: false);
        Require(running is { Outcome: "unloaded", ModelReleased: true, Failure: null } && running.Elapsed < TimeSpan.FromSeconds(10)
            && runningWorker.WaitForExit(5000), $"Closing during a page must end the page and still get the acknowledgement: {running}.");
        foreach (string mode in new[] { "other-id", "error", "taken-back" })
        {
            var (refused, _) = await StopDuringPage(mode, TimeSpan.FromSeconds(10));
            Require(refused is { Outcome: "failed", Failure: "malformed-ack" }, $"'{mode}' in place of the acknowledgement must fail the shutdown: {refused}.");
        }
        var (silent, silentWorker) = await StopDuringPage("silent", TimeSpan.FromSeconds(1));
        Require(silent is { Outcome: "failed", Failure: "timeout" } && silent.Elapsed < TimeSpan.FromSeconds(2)
            && silentWorker.WaitForExit(2000), $"A worker that never acknowledges must be killed at the deadline: {silent}.");
        var (boolean, _) = await StopDuringPage("bool-ack", TimeSpan.FromSeconds(10));
        Require(boolean is { Outcome: "failed", Failure: "malformed-ack" },
            $"An acknowledgement without release metadata must fail the shutdown: {boolean}.");
        var (exited, _) = await StopDuringPage("exit", TimeSpan.FromSeconds(10));
        Require(exited is { Outcome: "failed", Failure: "worker-exited" },
            $"A worker that exits instead of acknowledging must fail the shutdown: {exited}.");
        var idle = new SpatialOcr(tessdata, python, ShutdownWorker("ok"), ShutdownWorker("ok"));
        await idle.DisposeAsync();
        var idleShutdown = idle.Shutdown;
        await idle.DisposeAsync();
        Require(idleShutdown is { Outcome: "not-started" } && ReferenceEquals(idleShutdown, idle.Shutdown),
            "A never-started worker must report not-started once, however often it is shut down.");
        string goneWorker = ShutdownWorker("gone");
        var gone = new SpatialOcr(tessdata, python, goneWorker, goneWorker);
        gone.Channel.Pauses = [];   // no process after this one
        using (var bitmap = new Bitmap(200, 100))
        {
            var recognized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var page = gone.RecognizeProgressiveAsync(bitmap, "en-comic", CancellationToken.None, _ => { recognized.TrySetResult(); return Task.CompletedTask; });
            await recognized.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (var victim = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(goneWorker + ".pid")))) victim.Kill();
            try { await page.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A page outlived its worker."); }
            catch (InvalidOperationException error) { Require(error.Message.StartsWith("Local manga detector stopped.", StringComparison.Ordinal), error.Message); }
        }
        await gone.DisposeAsync();
        Require(gone.Shutdown is { Outcome: "failed", Failure: "worker-exited" }, $"A worker that is gone released nothing: {gone.Shutdown}.");
        string coverWorker = Path.Combine(output, "cover_worker.py");
        File.WriteAllText(coverWorker, """
import json, sys
count = 0
for line in sys.stdin:
    count += 1
    request = json.loads(line)
    rejected = {'x':10,'y':10,'width':100,'height':40,'vertical':False,'text':'transport-ok','needsPatch':True,
                'letteringBounds':[5,5,110,50],'inpaint':{'x':5,'y':5,'png':'!!'}}
    missing = {'x':120,'y':10,'width':40,'height':40,'vertical':False,'text':'missing','needsPatch':True,
               'letteringBounds':[115,5,50,50],'patchMissing':'weights-missing'}
    paper = {'x':120,'y':60,'width':40,'height':30,'vertical':False,'text':'paper','needsPatch':False,
             'letteringBounds':[115,55,50,40]}
    if count == 1: regions = [rejected, missing, paper]
    elif count == 2: regions = [dict(paper, text=f'alive|{count}')]
    else: regions = [{key: value for key, value in missing.items() if key != 'patchMissing'}]
    print(json.dumps({'id':request['id'], 'ev':'result', 'regions': regions}), flush=True)
""");
        using (var coverOcr = new SpatialOcr(tessdata, python, coverWorker, coverWorker))
        using (var bitmap = new Bitmap(200, 100))
        {
            var covered = await coverOcr.RecognizeAsync(bitmap, "en-comic", CancellationToken.None);
            Require(covered.Count == 3 && covered[0].Text == "transport-ok"
                && covered[0].Cover.Parts.Count == 1
                && covered[0].Cover.Parts[0] is { Core: { X: 0, Y: 0, Width: 100, Height: 40 }, Lettering: { X: -5, Y: -5, Width: 110, Height: 50 },
                    Patch: PatchState.Missing { Reason: PatchFailure.Rejected } }
                && covered[1].Cover.Equals(RegionCover.Single(new CoverPart(new Rectangle(0, 0, 40, 40), new Rectangle(-5, -5, 50, 50),
                    new PatchState.Missing(PatchFailure.WeightsMissing))))
                && covered[2].Cover.Equals(RegionCover.Single(new CoverPart(new Rectangle(0, 0, 40, 30), new Rectangle(-5, -5, 50, 40),
                    new PatchState.NotNeeded()))),
                "A rejected patch must become that region's missing art and keep the page's OCR; reported outcomes stay typed.");
            Require((await coverOcr.RecognizeAsync(bitmap, "en-comic", CancellationToken.None))[0].Text == "alive|2",
                "A rejected patch must not stop the OCR worker.");
            try
            {
                await coverOcr.RecognizeAsync(bitmap, "en-comic", CancellationToken.None);
                throw new Exception("A needed patch without an outcome was accepted.");
            }
            catch (InvalidOperationException) { }
        }
        var statuses = new List<string>();
        var overlay = new SubtitleOverlay(); // No handle, Show, capture, or desktop mutation.
        using var translator = new LocalTranslator(Path.Combine(root, ".venv/Scripts/python.exe"), worker, output);
        using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"),
            Path.Combine(root, ".venv/Scripts/python.exe"), worker, worker);
        var session = new LiveTranslationSession(translator, overlay, statuses.Add, ocr);

        async Task<LiveTranslationSession.TranslatedFrame?> Process(bool readable)
        {
            var bitmap = new Bitmap(800, 200);
            using (var graphics = Graphics.FromImage(bitmap))
            using (var font = new Font("Arial", 32, GraphicsUnit.Pixel))
            {
                graphics.Clear(Color.White);
                if (readable) graphics.DrawString("Hello world.", font, Brushes.Black, 40, 40);
            }
            return await session.RunPassAsync(new(bitmap, new Rectangle(0, 0, 800, 200), 0, "en-comic", "th", HideOriginals: true,
                    Overwrite: true, Provisional: false, Task.CompletedTask, 0, Array.Empty<byte>(), 0, new ScrollAlignment.ChromeEvidence()),
                SubtitleStyle.Overwrite, 6, CaptionStyles.ResolveInstalled(new CaptionStyleOptions()), (_, _) => { }, _ => { }, _ => true, null,
                CancellationToken.None);
        }

        var mixed = await Process(true) ?? throw new Exception("A readable neighbor must still translate.");
        var (regions, captions, heldFrame) = (mixed.Regions, mixed.Translations, mixed.Frame);
        Require(regions.Count == 2 && regions[1].Text == "", "Detected unreadable region was discarded.");
        Require(regions[1].Bounds == new Rectangle(400, 25, 250, 75), "Unreadable source mask lost its detected bounds.");
        Require(captions.Count == 2 && captions[0] == "translated text" && string.IsNullOrWhiteSpace(captions[1]),
            "Unreadable crop must stay uncovered beside its translated neighbor.");
        Require(mixed.UnreadableCount == 1, "Status must retain the unreadable count.");
        Require(heldFrame is not null, "A successful mixed frame must retain its captured page.");
        if (visual)
        {
            var renderOverlay = new SubtitleOverlay();
            try
            {
                void AssertReadyOnly(string phase)
                {
                    var visuals = ((Canvas)renderOverlay.Content).Children.OfType<Border>().ToArray();
                    Require(visuals.Count(border => border.Child is null) == 1
                        && visuals.Count(border => border.Child is TextBlock) == 1
                        && visuals.All(border => Equals(border.Tag, 0)),
                        $"{phase} must render only the translated region, without an unreadable mask or placeholder.");
                }

                renderOverlay.Render(new Rectangle(0, 0, 800, 200), regions, captions,
                    SubtitleStyle.Overwrite, 6, heldFrame, japaneseToThai: true);
                AssertReadyOnly("The completed frame");
                renderOverlay.Hide();
                renderOverlay.Render(new Rectangle(0, 0, 800, 200), regions, captions,
                    SubtitleStyle.Overwrite, 6, heldFrame, japaneseToThai: true);
                AssertReadyOnly("The restored frame");

                var readableRegions = regions.Select((region, index) => index == 1
                    ? region with { Text = "readable text" } : region).ToArray();
                try
                {
                    renderOverlay.Render(new Rectangle(0, 0, 800, 200), readableRegions, captions,
                        SubtitleStyle.Overwrite, 6, heldFrame, japaneseToThai: true);
                    throw new Exception("A missing readable translation did not fail.");
                }
                catch (InvalidOperationException error) when (error.Message.Contains("empty translation", StringComparison.Ordinal)) { }
                AssertReadyOnly("A rejected empty model reply");
            }
            finally
            {
                renderOverlay.Clear();
                renderOverlay.Close();
            }
        }
        Require(await Process(false) is null, "An entirely unreadable page must not publish a translated frame.");
        Require(statuses.Any(text => text.Contains("could not be read") && text.Contains("try zooming in")),
            "Unreadable frame must explain why the changed view was cleared.");
        Console.WriteLine("PASS: mapped BGRA transport and progressive OCR keep every reply with its request, survive callback failures on the same worker, replace a worker that fails twice or sends malformed progress, release mappings, retain unreadable source bounds, keep rejected patches region-local, and record acknowledged or failed worker shutdowns. "
            + (visual ? "The test-owned desktop overlay rendered ready captions only; no GPU used."
                : "No desktop or GPU used."));
    }

    private static void CheckChromeTransport()
    {
        var encode = typeof(SpatialOcr).GetMethod("EncodeComicRequest", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var ocr = new SpatialOcr();
        using var bitmap = new Bitmap(200, 100);
        JsonDocument Request(Rectangle[]? scope)
        {
            var (body, frame) = ((JsonObject, MemoryMappedFile))encode.Invoke(ocr, new object?[] { bitmap, "ja", Array.Empty<TextRegion>(),
                false, false, false, false, false, false, null, false, scope, (10, 90), null })!;
            using (frame) return JsonDocument.Parse(body.ToJsonString());
        }
        using var unknown = Request(null);
        Require(unknown.RootElement.GetProperty("chromeBands").EnumerateArray().Select(value => value.GetInt32())
                .SequenceEqual(new[] { 10, 90 }), "Unknown scope must carry fixed-band evidence to the worker.");
        using var known = Request(new[] { new Rectangle(10, 20, 100, 60) });
        Require(known.RootElement.TryGetProperty("readingScope", out _) && !known.RootElement.TryGetProperty("chromeBands", out _),
            "Known reading scope must take precedence over fixed-band evidence.");
    }

    private static async Task CheckLatinRecognition(string root, string output)
    {
        string worker = Path.Combine(output, "latin_worker.py"), requests = worker + ".requests";
        File.Delete(requests);
        File.WriteAllText(worker, $$"""
import json, sys
requests = {{JsonSerializer.Serialize(requests)}}
texts = ['Kineingotame_Nokichoneが', 'Bobが来た', '行く']
def say(ev, **body): print(json.dumps({'id':request['id'], 'ev':ev, **body}), flush=True)
for line in sys.stdin:
    request = json.loads(line)
    with open(requests, 'a', encoding='utf-8') as log: log.write(json.dumps(request) + '\n')
    rows = [dict(x=10+i*80, y=10, width=50, height=30, vertical=False, text=text,
                 textCompleteness='Complete', membershipEvidence='IndependentDetection', membershipConfidence='Confirmed',
                 needsPatch=True, letteringBounds=[8+i*80,8,54,34], patchMissing='disabled') for i,text in enumerate(texts)]
    if request.get('inpaintOnly'):
        rows = [dict(row, patchMissing='not-produced') for row in rows if any(row['text'] == known['text'] for known in request['known'])]
    elif request.get('progress'):
        say('progress', detected=[{key:value for key,value in row.items() if key not in ('text','patchMissing')} for row in rows])
        say('progress', recognized=[dict(index=i,text=text) for i,text in enumerate(texts)])
    say('result', regions=rows, reused=0)
""");
        using var bitmap = new Bitmap(360, 240, PixelFormat.Format32bppArgb);
        using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"), Path.Combine(root, ".venv/Scripts/python.exe"),
            worker, worker, new ReadingSessionOptions(true, true));
        IReadOnlyList<TextRegion>? progress = null;
        var result = await ocr.RecognizeTextFrameAsync(bitmap, "ja-comic", CancellationToken.None, Array.Empty<TextRegion>(),
            regions => { progress = regions; return Task.CompletedTask; });
        Require(progress is not null && progress.Select(region => region.LatinDisposition)
                .SequenceEqual(new string?[] { "latin-kept", "latin-mixed", null })
            && result.Regions.Select(region => region.LatinDisposition).SequenceEqual(progress.Select(region => region.LatinDisposition)),
            "Live/replay recognition must classify both progressive and final results before translation.");
        var kept = new[] { result.Regions[0] };
        int before = File.ReadAllLines(requests).Length;
        Require(ReferenceEquals(kept, await ocr.InpaintFrameAsync(bitmap, kept, CancellationToken.None))
            && File.ReadAllLines(requests).Length == before, "A kept region never requests or loads cleaning work.");
        var painted = await ocr.InpaintFrameAsync(bitmap, result.Regions, CancellationToken.None);
        using var requested = JsonDocument.Parse(File.ReadAllLines(requests)[^1]);
        Require(requested.RootElement.GetProperty("known").EnumerateArray().Select(region => region.GetProperty("text").GetString())
                .SequenceEqual(new[] { "Bobが来た", "行く" })
            && painted[0] == result.Regions[0], "Cleaning requests only Japanese/mixed regions and preserves the kept owner.");
        var english = await ocr.RecognizeTextFrameAsync(bitmap, "en-comic", CancellationToken.None, Array.Empty<TextRegion>());
        Require(english.Regions.All(region => region.Disposition == SourceTextDisposition.None),
            "The shared recognition boundary leaves non-Japanese processing unchanged.");
        Console.WriteLine("PASS: literal Latin recognition progress/final, unchanged non-Japanese processing, and zero kept-region cleaning requests.");
    }

    private static async Task CheckDeferredInpainting(string root, string output)
    {
        string worker = Path.Combine(output, "deferred_inpaint_worker.py");
        string modeFile = worker + ".mode", marker = worker + ".started", requests = worker + ".requests";
        File.Delete(marker); File.Delete(requests);
        File.WriteAllText(modeFile, "deliver");
        using var bitmap = new Bitmap(200, 100, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        File.WriteAllText(worker, $$"""
import json, mmap, os, queue, sys, threading, time
mode_file = {{JsonSerializer.Serialize(modeFile)}}
marker = {{JsonSerializer.Serialize(marker)}}
requests = {{JsonSerializer.Serialize(requests)}}
png = {{JsonSerializer.Serialize(Convert.ToBase64String(png.ToArray()))}}
lines, stops = queue.Queue(), {}
def read():
    for line in sys.stdin:
        request = json.loads(line)
        if request['op'] == 'read':
            stops[request['id']] = threading.Event()
            lines.put(request)
        for number in request.get('ids', []): stops[number].set()
    lines.put(None)
threading.Thread(target=read, daemon=True).start()
def say(ev, **body): print(json.dumps({'id':request['id'], 'ev':ev, **body}), flush=True)
while (request := lines.get()) is not None:
    stop = stops[request['id']]
    if stop.is_set():
        say('canceled')
        continue
    frame = request['mapping']
    with open(requests, 'a', encoding='utf-8') as log:
        log.write(json.dumps(request) + '\n')
    if request.get('warm'):
        say('result', regions=[])
        continue
    if not request.get('inpaintOnly'):
        assert not request.get('inpaint'), 'Text recognition started inpainting before translation'
        say('result', regions=[{'x':10, 'y':10, 'width':30, 'height':20, 'vertical':False,
            'text':f'text|{os.getpid()}', 'needsPatch':True, 'letteringBounds':[8,8,34,24],
            'patchMissing':'disabled'}])
        continue
    assert request.get('inpaint') is True
    assert [(r['x'], r['y'], r['width'], r['height']) for r in request['known']] == [(10,10,30,20), (75,10,20,20)]
    mode = open(mode_file, encoding='utf-8').read()
    with mmap.mmap(-1, frame['length'], tagname=frame['name'], access=mmap.ACCESS_READ) as shared:
        assert shared[0] == 255
        if mode in ('stop', 'slow-stop', 'hang'):
            with open(marker + '.tmp', 'w', encoding='utf-8') as log:
                json.dump({'pid':os.getpid(), 'mapping':frame['name']}, log)
            os.replace(marker + '.tmp', marker)
            if mode == 'hang': time.sleep(60)
            else:
                assert stop.wait(60), 'No stop reached the inpainting worker'
                if mode == 'slow-stop': time.sleep(2.5)
                say('canceled')
                continue
        regions = []
        for index, region in enumerate(request['known']):
            value = dict({key:value for key,value in region.items() if value is not None}, vertical=False, needsPatch=True,
                letteringBounds=([8,8,34,24] if index == 0 else [73,7,24,26]))
            if index == 0: value['inpaint'] = {'x':0, 'y':0, 'png':png}
            else: value['patchMissing'] = 'not-produced'
            if mode == 'malformed' and index == 1: value['x'] += 1; value['width'] -= 1
            regions.append(value)
        if mode in ('wider', 'shifted', 'oversized'):
            for value in regions:
                value.pop('patchMissing', None); value['inpaint'] = {'x':0, 'y':0, 'png':png}
            regions[0]['letteringBounds'] = {'wider':[6,6,38,28], 'shifted':[9,8,34,24], 'oversized':[0,0,200,100]}[mode]
        say('result', regions=regions)
""");
        string tessdata = Path.Combine(root, "models/tessdata"), python = Path.Combine(root, ".venv/Scripts/python.exe");
        var owner = new TextRegion("merged text", new Rectangle(10, 10, 85, 20), "passage", 1, 2,
            SourceCompleteness.Complete, SourceCompleteness.Complete,
            PassageMembershipEvidence.SourceAnnotation, PassageMembershipConfidence.Confirmed,
            "source-owner", new Rectangle(8, 7, 89, 26))
        {
            VerifiedPassageContext = "verified sibling and current block",
            Cover = new RegionCover(new[] {
                new CoverPart(new Rectangle(0, 0, 30, 20), new Rectangle(-2, -2, 34, 24), new PatchState.Missing(PatchFailure.Disabled)),
                new CoverPart(new Rectangle(65, 0, 20, 20), new Rectangle(63, -3, 24, 26), new PatchState.Pending())
            })
        };
        var regions = new[] { owner, new TextRegion("untouched", new Rectangle(130, 10, 30, 20)) };
        using var ocr = new SpatialOcr(tessdata, python, worker, worker, new ReadingSessionOptions(true, true))
        { InpaintDeadline = TimeSpan.FromSeconds(1) };
        var stages = new List<(string Stage, JsonElement Data)>();
        Action<string, object?> firstPage = (stage, data) => { lock (stages) stages.Add((stage, JsonSerializer.SerializeToElement(data))); };
        EventLog.BeginPass(0, firstPage);
        async Task<int> TextWorker()
        {
            var text = await ocr.RecognizeTextFrameAsync(bitmap, "en-comic", CancellationToken.None,
                Array.Empty<TextRegion>());
            Require(text.HasOcrInputProof && text.Regions[0].Cover.Parts[0].Patch is PatchState.Missing { Reason: PatchFailure.Disabled },
                "Text-only Best recognition must retain typed Fast-cover evidence without requesting inpainting.");
            return int.Parse(text.Regions[0].Text.Split('|')[1]);
        }
        void SameOwner(IReadOnlyList<TextRegion> result)
            => Require(result.Count == regions.Length && (result[0] with { Cover = owner.Cover }) == owner
                && result[0].ContentRevision == owner.ContentRevision && result[1] == regions[1],
                "Inpainting must preserve owner membership, source association, context, revision, and unrelated regions.");
        await ocr.WarmAsync(CancellationToken.None);
        using (var warm = JsonDocument.Parse(File.ReadAllLines(requests)[0]))
            Require(warm.RootElement.GetProperty("warm").GetBoolean()
                && warm.RootElement.GetProperty("inpaint").GetBoolean()
                && !warm.RootElement.TryGetProperty("ownership", out _),
                "Best warm-up must request its inpainter before any patch deadline starts.");
        int firstPid = await TextWorker();
        using (var textRequest = JsonDocument.Parse(File.ReadAllLines(requests)[^1]))
            Require(textRequest.RootElement.GetProperty("ownership").GetBoolean(),
                "AutoStyling must request ownership with text recognition.");
        var delivered = await ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        lock (stages)
        {
            var paintStages = stages.Where(item => item.Data.GetProperty("kind").GetString() == "inpaint").ToArray();
            Require(paintStages.Select(item => item.Stage).SequenceEqual(new[] { "enqueued", "dispatched", "inpaint-start", "final", "inpaint-end" })
                && paintStages.Select(item => item.Data.GetProperty("requestId").GetInt64()).Distinct().Count() == 1
                && paintStages.Select(item => item.Data.GetProperty("elapsedMs").GetDouble()).SequenceEqual(
                    paintStages.Select(item => item.Data.GetProperty("elapsedMs").GetDouble()).OrderBy(value => value)),
                "Inpainting stage events must carry one request identity and monotonic elapsed timestamps.");
        }
        using (var paintRequest = JsonDocument.Parse(File.ReadAllLines(requests)[^1]))
            Require(!paintRequest.RootElement.TryGetProperty("ownership", out _),
                "The separate inpainting request must not regenerate styling ownership.");
        using (var cleaningOnly = new SpatialOcr(tessdata, python, worker, worker, new ReadingSessionOptions(true, false)))
        {
            await cleaningOnly.RecognizeTextFrameAsync(bitmap, "en-comic", CancellationToken.None, Array.Empty<TextRegion>());
            using var cleaningRequest = JsonDocument.Parse(File.ReadAllLines(requests)[^1]);
            Require(!cleaningRequest.RootElement.TryGetProperty("ownership", out _),
                "Inpainting without AutoStyling must not request ownership before unit 9.");
        }
        SameOwner(delivered);
        Require(delivered[0].Cover.Parts.Count == 2
            && (delivered[0].Cover.Parts[0] with { Patch = owner.Cover.Parts[0].Patch }) == owner.Cover.Parts[0]
            && (delivered[0].Cover.Parts[1] with { Patch = owner.Cover.Parts[1].Patch }) == owner.Cover.Parts[1]
            && delivered[0].Cover.Parts[0].Patch is PatchState.Delivered
            && delivered[0].Cover.Parts[1].Patch is PatchState.Missing { Reason: PatchFailure.NotProduced },
            "Merged regions must request each original core, retain each lettering extent, and attach typed patch results: "
                + string.Join("; ", delivered[0].Cover.Parts.Select(part => part.Patch)));
        File.WriteAllText(modeFile, "shifted");
        var shifted = await ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        SameOwner(shifted);
        Require(shifted[0].Cover.Parts[0] is { Patch: PatchState.Missing { Reason: PatchFailure.InferenceFailed } } lost
                && (lost with { Patch = owner.Cover.Parts[0].Patch }) == owner.Cover.Parts[0]
                && shifted[0].Cover.Parts[1] is { Patch: PatchState.Delivered } kept
                && (kept with { Patch = owner.Cover.Parts[1].Patch }) == owner.Cover.Parts[1]
                && await TextWorker() == firstPid,
            "A returned lettering that does not hold the requested one must fail only its item, keep its siblings and the detector: "
                + string.Join("; ", shifted[0].Cover.Parts.Select(part => part.Patch)));
        File.WriteAllText(modeFile, "wider");
        var wider = await ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        SameOwner(wider);
        Require(wider[0].Cover.Parts[0] is { Patch: PatchState.Delivered } grown
                && (grown with { Patch = owner.Cover.Parts[0].Patch }) == (owner.Cover.Parts[0] with { Lettering = new Rectangle(-4, -4, 38, 28) })
                && wider[0].Cover.Parts[1] is { Patch: PatchState.Delivered } sibling
                && (sibling with { Patch = owner.Cover.Parts[1].Patch }) == owner.Cover.Parts[1]
                && await TextWorker() == firstPid,
            "A returned lettering that holds the requested one must deliver the patch with the returned lettering and keep its siblings: "
                + string.Join("; ", wider[0].Cover.Parts.Select(part => $"{part.Patch} {part.Lettering}")));
        File.WriteAllText(modeFile, "oversized");
        var oversized = await ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        SameOwner(oversized);
        Require(oversized[0].Cover.Parts[0] is { Patch: PatchState.Missing { Reason: PatchFailure.InferenceFailed } } refused
                && (refused with { Patch = owner.Cover.Parts[0].Patch }) == owner.Cover.Parts[0]
                && oversized[0].Cover.Parts[1] is { Patch: PatchState.Delivered } neighbour
                && (neighbour with { Patch = owner.Cover.Parts[1].Patch }) == owner.Cover.Parts[1]
                && await TextWorker() == firstPid,
            "A returned lettering beyond the worker's own margin must fail only its item, keep its siblings and the detector: "
                + string.Join("; ", oversized[0].Cover.Parts.Select(part => $"{part.Patch} {part.Lettering}")));
        File.WriteAllText(modeFile, "stop");
        using (var process = Process.GetProcessById(firstPid))
        {
            _ = process.Handle;
            var pending = ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
            await Until(() => File.Exists(marker));
            using var started = JsonDocument.Parse(File.ReadAllText(marker));
            string mapping = started.RootElement.GetProperty("mapping").GetString()!;
            Require(started.RootElement.GetProperty("pid").GetInt32() == firstPid && MappingExists(mapping),
                "The timeout probe must reach the warm worker while it owns the mapped capture.");
            var timedOut = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            SameOwner(timedOut);
            Require(timedOut[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.DeadlineExceeded })
                && !process.HasExited, "An honored patch deadline must retain the warm worker.");
            await Until(() => !MappingExists(mapping));
        }
        int nextPid = await TextWorker();
        Require(nextPid == firstPid, "OCR after an honored patch deadline must retain its worker PID and receive its own reply.");
        File.Delete(marker);
        using (var process = Process.GetProcessById(nextPid))
        using (var cancellation = new CancellationTokenSource())
        {
            _ = process.Handle;
            var pending = ocr.InpaintFrameAsync(bitmap, regions, cancellation.Token);
            await Until(() => File.Exists(marker));
            using var started = JsonDocument.Parse(File.ReadAllText(marker));
            string mapping = started.RootElement.GetProperty("mapping").GetString()!;
            cancellation.Cancel();
            try { await pending; throw new Exception("Canceled inpainting returned a result."); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Require(!process.HasExited, "Navigation cancellation must preserve the worker that honors stop.");
            Require(await TextWorker() == firstPid && !MappingExists(mapping),
                "The worker must be done with the canceled capture before it answers the next OCR request.");
        }
        Require(await TextWorker() == firstPid, "OCR after navigation must use the same warm worker PID.");
        File.WriteAllText(modeFile, "slow-stop");
        File.Delete(marker);
        using (var process = Process.GetProcessById(firstPid))
        using (var cancellation = new CancellationTokenSource())
        {
            _ = process.Handle;
            var pending = ocr.InpaintFrameAsync(bitmap, regions, cancellation.Token);
            await Until(() => File.Exists(marker));
            using var started = JsonDocument.Parse(File.ReadAllText(marker));
            string mapping = started.RootElement.GetProperty("mapping").GetString()!;
            cancellation.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); throw new Exception("Canceled inpainting returned a result."); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Require(!process.HasExited && MappingExists(mapping),
                "Navigation must return before a slow patch stops, retaining its warm worker and owned mapping.");
            long canceledRequest;
            lock (stages) canceledRequest = stages.Last(item => item.Stage == "inpaint-start").Data.GetProperty("requestId").GetInt64();
            var nextStages = new List<(string Stage, JsonElement Data)>();
            EventLog.BeginPass(0, (stage, data) => { lock (nextStages) nextStages.Add((stage, JsonSerializer.SerializeToElement(data))); });
            using (var nextPage = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            {
                try { await ocr.InpaintFrameAsync(bitmap, regions, nextPage.Token); throw new Exception("Inpainting canceled while it waited returned a result."); }
                catch (OperationCanceledException) when (nextPage.IsCancellationRequested) { }
            }
            Require(await TextWorker().WaitAsync(TimeSpan.FromSeconds(5)) == firstPid && !MappingExists(mapping),
                "A worker that is slow to stop must keep its PID across navigation and serve the next page.");
            lock (stages) lock (nextStages)
                Require(stages.All(item => item.Stage != "inpaint-end" || item.Data.GetProperty("requestId").GetInt64() != canceledRequest)
                    && nextStages.Count > 0 && nextStages.All(item => item.Data.GetProperty("requestId").GetInt64() != canceledRequest),
                    "The end of an abandoned request must not be reported as a finished patch, least of all against the next page.");
            EventLog.BeginPass(0, firstPage);
        }
        File.WriteAllText(modeFile, "hang");
        File.Delete(marker);
        ocr.Channel.CancelLimit = TimeSpan.FromSeconds(1);
        using (var process = Process.GetProcessById(firstPid))
        {
            _ = process.Handle;
            var pending = ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
            await Until(() => File.Exists(marker));
            using var started = JsonDocument.Parse(File.ReadAllText(marker));
            string mapping = started.RootElement.GetProperty("mapping").GetString()!;
            var timedOut = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            SameOwner(timedOut);
            Require(timedOut[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.DeadlineExceeded })
                && !process.HasExited && MappingExists(mapping), "A patch deadline must not wait for a worker that ignores its stop.");
            await Until(() => process.HasExited && !MappingExists(mapping)); // The channel's own limit ends that worker.
        }
        int replacedPid = await TextWorker();
        Require(replacedPid != firstPid, "OCR after an ignored stop must replace the hung worker.");
        File.WriteAllText(modeFile, "malformed");
        var rejected = await ocr.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        SameOwner(rejected);
        Require(rejected[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.InferenceFailed }),
            "A patch reply that changes an original core must fall back without attaching partially validated art.");
        Require(await TextWorker() != replacedPid, "A worker that changed an original core must be replaced.");
        int requestsBeforeLongText = File.ReadAllLines(requests).Length;
        var longOwner = owner with { Text = new string('x', 4097) };
        var longResult = await ocr.InpaintFrameAsync(bitmap, new[] { longOwner }, CancellationToken.None);
        Require((longResult[0] with { Cover = longOwner.Cover }) == longOwner
            && longResult[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.InferenceFailed })
            && File.ReadAllLines(requests).Length == requestsBeforeLongText,
            "Merged OCR text beyond the per-request limit must retain its translation and use fallback covers without sending invalid IPC.");
        int requestsBeforeFast = File.ReadAllLines(requests).Length;
        using var fast = new SpatialOcr(tessdata, python, worker, worker, ReadingSessionOptions.Fast);
        Require(ReferenceEquals(await fast.InpaintFrameAsync(bitmap, regions, CancellationToken.None), regions)
            && File.ReadAllLines(requests).Length == requestsBeforeFast,
            "Fast mode must not start a worker or issue an optional inpaint request.");
        await fast.WarmAsync(CancellationToken.None);
        using (var warm = JsonDocument.Parse(File.ReadAllLines(requests)[^1]))
            Require(warm.RootElement.GetProperty("warm").GetBoolean()
                && !warm.RootElement.TryGetProperty("inpaint", out _),
                "Fast warm-up must never request an inpainter.");
        long[] ids = File.ReadAllLines(requests).Select(line => JsonNode.Parse(line)!["id"]!.GetValue<long>()).ToArray();
        Require(ids[0] > 0 && ids.Zip(ids.Skip(1)).All(pair => pair.First < pair.Second), "Request ids must rise and never repeat, whichever reader asks.");
        await CheckOptionalInpaintingFailures(bitmap, regions, tessdata, worker, output);
        Console.WriteLine("PASS: Best warm-up requests inpainting; honored deadline/navigation preserve the worker PID; a deadline never waits for the worker; ignored stop replaces it; mappings go with their requests; optional startup/disposal and malformed patches fall back; Fast never requests inpainting.");
    }

    private static async Task CheckOptionalInpaintingFailures(Bitmap bitmap, IReadOnlyList<TextRegion> regions,
        string tessdata, string worker, string output)
    {
        string invalidPython = Path.Combine(output, "invalid-python.exe");
        File.WriteAllText(invalidPython, "This is not a Windows executable.");
        using var failedStart = new SpatialOcr(tessdata, invalidPython, worker, worker, new ReadingSessionOptions(true, true));
        var startupFallback = await failedStart.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        Require(startupFallback[0].Text == "merged text" && startupFallback[1].Text == "untouched"
            && startupFallback[0].Cover.Parts.Count == 2
            && startupFallback[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.InferenceFailed }),
            "A Win32 process-start failure must retain both translated regions and mark both optional patches failed.");
        failedStart.Dispose();
        var disposedFallback = await failedStart.InpaintFrameAsync(bitmap, regions, CancellationToken.None);
        Require(disposedFallback[0].Text == "merged text" && disposedFallback[1].Text == "untouched"
            && disposedFallback[0].Cover.Parts.Count == 2
            && disposedFallback[0].Cover.Parts.All(part => part.Patch is PatchState.Missing { Reason: PatchFailure.InferenceFailed }),
            "A disposed OCR worker must retain translated text and optional-cover fallbacks.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool MappingExists(string name)
    {
        try { using var mapping = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Expected worker state was not reached.");
            await Task.Delay(20);
        }
    }
}
