using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Translumo.Local;

// Offline only: recorded/synthetic accessibility trees and saved comic-days regions; no live window is read.
static Rectangle R(JsonElement value) => new(value[0].GetInt32(), value[1].GetInt32(), value[2].GetInt32(), value[3].GetInt32());
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static ScopeNode Node(string type, int x, int y, int width, int height, params ScopeNode[] children)
    => new(type, new Rectangle(x, y, width, height), children);

var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cd-live7-regions.json"))).RootElement;
var window = R(fixture.GetProperty("window"));
var document = R(fixture.GetProperty("document"));
var pages = fixture.GetProperty("pages").EnumerateArray().Select(R).ToArray();
var views = fixture.GetProperty("views").EnumerateArray().Select(view => (
    Id: view.GetProperty("id").GetString()!,
    Regions: view.GetProperty("regions").EnumerateArray().Select(region => (
        Region: new TextRegion(region.GetProperty("text").GetString()!, R(region.GetProperty("bounds")),
            region.GetProperty("passageId").GetString()),
        Manga: region.GetProperty("manga").GetBoolean())).ToArray())).ToArray();

// Chrome as Chromium exposes it: favicons in the tab strip, a toolbar, and the page with its own controls.
ScopeNode Browser(params ScopeNode[] content) => Node("Window", window.X, window.Y, window.Width, window.Height,
    Node("Pane", 0, 0, 3840, 60, Node("Image", 40, 16, 32, 32), Node("Image", 230, 16, 32, 32)),
    Node("ToolBar", 0, 70, 3840, 110, Node("Button", 30, 80, 40, 40)),
    Node("Document", document.X, document.Y, document.Width, document.Height, content));

void Census(string name, Rectangle[]? scope, bool requireNoFalse)
{
    foreach (var (id, regions) in views)
    {
        var kept = ReadingScope.Keep(regions.Select(item => item.Region).ToArray(), scope, window).ToHashSet();
        int lost = regions.Count(item => item.Manga && !kept.Contains(item.Region));
        int falseBefore = regions.Count(item => !item.Manga);
        int falseAfter = regions.Count(item => !item.Manga && kept.Contains(item.Region));
        Console.WriteLine($"{name,-9} {id}: regions {regions.Length}, false {falseBefore} -> {falseAfter}, manga lost {lost}");
        Require(lost == 0, $"{name} scope dropped manga text in {id}.");
        Require(!requireNoFalse || falseAfter == 0, $"{name} scope kept website text in {id}.");
    }
}

// The saved reader: two page images, a cover thumbnail promotion, small icons; all must keep every manga region.
var thumbnail = Node("Image", 1172, 1672, 364, 202);
var reader = Browser(Node("Group", 1065, 189, 1689, 1200,
        Node("Image", pages[0].X, pages[0].Y, pages[0].Width, pages[0].Height),
        Node("Image", pages[1].X, pages[1].Y, pages[1].Width, pages[1].Height)),
    Node("Button", 1800, 1400, 60, 40, Node("Image", 1805, 1405, 24, 24)), thumbnail);
var imageScope = ReadingScope.Resolve(reader, true, window);
Require(imageScope!.SequenceEqual(new[] { new Rectangle(1065, 189, 845, 1200),
        new Rectangle(1910, 189, 844, 1200), new Rectangle(1172, 1672, 364, 202) }),
    "A spread on a wide display must use its images even when they occupy less than 65% of the document.");
Census("images", imageScope, true);

var mixed = Browser(new ScopeNode("Group", pages[0], Array.Empty<ScopeNode>()),
    new ScopeNode("Image", pages[1], Array.Empty<ScopeNode>()), thumbnail);
var mixedScope = ReadingScope.Resolve(mixed, true, window);
Require(mixedScope!.SequenceEqual(new[] { document }),
    "A canvas story beside a promotion image must keep the document, not mask the story.");
Census("mixed", mixedScope, false);
Require(ReadingScope.Resolve(Browser(new ScopeNode("Image", pages[1], Array.Empty<ScopeNode>())), true, window)!
        .SequenceEqual(new[] { new Rectangle(1910, 189, 844, 1200) }),
    "A portrait image alone is positive page evidence even on a wide document.");
foreach (string graphicsType in new[] { "Canvas", "Custom", "Group" })
{
    var canvasAndPromo = Browser(Node(graphicsType, 1065, 189, 845, 1200),
        Node("Image", 2300, 200, 600, 900));
    Require(ReadingScope.Resolve(canvasAndPromo, true, window)!.SequenceEqual(new[] { new Rectangle(0, 188, 3840, 1900) }),
        $"An unmasked {graphicsType} beside a page-sized promotion must keep the canvas story.");
    var canvasWithIcon = Browser(Node(graphicsType, 1065, 189, 845, 1200, Node("Image", 1100, 200, 24, 24)),
        Node("Image", 2300, 200, 600, 900));
    Require(ReadingScope.Resolve(canvasWithIcon, true, window)!.SequenceEqual(new[] { new Rectangle(0, 188, 3840, 1900) }),
        $"A small toolbar icon inside {graphicsType} cannot mask its canvas story to the neighbouring promotion.");
}
var duplicated = Browser(Enumerable.Range(0, 5).Select(_ => Node("Image", 0, 188, 1920, 1900)).ToArray());
Require(ReadingScope.Resolve(duplicated, true, window)!.SequenceEqual(new[] { new Rectangle(0, 188, 1920, 1900) }),
    "Duplicate images must produce one page mask.");

// Canvas reader: no image nodes, so only browser chrome is removed.
var canvas = Browser(Node("Group", 1065, 189, 1689, 1200), Node("Button", 1800, 1400, 60, 40));
var documentScope = ReadingScope.Resolve(canvas, true, window);
Require(documentScope is { Length: 1 } && documentScope[0] == document, "A canvas reader must fall back to the document.");
Census("document", documentScope, false);
Require(ReadingScope.Resolve(reader, false, window)!.SequenceEqual(new[] { document }),
    "A truncated read must not trust a partial image list.");

// Standard ads alone (leaderboard, rectangle, skyscraper) are not pages: a canvas story beside them must stay.
var ads = Browser(Node("Image", 100, 300, 728, 90), Node("Image", 100, 500, 300, 250), Node("Image", 3400, 300, 300, 600),
    Node("Document", 3000, 1300, 728, 300, Node("Image", 3000, 1300, 728, 300)));
Require(ReadingScope.Resolve(ads, true, window)!.SequenceEqual(new[] { document }),
    "Ads without a page-sized image must keep the whole document.");

// Minimized/cloaked browsers report far-away bounds without IsOffscreen; nothing must be masked from them.
var minimized = Node("Window", window.X, window.Y, window.Width, window.Height,
    Node("Document", -31982, -31811, 3826, 1892, Node("Image", -31000, -31700, 900, 1200)));
Require(ReadingScope.Resolve(minimized, true, window) is null, "A minimized window's document must fail open.");
// Recorded from Comet on comic-days (2026-10-22): an empty document sits before the live one with the same bounds.
var comet = Node("Window", -11, -11, 3862, 2110, Node("Document", 8, 189, 3826, 1892),
    Node("Document", 8, 189, 3825, 1892, Node("Image", 597, 189, 1324, 1892), Node("Image", 1920, 189, 1324, 1892),
        Node("Image", 1793, 1020, 75, 75), Node("Image", 1770, 1191, 301, 62)), Node("Document", 0, 0, 0, 0));
Require(ReadingScope.Resolve(comet, true, new Rectangle(-11, -11, 3862, 2110))!.SequenceEqual(new[] {
    new Rectangle(597, 189, 1324, 1892), new Rectangle(1920, 189, 1324, 1892) }), "The live page document, not an empty twin, gives the mask.");
Require(ReadingScope.Resolve(Node("Window", 0, 0, 3840, 2088, new ScopeNode("Document", document, true, Array.Empty<ScopeNode>())), true, window) is null
    && ReadingScope.Resolve(Node("Window", 0, 0, 3840, 2088), true, window) is null && ReadingScope.Resolve(null, true, window) is null,
    "An offscreen, missing or unread document must keep the whole capture.");

// A background tab's document is offscreen; the visible one is chosen and its iframe's images belong to it.
var tabs = Node("Window", 0, 0, 3840, 2088,
    new ScopeNode("Document", document, true, new[] { Node("Image", 0, 200, 1000, 1500) }),
    Node("Document", document.X, document.Y, document.Width, document.Height,
        Node("Image", 1000, 200, 800, 1300), Node("Document", 2000, 200, 800, 1000, Node("Image", 2000, 200, 800, 1000))));
Require(ReadingScope.Resolve(tabs, true, window)!.SequenceEqual(new[] { new Rectangle(1000, 200, 800, 1300),
        new Rectangle(2000, 200, 800, 1000) }),
    "Images in the active document, including framed ones, give the page mask.");

// Nested and overlapping images, and a page partly scrolled out: the visible part only, judged by its full size.
var overlapping = Browser(Node("Image", 1000, 100, 900, 1300, Node("Image", 1200, 300, 300, 300)),
    Node("Image", 1700, 1000, 900, 1400));
var overlapScope = ReadingScope.Resolve(overlapping, true, window)!;
Require(overlapScope.SequenceEqual(new[] { new Rectangle(1000, 188, 900, 1212),
    new Rectangle(1200, 300, 300, 300), new Rectangle(1700, 1000, 900, 1088) }),
    "Overlapping images must keep their visible page extents.");
var probe = new[] {
    new TextRegion("on overlapping pages", new Rectangle(1850, 1300, 100, 200)),
    new TextRegion("between pages", new Rectangle(2000, 400, 300, 60)),
    new TextRegion("edge lettering", new Rectangle(1865, 600, 100, 100)),
    new TextRegion("passage head", new Rectangle(1100, 400, 50, 200), "p", 0, 2),
    new TextRegion("passage tail outside", new Rectangle(2700, 400, 50, 200), "p", 1, 2) };
var probeKept = ReadingScope.Keep(probe, overlapScope, window);
Require(probeKept.Select(region => region.Text).SequenceEqual(new[] { "on overlapping pages", "edge lettering", "passage head", "passage tail outside" }),
    "UI between images must drop while edge lettering and whole passages stay.");

// Capture origins away from the desktop origin: scope is desktop, regions are capture-local.
var moved = new Rectangle(-1920, 100, 1900, 1000);
var movedKept = ReadingScope.Keep(new[] { new TextRegion("in", new Rectangle(10, 10, 50, 50)), new TextRegion("out", new Rectangle(500, 10, 50, 50)) },
    new[] { new Rectangle(-1920, 100, 300, 300) }, moved);
Require(movedKept.Count == 1 && movedKept[0].Text == "in", "Capture-local regions must be compared in desktop coordinates.");
var unchanged = probe.ToArray();
Require(ReferenceEquals(ReadingScope.Keep(unchanged, null, window), unchanged), "No scope must keep the original regions.");
// A window half off the desktop still has its document mostly visible; one mostly off it fails open.
Require(ReadingScope.Resolve(Node("Window", 0, 0, 1000, 800, Node("Document", -300, 100, 1300, 700)), true, new Rectangle(0, 0, 1000, 800))!
        .SequenceEqual(new[] { new Rectangle(0, 100, 1000, 700) })
    && ReadingScope.Resolve(Node("Window", 0, 0, 1000, 800, Node("Document", -900, 100, 1300, 700)), true, new Rectangle(0, 0, 1000, 800)) is null,
    "Partly offscreen documents must be clipped, or fail open when mostly hidden.");

// One bounded owner: a hung read fails open without starting more, a failing read fails open, cancellation is honored.
using var release = new ManualResetEventSlim();
int reads = 0;
var hung = new UiaReadingScope(1, _ => { Interlocked.Increment(ref reads); release.Wait(); return (reader, true); });
var watch = System.Diagnostics.Stopwatch.StartNew();
Require(await hung.ScopeAsync(window, CancellationToken.None) is null && watch.Elapsed < UiaReadingScope.Budget * 3,
    "A slow read must fail open within its budget.");
Require(await hung.ScopeAsync(window, CancellationToken.None) is null && reads == 1, "A hung read must not be stacked with another.");
release.Set();
await Task.Delay(100);
Require((await hung.ScopeAsync(window, CancellationToken.None))!.SequenceEqual(new[] {
    new Rectangle(1065, 189, 845, 1200), new Rectangle(1910, 189, 844, 1200), new Rectangle(1172, 1672, 364, 202) })
    && reads == 2, "A finished read must allow the next.");
var failing = new UiaReadingScope(1, _ => throw new System.Runtime.InteropServices.COMException("element gone"));
Require(await failing.ScopeAsync(window, CancellationToken.None) is null, "An accessibility error must fail open.");
using var canceled = new CancellationTokenSource();
canceled.Cancel();
bool threw = false;
try { await new UiaReadingScope(1, _ => (reader, true)).ScopeAsync(window, canceled.Token); }
catch (OperationCanceledException) { threw = true; }
Require(threw, "Session cancellation must propagate.");
Console.WriteLine("PASS: reading scope keeps manga, drops browser and website UI, and fails open when evidence is missing.");
