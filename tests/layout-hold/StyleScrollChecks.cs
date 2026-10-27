using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

// Raw observations and page-qualified evidence intentionally differ. Copying the
// former into the latter cannot pass this actual session handoff check.
internal static class StyleScrollChecks
{
    internal static void Run()
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false, Topmost = false };
        try
        {
            var session = new LiveTranslationSession(new LocalTranslator(), overlay, _ => { });
            var frameType = Nested("TranslatedFrame");
            var fingerprintType = Nested("RegionFingerprint");
            var analysisType = Nested("ScrollAnalysis");
            var oldBounds = new Rectangle(20, 30, 100, 60);
            var shiftedBounds = new Rectangle(25, 70, 100, 60);
            var bodyBounds = new Rectangle(130, 10, 50, 20);
            var regions = new[]
            {
                Region("body", bodyBounds),
                Region("title", oldBounds) with { SourceEvidenceBounds = new Rectangle(18, 28, 104, 64) }
            };
            var rawTitle = new SourceStyleEvidence(LetterHeight: 64, Weight: .125,
                Footprint: new Rect(22, 32, 80, 50));
            var qualifiedTitle = rawTitle with { Role = LetteringRole.Title, RoleCue = "double-body-scale",
                Weight = 2, WeightIsRelative = true };
            var body = new SourceStyleEvidence(LetterHeight: 32, Role: LetteringRole.Body,
                RoleCue: "body-scale", Weight: 1, WeightIsRelative: true);
            var baseProfile = new CaptionStyleProfile(CaptionRole.Auto, "Leelawadee UI", FontWeights.Normal,
                Colors.Black, CaptionEffect.Outline, Colors.White, new CaptionStyleOptions(CaptionRole.Auto),
                AutoStyling: true);
            var titleProfile = baseProfile with
            {
                Typeface = "Kanit", Weight = FontWeights.Bold, Foreground = Colors.Gold,
                Paint = new CaptionPaint(Colors.Gold, null, Colors.Red, 45,
                    new Stroke(Colors.White, .05), new Stroke(Colors.Black, .07),
                    new Halo(Colors.Blue, .1, .6, 0, 0), null, Terminal.Square),
                Match = new FaceMatch("Kanit", 700, "retained-title-face", .12, "Mitr", .3, null,
                    "first-fit", LetteringRole.Title, "double-body-scale", "Kanit", .12, .18)
            };
            var prepared = new PreparedCaptionStyles(new SourceStyleEvidence?[] { body, qualifiedTitle },
                new[] { baseProfile, titleProfile }, new[] { "body", "hierarchy:title" },
                new[] { CaptionHierarchy.Body, CaptionHierarchy.Title }, new[] { "body target", "title target" });
            var before = Frame();
            var after = Frame();
            var oldFingerprints = Fingerprints(fingerprintType, bodyBounds, oldBounds);
            var shiftedFingerprints = Fingerprints(fingerprintType, shiftedBounds);
            var source = Activator.CreateInstance(frameType, new object?[]
            {
                7, new Rectangle(0, 0, 200, 160), regions, new[] { "body target", "title target" },
                1L, 2L, 3L, before, 0, oldFingerprints,
                new[] { new OcrRegionProof(bodyBounds, new byte[] { 1 }), new OcrRegionProof(oldBounds, new byte[] { 2 }) },
                new byte[] { 3 }, 4L, null, new SourceStyleEvidence?[] { body, rawTitle }, prepared
            }) ?? throw new InvalidOperationException("Could not construct the source frame.");
            var analysis = Activator.CreateInstance(analysisType, new object?[]
            {
                true, 40, new[] { oldBounds }, new[] { shiftedBounds }, new[] { 1 }, after,
                shiftedFingerprints, new[] { new OcrRegionProof(shiftedBounds, new byte[] { 4 }) }, new byte[] { 5 }
            }) ?? throw new InvalidOperationException("Could not construct the verified scroll analysis.");
            var method = typeof(LiveTranslationSession).GetMethod("TryApplyScroll", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The session scroll handoff is missing.");
            object?[] arguments = { source, analysis, null };
            Require(method.Invoke(session, arguments) is true && arguments[2] is not null,
                "The actual verified scroll handoff must accept the retained title.");
            var updated = arguments[2]!;
            var movedRegions = Property<IReadOnlyList<TextRegion>>(updated, "Regions");
            var movedRaw = Property<IReadOnlyList<SourceStyleEvidence?>>(updated, "Styles");
            var moved = Property<PreparedCaptionStyles>(updated, "CaptionStyles");
            Require(movedRegions.Count == 1 && movedRegions[0].Text == "title"
                && movedRegions[0].Bounds == new Rectangle(25, 70, 100, 60)
                && movedRegions[0].SourceEvidenceBounds == new Rectangle(23, 68, 104, 64),
                "Verified scroll must retain the selected title and shift its evidence bounds by (5, 40).");
            Require(moved.Evidence.Length == 1 && moved.Evidence[0] is
                { Role: LetteringRole.Title, RoleCue: "double-body-scale", Weight: 2, WeightIsRelative: true,
                    LetterHeight: 64 } title && title.Footprint == new Rect(27, 72, 80, 50),
                "Scroll must retain the page-qualified Title, role cue, relative weight 2, and shifted footprint.");
            Require(movedRaw.Count == 1 && movedRaw[0] is { Role: null, Weight: .125, WeightIsRelative: false } raw
                && raw.Footprint == new Rect(27, 72, 80, 50)
                && rawTitle.Footprint == new Rect(22, 32, 80, 50)
                && qualifiedTitle.Footprint == new Rect(22, 32, 80, 50),
                "Scrolling must shift raw and qualified evidence independently without modifying the source snapshot.");
            Require(moved.Profiles.Length == 1 && moved.Profiles[0] == titleProfile
                && moved.Profiles[0].Typeface == "Kanit" && moved.Profiles[0].Weight.ToOpenTypeWeight() == 700
                && moved.Profiles[0].Match is { Family: "Kanit", Fit: "first-fit", Distance: .12 }
                && moved.Profiles[0].Paint is { Angle: 45, Terminals: Terminal.Square }
                && moved.Notes.Length == 1 && moved.Notes[0] == "hierarchy:title"
                && moved.Hierarchies.Length == 1 && moved.Hierarchies[0] == CaptionHierarchy.Title
                && moved.Targets.Length == 1 && moved.Targets[0] == "title target"
                && Property<IReadOnlyList<string>>(updated, "Translations")[0] == "title target",
                "Verified scroll must preserve the chosen profile, paint, matching provenance, and target exactly.");
            Console.WriteLine("PASS: verified scroll retains Title/double-body-scale, relative weight 2, footprint (27,72,80,50), and the exact chosen Kanit 700 profile.");
        }
        finally { overlay.Close(); }
    }

    private static TextRegion Region(string text, Rectangle bounds) => new(text, bounds,
        TextCompleteness: SourceCompleteness.Complete, ContainerCompleteness: SourceCompleteness.Complete,
        MembershipEvidence: PassageMembershipEvidence.IndependentDetection,
        MembershipConfidence: PassageMembershipConfidence.Confirmed);

    private static BitmapSource Frame()
    {
        var frame = BitmapSource.Create(200, 160, 96, 96, PixelFormats.Bgra32,
            null, new byte[200 * 160 * 4], 200 * 4);
        frame.Freeze();
        return frame;
    }

    private static Type Nested(string name) => typeof(LiveTranslationSession).GetNestedType(name, BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Missing session record: " + name);

    private static Array Fingerprints(Type type, params Rectangle[] bounds)
    {
        var values = Array.CreateInstance(type, bounds.Length);
        for (int i = 0; i < bounds.Length; i++)
            values.SetValue(Activator.CreateInstance(type, new object[] { bounds[i], new byte[] { (byte)(10 + i) } }), i);
        return values;
    }

    private static T Property<T>(object value, string name) => value.GetType().GetProperty(name)?.GetValue(value) is T typed
        ? typed : throw new InvalidOperationException("Missing or invalid session property: " + name);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
