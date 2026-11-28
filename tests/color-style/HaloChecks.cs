using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;

internal static partial class Program
{
    private static SourceCoverPlan? SampledHalo(byte[] source, int width, int height, Rectangle text, Rectangle area) =>
        (SourceCoverPlan?)typeof(SourceCover).GetMethod("TryCreateSampled", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { source, width, height, width * 4, text, area, default(System.Threading.CancellationToken) });

    private static bool CheckHalos(string[] args)
    {
        if (args.Length == 2 && args[0] == "--halo-covers") { CheckSavedHalos(args[1]); return true; }
        foreach (bool tinted in new[] { false, true })
        foreach (bool transpose in new[] { false, true })
        {
            const int size = 160;
            var ground = tinted ? System.Drawing.Color.FromArgb(239, 205, 91) : System.Drawing.Color.White;
            var pixels = new byte[size * size * 4];
            Rectangle Box(int x, int y, int w, int h) => transpose ? new(y, x, h, w) : new(x, y, w, h);
            void Paint(Rectangle box, int deviation)
            {
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                {
                    int at = (y * size + x) * 4;
                    pixels[at] = (byte)(ground.B - deviation); pixels[at + 1] = (byte)(ground.G - deviation);
                    pixels[at + 2] = (byte)(ground.R - deviation); pixels[at + 3] = 255;
                }
            }
            Paint(new Rectangle(0, 0, size, size), 0);
            var text = Box(50, 40, 60, 70);
            // Wide detached fringe extends past the OCR edge; a noise bridge must not own it as artwork.
            Paint(Box(47, 60, 14, 20), 12);
            Paint(Box(53, 63, 3, 14), 80);
            Paint(Box(75, 63, 3, 14), 80);
            Paint(Box(90, 63, 3, 14), 80);
            for (int x = 0; x < 47; x++) Paint(Box(x, 60, 1, 1), 1 + x % 8);
            for (int y = 0; y < size; y++) Paint(Box(62, y, 1, 1), y is 64 or 76 ? 1 : 6);
            var original = (byte[])pixels.Clone();
            var area = Rectangle.Inflate(text, 8, 8);
            var plan = SampledHalo(pixels, size, size, text, area);
            Require(plan is not null, "Sampled flat paper with sparse noise and crossing art must qualify.");
            var after = plan!.Apply(pixels, size, size, size * 4);
            int ghosts = 0, damaged = 0;
            var halo = Box(47, 60, 14, 20);
            for (int y = halo.Top; y < halo.Bottom; y++) for (int x = halo.Left; x < halo.Right; x++)
                if (after[(y * size + x) * 4] != ground.B) ghosts++;
            var art = Box(62, 0, 1, size);
            for (int y = art.Top; y < art.Bottom; y++) for (int x = art.Left; x < art.Right; x++)
                if (!after.AsSpan((y * size + x) * 4, 4).SequenceEqual(pixels.AsSpan((y * size + x) * 4, 4))) damaged++;
            Console.WriteLine($"HALO sampled tinted={tinted}, transpose={transpose}: ghosts={ghosts}, damaged-art={damaged}");
            Require(ghosts == 0 && damaged == 0, "Bounded sampled halos must clear without damaging faint crossing art.");
            var neighbor = Box(47, 60, 3, 20);
            var excluded = plan.Excluding(new[] { (neighbor, (SourceCoverPlan?)null) }, _ => { }, default)!.Apply(pixels, size, size, size * 4);
            for (int y = neighbor.Top; y < neighbor.Bottom; y++) for (int x = neighbor.Left; x < neighbor.Right; x++)
                Require(excluded.AsSpan((y * size + x) * 4, 4).SequenceEqual(pixels.AsSpan((y * size + x) * 4, 4)),
                    "Neighbor exclusions must retain an external halo owned by another caption.");
            Require(pixels.AsSpan().SequenceEqual(original), "Sampled halo qualification cannot mutate source pixels.");
        }
        foreach (bool tinted in new[] { false, true })
        {
            var ground = tinted ? System.Drawing.Color.FromArgb(239, 205, 91) : System.Drawing.Color.White;
            var source = Frame((x, y) => x is >= 17 and < 23 or >= 57 and < 63 && y >= 16 && y < 32
                ? System.Drawing.Color.FromArgb(ground.R - 2, ground.G - 2, ground.B - 2) : ground);
            DrawLettering(source, System.Drawing.Color.Black);
            var plan = SampledHalo(source, Width, Height, TextRegion, Permitted);
            Require(plan is not null, "Contaminated flank strips must retain qualified flat-paper lettering.");
            var after = plan!.Apply(source, Width, Height, Stride);
            int glyph = (20 * Width + 26) * 4;
            Require(after[glyph] == ground.B && after[glyph + 1] == ground.G && after[glyph + 2] == ground.R,
                "Independent white/tinted paper must replace contaminated flank interpolation for glyph pixels.");
        }
        CheckGradientCover();
        foreach (bool vertical in new[] { false, true })
        {
            var clean = Frame((x, y) =>
            {
                int shade = vertical ? 235 + y / 3 : 240 + x / 6;
                return System.Drawing.Color.FromArgb(shade, shade, shade);
            });
            var source = (byte[])clean.Clone();
            DrawLettering(source, System.Drawing.Color.Black);
            var plan = SampledHalo(source, Width, Height, TextRegion, Permitted);
            Require(plan is not null, "A shallow sampled gradient must qualify without becoming flat paper.");
            var after = plan!.Apply(source, Width, Height, Stride);
            foreach (int y in new[] { 18, 29 }) foreach (int x in new[] { 26, 51 })
                Require(Math.Abs(after[(y * Width + x) * 4] - clean[(y * Width + x) * 4]) <= 1,
                    "Shallow real gradients must retain sampled background levels at both ends of lettering.");
        }
        CheckSparseNoiseResidue();
        Console.WriteLine("PASS halos: sampled white/tinted paper, both axes, external fringe, neighbors, crossing art, contaminated strips and gradient control.");
        return args.Contains("--check-halos");
    }

    // Read private source and frozen cover files in place; never export their pixels.
    private static void CheckSavedHalos(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string name = item.GetProperty("id").GetString()!;
            byte[] Read(string property, out int width, out int height)
            {
                string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, item.GetProperty(property).GetString()!));
                var bitmap = new FormatConvertedBitmap(new BitmapImage(new Uri(path)), PixelFormats.Bgra32, null, 0);
                width = bitmap.PixelWidth; height = bitmap.PixelHeight;
                var result = new byte[width * height * 4]; bitmap.CopyPixels(result, width * 4, 0); return result;
            }
            var source = Read("image", out int w, out int h);
            var frozen = Read("cover", out int cw, out int ch);
            Require(w == cw && h == ch, "Saved source/cover dimensions must agree.");
            var r = item.GetProperty("region"); var region = new Rectangle(r[0].GetInt32(), r[1].GetInt32(), r[2].GetInt32(), r[3].GetInt32());
            var area = Rectangle.Intersect(Rectangle.Inflate(region, 8, 8), new Rectangle(0, 0, w, h));
            var plan = SampledHalo(source, w, h, region, area);
            Require(plan is not null, name + ": sampled path must qualify.");
            var after = plan!.Apply(source, w, h, w * 4);
            var paper = LetteringEraser.Erase(source, w, h, region, default);
            int Count(byte[] output, bool noiseOnly = false)
            {
                int count = 0;
                for (int y = region.Top; y < region.Bottom; y++) for (int x = region.Left; x < region.Right; x++)
                {
                    int at = (y * w + x) * 4, shade = (output[at] + output[at + 1] + output[at + 2]) / 3;
                    int contrast = paper is null ? 255 : Math.Max(Math.Abs(source[at] - paper.Background.B),
                        Math.Max(Math.Abs(source[at + 1] - paper.Background.G), Math.Abs(source[at + 2] - paper.Background.R)));
                    if (shade >= 192 && shade < 255 && output.AsSpan(at, 3).SequenceEqual(source.AsSpan(at, 3))
                        && (!noiseOnly || contrast <= paper!.PaperNoise)) count++;
                }
                return count;
            }
            int Damage(byte[] output)
            {
                int count = 0;
                foreach (var box in item.GetProperty("art").EnumerateArray())
                    for (int y = box[1].GetInt32(); y < box[3].GetInt32(); y++) for (int x = box[0].GetInt32(); x < box[2].GetInt32(); x++)
                    {
                        int at = (y * w + x) * 4;
                        if (source[at] <= 215 && source[at + 1] <= 215 && source[at + 2] <= 215
                            && output[at] >= 240 && output[at + 1] >= 240 && output[at + 2] >= 240) count++;
                    }
                return count;
            }
            string damage = item.GetProperty("art").GetArrayLength() == 0 ? "unannotated" : $"{Damage(frozen)}->{Damage(after)}";
            Console.WriteLine($"SAMPLED {name}: unchanged-pale={Count(frozen)}->{Count(after)}, retained-at-noise={Count(frozen, true)}, damaged-art={damage}, flat={paper?.FlatBackground}, noise={paper?.PaperNoise}");
            Require(Damage(after) <= Damage(frozen), name + ": sampled path must not add annotated art damage.");
        }
    }
}
