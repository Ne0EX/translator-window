using System;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;
using MediaColor = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

internal static partial class Program
{
    private static readonly string[] Installed = { "Leelawadee UI", "Tahoma", "Microsoft Sans Serif" };

    private static byte[] RenderThai(string value, string family, FontWeight weight, int width = 260, int height = 90)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            drawing.DrawText(new FormattedText(value, System.Globalization.CultureInfo.GetCultureInfo("th-TH"), FlowDirection.LeftToRight,
                new Typeface(ThaiFonts.Family(family), FontStyles.Normal, weight, FontStretches.Normal), 36, Brushes.Black, 1),
                new System.Windows.Point(20, 30));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[width * height * 4]; bitmap.CopyPixels(pixels, width * 4, 0); return pixels;
    }

    private static (int Top, int Bottom, int Left, int Right) Ink(byte[] pixels, int width, int height)
    {
        int top = height, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            if (pixels[(y * width + x) * 4] < 128) { top = Math.Min(top, y); bottom = Math.Max(bottom, y); left = Math.Min(left, x); right = Math.Max(right, x); }
        return (top, bottom, left, right);
    }

    private static void CheckThaiCharacterAndHierarchy()
    {
        var regular = ThaiTypefaces.Pick(ThaiTypefaceCategory.Regular, Installed);
        var heavy = ThaiTypefaces.Pick(ThaiTypefaceCategory.Heavy, Installed);
        Require(regular.Family == "Leelawadee UI" && regular.Weight == FontWeights.Normal && !regular.Matched,
            "The readable default is the verified Leelawadee UI face.");
        Require(heavy is { Family: "Leelawadee UI", Matched: true } && heavy.Weight == FontWeights.Bold,
            "The heavy display category uses the installed verified bold Thai face.");
        Require(ThaiTypefaces.Pick(ThaiTypefaceCategory.Handwritten, Installed) is { Family: "Sriracha", Matched: true },
            "A bundled category face works without an installed copy.");
        Require(ThaiTypefaces.Pick(ThaiTypefaceCategory.Handwritten, Installed, covers: (family, _, _) => family == "Leelawadee UI")
            is { Family: "Leelawadee UI", Matched: false }, "An unusable category face falls back to the readable default.");
        Require(ThaiTypefaces.Pick(ThaiTypefaceCategory.Rounded, new[] { "Mitr", "Leelawadee UI" }, covers: (_, _, _) => true) is { Family: "Mitr", Matched: true },
            "An installed verified rounded face is used for the rounded category.");
        Require(ThaiTypefaces.Pick(ThaiTypefaceCategory.Rounded, new[] { "Mitr", "Tahoma" }, covers: (family, _, _) => family != "Mitr")
            is { Family: "Tahoma", Matched: false },
            "A candidate that lacks Thai marks, digits or Latin is rejected for the readable default.");
        Require(!ThaiTypefaces.Covers("Definitely Not A Font", FontWeights.Normal, "ก"),
            "Silent system fallback must not count as coverage for a missing family.");
        Require(!ThaiTypefaces.Covers("Leelawadee UI", FontWeights.Normal, "ก"), "A glyph the face lacks must fail coverage.");

        foreach (var (family, weight) in new[] { (regular.Family, regular.Weight), (heavy.Family, heavy.Weight) })
        {
            Require(ThaiTypefaces.Covers(family, weight, ThaiTypefaces.CoverageSample), $"{family} {weight} must cover the Thai sample.");
            var withMarks = Ink(RenderThai("ที่", family, weight), 260, 90);
            var bare = Ink(RenderThai("ท", family, weight), 260, 90);
            Require(withMarks.Top <= bare.Top - 4 && withMarks.Top > 1 && withMarks.Bottom < 88 && withMarks.Left > 1 && withMarks.Right < 258,
                $"{family} {weight}: stacked vowel and tone mark must render above the consonant without clipping.");
            var mixed = Ink(RenderThai("ที่ 123 ABC ?!", family, weight), 260, 90);
            Require(mixed.Right < 258 && mixed.Right - mixed.Left > withMarks.Right - withMarks.Left + 60,
                $"{family} {weight}: numerals, Latin and punctuation must render with the Thai.");
        }

        SourceStyleEvidence Body(double h = 20, double stroke = .05, Color? outline = null) => new(Colors.Black, outline, h, stroke);
        var evidence = new SourceStyleEvidence?[] { Body(), Body(), Body(), Body(32, .09), Body(32, .05), Body(12), null, Body(32, .09, Colors.White) };
        var hierarchy = CaptionStyles.Hierarchies(evidence);
        Require(hierarchy.SequenceEqual(new[] { CaptionHierarchy.Body, CaptionHierarchy.Body, CaptionHierarchy.Body, CaptionHierarchy.Shout,
            CaptionHierarchy.Title, CaptionHierarchy.Aside, CaptionHierarchy.Body, CaptionHierarchy.Title }),
            "Large heavy ink is a reaction, large ordinary ink a title, small ink an aside; unmeasured and halo-only evidence never promotes weight.");
        Require(CaptionStyles.Hierarchies(new[] { Body(), Body(32, .09), null }).All(item => item == CaptionHierarchy.Body),
            "Fewer than three measured blocks provide no reliable body baseline.");

        var auto = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), Installed) with { AutoStyling = true };
        var styles = CaptionStyles.ForPassages(auto, evidence, new string?[8], new string?[8], Installed, out var notes);
        Require(styles[3].Weight == FontWeights.Bold && styles[0].Weight == FontWeights.Normal && styles[4].Weight == FontWeights.Normal
            && styles[5].Weight == FontWeights.Normal && styles[6].Weight == FontWeights.Normal && notes[3] == "hierarchy:shout"
            && notes[5] == "hierarchy:aside" && notes[0] == "body",
            "Only the reliably measured heavy reaction gets the heavy face; body, title, aside and unmeasured blocks stay readable.");
        var explicitWeight = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, "Tahoma", CaptionWeight.Normal), Installed) with { AutoStyling = true };
        var kept = CaptionStyles.ForPassages(explicitWeight, evidence, new string?[8], new string?[8], Installed, out _);
        Require(kept[3].Weight == FontWeights.Normal && kept[3].Typeface == "Tahoma", "Explicit family and weight always win over hierarchy.");
        const string bodyWithHeart = "\u0e0a\u0e2d\u0e1a\u2665";
        var bodyFace = ThaiTypefaces.Pick(ThaiTypefaceCategory.Regular, Installed, bodyWithHeart);
        var body = CaptionStyles.ForHierarchy(auto, CaptionHierarchy.Body, new SourceStyleEvidence(), Installed, bodyWithHeart);
        Require(body.Typeface == bodyFace.Family && ThaiTypefaces.Covers(body.Typeface, body.Weight, bodyWithHeart),
            "An implicit body face must cover its actual caption, including symbols.");
        var lockedBody = CaptionStyles.ForHierarchy(explicitWeight, CaptionHierarchy.Body, new SourceStyleEvidence(), Installed, bodyWithHeart);
        Require(lockedBody.Typeface == "Tahoma" && lockedBody.Weight == FontWeights.Normal,
            "An explicit body face and weight remain selected.");
        var dialogue = CaptionStyles.Resolve(new CaptionStyleOptions(), Installed);
        Require(CaptionStyles.ForPassages(dialogue, evidence, new string?[8], new string?[8], Installed, out _)[3] == dialogue,
            "A fixed dialogue role ignores source hierarchy.");
        var categorized = CaptionStyles.ForHierarchy(auto, CaptionHierarchy.Body,
            new SourceStyleEvidence(Role: LetteringRole.Title, FontCategory: ThaiTypefaceCategory.Handwritten), Installed);
        Require(categorized.Typeface == "Sriracha", "A measured title category resolves its bundled face without an installed copy.");

        var uniform = CaptionStyles.ForPassages(auto, evidence, new string?[] { "p", "p", "p", null, null, null, null, null }, new string?[8], Installed, out var uniformNotes);
        Require(uniformNotes[0] == "body" && uniform[0].Weight == FontWeights.Normal, "A passage whose blocks share one treatment keeps it.");
        var mixedStyles = CaptionStyles.ForPassages(auto, evidence, new string?[] { "p", "p", "p", "p", null, null, null, null }, new string?[8], Installed, out var mixedNotes);
        Require(Enumerable.Range(0, 4).All(i => mixedStyles[i] == auto && mixedNotes[i] == "body;emphasis-unreproduced"),
            "Unproven phrase correspondence yields one consistent passage style and records the unreproduced emphasis.");
    }

    private static void CheckGradientAndHaloEvidence()
    {
        const int width = 160, height = 80;
        byte[] Make(Func<int, Color> fill, int halo = 0, Func<int, int, Color>? background = null, Func<int, int, int, Color>? noise = null)
        {
            var pixels = new byte[width * height * 4];
            void Set(int x, int y, Color c) { int i = (y * width + x) * 4; pixels[i] = c.B; pixels[i + 1] = c.G; pixels[i + 2] = c.R; pixels[i + 3] = 255; }
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) Set(x, y, background?.Invoke(x, y) ?? MediaColor.FromRgb(60, 60, 60));
            for (int glyph = 0; glyph < 3; glyph++)
            {
                int x0 = 20 + glyph * 42;
                var strokes = new[] { new Rectangle(x0, 20, 8, 32), new Rectangle(x0 + 16, 20, 8, 32), new Rectangle(x0 + 8, 32, 8, 8) };
                if (halo > 0)
                    foreach (var stroke in strokes)
                        for (int y = stroke.Top - halo; y < stroke.Bottom + halo; y++) for (int x = stroke.Left - halo; x < stroke.Right + halo; x++)
                            Set(x, y, Colors.Black);
                foreach (var stroke in strokes)
                    for (int y = stroke.Top; y < stroke.Bottom; y++) for (int x = stroke.Left; x < stroke.Right; x++)
                        Set(x, y, noise?.Invoke(x, y, glyph) ?? fill(y - 20));
            }
            return pixels;
        }
        Color Blend(int row)
        {
            double t = Math.Clamp(row / 31d, 0, 1);
            return MediaColor.FromRgb((byte)(250 + (230 - 250) * t), (byte)(225 + (60 - 225) * t), (byte)(40 + (90 - 40) * t));
        }
        bool Near(Color a, Color b) => Math.Abs(a.R - b.R) <= 32 && Math.Abs(a.G - b.G) <= 32 && Math.Abs(a.B - b.B) <= 32;

        var plain = SourceStyleCache.Analyze(Make(Blend), width, height);
        Require(plain.ForegroundGradient is { } pair && Near(pair.Top, MediaColor.FromRgb(250, 225, 40)) && Near(pair.Bottom, MediaColor.FromRgb(230, 60, 90))
            && plain.Foreground is null && plain.Outline is null,
            "A two-color vertical foreground gradient is qualified without inventing a solid ink or halo.");
        var thin = SourceStyleCache.Analyze(Make(Blend, 1), width, height);
        var thick = SourceStyleCache.Analyze(Make(Blend, 3), width, height);
        Require(thin.ForegroundGradient is not null && thin.Outline == Colors.Black && thick.ForegroundGradient is not null && thick.Outline == Colors.Black
            && thick.OutlineRatio > thin.OutlineRatio && thin.OutlineRatio > 0,
            "A gradient with a halo reports the halo color and a thickness that grows with the halo.");
        var solidHalo = SourceStyleCache.Analyze(Make(_ => Colors.White, 2), width, height);
        Require(solidHalo.Foreground == Colors.White && solidHalo.Outline == Colors.Black && solidHalo.ForegroundGradient is null && solidHalo.OutlineRatio > 0,
            "A solid fill with a dark halo keeps its solid ink and measured halo.");
        Require(SourceStyleCache.Analyze(Make(_ => MediaColor.FromRgb(250, 225, 40)), width, height).ForegroundGradient is null,
            "Solid colored lettering is not a gradient.");
        var random = new Random(7);
        Require(SourceStyleCache.Analyze(Make(Blend, 0, null, (x, y, _) => MediaColor.FromRgb((byte)random.Next(60, 255), (byte)random.Next(60, 255), (byte)random.Next(60, 255))), width, height)
            .ForegroundGradient is null, "Noisy or textured lettering is not a gradient.");
        Require(SourceStyleCache.Analyze(Make(Blend, 0, null, (x, y, glyph) => glyph == 1 ? MediaColor.FromRgb(30, 200, 240) : Blend(y - 20)), width, height)
            .ForegroundGradient is null, "Glyphs that disagree on their gradient are not a single treatment.");
        Require(SourceStyleCache.Analyze(Make(Blend, 0, null, (x, y, glyph) => Blend(x % 32)), width, height).ForegroundGradient is null,
            "A horizontal color change is not a supported vertical gradient.");
        Require(SourceStyleCache.Analyze(Make(_ => Colors.White, 0, (x, y) => MediaColor.FromRgb((byte)(40 + x), (byte)(40 + y), 90)), width, height).ForegroundGradient is null,
            "A gradient background beside plain text assigns no text gradient.");

        var auto = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), Installed) with { AutoStyling = true };
        var sourced = CaptionStyles.FromSource(auto, thick);
        Require(sourced.Gradient is not null && sourced.EffectColor == Colors.Black && sourced.EffectRatio == thick.OutlineRatio,
            "Qualified gradient and halo reach the resolved caption style.");
        var fixedColor = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, null, null, "#FF0066CC", CaptionEffect.None), Installed) with { AutoStyling = true };
        var locked = CaptionStyles.FromSource(fixedColor, thick);
        Require(locked.Gradient is null && locked.Foreground == MediaColor.FromRgb(0, 102, 204) && locked.Effect == CaptionEffect.None && locked.EffectRatio == 0,
            "Explicit foreground and no-effect choices override gradient and halo evidence.");
    }

    private static void CheckInlineEmphasisContract()
    {
        var accents = new[] { new SourceAccent("友達", Colors.Pink), new SourceAccent("待つ", Colors.Purple) };
        var mapped = InlineEmphasis.MapAsync("友達を待つ", "เพื่อนของฉัน", accents,
            (word, _) => System.Threading.Tasks.Task.FromResult(word == "友達" ? "เพื่อน" : "รอ"), default).GetAwaiter().GetResult();
        Require(mapped is { Count: 1 } && mapped[0].SourceText == "友達" && mapped[0].TargetText == "เพื่อน"
            && mapped[0].Foreground == Colors.Pink, "A located standalone translation colours only its canonical span.");
        var normalized = InlineEmphasis.MapAsync("友達", "เพื่ อนอยู่", new[] { accents[0] },
            (_, _) => System.Threading.Tasks.Task.FromResult("เพื่อน"), default).GetAwaiter().GetResult();
        Require(normalized is { Count: 1 } && normalized[0].TargetText == "เพื่ อน", "Whitespace-normalized matches retain the original canonical substring.");
        var fragment = InlineEmphasis.MapAsync("学校", "โรงเรียน", new[] { new SourceAccent("学校", Colors.Pink) },
            (_, _) => System.Threading.Tasks.Task.FromResult("เรียน"), default).GetAwaiter().GetResult();
        Require(fragment is null, "A unique grapheme-aligned substring inside a Thai word stays uniform.");
        var overLimit = InlineEmphasis.MapAsync("友達", "เพื่อน", Enumerable.Repeat(accents[0], 5).ToArray(),
            (_, _) => throw new InvalidOperationException("Over-limit runs must not submit translator requests."), default).GetAwaiter().GetResult();
        Require(overLimit is null, "More than four runs abstain before any translator request.");
        var repeated = InlineEmphasis.MapAsync("友達", "เพื่อนกับเพื่อน", new[] { accents[0] },
            (_, _) => System.Threading.Tasks.Task.FromResult("เพื่อน"), default).GetAwaiter().GetResult();
        Require(repeated is null, "An ambiguous target phrase stays uniform.");
        const string source = "彼は友達と学校へ行った", canonical = "เขาไปโรงเรียนกับเพื่อนที่ดี";
        var span = new EmphasisSpan("友達", "เพื่อน", canonical.IndexOf("เพื่อน", StringComparison.Ordinal), Colors.Red);
        var verified = InlineEmphasis.Verify(source, canonical, new[] { span });
        Require(verified is not null, "An explicit, checkable mapping is accepted.");
        string wrapped = canonical.Insert(span.TargetStart, "\n");
        var effects = InlineEmphasis.Effects(wrapped, canonical, verified!);
        Require(effects is { Count: 1 } && wrapped.Substring(effects[0].PositionStart, effects[0].PositionCount) == "เพื่อน",
            "Line breaks added by layout shift the emphasis range without changing the canonical text.");
        Require(InlineEmphasis.Effects(wrapped.Replace("เพื่อน", "เพื่อ"), canonical, verified!) is null, "Changed displayed text proves no correspondence.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span with { TargetText = "เรียน" } }) is null, "A target phrase absent at the claimed offset is rejected.");
        Require(InlineEmphasis.Verify("友達と友達", canonical, new[] { span }) is null, "A repeated source phrase is ambiguous.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span with { SourceText = "先生" } }) is null, "A phrase absent from the source is rejected.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span with { TargetStart = span.TargetStart + 2, TargetText = "่อน" } }) is null,
            "A range beginning inside a Thai grapheme is rejected.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span with { TargetText = "เ", SourceText = "友", TargetStart = span.TargetStart } }) is null,
            "A range ending after a leading vowel is rejected.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span, span }) is null, "Overlapping ranges are rejected.");
        Require(InlineEmphasis.Verify(source, canonical, new[] { span with { TargetStart = int.MaxValue } }) is null,
            "An invalid target offset abstains without overflow or substring access.");
        Require(InlineEmphasis.Verify(source, canonical, Array.Empty<EmphasisSpan>()) is null, "No mapping means no phrase emphasis.");
    }
}
