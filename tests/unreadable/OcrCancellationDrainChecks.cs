using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Translumo.Local;

internal static class OcrCancellationDrainChecks
{
    internal static async Task Run(string root, string output)
    {
        string worker = Path.Combine(output, "canceled_reply_worker.py");
        string modeFile = worker + ".mode", marker = worker + ".started";
        string release = worker + ".release", requests = worker + ".requests";
        File.WriteAllText(modeFile, "plain");
        File.WriteAllText(requests, "");
        File.Delete(marker); File.Delete(release);
        File.WriteAllText(worker, $$"""
import json, mmap, os, sys, time
mode_file = {{JsonSerializer.Serialize(modeFile)}}
marker = {{JsonSerializer.Serialize(marker)}}
release = {{JsonSerializer.Serialize(release)}}
requests = {{JsonSerializer.Serialize(requests)}}
for line in sys.stdin:
    request = json.loads(line)
    with open(requests, 'a', encoding='utf-8') as log:
        log.write(line)
    frame = request['mapping']
    mode = open(mode_file, encoding='utf-8').read()
    with mmap.mmap(-1, frame['length'], tagname=frame['name'], access=mmap.ACCESS_READ) as shared:
        assert shared[0] == 255
        if mode != 'plain':
            with open(marker + '.tmp', 'w', encoding='utf-8') as log:
                json.dump({'pid':os.getpid(), 'mapping':frame['name']}, log)
            os.replace(marker + '.tmp', marker)
            deadline = time.monotonic() + 10
            while not os.path.exists(release):
                if time.monotonic() >= deadline: raise RuntimeError('No release reached the reply probe')
                time.sleep(.005)
    reply = {'regions': 'malformed'} if mode == 'invalid-race' else {'regions': [
        {'x':10, 'y':10, 'width':30, 'height':20, 'vertical':False, 'text':f'text|{os.getpid()}'}]}
    print(json.dumps(reply), flush=True)
""");
        using var bitmap = new Bitmap(200, 100, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"),
            Path.Combine(root, ".venv/Scripts/python.exe"), worker, worker);
        async Task<int> TextWorker()
        {
            var result = await ocr.RecognizeTextFrameAsync(bitmap, "en-comic", CancellationToken.None,
                Array.Empty<TextRegion>());
            return int.Parse(result.Regions[0].Text.Split('|')[1]);
        }
        int firstPid = await TextWorker();
        using var originalWorker = Process.GetProcessById(firstPid);
        _ = originalWorker.Handle;
        var pendingReply = typeof(SpatialOcr).GetField("pendingDetectorReply", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (bool malformed in new[] { false, true })
        {
            File.Delete(marker); File.Delete(release);
            File.WriteAllText(modeFile, malformed ? "invalid-race" : "valid-race");
            using var cancellation = new CancellationTokenSource();
            var pending = ocr.RecognizeTextFrameAsync(bitmap, "en-comic", cancellation.Token, Array.Empty<TextRegion>());
            var wait = Stopwatch.StartNew();
            while (!File.Exists(marker))
            {
                Require(wait.Elapsed < TimeSpan.FromSeconds(5), "The canceled-reply probe did not reach its worker.");
                await Task.Delay(5);
            }
            using var started = JsonDocument.Parse(File.ReadAllText(marker));
            string mapping = started.RootElement.GetProperty("mapping").GetString()!;
            Require(started.RootElement.GetProperty("pid").GetInt32() == firstPid && MappingExists(mapping),
                "The race must start on the warm worker with its capture mapping retained.");
            var reader = (Task?)pendingReply.GetValue(ocr)
                ?? throw new InvalidOperationException("The probe has no pending worker reader.");
            // WaitAsync captures this dispatcher. Cancel it first, then finish the independent reader
            // while this continuation holds the dispatcher; the canceled await cannot resume yet.
            cancellation.Cancel();
            File.WriteAllText(release, "go");
            try { Require(reader.Wait(TimeSpan.FromSeconds(5)), "The old reply did not finish while the dispatcher was held."); }
            catch (AggregateException) when (malformed && reader.IsFaulted) { }
            Require(malformed ? reader.IsFaulted : reader.IsCompletedSuccessfully,
                "The reader must finish with the selected valid or malformed old reply before cancellation resumes.");
            try { await pending; throw new InvalidOperationException("Canceled recognition published its old result."); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Require(!originalWorker.HasExited && !MappingExists(mapping),
                "Caller cancellation must keep the worker warm and let its finished reader release the mapping.");
            File.WriteAllText(modeFile, "plain");
            if (malformed)
            {
                int before = File.ReadAllLines(requests).Length;
                try { await TextWorker(); throw new InvalidOperationException("Canceled malformed OCR reply was discarded."); }
                catch (InvalidOperationException error) when (error.Message.Contains("invalid final metadata", StringComparison.Ordinal)) { }
                Require(File.ReadAllLines(requests).Length == before && originalWorker.HasExited,
                    "The next request must surface the old protocol fault before dispatch and retire the malformed worker.");
                Require(await TextWorker() != firstPid, "OCR must recover with a new worker after a malformed reply.");
            }
            else Require(await TextWorker() == firstPid,
                "A valid completed reply must drain without killing or reloading the warm worker.");
        }
        Console.WriteLine("PASS: canceled completed OCR replies preserve validation faults, release mappings, and retain the warm worker for valid drains.");
    }

    private static bool MappingExists(string name)
    {
        try { using var mapping = MemoryMappedFile.OpenExisting(name); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
