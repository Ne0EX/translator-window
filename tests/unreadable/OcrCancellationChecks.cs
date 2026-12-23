using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuki.Local;
using Windows.Globalization;
using Windows.Media.Ocr;

/// <summary>Several requests to the reader at once, and callers that leave early. The scripted worker keeps the rules of
/// local-ocr/worker.py: one request at a time, a cancel ends a waiting one at once and a running one when it looks.</summary>
internal static class OcrCancellationChecks
{
    // A request is named by its known text. A "held" one runs until <name>.go is there; "left" and "right" are answered together, line by line.
    private const string Script = """
import json, mmap, os, pathlib, queue, sys, threading, time
folder = pathlib.Path(__file__).parent
arrived, waiting, stops, pair, out = queue.Queue(), {}, {}, [], threading.Lock()
def note(name, kind, text=''):
    part = folder / f'{name}.{kind}.tmp'
    part.write_text(text, encoding='utf-8')
    os.replace(part, folder / f'{name}.{kind}')
def say(number, ev, **body):
    with out: print(json.dumps({'id': number, 'ev': ev, **body}), flush=True)
def read():
    for line in sys.stdin:
        request = json.loads(line)
        if request['op'] == 'read':
            number = request['id']
            stops[number], waiting[number] = threading.Event(), request
            note(request['known'][0]['text'], 'asked', request['mapping']['name'])
            arrived.put(number)
        for number in request.get('ids', []):
            stops[number].set()
            if waiting.pop(number, None): say(number, 'canceled')
    arrived.put(None)
threading.Thread(target=read, daemon=True).start()
box = {'x': 10, 'y': 10, 'width': 60, 'height': 20, 'vertical': False}
def answer(requests):
    for number, name in requests: say(number, 'progress', detected=[box, dict(box, x=100)])
    for index in range(2):
        for number, name in requests: say(number, 'progress', recognized=[{'index': index, 'text': f'{name}-{index}'}])
    for number, name in reversed(requests):
        say(number, 'result', regions=[dict(box, text=f'{name}-0'), dict(box, x=100, text=f'{name}-1')], reused=0)
while (number := arrived.get()) is not None:
    request = waiting.pop(number, None)
    if request is None: continue
    name, frame = request['known'][0]['text'], request['mapping']
    note(name, 'run')
    if name.endswith(('left', 'right')):
        pair.append((number, name))
        if len(pair) < 2: continue
        if name.startswith('unread'):
            for number, name in pair: say(number, 'result', regions=[dict(box, width=frame['width'] - 20, height=frame['height'] - 20, vertical=True)])
        else: answer(pair)
        pair.clear()
        continue
    if name == 'burst':
        answer([(number, name)])
        continue
    if name.startswith('held'):
        while not (folder / f'{name}.go').exists(): time.sleep(.005)
        # Opened only now: a frame the app had let go would be a new one, full of zeros.
        with mmap.mmap(-1, frame['length'], tagname=frame['name'], access=mmap.ACCESS_READ) as shared: note(name, 'frame', str(shared[0]))
        if request.get('progress'):
            say(number, 'progress', detected=[box])
            say(number, 'progress', recognized=[{'index': 0, 'text': 'too late'}])
        if stops[number].is_set():
            say(number, 'canceled')
            continue
    say(number, 'result', regions=[dict(box, text=str(os.getpid()))], reused=0)
""";

    internal static async Task Run(string root, string output)
    {
        string folder = Path.Combine(output, "cancellation"), worker = Path.Combine(folder, "worker.py");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        File.WriteAllText(worker, Script);
        using var page = Paper(200, 100); using var other = Paper(200, 100);   // GDI+ lends a bitmap to one reader at a time
        using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"), Path.Combine(root, ".venv/Scripts/python.exe"), worker, worker,
            new ReadingSessionOptions(true, false)) { InpaintDeadline = TimeSpan.FromSeconds(1) };

        async Task<string> Note(string name, string kind)
        {
            string path = Path.Combine(folder, name + "." + kind);
            await Until(() => File.Exists(path), name + "." + kind);
            return File.ReadAllText(path);
        }
        void Go(string name) => File.WriteAllText(Path.Combine(folder, name + ".go"), "");
        bool Ran(string name) => File.Exists(Path.Combine(folder, name + ".run"));
        async Task<string> Read(string name, Bitmap image, CancellationToken token = default,
            Func<IReadOnlyList<TextRegion>, Task>? progress = null, string language = "en-comic")
            => string.Join(",", (await ocr.RecognizeTextFrameAsync(image, language, token, new[] { new TextRegion(name, new Rectangle(10, 10, 60, 20)) },
                progress)).Regions.Select(region => region.Text));

        // A pass that is canceled while one of its requests runs and another waits. The worker does not stop before it is told to go on.
        string first = await Read("first", page);
        using (var pass = new CancellationTokenSource())
        {
            bool late = false;
            var running = Read("held-running", page, pass.Token, _ => { late = true; return Task.CompletedTask; });
            await Note("held-running", "run");
            var waiting = Read("waiting", other, pass.Token);
            string runningFrame = await Note("held-running", "asked"), waitingFrame = await Note("waiting", "asked");
            pass.Cancel();
            foreach (var call in new[] { running, waiting })
                try { await call.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A canceled request gave a result."); }
                catch (OperationCanceledException) when (pass.IsCancellationRequested) { }
            await Until(() => !MappingExists(waitingFrame), "the frame of a request that was canceled while it waited");
            Require(MappingExists(runningFrame), "The frame of a canceled request went while the worker could still open it.");
            var next = Read("next", page);
            await Note("next", "asked");   // the next page asks at once, whatever the worker is still busy with
            Go("held-running");
            Require(await next.WaitAsync(TimeSpan.FromSeconds(5)) == first, "A cancel cost the worker its process, or the next page another's reply.");
            Require(await Note("held-running", "frame") == "255" && !MappingExists(runningFrame), "A frame went before its request ended, or stayed after it.");
            Require(!Ran("waiting"), "A request that was canceled while it waited was run.");
            Require(!late, "A canceled caller still got progress.");
        }

        // The pass is canceled while its callback runs and the rest of the replies is there already.
        using (var pass = new CancellationTokenSource())
        {
            int calls = 0;
            var burst = Read("burst", page, pass.Token, async _ => { calls++; await Task.Delay(200); pass.Cancel(); });
            try { await burst.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A canceled request gave a result."); }
            catch (OperationCanceledException) when (pass.IsCancellationRequested) { }
            Require(calls == 1, $"A canceled caller was called back {calls - 1} more times.");
        }

        // Two reads at once, their replies in turns: each gets its own.
        var seen = new Dictionary<string, List<string>> { ["left"] = new(), ["right"] = new() };
        Task<string> Side(string name, Bitmap image) => Read(name, image, progress: regions =>
        {
            seen[name].Add(string.Join(",", regions.Select(region => region.Text)));
            return Task.CompletedTask;
        });
        var sides = await Task.WhenAll(Side("left", page), Side("right", other)).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var (name, text) in seen.Keys.Zip(sides))
            Require(text == $"{name}-0,{name}-1" && seen[name].SequenceEqual(new[] { $"{name}-0,", text }),
                $"Two reads at once got mixed up: {name} ended with {text} after {string.Join(" | ", seen[name])}.");

        // A cleaning deadline waits for nobody: not for the worker that is still at it, and not for its turn behind a read.
        TextRegion[] Cleaning(string name) => new[] { new TextRegion(name, new Rectangle(10, 10, 60, 20)) {
            Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 60, 20), new Rectangle(-2, -2, 64, 24), new PatchState.Pending())) } };
        static bool Overdue(IReadOnlyList<TextRegion> regions)
            => regions.Single().Cover.Parts.Single().Patch is PatchState.Missing { Reason: PatchFailure.DeadlineExceeded };
        var cleaning = ocr.InpaintFrameAsync(page, Cleaning("held-cleaning"), default);
        await Note("held-cleaning", "run");
        var behind = Read("behind", other);
        await Note("behind", "asked");
        Require(Overdue(await cleaning.WaitAsync(TimeSpan.FromSeconds(5))) && !behind.IsCompleted, "A cleaning deadline did not end the cleaning alone.");
        Go("held-cleaning");
        Require(await behind.WaitAsync(TimeSpan.FromSeconds(5)) == first, "A cleaning deadline cost the read behind it.");
        var reading = Read("held-reading", other);
        await Note("held-reading", "run");
        Require(Overdue(await ocr.InpaintFrameAsync(page, Cleaning("overdue"), default).WaitAsync(TimeSpan.FromSeconds(5))) && !reading.IsCompleted,
            "A cleaning that never got its turn did not end at its deadline.");
        Go("held-reading");
        Require(await reading.WaitAsync(TimeSpan.FromSeconds(5)) == first && !Ran("overdue"), "A cleaning behind a read was run after its deadline, or cost the read.");

        // Reads that overlap never share one of the app's own engines, nor need .NET's list of image encoders: a second thread sees
        // that list before it is filled, and so it stays while they run here.
        var encoders = Type.GetType("System.Drawing.ImageCodecInfoHelper, System.Private.Windows.GdiPlus")?.GetField("s_encoders", BindingFlags.Static | BindingFlags.NonPublic);
        if (encoders is null) Console.WriteLine("NOT CHECKED: .NET keeps its list of image encoders elsewhere now, so a read that needs it was not noticed.");
        encoders?.SetValue(null, new (Guid, Guid)[5]);
        using (var column = Paper(700, 900))
        {
            using (var graphics = Graphics.FromImage(column))
            using (var font = new Font("Yu Gothic", 40, GraphicsUnit.Pixel))
            using (var format = new StringFormat(StringFormatFlags.DirectionVertical))
                for (int x = 40; x < 640; x += 70) graphics.DrawString("今日は天気がいいから散歩しよう", font, Brushes.Black, x, 30, format);
            using var copy = new Bitmap(column);
            foreach (int round in new[] { 1, 2 })   // in the second one an idle engine is there to be taken
            {
                var texts = await Task.WhenAll(Read("unread-left", column, language: "ja-vert"), Read("unread-right", copy, language: "ja-vert"))
                    .WaitAsync(TimeSpan.FromSeconds(60));
                Require(texts[0].Length > 0 && texts[0] == texts[1], $"Two reads at once disagree about the same lettering in round {round}.");
            }
        }
        if (OcrEngine.IsLanguageSupported(new Language("en")))
        {
            var idle = (IDictionary)typeof(SpatialOcr).GetField("engines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ocr)!;
            using var large = Paper(2000, 2000);   // read for longer than this check needs to look
            await ocr.RecognizeAsync(large, "en", default);
            Require(idle.Contains("en"), "An engine is not kept for the next read.");
            var busy = ocr.RecognizeAsync(large, "en", default);
            Require(!idle.Contains("en"), "An engine in use is there for the next read to take.");
            await busy;
            using var pass = new CancellationTokenSource();
            var left = ocr.RecognizeAsync(large, "en", pass.Token);
            pass.Cancel();
            try { await left; throw new Exception("A canceled Windows OCR gave a result."); }
            catch (OperationCanceledException) { Require(!idle.Contains("en"), "An engine that may still be at a canceled read is there for the next one to take."); }
        }
        else Console.WriteLine("NOT CHECKED: Windows OCR has no English here, so the guard of its engines was not tried.");
        encoders?.SetValue(null, null);   // whoever needs it next fills it

        // Closing in the middle of a request: its caller hears of it, and the frame goes with the process.
        var open = Read("held-closing", page);
        await Note("held-closing", "run");
        ocr.Dispose();
        try { await open.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A read went on after its reader was closed."); }
        catch (InvalidOperationException) { }
        string closingFrame = await Note("held-closing", "asked");
        await Until(() => !MappingExists(closingFrame), "the frame of a request whose process is gone");
        Console.WriteLine("PASS: a canceled reader request, running or waiting, frees its caller at once and costs neither the process nor another request; "
            + "frames stay until their request ended; overlapping reads share no replies and no engine; a cleaning deadline waits for nobody.");
    }

    private static Bitmap Paper(int width, int height)
    {
        var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        return bitmap;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (int tries = 0; !condition(); tries++) { Require(tries < 1000, "Waited 10 s for: " + what); await Task.Delay(10); }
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
