using System.Drawing;
using System.IO;
using System.Text.Json;
using Tsuzuki.Local;

var root = Path.GetFullPath(args[0]);
var output = Path.Combine(root, "tests", "overlay", "obj", "bridge-check");
Directory.CreateDirectory(output);
var worker = Path.Combine(output, "worker.py");
var requests = Path.Combine(output, "requests.jsonl");
File.WriteAllText(requests, "");
File.WriteAllText(worker, $$"""
import json, sys
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] != 'read': continue
    with open({{JsonSerializer.Serialize(requests)}}, 'a', encoding='utf-8') as log:
        log.write(json.dumps(request) + '\n')
    assert request.get('inpaintOnly') and request.get('inpaint')
    rows = [dict(x=r['x'], y=r['y'], width=r['width'], height=r['height'], text=r['text'],
        vertical=False, needsPatch=True, letteringBounds=[r['x'],r['y'],r['width'],r['height']],
        patchMissing='not-produced') for r in request['known']]
    print(json.dumps({'id':request['id'], 'ev':'result', 'regions':rows, 'reused':0}), flush=True)
""");
using var bitmap = new Bitmap(200, 100);
using var ocr = new SpatialOcr(Path.Combine(root, "models", "tessdata"), Path.Combine(root, ".venv", "Scripts", "python.exe"),
    worker, worker, new ReadingSessionOptions(true, false));
TextRegion Region(int x) => new TextRegion("source", new Rectangle(x, 20, 30, 40)) {
    Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 30, 40), new Rectangle(0, 0, 30, 40), new PatchState.NotNeeded())) };
var regions = new[] { Region(20), Region(100) };
Require(ReferenceEquals(await ocr.InpaintFrameAsync(bitmap, regions, default), regions),
    "Without renderer qualification, NotNeeded must not start reconstruction.");
var result = await ocr.InpaintFrameAsync(bitmap, regions, default, new HashSet<int> { 1 });
using var requested = JsonDocument.Parse(File.ReadAllLines(requests).Single());
var known = requested.RootElement.GetProperty("known").EnumerateArray().ToArray();
Require(known.Length == 1 && known[0].GetProperty("x").GetInt32() == 20,
    "Only the renderer-rejected NotNeeded source must request reconstruction.");
var protectedRegions = requested.RootElement.GetProperty("protectedRegions").EnumerateArray().ToArray();
Require(protectedRegions.Length == 1 && protectedRegions[0][0].GetInt32() == 100,
    "The requested source must not protect itself; the qualified neighbor stays protected.");
Require(result[0].Cover.Parts[0].Patch is PatchState.Missing { Reason: PatchFailure.NotProduced }
    && result[1].Cover == regions[1].Cover,
    "Failed reconstruction must reach the existing terminal opaque fallback without changing its neighbor.");
Console.WriteLine("PASS: rejected NotNeeded reconstruction request, neighbor protection and terminal failure transport; no models loaded.");
void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
