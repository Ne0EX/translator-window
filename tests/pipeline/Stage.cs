using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

/// <summary>The app's own two worker clients on scripted workers, a scripted window, and what happened on them in order.</summary>
internal sealed class Stage : IPageView, IDisposable
{
    // Says the lines it is given. "name" among them waits while the file name.hold exists; the translator waits so before each of its texts.
    private const string Shared = """
import json, os, sys, time
folder = os.path.dirname(os.path.abspath(__file__))
sys.stdin.reconfigure(encoding='utf-8'); sys.stdout.reconfigure(encoding='utf-8')
def hold(name):
    while os.path.exists(os.path.join(folder, name + '.hold')): time.sleep(.002)
def say(value): print(json.dumps(value), flush=True)
def note(value):
    with open(__file__ + '.requests', 'a', encoding='utf-8') as log: log.write(json.dumps(value) + '\n')
def page(part):
    while True:
        try:
            with open(os.path.join(folder, 'page.json'), encoding='utf-8') as file: return json.load(file).get(part)
        except ValueError: time.sleep(.002)   # it is just being written, for the page after the one this request belongs to

""";
    private const string Reader = Shared + """
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] != 'read': continue   # everything before a cancel has been answered by now
    kind = 'clean' if request.get('inpaintOnly') else 'recover' if 'lettering' in request else 'read'
    note({'kind': kind, 'gen': request.get('gen'), 'steps': request.get('progress', False), 'known': [region['text'] for region in request['known']]})
    for step in page(kind):
        if isinstance(step, str): hold(step)
        elif 'once' in step:
            if os.path.exists(os.path.join(folder, step['once'])): continue
            open(os.path.join(folder, step['once']), 'w').close()
            if step['once'] != 'failed': os._exit(3)
            say({'id': request['id'], 'ev': 'error', 'code': 'failed', 'message': 'simulated'})
            break
        elif 'error' in step: say({'id': request['id'], 'ev': 'error', 'code': 'failed', 'message': step['error']})
        else: say({'id': request['id'], 'ev': 'result' if 'regions' in step else 'progress', **step})
""";
    private const string Translator = Shared + """
import hashlib
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] == 'cancel': continue   # everything before it has been answered by now
    note({'text': request['text'], 'scope': request['scope'], 'plain': request['suppressSheet'], 'gen': request.get('gen')})
    thai = page('thai')
    hold('translator')
    hold(request['text'])
    if request['text'] == page('exit') and not os.path.exists(__file__ + '.exit'):
        open(__file__ + '.exit', 'w').close()
        os._exit(3)
    source = ''.join(f'{len(text.encode())}:{text}' for text in [request['scope'], *request['blocks']])
    proof = {'sourceRevision': hashlib.sha256(source.encode()).hexdigest().upper(),
             'configurationIdentity': 'A' * 64, 'promptRevision': 'canonical-passage-v5', 'glossaryIdentity': 'none', 'finishReason': 'stop',
             'mangaMode': True, 'promptTokens': 40, 'outputTokenLimit': 128, 'contextTokenLimit': 2048}
    if request['text'] == page('unproved'): proof['sourceRevision'] = 'B' * 64
    say({'id': request['id'], 'ev': 'result', 'translation': thai.get(request['text'], thai['']), 'canonical': proof, 'parallelism': 4})
""";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tsuzuki-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string What, object? Detail)> events = new();
    private readonly CaptionStyleProfile profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions()) with { AutoStyling = true };

    internal SpatialOcr Ocr { get; }
    internal LocalTranslator Llm { get; }
    /// <summary>The source evidence of a region that has text.</summary>
    internal Func<TextRegion, SourceStyleEvidence?> Evidence = _ => null;
    internal volatile int OnScreen;
    /// <summary>How many preparations of the cleaned page still leave some rebuilt art unproved.</summary>
    internal int Unproved;
    /// <summary>The regions whose rebuilt art the window says it would not use.</summary>
    internal IReadOnlySet<int> Unused = new HashSet<int>();
    /// <summary>What the rebuilt art shows of a region's lettering that the source did not.</summary>
    internal Func<SourceStyleEvidence?, SourceStyleEvidence?> OnArt = evidence => evidence;
    private bool cleaned;
    private PageFrame? drawn;
    private Task running = Task.CompletedTask;

    internal Stage(string python, int llmJobsWhileOcrActive = 4, bool inpainting = true)
    {
        Directory.CreateDirectory(folder);
        foreach (var (name, code) in new[] { ("reader", Reader), ("translator", Translator) }) File.WriteAllText(Worker(name), code);
        Ocr = new SpatialOcr(folder, python, Worker("reader"), Worker("reader"), new ReadingSessionOptions(inpainting, AutoStyling: true) {
            LlmJobsWhileOcrActive = llmJobsWhileOcrActive });
        Llm = new LocalTranslator(python, Worker("translator"), folder);
    }

    private string Worker(string name) => Path.Combine(folder, name + ".py");
    internal void Script(object page) => File.WriteAllText(Path.Combine(folder, "page.json"), JsonSerializer.Serialize(page));
    internal void Hold(string name) => File.WriteAllText(Path.Combine(folder, name + ".hold"), "");
    internal void Release(string name) => File.Delete(Path.Combine(folder, name + ".hold"));
    internal JsonElement[] Requests(string worker)
    {
        string path = Worker(worker) + ".requests";
        if (!File.Exists(path)) return Array.Empty<JsonElement>();
        // The worker may append at this moment: do not lock it out.
        using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return file.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
    }
    internal string[] Asked() => Requests("translator").Select(request => request.GetProperty("text").GetString()!).ToArray();

    internal (string What, object? Detail)[] Events { get { lock (events) return events.ToArray(); } }
    internal IEnumerable<PageFrame> Frames(string what) => Events.Where(item => item.What == what).Select(item => (PageFrame)item.Detail!);
    /// <summary>Where an event stands in the order of all events, counted from the end when <paramref name="last"/>.</summary>
    internal int At(string what, bool last = false)
    {
        var all = Events;
        int at = last ? Array.FindLastIndex(all, item => item.What == what) : Array.FindIndex(all, item => item.What == what);
        return at >= 0 ? at : throw new Exception($"'{what}' never happened. Events: {string.Join(", ", all.Select(item => item.What))}");
    }
    private void Note(string what, object? detail = null) { lock (events) events.Add((what, detail)); }

    internal async Task Until(Func<bool> condition, string what)
    {
        for (int tries = 0; !condition(); tries++)
        {
            if (running.IsFaulted) await running; // It says why; what was waited for does not.
            if (tries > 1500) throw new Exception($"Waited 15 s for: {what}. Events: {string.Join(", ", Events.Select(item => item.What))}");
            await Task.Delay(10);
        }
    }

    internal Task<PageFrame?> Run(Bitmap bitmap, PageFrame? shown = null, bool hide = true, CancellationToken token = default,
        Func<PagePass.Page, PagePass.Page>? change = null)
    {
        lock (events) events.Clear();
        (cleaned, drawn) = (false, null);
        int generation = OnScreen;
        var page = new PagePass.Page(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height), generation, "ja-comic", "th", HideOriginals: hide,
            Overwrite: hide, Provisional: true, Task.CompletedTask, 1, new byte[32], 0, new ScrollAlignment.ChromeEvidence(), Shown: shown);
        var pass = new PagePass(Ocr, Llm, this, change?.Invoke(page) ?? page, new PassTrace(generation, (stage, detail) => Note(stage, detail))).RunAsync(token);
        running = pass;
        return pass;
    }

    int IPageView.Generation => OnScreen;
    void IPageView.Status(string text) => Note("status", text);
    Task<SourceStyleEvidence?[]> IPageView.EvidenceAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token, bool recovered)
    {
        Note(recovered ? "evidence-recovered" : "evidence", regions);
        return Task.FromResult(regions.Select(region => region.Text.Length == 0 ? null : Evidence(region)).ToArray());
    }
    Task<PreparedCaptionStyles> IPageView.PrepareAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, IReadOnlyList<string> targets,
        IReadOnlyList<SourceStyleEvidence?> evidence, CancellationToken token, IReadOnlyList<TextRegion>? retainedRegions, PreparedCaptionStyles? retained)
    {
        Note("prepare", regions);
        if (retained is not null) Note("retained", (retainedRegions, retained));
        return Task.FromResult(new PreparedCaptionStyles(evidence.Select(item => cleaned ? OnArt(item) : item).ToArray(), Enumerable.Repeat(profile, regions.Count).ToArray(),
            Enumerable.Repeat("", regions.Count).ToArray(), new CaptionHierarchy[regions.Count], targets.ToArray()) { PendingInpaint = cleaned && Unproved-- > 0 });
    }
    bool IPageView.Fits(PreparedCaptionStyles? prepared) => true;
    Task IPageView.KeepCalibrationAsync(BitmapSource previous, BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token)
        => Done("keep-calibration", regions);
    // As the window does it: a passage that its regions do not carry is refused, and a state that is on screen is not drawn again.
    private Task<bool> Take(PageFrame page, bool publish, bool draw)
    {
        foreach (var passage in page.CanonicalPassages!)
            for (int n = 0; n < passage.RegionIndices.Length; n++)
            {
                var region = page.Regions[passage.RegionIndices[n]];
                if (region.Text != passage.Translation.Source.Blocks[passage.SourceOrders[n]] || region.PassageCount != passage.Translation.Source.Blocks.Length
                    || region.PassageOrder != passage.SourceOrders[n] || region.PassageId != passage.AssociationId)
                    throw new ArgumentException("Canonical passage source associations do not match this view.");
            }
        if (publish) Note("publish", page);
        if (!draw || drawn is { } last && OverlayPageView.Same(last, page)) return Task.FromResult(draw);
        drawn = page;
        Note("present", page);
        return Task.FromResult(true);
    }
    Task IPageView.PublishAsync(PageFrame page, CancellationToken token) => Take(page, publish: true, draw: false);
    Task<bool> IPageView.PresentAsync(PageFrame page, bool publish, CancellationToken token) => Take(page, publish, draw: true);
    Task IPageView.PresentPendingAsync(PageFrame page, CancellationToken token) => Done("pending", page);
    Task<IReadOnlySet<int>> IPageView.UnusedCleaningAsync(PageFrame page, bool draw, CancellationToken token)
    {
        Take(page, publish: false, draw);
        Note("unused", page);
        cleaned = true;
        return Task.FromResult(Unused);
    }
    Task IPageView.ClearAsync(string reason, CancellationToken token) => Done("clear", reason);
    object? IPageView.UiTime() => null;
    private Task Done(string what, object? detail) { Note(what, detail); return Task.CompletedTask; }

    public void Dispose()
    {
        Ocr.Dispose(); Llm.Dispose();
        // The workers are gone a moment later; their scripts are not worth a failure.
        try { Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
