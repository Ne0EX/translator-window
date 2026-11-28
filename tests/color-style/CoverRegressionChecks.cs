#if COVER_REGRESSIONS
using System;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static class CoverRegressionChecks
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            RecoveryBudget(); HaloOwnership(); TerminalPunctuation(); TransparentPaper(); ContourAndCaptureEdge();
            if (args.Length == 2 && args[0] == "--saved") Saved(args[1]);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static void RecoveryBudget()
    {
        const int width = 180, height = 220, area = width * height;
        var pixels = Enumerable.Repeat((byte)255, area * 4).ToArray();
        void Paint(Rectangle box, byte shade)
        {
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = shade;
        }
        Paint(new Rectangle(0, 0, width, height), 128);
        Paint(new Rectangle(20, 20, 140, 180), 255);
        var owner = new Rectangle(55, 45, 70, 110);
        foreach (int y in new[] { 55, 80, 105 })
        {
            Paint(new Rectangle(70, y, 3, 14), 0);
            Paint(new Rectangle(70, y + 5, 15, 3), 0);
            Paint(new Rectangle(82, y, 3, 14), 0);
        }
        Paint(new Rectangle(95, 145, 14, 55), 0);
        SourceCoverPlan? Create(Func<int, bool> reserve) => SourceCover.TryCreateBubble(pixels, width, height,
            owner, new Rectangle(0, 0, width, height), null, new[] { owner }, reserve, default);
        int unlimited = 0;
        var expected = Create(n => { unlimited += n; return true; });
        Require(expected is not null, "The framed label must qualify.");
        Require(unlimited < area * 1.1, $"Recovery must charge inspected pixels, not a second search: {unlimited}.");
        foreach (bool late in new[] { false, true })
        {
            int budget = area * 20 + 512, charged = late ? area * 19 : 0;
            var actual = Create(n => (charged += n) <= budget);
            Require(actual is not null && actual.Classification == expected!.Classification,
                "The late label must keep its cover class regardless of harmless ordering.");
            Require(actual!.CreatePatch().SequenceEqual(expected!.CreatePatch()), "Late label pixels must stay identical.");
        }
        int limited = 0;
        var exhausted = Create(n => (limited += n) <= area);
        Require(exhausted is not null && exhausted.Covers(71, 60) && !exhausted.Covers(100, 150),
            "Optional recovery exhaustion must retain cleaned known lettering and protect the contour.");
        Require(Create(_ => false) is null, "Required qualification must still respect an exhausted page budget.");
        Console.WriteLine($"PASS recovery budget: charged={unlimited}, search={area}, exhausted={limited}; ordering identical.");

        const int columns = 2, rows = 10, denseWidth = columns * width, denseHeight = rows * height;
        var dense = new byte[denseWidth * denseHeight * 4];
        var owners = Enumerable.Range(0, columns * rows).Select(i =>
            new Rectangle(owner.X + i % columns * width, owner.Y + i / columns * height, owner.Width, owner.Height)).ToArray();
        for (int tile = 0; tile < owners.Length; tile++) for (int y = 0; y < height; y++)
            pixels.AsSpan(y * width * 4, width * 4).CopyTo(dense.AsSpan(((tile / columns * height + y) * denseWidth + tile % columns * width) * 4));
        foreach (bool reverse in new[] { false, true })
        {
            int charged = 0, budget = denseWidth * denseHeight * 2;
            SourceCoverPlan? Label(int i) => SourceCover.TryCreateBubble(dense, denseWidth, denseHeight, owners[i],
                new Rectangle(i % columns * width, i / columns * height, width, height), null, owners,
                n => (charged += n) <= budget, default);
            // Preparation has already examined nineteen cells before the final render uses the same page allowance.
            for (int i = 0; i < 19; i++) Require(Label(i) is not null, "Dense-page preparation must qualify.");
            foreach (int i in reverse ? Enumerable.Range(0, 20).Reverse() : Enumerable.Range(0, 20))
            {
                var label = Label(i);
                Require(label is not null && label.CreatePatch().SequenceEqual(expected!.CreatePatch()),
                    "Dense-page late cells must keep the same clean contour in either order.");
            }
            Console.WriteLine($"PASS dense page: reverse={reverse}, charged={charged}/{budget}, 20/20 identical label patches.");
        }
    }

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    private static void HaloOwnership()
    {
        const int width = 160, height = 200;
        var text = new Rectangle(50, 50, 60, 100);
        var area = Rectangle.Inflate(text, 6, 6);
        foreach (bool through in new[] { false, true })
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(Rectangle box, byte shade)
            {
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = shade;
            }
            for (int y = 60; y < 140; y += 25)
            {
                Paint(new Rectangle(70, y, 3, 16), 0);
                Paint(new Rectangle(70, y + 6, 16, 3), 0);
            }
            // Pale scan noise bridges an interrupted connector and the aligned glyph stems.
            Paint(new Rectangle(70, 0, 3, 44), 0);
            Paint(new Rectangle(70, 156, 3, 44), 0);
            for (int y = 44; y < 156; y++)
                if (pixels[(y * width + 71) * 4] == 255) Paint(new Rectangle(70, y, 3, 1), 254);
            if (through) Paint(new Rectangle(70, 0, 3, height), 0);
            var paper = new ErasedLettering(area, Array.Empty<byte>(), System.Windows.Media.Colors.Black,
                null, System.Windows.Media.Colors.White, true);
            var patch = new byte[area.Width * area.Height * 4];
            var owned = new bool[area.Width * area.Height];
            for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
            {
                int i = (y - area.Top) * area.Width + x - area.Left;
                pixels.AsSpan((y * width + x) * 4, 4).CopyTo(patch.AsSpan(i * 4));
                owned[i] = text.Contains(x, y) && pixels[(y * width + x) * 4] == 0;
            }
            var repaired = LetteringEraser.RepairResidue(pixels, width, text, area, patch, paper, false,
                Array.Empty<Rectangle>(), default, includeOuterHalo: true, ownedLettering: owned);
            int sample = ((65 - area.Top) * area.Width + 71 - area.Left) * 4;
            Require(repaired[sample] == (through ? 0 : 255), "Owned stems must clean; independent through-lines must survive.");
            Console.WriteLine($"PASS halo ownership: through={through}; stem={repaired[sample]}.");
        }
    }

    private static void Saved(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        int failures = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            try
            {
                var bitmap = new FormatConvertedBitmap(new BitmapImage(new Uri(item.GetProperty("image").GetString()!)),
                    PixelFormats.Bgra32, null, 0);
                int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
                var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
                byte[]? before = null;
                if (item.TryGetProperty("before", out var savedCover))
                {
                    var old = new FormatConvertedBitmap(new BitmapImage(new Uri(savedCover.GetString()!)), PixelFormats.Bgra32, null, 0);
                    Require(old.PixelWidth == width && old.PixelHeight == height, "Saved source and cover dimensions differ.");
                    before = new byte[pixels.Length]; old.CopyPixels(before, width * 4, 0);
                }
                Rectangle Box(JsonElement value) { var v = value.EnumerateArray().Select(n => n.GetInt32()).ToArray(); return new(v[0], v[1], v[2], v[3]); }
                var text = Box(item.GetProperty("region"));
                var owners = item.GetProperty("owners").EnumerateArray().Select(Box).ToArray();
                var image = new Rectangle(0, 0, width, height);
                var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, text,
                    item.TryGetProperty("mask", out var mask) ? Box(mask) : Rectangle.Intersect(image, Rectangle.Inflate(text, 6, 6)));
                int sx = Math.Max(96, Math.Max(text.Width, text.Height)), sy = Math.Max(96, text.Height);
                var search = Rectangle.Intersect(image, Rectangle.Inflate(text, sx, sy));
                while (!SourceCover.IsWithinBudget(search))
                { sx /= 2; sy /= 2; search = Rectangle.Intersect(image, Rectangle.Inflate(text, sx, sy)); }
                int charged = 0;
                var plan = SourceCover.TryCreateBubble(pixels, width, height, text, search, footprint, owners,
                    n => { charged += n; return true; }, default);
                if (plan is not null && footprint is not null) plan = plan.IncludeFootprint(footprint, text, _ => { }, default);
                string kind = plan is null ? "sampled" : "container";
                plan ??= footprint;
                if (plan is not null)
                {
                    plan = plan.Excluding(owners.Where(r => r != text).Select(r => (r, (SourceCoverPlan?)null)).ToArray(), _ => { }, default);
                    Console.WriteLine($"PROOF {id}: footprint={footprint?.FootprintBounds}, contour={plan?.FootprintBounds}, complete={plan?.ContainsLettering(pixels, width, text, _ => { }, default, true)}, contains-footprint={footprint is not null && plan?.ContainsFootprint(footprint, _ => { }, default) == true}");
                }
                var paper = LetteringEraser.Erase(pixels, width, height, text, default);
                Console.WriteLine($"PAPER {id}: flat={paper?.FlatBackground}, noise={paper?.PaperNoise}, background={paper?.Background}");
                Rectangle bounds;
                byte[] patch;
                if (plan is not null) { bounds = plan.FootprintBounds; patch = plan.CreatePatch(); }
                else if (paper is not null) { kind = "eraser"; bounds = paper.Bounds; patch = paper.Patch; }
                else throw new InvalidOperationException("No source-backed cleanup qualified.");
                if (paper is { FlatBackground: true }) patch = LetteringEraser.RepairResidue(pixels, width, text, bounds,
                    patch, paper, false, owners.Where(r => r != text).ToArray(), default);
                var output = (byte[])pixels.Clone();
                for (int y = bounds.Top; y < bounds.Bottom; y++) for (int x = bounds.Left; x < bounds.Right; x++)
                {
                    int i = ((y - bounds.Top) * bounds.Width + x - bounds.Left) * 4;
                    if (patch[i + 3] == 255) patch.AsSpan(i, 4).CopyTo(output.AsSpan((y * width + x) * 4));
                }
                int remaining = 0, original = 0, previous = 0, paleBefore = 0, paleAfter = 0;
                int paperRemaining = 0;
                foreach (var box in item.GetProperty("lettering").EnumerateArray().Select(Box))
                    for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    {
                        int at = (y * width + x) * 4;
                        if (pixels[at] < 192)
                        {
                            original++; if (output[at] < 192) remaining++;
                            if (before is not null && before[at] < 192) previous++;
                            if (paper is not null && paper.Bounds.Contains(x, y)
                                && paper.Patch[((y - paper.Bounds.Top) * paper.Bounds.Width + x - paper.Bounds.Left) * 4] < 192) paperRemaining++;
                        }
                        else if (pixels[at] < 255)
                        {
                            if (before is not null && before.AsSpan(at, 3).SequenceEqual(pixels.AsSpan(at, 3))) paleBefore++;
                            if (output.AsSpan(at, 3).SequenceEqual(pixels.AsSpan(at, 3))) paleAfter++;
                        }
                    }
                var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, output, width * 4);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(result));
                using (var stream = File.Create(Path.Combine(Path.GetDirectoryName(manifest)!, id + ".png"))) encoder.Save(stream);
                Console.WriteLine($"SAVED {id}: {kind}, bounds={bounds}, charged={charged}, source-dark={original}, saved-dark={previous}->{remaining}, unchanged-pale={paleBefore}->{paleAfter}, eraser-left={paperRemaining}");
                Require(remaining <= item.GetProperty("maxRemaining").GetInt32(), id + ": owned lettering remains.");
                if (item.TryGetProperty("paperSamples", out var paperSamples))
                    foreach (var sample in paperSamples.EnumerateArray())
                    {
                        int at = (sample[1].GetInt32() * width + sample[0].GetInt32()) * 4;
                        Require(output[at] == sample[2].GetInt32(), id + ": supported paper sample retains residue.");
                    }
                if (item.TryGetProperty("kind", out var expected)) Require(kind == expected.GetString(), id + ": cover class changed.");
                if (item.TryGetProperty("preserve", out var preserved))
                    foreach (var box in preserved.EnumerateArray().Select(Box))
                        for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                            Require(output.AsSpan((y * width + x) * 4, 4).SequenceEqual(pixels.AsSpan((y * width + x) * 4, 4)),
                                id + $": protected art changed at {x},{y}.");
            }
            catch (Exception error) { failures++; Console.Error.WriteLine(id + ": " + error.Message); }
        }
        Require(failures == 0, $"{failures} saved-pixel probes failed.");
    }

    private static void TerminalPunctuation()
    {
        const int width = 220, height = 220;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        void Paint(Rectangle box, byte shade)
        {
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = shade;
        }
        Paint(new Rectangle(0, 0, width, height), 0); Paint(new Rectangle(20, 20, 180, 180), 255);
        var text = new Rectangle(70, 55, 60, 95);
        foreach (int y in new[] { 60, 85, 110 })
        { Paint(new Rectangle(80, y, 3, 16), 0); Paint(new Rectangle(80, y + 5, 16, 3), 0); }
        Paint(new Rectangle(80, 138, 3, 14), 0); Paint(new Rectangle(80, 154, 3, 3), 0);
        Paint(new Rectangle(120, 154, 3, 3), 0);
        var plan = SourceCover.TryCreateBubble(pixels, width, height, text, new Rectangle(0, 0, width, height),
            null, new[] { text }, _ => true, default);
        Require(plan is not null && plan.Covers(81, 156) && !plan.Covers(121, 156),
            "The terminal stem must own its detached dot without absorbing a nearby unrelated mark.");
        Require(plan!.ContainsLettering(pixels, width, text, _ => { }, default, true),
            "Detached punctuation must not cut the qualified container's terminal lettering.");
        Console.WriteLine("PASS detached terminal punctuation and unrelated-mark control.");
    }

    private static void TransparentPaper()
    {
        const int width = 160, height = 160;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var bounds = new Rectangle(40, 40, 80, 80);
        var text = new Rectangle(50, 50, 60, 60);
        void Paint(Rectangle box, byte shade)
        {
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = shade;
        }
        Paint(new Rectangle(66, 66, 18, 23), 235);
        Paint(new Rectangle(70, 70, 3, 15), 0); Paint(new Rectangle(70, 75, 12, 3), 0);
        Paint(new Rectangle(100, 0, 2, height), 218);
        var patch = new byte[bounds.Width * bounds.Height * 4];
        var paper = new ErasedLettering(bounds, Array.Empty<byte>(), Colors.Black, null, Colors.White, true);
        var protectedArea = new Rectangle(67, 72, 1, 3);
        var result = LetteringEraser.RepairResidue(pixels, width, text, bounds, patch, paper, false,
            new[] { protectedArea }, default);
        int At(int x, int y) => ((y - bounds.Top) * bounds.Width + x - bounds.Left) * 4;
        Require(result[At(68, 74)] == 255 && result[At(68, 74) + 3] == 255,
            "An unpainted path to the patch edge must not protect owned lettering's pale halo.");
        Require(result[At(100, 74) + 3] == 0 && result[At(67, 74) + 3] == 0,
            "A source-backed contour opening and an explicit neighbor exclusion must remain transparent.");
        var cropped = new Rectangle(67, 67, 36, 19);
        var croppedResult = LetteringEraser.RepairResidue(pixels, width, text, cropped,
            new byte[cropped.Width * cropped.Height * 4], paper, false, new[] { protectedArea }, default);
        Require(croppedResult[((74 - cropped.Top) * cropped.Width + 68 - cropped.Left) * 4 + 3] == 255,
            "A halo reaching a cropped patch edge still needs independent exterior ink to be protected.");
        Require(croppedResult[((74 - cropped.Top) * cropped.Width + 100 - cropped.Left) * 4 + 3] == 0,
            "A genuine contour must remain open even when the patch is cropped around lettering.");
        Console.WriteLine("PASS transparent paper: pale lettering cleared; contour and neighbor exclusions retained.");
    }

    private static void ContourAndCaptureEdge()
    {
        foreach (bool clipped in new[] { false, true })
        {
            const int width = 120;
            int height = clipped ? 160 : 200;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(Rectangle box)
            {
                box.Intersect(new Rectangle(0, 0, width, height));
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = 0;
            }
            var text = new Rectangle(40, 60, 24, 100);
            foreach (int y in new[] { 70, 100, 145 })
            { Paint(new Rectangle(44, y, 3, 17)); Paint(new Rectangle(44, y + 7, 15, 3)); Paint(new Rectangle(56, y, 3, 17)); }
            var paper = LetteringEraser.Erase(pixels, width, height, text, default);
            Require(paper is { FlatBackground: true }, "Complete and capture-clipped glyphs with independent lettering must qualify.");
            for (int y = text.Top; y < Math.Min(height, 162); y++) for (int x = text.Left; x < text.Right; x++)
                Require(paper!.Patch[((y - paper.Bounds.Top) * paper.Bounds.Width + x - paper.Bounds.Left) * 4] == 255,
                    "Source-backed edge cleanup must reach every visible glyph pixel without a smear patch.");
        }
        {
            const int width = 240, height = 160;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(Rectangle box)
            {
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = 0;
            }
            var text = new Rectangle(40, 50, 140, 55);
            foreach (int x in new[] { 50, 75, 100, 130 })
            { Paint(new Rectangle(x, 70, 3, 24)); Paint(new Rectangle(x, 78, 20, 3)); Paint(new Rectangle(x + 17, 70, 3, 24)); }
            Paint(new Rectangle(150, 0, 3, 81)); Paint(new Rectangle(150, 78, 90, 3));
            var paper = LetteringEraser.Erase(pixels, width, height, text, default);
            Require(paper is { FlatBackground: true }, "A continued corner and independently supported lettering must qualify.");
            byte Pixel(int x, int y) => paper!.Patch[((y - paper.Bounds.Top) * paper.Bounds.Width + x - paper.Bounds.Left) * 4];
            Require(Pixel(131, 90) == 255 && Pixel(148, 90) == 255 && Pixel(151, 60) == 0 && Pixel(170, 79) == 0,
                "The joined glyph must clear while both sides of the frame corner remain intact.");
        }
        Console.WriteLine("PASS contour-adjacent cleanup and complete/capture-clipped glyph counterparts.");
    }
}
#endif
