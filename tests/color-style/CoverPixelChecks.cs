using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;

internal static partial class Program
{
    private static void CheckPaperColumns()
    {
        const int width = 180, height = 260;
        var text = new Rectangle(70, 40, 24, 180);
        foreach (string scenario in new[] { "connected-ruby", "lateral-ruby", "exterior-fringe", "sampled-shortcut", "faint-fringe", "detached-ruby", "overlapping-ruby", "contaminated-edge" })
        {
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Paint(Rectangle bounds, byte value)
            {
                for (int y = bounds.Top; y < bounds.Bottom; y++) for (int x = bounds.Left; x < bounds.Right; x++)
                    for (int c = 0; c < 3; c++) pixels[(y * width + x) * 4 + c] = value;
            }
            for (int y = 44; y < 210; y += 24)
            {
                Paint(new Rectangle(69, y - 3, 24, 19), 249);
                Paint(new Rectangle(75, y, 12, 12), 20);
                if (scenario != "faint-fringe")
                    Paint(new Rectangle(scenario is "overlapping-ruby" or "connected-ruby" ? 93 : scenario == "lateral-ruby" ? 102 : scenario == "contaminated-edge" ? 95 : 98, y, 9, 12), 30);
            }
            if (scenario == "connected-ruby") Paint(new Rectangle(93, 80, 9, 40), 30);
            if (scenario == "lateral-ruby") Paint(new Rectangle(102, 80, 9, 12), 30);
            if (scenario == "exterior-fringe") Paint(new Rectangle(65, 80, 12, 12), 243);
            if (scenario == "sampled-shortcut") Paint(new Rectangle(98, 44, 9, 168), 255);
            var plan = SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4));
            Require(plan is { Classification: SourceCoverClass.Plain }, scenario + ": uniform paper must qualify.");
            var output = plan!.Apply(pixels, width, height, width * 4);
            if (scenario == "connected-ruby" || scenario == "lateral-ruby" || scenario == "exterior-fringe")
            {
                int x = scenario == "connected-ruby" ? 100 : scenario == "lateral-ruby" ? 110 : 65;
                Require(output[(85 * width + x) * 4] == 255, scenario + ": complete owned extent must be erased.");
            }
            for (int y = 38; y < 222; y++) for (int x = 68; x < (scenario == "faint-fringe" ? 96 : 109); x++)
                Require(output[(y * width + x) * 4] == 255 && output[(y * width + x) * 4 + 3] == 255,
                    scenario + $": opaque paper must replace faint lettering/ruby without a smear at {x},{y}.");
            Require(output.AsSpan(0, width * 20 * 4).SequenceEqual(pixels.AsSpan(0, width * 20 * 4)),
                "Painting remains local to the lettering.");
            if (scenario == "sampled-shortcut")
            {
                Paint(new Rectangle(65, 80, 2, 2), 243);
                Paint(new Rectangle(63, 83, 1, height - 83), 243);
                var fringe = SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4));
                Require(fringe is not null, "Fringe growth must not claim a later exterior component.");
                var cleaned = fringe!.Apply(pixels, width, height, width * 4);
                Require(cleaned[(80 * width + 65) * 4] == 255 && cleaned[(83 * width + 63) * 4] == 243,
                    "Clean a bounded detached fringe while preserving the adjacent pale exterior line, including its tip.");
            }
            Paint(new Rectangle(95, 42, 1, 1), 30);
            var guarded = SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4));
            Require(guarded is not null && guarded.Apply(pixels, width, height, width * 4)[(42 * width + 95) * 4] == 30,
                "An isolated unowned mark beside the box must survive complete paper treatment.");
            // A stroke the box cut off is lettering when the region's mask has it, and somebody else's mark when not.
            if (scenario != "sampled-shortcut") Paint(new Rectangle(64, 130, 4, 8), 30);   // there a pale line runs along it, out of the picture
            foreach (var mask in scenario == "sampled-shortcut" ? Array.Empty<Rectangle>() : new[] { text, Rectangle.Inflate(text, 8, 8) })
                Require(SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4), region: new TextRegion("text", text)
                    { StyleSupport = new OwnershipMask(mask, Enumerable.Repeat((byte)1, mask.Width * mask.Height).ToArray()) }) is { } cut
                    && cut.Apply(pixels, width, height, width * 4)[(133 * width + 65) * 4] == (mask == text ? 30 : 255),
                    "On open paper, too, a stroke just outside its box goes with its lettering exactly when the mask has it.");
            if (scenario != "sampled-shortcut") Paint(new Rectangle(64, 130, 4, 8), 255);
            var borderingArt = new Rectangle(122, 190, width - 122, height - 190);
            Paint(borderingArt, 30);
            var restricted = SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4));
            Require(restricted is not null, "Bordering art must not discard independently qualified local lettering support.");
            var restrictedOutput = restricted!.Apply(pixels, width, height, width * 4);
            for (int y = borderingArt.Top; y < borderingArt.Bottom; y++) for (int x = borderingArt.Left; x < borderingArt.Right; x++)
                Require(restrictedOutput.AsSpan((y * width + x) * 4, 4).SequenceEqual(pixels.AsSpan((y * width + x) * 4, 4)),
                    "Restricted lettering support must exclude detached bordering art.");
            Console.WriteLine("PASS paper-column pixels: " + scenario);
            for (int y = 0; y < height; y++) Paint(new Rectangle(80, y, 1, 1), 0);
            Require(SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4)) is null,
                "A stroke crossing the column and context must still reject paper qualification.");
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
                Paint(new Rectangle(x, y, 1, 1), (byte)((x + y) % 2 == 0 ? 255 : 220));
            Require(SourceCover.TryCreate(pixels, width, height, width * 4, text, Rectangle.Inflate(text, 4, 4)) is null,
                "Original screentone pixels must not qualify as uniform paper.");
        }
    }

    private static void CheckResidueRepair()
    {
        CheckSparseNoiseResidue();
        foreach (var ground in new[] { System.Drawing.Color.White, System.Drawing.Color.FromArgb(239, 205, 91) })
        foreach (int noise in new[] { 0, 1, 4, 6, 8 })
        {
            // A connected low-contrast compression grid must not connect every glyph to the image boundary.
            var source = Frame((x, y) => x % 6 == 0 || y % 6 == 0
                ? System.Drawing.Color.FromArgb(ground.R - noise, ground.G - noise, ground.B - noise) : ground);
            DrawLettering(source, System.Drawing.Color.FromArgb(38, 31, 24));
            // A faint source halo is much wider than the old one-pixel cover dilation.
            for (int y = 18; y < 28; y++) for (int x = 26; x < 48; x++)
                if (source[(y * Width + x) * 4] == ground.B)
                    Set(source, x, y, System.Drawing.Color.FromArgb(ground.R - 12, ground.G - 12, ground.B - 12));
            // Faint artwork also crosses the box. It stays separate from the enclosed halo by a column of paper.
            for (int y = 0; y < Height; y++)
                Set(source, 24, y, System.Drawing.Color.FromArgb(ground.R - 6, ground.G - 6, ground.B - 6));
            // A line crossing the text and its ring is protected art, not a glyph.
            for (int x = 0; x < Width; x++) Set(source, x, 16, System.Drawing.Color.Black);
            var reference = LetteringEraser.Erase(source, Width, Height, TextRegion, default);
            Require(reference is { FlatBackground: true }, "Original flat paper must qualify independently of its cleaned output.");
            Require(reference!.PaperNoise == noise, "The paper noise floor must follow its original supporting ring pixels.");
            var patch = (byte[])source.Clone();
            var bounds = new Rectangle(0, 0, Width, Height);
            var protectedArea = new Rectangle(31, 18, 2, 10);
            var repaired = LetteringEraser.RepairResidue(source, Width, TextRegion, bounds, patch, reference!,
                preserveUnchanged: false, new[] { protectedArea }, default);
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++)
            {
                int at = (y * Width + x) * 4;
                if (!TextRegion.Contains(x, y) || protectedArea.Contains(x, y) || y == 16 || x == 24)
                    Require(repaired.AsSpan(at, 4).SequenceEqual(source.AsSpan(at, 4)),
                        "Residue repair must preserve outside pixels, neighbors and strong or faint crossing artwork.");
            }
            int halo = (20 * Width + 29) * 4;
            Require(repaired[halo] == ground.B && repaired[halo + 1] == ground.G && repaired[halo + 2] == ground.R,
                "A source-correlated faint halo must disappear from the actual paper output.");
            Require(ReferenceEquals(repaired, LetteringEraser.RepairResidue(source, Width, TextRegion, bounds,
                repaired, reference!, false, new[] { protectedArea }, default)), "A clean output must be unchanged by a second pass.");
            Require(ReferenceEquals(patch, LetteringEraser.RepairResidue(source, Width, TextRegion, bounds,
                patch, reference! with { FlatBackground = false }, false, Array.Empty<Rectangle>(), default)),
                "Textured art without an independently qualified paper reference must never be flattened.");

            // A neighboring display's footprint can extend beyond its OCR box. Its transparent exclusion must survive
            // repair, including source-correlated pixels which otherwise look exactly like the local faint halo.
            var neighborFootprint = new Rectangle(29, 18, 5, 10);
            var permitted = Enumerable.Repeat(true, Width * Height).ToArray();
            var plan = new SourceCoverPlan(SourceCoverClass.Plain, bounds, bounds, bounds, permitted,
                (byte[])source.Clone(), Width * Height);
            var excluded = plan.Excluding(new[] { (neighborFootprint, (SourceCoverPlan?)null) }, _ => { }, default)!
                .CreatePatch();
            Require(excluded[halo + 3] == 0 && !protectedArea.Contains(29, 20),
                "The expanded neighbor fixture must exclude a pixel beyond its smaller OCR box.");
            var sourceOnly = LetteringEraser.RepairResidue(source, Width, TextRegion, bounds, excluded, reference!,
                false, new[] { protectedArea }, default);
            Require(sourceOnly[halo + 3] == 255,
                "Protecting only the OCR box would incorrectly make the excluded neighbor pixel opaque.");
            var footprintProtected = LetteringEraser.RepairResidue(source, Width, TextRegion, bounds, excluded, reference!,
                false, new[] { protectedArea, neighborFootprint }, default);
            for (int y = neighborFootprint.Top; y < neighborFootprint.Bottom; y++)
                for (int x = neighborFootprint.Left; x < neighborFootprint.Right; x++)
                {
                    int at = (y * Width + x) * 4;
                    Require(footprintProtected.AsSpan(at, 4).SequenceEqual(excluded.AsSpan(at, 4)),
                        "Residue repair must retain transparent exclusions across the full neighboring display footprint.");
                }

            var inpaint = (byte[])source.Clone();
            int glyph = (20 * Width + 26) * 4;
            for (int c = 0; c < 3; c++) inpaint[glyph + c] = (byte)((source[glyph + c] + (c == 0 ? ground.B : c == 1 ? ground.G : ground.R)) / 2);
            var restored = LetteringEraser.RepairResidue(source, Width, TextRegion, bounds, inpaint, reference!,
                true, Array.Empty<Rectangle>(), default);
            Require(restored[glyph] == ground.B && restored[halo] == source[halo],
                "Patch residue must clear changed source strokes while unchanged protected pixels remain intact.");
        }
    }

    private static void CheckSparseNoiseResidue()
    {
        var failures = new System.Collections.Generic.List<string>();
        foreach (string crossingArt in new[] { "attenuated", "continuous", "none" })
        {
            var source = Frame((_, _) => System.Drawing.Color.White);
            DrawLettering(source, System.Drawing.Color.Black);
            for (int y = 18; y < 28; y++) for (int x = 26; x < 48; x++)
                if (source[(y * Width + x) * 4] == 255)
                    Set(source, x, y, System.Drawing.Color.FromArgb(243, 243, 243));
            // Sparse nonuniform noise joins the accepted glyph's halo to the context edge.
            for (int x = 0; x < 26; x++)
            {
                int value = 255 - (1 + x % 8);
                Set(source, x, 17, System.Drawing.Color.FromArgb(value, value, value));
            }
            if (crossingArt != "none")
                for (int y = 0; y < Height; y++)
                {
                    int shade = crossingArt == "attenuated" && y is 19 or 29 ? 254 : 249;
                    Set(source, 24, y, System.Drawing.Color.FromArgb(shade, shade, shade));
                }
            var reference = LetteringEraser.Erase(source, Width, Height, TextRegion, default);
            Require(reference is { FlatBackground: true, PaperNoise: 0 },
                "Sparse noise must reproduce independently qualified paper with a zero measured noise floor.");
            var repaired = LetteringEraser.RepairResidue(source, Width, TextRegion,
                new Rectangle(0, 0, Width, Height), (byte[])source.Clone(), reference!, false,
                Array.Empty<Rectangle>(), default);
            int damaged = 0, ghosts = 0;
            if (crossingArt != "none")
                for (int y = 0; y < Height; y++)
                    if (!repaired.AsSpan((y * Width + 24) * 4, 4).SequenceEqual(source.AsSpan((y * Width + 24) * 4, 4))) damaged++;
            for (int y = 18; y < 28; y++) for (int x = 26; x < 48; x++)
                if (source[(y * Width + x) * 4] == 243 && repaired[(y * Width + x) * 4] != 255) ghosts++;
            Console.WriteLine($"B1 sparse-noise/{crossingArt}: ghost-pixels={ghosts}, damaged-art={damaged}");
            if (damaged != 0) failures.Add(crossingArt + ": six-level crossing art must survive sparse-noise halo repair, including antialiased weak points.");
            if (ghosts != 0) failures.Add(crossingArt + ": sparse nonuniform 1-8-level noise must not protect the accepted lettering's wide halo.");
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void CheckUnclaimedContainerInk()
    {
        bool Inside(int x, int y, int inset) => Math.Pow((x - 40d) / (14 - inset), 2)
            + Math.Pow((y - 13d) / (11 - inset), 2) <= 1
            || Math.Pow((x - 40d) / (27 - inset), 2) + Math.Pow((y - 31d) / (15 - inset), 2) <= 1;
        var source = Frame((x, y) => Inside(x, y, 2) ? System.Drawing.Color.White
            : Inside(x, y, 0) ? System.Drawing.Color.Black : System.Drawing.Color.Gray);
        for (int y = 26; y < 34; y++) foreach (int x in new[] { 33, 34, 35, 44, 45, 46 })
            Set(source, x, y, System.Drawing.Color.Black);
        foreach (int top in new[] { 7, 12, 17 })
            for (int y = top; y < top + 2; y++) for (int x = 39; x < 41; x++)
                Set(source, x, y, System.Drawing.Color.Black);
        var original = (byte[])source.Clone();
        var text = new Rectangle(24, 23, 32, 14);
        var punctuation = new Rectangle(38, 6, 5, 14);
        foreach (bool claimed in new[] { false, true })
        {
            var plan = SourceCover.TryCreateBubble(source, Width, Height, text,
                new Rectangle(0, 0, Width, Height), null,
                claimed ? new[] { text, punctuation } : new[] { text }, _ => true, default);
            Require(plan is not null && plan.Covers(34, 29), "Known lettering must retain its container cover.");
            var result = plan!.Apply(source, Width, Height, Stride);
            Require(result[(29 * Width + 34) * 4] == 255, "The lower lobe's lettering must be reconstructed.");
            foreach (int top in new[] { 7, 12, 17 })
                for (int y = top; y < top + 2; y++) for (int x = 39; x < 41; x++)
                {
                    int at = (y * Width + x) * 4;
                    Require(claimed ? result[at] == 255 : result.AsSpan(at, 4).SequenceEqual(source.AsSpan(at, 4)),
                        "A container must preserve unclaimed punctuation; independently claimed punctuation can be covered.");
                }
            Require(plan.CoversRow(37, 12, 8) == claimed,
                "Preserved punctuation must also be excluded from caption placement space.");
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++)
                if (!Inside(x, y, 2))
                {
                    int at = (y * Width + x) * 4;
                    Require(result.AsSpan(at, 4).SequenceEqual(source.AsSpan(at, 4)),
                        "Container recovery must preserve its outline and surrounding artwork.");
                }
        }
        var upperText = new Rectangle(38, 6, 5, 9);
        // In line with the two dots above it the third is the next of their row; beside that line it is unknown ink.
        var beside = (byte[])source.Clone();
        for (int y = 17; y < 19; y++) for (int x = 39; x < 41; x++)
        { Set(beside, x, y, System.Drawing.Color.White); Set(beside, x + 5, y, System.Drawing.Color.Black); }
        SourceCoverPlan? Joined(byte[] page) => SourceCover.TryCreateBubble(page, Width, Height, Rectangle.Union(text, upperText),
            new Rectangle(0, 0, Width, Height), null, new[] { text, upperText }, _ => true, default);
        Require(Joined(beside) is { } joined && joined.Covers(39, 7) && joined.Covers(34, 29) && !joined.Covers(44, 17),
            "A passage's union rectangle must not claim unknown ink in the gap between its actual source regions.");
        Require(Joined(source) is { } row && row.Covers(39, 17), "The next dot of a row goes with it, across the edge of its box too.");
        Require(source.AsSpan().SequenceEqual(original), "Container qualification must not mutate the captured source.");
        CheckSupportedContainerStems();
        CheckUnclaimedFringeCompleteness();
        CheckClippedLettering();
    }

    private static void CheckUnclaimedFringeCompleteness()
    {
        foreach (int scale in new[] { 1, 2 })
        foreach (bool transpose in new[] { false, true })
        {
            int width = 128 * scale, height = width;
            var pixels = new byte[width * height * 4];
            for (int at = 3; at < pixels.Length; at += 4) pixels[at] = 255;
            Rectangle Area(int x, int y, int w, int h) => transpose
                ? new Rectangle(y * scale, x * scale, h * scale, w * scale)
                : new Rectangle(x * scale, y * scale, w * scale, h * scale);
            void Fill(Rectangle area, byte shade)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
                { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; }
            }
            Fill(Area(12, 12, 104, 104), 255);
            foreach (int x in new[] { 36, 44, 52 }) Fill(Area(x, 40, 3, 16), 0);
            Fill(Area(77, 60, 6, 3), 0);
            var text = Area(32, 32, 48, 48);
            // Keep the mark narrow at both scales; compact solid islands are a separate artwork rejection case.
            var unclaimed = Area(82, 42, 2, 4);
            Fill(unclaimed, 0);
            var plan = SourceCover.TryCreateBubble(pixels, width, height, text,
                new Rectangle(0, 0, width, height), null, new[] { text }, _ => true, default);
            Require(plan is not null && plan.ContainsLettering(pixels, width, text, _ => { }, default, contour: true),
                "Preserved punctuation beside fully covered lettering cannot invalidate that lettering's qualified container.");
            Require(!plan!.CoversRow(unclaimed.Left, unclaimed.Top, unclaimed.Width),
                "Unclaimed fringe ink remains excluded from caption placement even when the owner's lettering is complete.");
            var result = plan.Apply(pixels, width, height, width * 4);
            for (int y = unclaimed.Top; y < unclaimed.Bottom; y++) for (int x = unclaimed.Left; x < unclaimed.Right; x++)
            {
                int at = (y * width + x) * 4;
                Require(result.AsSpan(at, 4).SequenceEqual(pixels.AsSpan(at, 4)),
                    "Completeness must not authorize erasing unclaimed neighboring ink.");
            }
            var incomplete = plan.Excluding(new[] { (Area: Area(44, 40, 3, 16), Cover: (SourceCoverPlan?)null) },
                _ => { }, default);
            Require(incomplete is not null && !incomplete.ContainsLettering(pixels, width, text, _ => { }, default, contour: true),
                "Missing a known glyph still makes the owner's container incomplete.");
            var overhang = Area(80, 60, 3, 3);
            Require(!text.IntersectsWith(overhang) && plan.CoversRow(overhang.Left, overhang.Top, overhang.Width),
                "The connected glyph's overhang must start covered and lie wholly outside its detected text region.");
            var clipped = plan.Excluding(new[] { (Area: overhang, Cover: (SourceCoverPlan?)null) }, _ => { }, default);
            Require(clipped is not null && !clipped.ContainsLettering(pixels, width, text, _ => { }, default, contour: true),
                "Missing only an external overhang still makes a glyph connected to owned lettering incomplete.");
            // The same overhang lying in the next lobe of one passage: that lobe's cover erases it.
            var lobe = transpose ? Rectangle.FromLTRB(0, 0, width, overhang.Top) : Rectangle.FromLTRB(0, 0, overhang.Left, height);
            var parted = plan.Within(lobe, _ => { }, default);
            Require(parted is not null && !parted.ContainsLettering(pixels, width, text, _ => { }, default, contour: true)
                && parted.ContainsLettering(pixels, width, text, _ => { }, default, contour: true, lobe: lobe),
                "A glyph crossing into the next lobe of its passage leaves this lobe complete; with no lobe it stays incomplete.");
            Require(!incomplete!.Within(lobe, _ => { }, default)!.ContainsLettering(pixels, width, text, _ => { }, default, contour: true, lobe: lobe),
                "A lobe still misses a known glyph that lies wholly inside it.");
        }
    }

    private static void CheckClippedLettering()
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
        // A stroke cut off by the box, a mark farther out right above it, a ruled line, and a spur of the outline with a piece at its corner.
        Paint(new Rectangle(131, 88, 5, 3), 0); Paint(new Rectangle(133, 82, 3, 4), 0); Paint(new Rectangle(25, 104, 170, 3), 0);
        Paint(new Rectangle(133, 20, 2, 30), 0); Paint(new Rectangle(131, 50, 2, 3), 0);
        SourceCoverPlan? Cover(Rectangle lettering) => SourceCover.TryCreateBubble(pixels, width, height, text,
            new Rectangle(0, 0, width, height), null, new[] { text }, _ => true, default, region: new TextRegion("text", text)
            { StyleSupport = new OwnershipMask(lettering, Enumerable.Repeat((byte)1, lettering.Width * lettering.Height).ToArray()) });
        var mask = new Rectangle(68, 30, 102, 150);
        var detected = Cover(mask);
        Require(detected is not null && detected.Covers(133, 89),
            "A stroke one pixel outside its box, under the lettering mask, must go with its lettering, whatever is put back beside it.");
        Require(!detected!.Covers(100, 105) && !detected.Covers(135, 84) && !detected.Covers(131, 51),
            "A ruled line through the box, a mark farther away and a corner-joined piece of the outline must stay, whatever the mask covers.");
        Require(Cover(text) is { } boxed && !boxed.Covers(133, 89), "Ink outside both the box and the mask must stay.");
        Paint(new Rectangle(25, 104, 170, 3), 255);
        var bracket = new[] { new Rectangle(64, 50, 1, 105), new Rectangle(64, 50, 21, 1), new Rectangle(64, 154, 21, 1) };
        foreach (var side in bracket) Paint(side, 0);
        Require(Cover(mask) is { } bracketed && !bracketed.Covers(64, 70),
            "A bracket drawn around the lettering must stay: the lettering inside its rectangle is not its own ink.");
        foreach (var side in bracket) Paint(side, 255);
        Paint(new Rectangle(50, 104, 100, 3), 0);
        Require(Cover(mask) is { } crossed && !crossed.Covers(133, 89),
            "A cover that fills a shorter ruled line with the lettering must stay incomplete.");
        Paint(new Rectangle(50, 104, 100, 3), 255);
        // The box ends before the third dot of a row, and the mask does not have it. Dots this small are crosses on the page.
        foreach (int y in new[] { 132, 142, 152, 172 }) { Paint(new Rectangle(116, y, 1, 3), 0); Paint(new Rectangle(115, y + 1, 3, 1), 0); }
        // Pieces half as tall as the letters, one step after the other.
        foreach (int y in new[] { 117, 134, 151 }) { Paint(new Rectangle(98, y, 4, 9), 0); Paint(new Rectangle(96, y + 3, 9, 3), 0); }
        var dotted = Cover(text);
        Require(dotted?.Covers(116, 153) == true, "The next dot of a row goes with its lettering.");
        Require(!dotted!.Covers(116, 173), "A dot farther on than the next step of the row stays.");
        Require(dotted.Covers(100, 138) && !dotted.Covers(100, 155), "A piece half as tall as the letters is no dot of their row.");
    }

    private static void CheckSupportedContainerStems()
    {
        foreach (int scale in new[] { 1, 2 })
        foreach (bool neck in new[] { false, true })
        foreach (int glyph in new[] { 0, 1, 2, 3 })
        {
            int offset = scale == 1 ? 0 : 17, width = 160 * scale + offset, height = 180 * scale + offset;
            var pixels = new byte[width * height * 4];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            Rectangle Area(int x, int y, int w, int h) => new(x * scale + offset, y * scale + offset, w * scale, h * scale);
            void Fill(Rectangle area, byte shade)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = shade;
                }
            }
            if (neck)
            {
                Fill(Area(40, 20, 60, 45), 255); Fill(Area(65, 65, 10, 10), 255); Fill(Area(20, 75, 100, 85), 255);
            }
            else Fill(Area(20, 20, 100, 140), 255);
            if (glyph == 0)
                foreach (int x in new[] { 60, 80 }) Fill(Area(x, 80, 3, 35), 0);
            else if (glyph == 1)
            {
                Fill(Area(55, 80, 35, 35), 0); Fill(Area(58, 83, 29, 29), 255);
            }
            else if (glyph == 2) Fill(Area(65, 80, 4, 60), 0);
            else { Fill(Area(60, 80, 3, 12), 0); Fill(Area(80, 45, 4, 12), 0); }
            Fill(Area(60, 45, 4, 12), 0);
            Fill(Area(90, 43, 1, 10), 0); Fill(Area(97, 43, 1, 10), 0); Fill(Area(90, 52, 8, 1), 0);
            var text = Area(50, 78, 50, 45);
            var search = new Rectangle(0, 0, width, height);
            var plan = SourceCover.TryCreateBubble(pixels, width, height, text, search, null, new[] { text }, _ => true, default);
            int knownX = glyph == 1 ? 56 : glyph == 2 ? 66 : 61;
            Require(plan is not null && plan.Covers(knownX * scale + offset, 90 * scale + offset),
                "Known strokes must remain covered in both simple and joined containers.");
            Require(plan!.Covers(61 * scale + offset, 50 * scale + offset) == !neck,
                $"A cropped stem needs matching stroke or collinear continuation evidence in its lobe, at scale {scale}, glyph {glyph}.");
            Require(!plan.Covers(90 * scale + offset, 46 * scale + offset), "A hollow decoration is not a supported lettering stem.");
            if (glyph == 3) Require(!plan.Covers(81 * scale + offset, 50 * scale + offset),
                "A similarly near but off-axis fragment needs independent support beyond a single short stem.");
            if (!neck)
            {
                var upper = Area(50, 25, 50, 15);
                Fill(Area(80, 28, 3, 8), 0);
                var gap = SourceCover.TryCreateBubble(pixels, width, height, Rectangle.Union(text, upper), search,
                    null, new[] { text, upper }, _ => true, default);
                Require(gap is not null && !gap.Covers(61 * scale + offset, 50 * scale + offset),
                    "Even a matching stem in the gap between independently claimed regions must stay unclaimed.");
                var neighbor = Area(50, 40, 50, 20);
                Fill(Area(80, 45, 3, 12), 0); Fill(Area(60, 23, 4, 12), 0);
                var pending = SourceCover.TryCreateBubble(pixels, width, height, text, search, null,
                    new[] { text, neighbor }, _ => true, default);
                Require(pending is not null && !pending.Covers(61 * scale + offset, 28 * scale + offset),
                    "A neighboring passage's stems must not authorize erasure of its undetected extension before that passage is ready.");
                if (glyph == 1)
                {
                    Fill(Area(20, 20, 100, 140), 255);
                    Fill(Area(50, 80, 50, 50), 0); Fill(Area(60, 90, 30, 30), 255);
                    Fill(Area(73, 95, 3, 15), 0); Fill(Area(60, 45, 4, 12), 0);
                    var nested = SourceCover.TryCreateBubble(pixels, width, height, text, search, null,
                        new[] { text }, _ => true, default);
                    Require(nested is not null && !nested.Covers(61 * scale + offset, 50 * scale + offset),
                        "One short stem inside a connected glyph must not count twice as independent recovery evidence.");
                }
            }
        }
        CheckSparseContainerStems();
    }

    private static void CheckSparseContainerStems()
    {
        foreach (int scale in new[] { 1, 2 })
        {
            int offset = scale == 1 ? 0 : 13, width = 220 * scale + offset, height = 460 * scale + offset;
            var pixels = new byte[width * height * 4];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            Rectangle Area(int x, int y, int w, int h) => new(x * scale + offset, y * scale + offset, w * scale, h * scale);
            void Fill(Rectangle area, byte shade)
            {
                for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
                {
                    int at = (y * width + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = shade;
                }
            }
            Fill(Area(40, 20, 120, 420), 255);
            foreach (int x in new[] { 85, 115 }) foreach (int y in new[] { 285, 330, 375 })
                Fill(Area(x, y, 3, 10), 0);
            Fill(Area(100, 190, 3, 12), 0); Fill(Area(100, 60, 3, 12), 0); Fill(Area(105, 160, 1, 1), 0);
            var text = Area(70, 270, 60, 120);
            var plan = SourceCover.TryCreateBubble(pixels, width, height, text, new Rectangle(0, 0, width, height),
                null, new[] { text }, _ => true, default);
            Require(plan is not null, $"The sparse-lettering container must fit the existing qualification gates at scale {scale}.");
            Require(plan!.Covers(101 * scale + offset, 195 * scale + offset),
                "Sparse source lettering must support a cropped stem using its column scale, rather than individual stroke height.");
            Require(!plan.Covers(101 * scale + offset, 65 * scale + offset),
                "A matching but distant unrelated stem must remain beyond the source owner's bounded reach.");
            Require(!plan.Covers(105 * scale + offset, 160 * scale + offset),
                "Sparse stem recovery must not absorb compact unclaimed punctuation.");
        }
    }

    private static void CheckEdgeLetteringAndArt()
    {
        CheckProtectedLettering();
        var text = new Rectangle(23, 16, 34, 24);
        byte[] source = Frame((x, y) => x < 14 || x >= 66 || y < 8 || y >= 42
            ? System.Drawing.Color.Black : System.Drawing.Color.White);
        DrawLettering(source, System.Drawing.Color.Black);
        for (int y = 35; y <= 42; y++) for (int x = 30; x < 34; x++) Set(source, x, y, System.Drawing.Color.Black);
        var plan = SourceCover.TryCreateBubble(source, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => true, default);
        Require(plan is not null && plan.Covers(31, 39) && !plan.Covers(31, 42),
            "Lettering touching a container edge must be recovered up to, but never across, the contour.");
        Require(SourceCover.TryCreateBubble(source, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => false, default) is null, "An exhausted flood budget must stop qualification.");
        int inspected = 0;
        var open = SourceCover.TryCreateBubble(Frame((x, y) => System.Drawing.Color.White), Width, Height,
            text, new Rectangle(0, 0, Width, Height), null, new[] { text }, n => { inspected += n; return true; },
            default, sealGaps: true);
        Require(open is null && inspected > 0 && inspected < Width * Height,
            "An escaped flood must charge inspected pixels, not unused search space.");
        var colored = (byte[])source.Clone();
        for (int y = 12; y < 36; y++) Set(colored, 64, y, System.Drawing.Color.FromArgb(210, 225, 250));
        var coloredPlan = SourceCover.TryCreateBubble(colored, Width, Height, text, new Rectangle(0, 0, Width, Height), null,
            new[] { text }, _ => true, default);
        Require(coloredPlan is null || !coloredPlan.Covers(64, 20),
            "Narrow colored artwork outside lettering must not be flattened into white container paper.");
        var clipped = coloredPlan?.Within(new Rectangle(14, 8, 48, 34), _ => { }, default);
        Require(clipped is not null && clipped.ContainsLettering(colored, Width, text, _ => { }, default, contour: true),
            "Artwork excluded from this lobe must not disqualify its lettering cover.");

        bool Interior(int x, int y) => x > 10 && x < 70 && y > 4 && y < 44
            && !(x <= 38 && y >= 8 + (x - 10) * 19.0 / 28 && y <= 20 + (x - 10) * 7.0 / 28);
        var jagged = Frame((x, y) => Interior(x, y)
            && Enumerable.Range(-1, 3).All(dx => Enumerable.Range(-1, 3).All(dy => Interior(x + dx, y + dy)))
            || !Interior(x, y) ? System.Drawing.Color.White : System.Drawing.Color.Black);
        for (int y = 14; y < 36; y++) for (int x = 50; x < 54; x++) Set(jagged, x, y, System.Drawing.Color.Black);
        var jaggedText = new Rectangle(20, 10, 40, 28);
        var jaggedPlan = SourceCover.TryCreateBubble(jagged, Width, Height, jaggedText, new Rectangle(0, 0, Width, Height),
            null, new[] { jaggedText }, _ => true, default);
        Require(jaggedPlan is not null && jaggedPlan.Covers(51, 18) && !jaggedPlan.Covers(39, 27)
            && jaggedPlan.ContainsLettering(jagged, Width, jaggedText, _ => { }, default, contour: true),
            "Recovering edge lettering must retain an inward outline tip between two paper spans.");

        var shortText = new Rectangle(23, 10, 34, 16);
        var lowerArt = Frame((x, y) => x < 14 || x >= 66 || y < 6 || y >= 44
            || x >= 30 && x < 34 && (y >= 35 || y >= 13 && y < 22)
            ? System.Drawing.Color.Black : System.Drawing.Color.White);
        var shortPlan = SourceCover.TryCreateBubble(lowerArt, Width, Height, shortText,
            new Rectangle(0, 0, Width, Height), null, new[] { shortText }, _ => true, default);
        Require(shortPlan is not null && shortPlan.Covers(31, 17) && !shortPlan.Covers(31, 37),
            "Lettering recovery must not extend its source-width strip into dark art below the text fringe.");

        var clippedText = new Rectangle(28, 8, 20, 26);
        var clippedGlyph = Frame((x, y) => x < 10 || x >= 70 || y < 4 || y >= 44
            ? System.Drawing.Color.FromArgb(25, 26, 26)
            : x >= 33 && (x < 39 && y >= 29 || x < 35 && y >= 12 && y < 22)
                ? System.Drawing.Color.FromArgb(130, 124, 80) : System.Drawing.Color.White);
        Set(clippedGlyph, 35, 41, System.Drawing.Color.FromArgb(255, 255, 100));
        var edgePlan = SourceCover.TryCreateBubble(clippedGlyph, Width, Height, clippedText,
            new Rectangle(0, 0, Width, Height), null, new[] { clippedText }, _ => true, default);
        Require(edgePlan is not null && edgePlan.Covers(34, 42) && !edgePlan.Covers(35, 41) && !edgePlan.Covers(34, 44)
            && edgePlan.ContainsLettering(clippedGlyph, Width, clippedText, _ => { }, default, contour: true),
            $"A clipped glyph keeps its tinted core, bright decoration and the captured content boundary distinct: {edgePlan?.FootprintBounds}; ink={edgePlan?.Covers(34, 42)}, decoration={edgePlan?.Covers(35, 41)}, boundary={edgePlan?.Covers(34, 44)}, complete={edgePlan?.ContainsLettering(clippedGlyph, Width, clippedText, _ => { }, default, contour: true)}.");
        var localBalloon = (byte[])clippedGlyph.Clone();
        for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++)
            if (x < 9 || x >= 71 || y >= 45) Set(localBalloon, x, y, System.Drawing.Color.White);
        var localPlan = SourceCover.TryCreateBubble(localBalloon, Width, Height, clippedText,
            new Rectangle(0, 0, Width, Height), null, new[] { clippedText }, _ => true, default);
        Require(localPlan is not null && !localPlan.Covers(34, 42),
            "A fully visible balloon near the capture bottom must keep its attached outline/art below the lettering fringe.");

        const int width = 180, height = 200;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            bool glyph = x >= 50 && x < 90 && y >= 45 && y < 125 && y % 24 < 8;
            bool art = x >= 112 && x < 120 && y >= 128;
            int at = (y * width + x) * 4;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = glyph || art ? (byte)255 : (byte)24;
            pixels[at + 3] = 255;
        }
        var erased = LetteringEraser.Erase(pixels, width, height, new Rectangle(40, 35, 90, 110), default);
        Require(erased is { FlatBackground: true }, "Flat paper with a small art intrusion must remain reconstructible.");
        int Pixel(int x, int y) => ((y - erased!.Bounds.Y) * erased.Bounds.Width + x - erased.Bounds.X) * 4;
        Require(erased!.Patch[Pixel(115, 136)] == 255 && erased.Patch[Pixel(60, 50)] == 24,
            "A flat rebuild must erase glyphs and preserve edge-connected art inside the text rectangle.");
    }

    private static void CheckProtectedLettering()
    {
        foreach (string scenario in new[] { "underline", "all-connected", "edge-outline", "crossing-line", "faint-art" })
        {
            var source = Frame((x, y) => System.Drawing.Color.White);
            DrawLettering(source, System.Drawing.Color.Black);
            if (scenario is "underline" or "all-connected")
                for (int x = 0; x < (scenario == "underline" ? 50 : Width); x++) Set(source, x, 29, System.Drawing.Color.Black);
            if (scenario == "edge-outline")
                for (int y = 20; y < 29; y++) for (int x = 20; x < 49; x++)
                    if (x == 20 || x == 48 || y == 20 || y == 28) Set(source, x, y, System.Drawing.Color.Black);
            if (scenario is "crossing-line" or "faint-art")
                for (int x = 0; x < Width; x++) Set(source, x, 16,
                    scenario == "faint-art" ? System.Drawing.Color.FromArgb(249, 249, 249) : System.Drawing.Color.Black);
            foreach (bool requireFlat in new[] { false, true })
            {
                var erased = LetteringEraser.Erase(source, Width, Height, TextRegion, default, requireFlat);
                if (scenario is "underline" or "all-connected" or "edge-outline")
                {
                    Require(erased is null, scenario + ": protecting most source glyphs must reject erasure, even on flat paper.");
                    continue;
                }
                Require(erased is { FlatBackground: true }, scenario + ": unrelated crossing art must retain a qualified paper reference.");
                if (scenario == "crossing-line")
                    for (int x = TextRegion.Left; x < TextRegion.Right; x++)
                        Require(erased!.Patch[((16 - erased.Bounds.Y) * erased.Bounds.Width + x - erased.Bounds.X) * 4] == 0,
                            "The flat eraser itself must preserve the unrelated crossing line.");
                var repaired = LetteringEraser.RepairResidue(source, Width, TextRegion,
                    new Rectangle(0, 0, Width, Height), (byte[])source.Clone(), erased!, false, Array.Empty<Rectangle>(), default);
                for (int x = 0; x < Width; x++)
                    Require(repaired.AsSpan((16 * Width + x) * 4, 4).SequenceEqual(source.AsSpan((16 * Width + x) * 4, 4)),
                        scenario + ": crossing artwork must remain byte-identical.");
                Require(repaired[(24 * Width + 35) * 4] == 255, scenario + ": independent glyphs must be removed.");
            }
            Console.WriteLine("PASS protected-lettering pixels: " + scenario);
        }
    }

    // Private saved pixels stay outside the repository; the manifest carries independent ink/art samples.
    private static void CheckSavedCovers(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string name = item.GetProperty("id").GetString()!;
            string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, item.GetProperty("image").GetString()!));
            var bitmap = new FormatConvertedBitmap(new BitmapImage(new Uri(path)), PixelFormats.Bgra32, null, 0);
            int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
            var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0);
            int[] r = item.GetProperty("region").EnumerateArray().Select(n => n.GetInt32()).ToArray();
            var region = new Rectangle(r[0], r[1], r[2], r[3]);
            var area = new Rectangle(0, 0, width, height);
            if (item.GetProperty("kind").GetString() == "residue")
            {
                // Probe only residue repair against a frozen cover; this does not replay caption publication.
                string coverPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, item.GetProperty("cover").GetString()!));
                var cover = new FormatConvertedBitmap(new BitmapImage(new Uri(coverPath)), PixelFormats.Bgra32, null, 0);
                Require(cover.PixelWidth == width && cover.PixelHeight == height, name + ": source/cover dimensions must agree.");
                var before = new byte[pixels.Length]; cover.CopyPixels(before, width * 4, 0);
                var paper = LetteringEraser.Erase(pixels, width, height, region, default);
                Require(paper is { FlatBackground: true }, name + ": saved residue probe requires independently qualified paper.");
                var exclusions = item.GetProperty("exclusions").EnumerateArray().Select(box =>
                {
                    var b = box.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                    return new Rectangle(b[0], b[1], b[2], b[3]);
                }).ToArray();
                var after = LetteringEraser.RepairResidue(pixels, width, region, area, before, paper!, false, exclusions, default);
                int Ghosts(byte[] output)
                {
                    int count = 0;
                    for (int y = region.Top; y < region.Bottom; y++) for (int x = region.Left; x < region.Right; x++)
                    {
                        int at = (y * width + x) * 4;
                        int shade = (output[at] + output[at + 1] + output[at + 2]) / 3;
                        if (shade >= 192 && shade < 255 && output.AsSpan(at, 3).SequenceEqual(pixels.AsSpan(at, 3))) count++;
                    }
                    return count;
                }
                int Damage(byte[] output)
                {
                    int count = 0;
                    foreach (var box in item.GetProperty("art").EnumerateArray())
                    {
                        var b = box.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                        for (int y = b[1]; y < b[3]; y++) for (int x = b[0]; x < b[2]; x++)
                        {
                            int at = (y * width + x) * 4;
                            if (pixels[at] <= 215 && pixels[at + 1] <= 215 && pixels[at + 2] <= 215
                                && output[at] >= 240 && output[at + 1] >= 240 && output[at + 2] >= 240) count++;
                        }
                    }
                    return count;
                }
                string artDamage = item.GetProperty("art").GetArrayLength() == 0 ? "unannotated" : $"{Damage(before)}->{Damage(after)}";
                Console.WriteLine($"RESIDUE {name}: unchanged-pale={Ghosts(before)}->{Ghosts(after)}, damaged-art={artDamage}, paper-noise={paper!.PaperNoise}");
                Require(Damage(after) <= Damage(before), name + ": residue repair must not increase annotated art damage.");
                continue;
            }
            var mask = Rectangle.Intersect(area, Rectangle.Inflate(region, 6, 6));
            var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, region, mask);
            var search = Rectangle.Intersect(area, Rectangle.Inflate(region, Math.Max(96, Math.Max(region.Width, region.Height)), Math.Max(96, region.Height)));
            if (item.TryGetProperty("search", out var searchBox))
            {
                var s = searchBox.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                search = new Rectangle(s[0], s[1], s[2], s[3]);
            }
            var container = SourceCover.TryCreateBubble(pixels, width, height, region, search, footprint, new[] { region }, _ => true, default);
            var contour = container;
            if (container is not null && footprint is not null) container = container.IncludeFootprint(footprint, region, _ => { }, default);
            var erased = LetteringEraser.Erase(pixels, width, height, region, default);
            var styles = new SourceStyleCache(); styles.BeginFrame(pixels);
            var style = styles.Get(pixels, width, height, region, default);
            Console.WriteLine($"{name}: footprint={footprint?.FootprintBounds}, container={container?.FootprintBounds}, complete={container?.ContainsLettering(pixels, width, region, _ => { }, default, true)}, eraser-flat={erased?.FlatBackground}, ink={style.Foreground}");
            byte[] result = (byte[])pixels.Clone();
            string kind = item.GetProperty("kind").GetString()!;
            Require(kind is "container" or "eraser" or "eraser-rejected" or "polarity", name + ": unknown saved-pixel check kind.");
            if (kind == "eraser-rejected")
            {
                Require(erased is null, name + ": protected lettering must reject erasure.");
                continue;
            }
            if (kind == "container")
            {
                Require(container is not null && container.ContainsLettering(pixels, width, region, _ => { }, default, true),
                    name + ": a bounded container must cover its lettering.");
                result = container!.Apply(pixels, width, height, width * 4);
            }
            else if (kind == "eraser")
            {
                Require(erased is { FlatBackground: true }, name + ": flat paper must use the eraser.");
                for (int y = 0; y < erased!.Bounds.Height; y++)
                    erased.Patch.AsSpan(y * erased.Bounds.Width * 4, erased.Bounds.Width * 4)
                        .CopyTo(result.AsSpan(((y + erased.Bounds.Y) * width + erased.Bounds.X) * 4));
            }
            if (item.TryGetProperty("darkFill", out var dark))
                Require(style.Foreground is { } fill && (dark.GetBoolean() ? fill.R < 64 : fill.R > 224), name + ": glyph fill polarity.");
            if (item.TryGetProperty("samples", out var samples))
                foreach (var sample in samples.EnumerateArray())
                {
                    var values = sample.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                    int at = (values[1] * width + values[0]) * 4;
                    Require(Enumerable.Range(0, 3).All(c => Math.Abs(result[at + c] - values[4 - c]) <= 8), name + ": reconstructed ink at " + values[0] + "," + values[1]);
                }
            if (item.TryGetProperty("preserve", out var preserve))
                foreach (var point in preserve.EnumerateArray())
                {
                    var xy = point.EnumerateArray().Select(n => n.GetInt32()).ToArray();
                    int at = (xy[1] * width + xy[0]) * 4;
                    Require(result.AsSpan(at, 4).SequenceEqual(pixels.AsSpan(at, 4)), name + ": preserved art at " + xy[0] + "," + xy[1]
                        + $" (contour={contour?.Covers(xy[0], xy[1])}, footprint={footprint?.Covers(xy[0], xy[1])})");
                }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, result, width * 4)));
            using var output = File.Create(Path.Combine(Path.GetDirectoryName(manifest)!, name + ".after.png")); encoder.Save(output);
        }
    }
}
