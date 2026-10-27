using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckGeometryRoleIsolation()
    {
        const int width = 480, height = 240;
        var regions = new[] {
            new TextRegion("大文字", new Rectangle(20, 20, 180, 60)),
            new TextRegion("本文", new Rectangle(20, 150, 80, 50)),
            new TextRegion("本文", new Rectangle(160, 150, 80, 50)),
            new TextRegion("本文", new Rectangle(300, 150, 80, 50))
        };
        var evidence = new SourceStyleEvidence?[] { new(LetterHeight: 60, ScaleIsEstimate: true),
            new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) };
        var targets = new[] { "คำใหญ่", "คำ", "คำ", "คำ" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        BitmapSource Frame(int displayHeight)
        {
            var pixels = new byte[width * height * 4];
            for (int at = 0; at < pixels.Length; at += 4)
            { pixels[at] = pixels[at + 1] = pixels[at + 2] = 100; pixels[at + 3] = 255; }
            for (int region = 0; region < regions.Length; region++)
                for (int glyph = 0; glyph < 3; glyph++)
                    for (int y = regions[region].Bounds.Y + 6; y < regions[region].Bounds.Y + 6 + (region == 0 ? displayHeight : 20); y++)
                        for (int x = regions[region].Bounds.X + 6 + glyph * 22; x < regions[region].Bounds.X + 16 + glyph * 22; x++)
                        { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze(); return frame;
        }
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            var display = overlay.PrepareCaptionStylesAsync(Frame(30), regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(display.Evidence[0] is { LetterHeight: 60, ScaleIsEstimate: true, Role: null, Footprint: null }
                && display.Hierarchies[0] == CaptionHierarchy.Title && display.Profiles[0].DisplayFit is null
                && display.Notes[0] == "hierarchy:title",
                "A new 30px/20px Display observation must retain the original 60px context estimate and legacy hierarchy; it cannot introduce rich display fitting.");
            for (int i = 1; i < regions.Length; i++)
                Require(display.Evidence[i] is { LetterHeight: 20, ScaleIsEstimate: false, Role: LetteringRole.Body, Footprint: null }
                    && display.Hierarchies[i] == CaptionHierarchy.Body && display.Notes[i] == "body",
                    "New geometry must leave each original 20px body evidence, hierarchy and note unchanged.");

            var title = overlay.PrepareCaptionStylesAsync(Frame(40), regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(title.Evidence[0] is { LetterHeight: 40, ScaleIsEstimate: false, Role: LetteringRole.Title,
                RoleCue: "double-body-scale", Footprint: { } footprint }
                && footprint == new Rect(26, 26, 54, 40) && title.Profiles[0].DisplayFit is not null,
                "An independently measured 40px/20px Title may publish its literal new footprint and enter rich fitting.");
            for (int i = 1; i < regions.Length; i++)
                Require(title.Evidence[i] is { LetterHeight: 20, Role: LetteringRole.Body, Footprint: null }
                    && title.Hierarchies[i] == CaptionHierarchy.Body,
                    "Publishing a measured Title cannot change sibling body geometry or hierarchy.");
            var punctuation = (TextRegion[])regions.Clone();
            punctuation[0] = punctuation[0] with { Text = "!?" };
            var reaction = overlay.PrepareCaptionStylesAsync(Frame(40), punctuation, targets, evidence, profile, default).GetAwaiter().GetResult();
            Require(reaction.Evidence[0] is { LetterHeight: 60, ScaleIsEstimate: true, Role: null, Footprint: null }
                && reaction.Profiles[0].DisplayFit is null,
                "Punctuation-only reactions must retain legacy scale evidence instead of becoming geometry-derived titles.");
            Console.WriteLine("PASS geometry role isolation: 30/20 Display preserves legacy evidence; 40/20 Title publishes; body evidence and hierarchy stay unchanged.");
        }
        finally { overlay.Close(); }
    }
}
