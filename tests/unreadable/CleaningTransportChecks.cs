using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Translumo.Local;

internal static class CleaningTransportChecks
{
    internal static async Task Run(string root, string output)
    {
        foreach (bool styling in new[] { true, false })
        {
            string worker = Path.Combine(output, styling ? "cleaning_best_worker.py" : "cleaning_custom_worker.py");
            string requests = worker + ".requests";
            File.WriteAllText(requests, "");
            // Small detected blocks keep the unrelated giant-column OCR fallback out of this transport check.
            using var bitmap = new Bitmap(360, 240, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
            using var encoded = new MemoryStream(); bitmap.Save(encoded, ImageFormat.Png);
            File.WriteAllText(worker, $$$"""
import base64, binascii, json, struct, sys, zlib
requests = {{{JsonSerializer.Serialize(requests)}}}
patch_png = {{{JsonSerializer.Serialize(Convert.ToBase64String(encoded.ToArray()))}}}
def mask_png(width, height):
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', binascii.crc32(kind + data) & 0xffffffff)
    raw = (b'\0' + b'\1' * width) * height
    return base64.b64encode(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 0, 0, 0, 0))
                           + chunk(b'IDAT', zlib.compress(raw)) + chunk(b'IEND', b'')).decode('ascii')
texts = ['Kineingotame_Nokichoneが', '日本語', '文字']
references = ['b' * 64, 'a' * 64, 'not-a-hash']
for line in sys.stdin:
    request = json.loads(line)
    if request == {'cancel': True}:
        print(json.dumps({'canceled': True}), flush=True)
        continue
    if request == {'unload': True}:
        print(json.dumps({'unloaded': {'modelReleased': False, 'reservedBytesBefore': None, 'reservedBytesAfter': None}}), flush=True)
        continue
    with open(requests, 'a', encoding='utf-8') as log:
        log.write(json.dumps(request) + '\n')
    if request.get('inpaintOnly'):
        rows = []
        for known in request['known']:
            glyph = known.get('cleaningMaskRef') == 'a' * 64
            row = dict({key: value for key, value in known.items() if value is not None},
                       needsPatch=True, letteringBounds=[known['x']-2, known['y']-2, known['width']+4, known['height']+4],
                       inpaint={'x': 0, 'y': 0, 'png': patch_png},
                       cleaning={'maskKind': 'seg' if glyph else 'rect', 'tileCount': 1, 'fallback': None,
                                 'contextBounds': [0, 0, 360, 240], 'maskSha256': ('c' if glyph else 'd') * 64,
                                 'version': 'lama-11d30fbb3000/cleaning-v2-ridge2-hole-native512'})
            rows.append(row)
    else:
        rows = [dict(x=10+i*80, y=10, width=50, height=30, vertical=False, text=text,
                     textCompleteness='Complete', membershipEvidence='IndependentDetection', membershipConfidence='Confirmed',
                     needsPatch=True, letteringBounds=[8+i*80, 8, 54, 34], patchMissing='disabled',
                     cleaningMaskRef=references[i]) for i, text in enumerate(texts)]
        if request.get('progress'):
            print(json.dumps({'detected': [{key:value for key,value in row.items()
                if key not in ('text', 'patchMissing', 'cleaningMaskRef')} for row in rows]}), flush=True)
            recognized = []
            for i, row in enumerate(rows):
                item = dict(index=i, text=row['text'], cleaningMaskRef=references[i])
                if request.get('ownership'):
                    item.update(letteringBounds=row['letteringBounds'], ownership={'png': mask_png(54, 34), 'scale': 1})
                recognized.append(item)
            print(json.dumps({'recognized': recognized}), flush=True)
    print(json.dumps({'regions': rows, 'reused': 0}), flush=True)
""");
            var rawReplies = new List<string>();
            using var ocr = new SpatialOcr(Path.Combine(root, "models/tessdata"), Path.Combine(root, ".venv/Scripts/python.exe"),
                worker, worker, new ReadingSessionOptions(true, styling)) { CleaningDiagnostics = rawReplies.Add };
            IReadOnlyList<TextRegion>? progressive = null;
            var recognized = await ocr.RecognizeTextFrameAsync(bitmap, "ja-comic", CancellationToken.None,
                Array.Empty<TextRegion>(), regions => { progressive = regions; return Task.CompletedTask; });
            Require(progressive is not null && progressive[1].Cover.Parts.Single().CleaningMaskRef == new string('a', 64),
                "The recognized progress chunk must retain its scalar mask reference before final completion.");
            Require(recognized.Regions[1].Cover.Parts.Single().CleaningMaskRef == new string('a', 64)
                && recognized.Regions[2].Cover.Parts.Single().CleaningMaskRef is null,
                "A valid final descriptor survives while a malformed descriptor falls back for that region.");
            Require((recognized.Regions[1].Ownership?.HasLabels ?? false) == styling,
                "Custom inpainting without styling must not retain ownership arrays.");
            string revision = recognized.Regions[1].ContentRevision;
            var painted = await ocr.InpaintFrameAsync(bitmap, recognized.Regions, CancellationToken.None);
            var sent = File.ReadAllLines(requests);
            Require(sent.Length == 2, "Recognition and deferred cleaning use exactly two worker requests.");
            using var first = JsonDocument.Parse(sent[0]); using var deferred = JsonDocument.Parse(sent[1]);
            Require(first.RootElement.GetProperty("cleaningMasks").GetBoolean()
                && first.RootElement.TryGetProperty("ownership", out var ownership) == styling
                && (!styling || ownership.GetBoolean()), "Cleaning-mask generation is independent of styling ownership.");
            var request = deferred.RootElement;
            Require(request.GetProperty("inpaint").GetBoolean() && request.GetProperty("inpaintOnly").GetBoolean()
                && request.GetProperty("cleaningDiagnostics").GetBoolean()
                && !request.TryGetProperty("ownership", out _) && !request.TryGetProperty("cleaningMasks", out _),
                "Deferred cleaning sends only inpaint flags and the explicitly enabled QA diagnostic request.");
            var known = request.GetProperty("known").EnumerateArray().ToArray();
            Require(known.Length == 2 && known[0].GetProperty("x").GetInt32() == 90
                && known[0].GetProperty("text").GetString() == "日本語"
                && known[0].GetProperty("cleaningMaskRef").GetString() == new string('a', 64)
                && !known[1].TryGetProperty("cleaningMaskRef", out _)
                && known.All(row => !row.TryGetProperty("ownership", out _)),
                "Original known cores carry only valid scalar references; ownership pixels are never resent.");
            Require(request.GetProperty("protectedRegions").EnumerateArray().Any(row =>
                    row.EnumerateArray().Select(value => value.GetInt32()).SequenceEqual(new[] { 10, 10, 50, 30 })),
                "Kept Latin bounds remain protected in the deferred request.");
            Require(painted[0] == recognized.Regions[0] && painted[1].ContentRevision == revision
                && painted[1].Cover.Parts.Single().Patch is PatchState.Delivered
                && painted[1].MaskKind == "seg" && painted[2].MaskKind == "rect",
                $"Cleanup retains the kept owner/content revision and final rect evidence overrides transient glyph ownership: kept={painted[0] == recognized.Regions[0]}, revision={painted[1].ContentRevision == revision}, patch={painted[1].Cover.Parts.Single().Patch}, masks={painted[1].MaskKind}/{painted[2].MaskKind}.");
            var part = painted[1].Cover.Parts.Single();
            Require(painted[1] == painted[1] with { Cover = RegionCover.Single(part with { Cleaning = new CleaningInfo("seg", 1, null) }) },
                "Scalar cleaning metadata must compare by value in region equality.");
            Require(rawReplies.Count == 1, "QA must capture exactly the deferred-cleaning response.");
            using var diagnostic = JsonDocument.Parse(rawReplies[0]);
            Require(diagnostic.RootElement.GetProperty("regions").GetArrayLength() == 2,
                "QA captures only the final deferred-cleaning response without retaining extra request frames.");
            ocr.CleaningDiagnostics = null;
            await ocr.RecognizeTextFrameAsync(bitmap, "ja-comic", CancellationToken.None,
                Array.Empty<TextRegion>(), regions => Task.CompletedTask);
            using var productRequest = JsonDocument.Parse(File.ReadAllLines(requests).Last());
            Require(!productRequest.RootElement.TryGetProperty("cleaningMasks", out _)
                && productRequest.RootElement.TryGetProperty("ownership", out _) == styling,
                "Product recognition requests ownership only for styling and never asks for unusable cleaning masks.");
        }
        Console.WriteLine("PASS: Best/Custom deferred scalar refs, progressive retention, malformed-ref fallback, Latin protection, final mask precedence and QA reply capture.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
