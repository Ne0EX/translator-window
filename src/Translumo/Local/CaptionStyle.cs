using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace Translumo.Local;

public enum CaptionRole { Auto, Dialogue, Narration, Emphasis }
public enum CaptionWeight { Normal, SemiBold, Bold }
public enum CaptionEffect { None, Outline, Shadow }

public sealed record CaptionStyleOptions(
    CaptionRole Role = CaptionRole.Dialogue,
    string? Typeface = null,
    CaptionWeight? Weight = null,
    string? Foreground = null,
    CaptionEffect? Effect = null);

public sealed record CaptionStyleProfile(
    CaptionRole Role,
    string Typeface,
    FontWeight Weight,
    Color Foreground,
    CaptionEffect Effect,
    Color EffectColor,
    CaptionStyleOptions? Choices = null,
    bool SourceForegroundQualified = false,
    (Color Top, Color Bottom)? Gradient = null,
    double EffectRatio = 0,
    bool AutoStyling = false)
{
    [JsonInclude] internal FaceMatch? Match { get; init; }
    [JsonInclude] internal CaptionPaint? Paint { get; init; }
    [JsonInclude] internal DisplayFit? DisplayFit { get; init; }
    [JsonInclude] internal bool RecoveredLettering { get; init; }
    [JsonInclude] internal TitlePlate? Plate { get; init; }
    public bool ForegroundExplicit => Choices is null || CaptionStyles.TryParseColor(Choices.Foreground, out _);
    public bool WeightExplicit => Choices is null || Choices.Weight is not null;
    public bool EffectExplicit => Choices is null || Choices.Effect is not null;
    public bool TypefaceExplicit => Choices is null || !string.IsNullOrWhiteSpace(Choices.Typeface);
}

public static class CaptionStyles
{
    public static CaptionStyleProfile Resolve(CaptionStyleOptions options, IEnumerable<string> installedFamilies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(installedFamilies);
        var installed = installedFamilies.Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var preset = options.Role switch
        {
            CaptionRole.Auto => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.Normal,
                Colors.Black, CaptionEffect.Outline, Colors.White),
            CaptionRole.Narration => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.SemiBold,
                Colors.Black, CaptionEffect.Outline, Colors.White),
            CaptionRole.Emphasis => new CaptionStyleProfile(options.Role, "Leelawadee UI", FontWeights.Bold,
                Colors.White, CaptionEffect.Shadow, Colors.Black),
            _ => new CaptionStyleProfile(CaptionRole.Dialogue, "Leelawadee UI", FontWeights.Normal,
                Colors.Black, CaptionEffect.Outline, Colors.White)
        };
        string requested = string.IsNullOrWhiteSpace(options.Typeface) ? preset.Typeface : options.Typeface.Trim();
        string typeface = ThaiFonts.IsBundled(requested) ? requested : installed.FirstOrDefault(name => name.Equals(requested, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Leelawadee UI", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Tahoma", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(name => name.Equals("Microsoft Sans Serif", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault() ?? preset.Typeface;
        var foreground = TryParseColor(options.Foreground, out var color) ? color : preset.Foreground;
        var effect = options.Effect ?? preset.Effect;
        return preset with
        {
            Choices = options,
            Typeface = typeface,
            Weight = options.Weight switch
            {
                CaptionWeight.Bold => FontWeights.Bold,
                CaptionWeight.SemiBold => FontWeights.SemiBold,
                CaptionWeight.Normal => FontWeights.Normal,
                _ => preset.Weight
            },
            Foreground = foreground,
            Effect = effect,
            EffectColor = Contrast(foreground)
        };
    }

    public static CaptionStyleProfile ResolveInstalled(CaptionStyleOptions options)
        => Resolve(options, Fonts.SystemFontFamilies.Select(font => font.Source));

    public static CaptionStyleProfile ForRegion(CaptionStyleProfile selected, TextRegion region, bool narration = false)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(region);
        if (selected.Role != CaptionRole.Auto) return selected;

        // Geometry, paper brightness and translated words do not establish a source role.
        return selected;
    }

    internal static CaptionStyleProfile FromSource(CaptionStyleProfile selected, SourceStyleEvidence? evidence)
    {
        if (!selected.AutoStyling || evidence is null) return selected;
        var gradient = !selected.ForegroundExplicit ? evidence.ForegroundGradient : null;
        var measuredPaint = !selected.ForegroundExplicit && (evidence.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit
            || evidence is { WeightSource: "patch-body", Outlines.Length: 0 })
            ? evidence.Fill : null;
        var foreground = evidence.RoleCue != "display-band" && measuredPaint is { Stops.Length: > 0 } ? measuredPaint.Stops[measuredPaint.Stops.Length / 2]
            : !selected.ForegroundExplicit && evidence.Foreground is { } ink ? ink
            : gradient is { } pair ? Color.FromRgb((byte)((pair.Top.R + pair.Bottom.R) / 2), (byte)((pair.Top.G + pair.Bottom.G) / 2),
                (byte)((pair.Top.B + pair.Bottom.B) / 2)) : selected.Foreground;
        var effect = !selected.EffectExplicit && measuredPaint is not null
            && evidence.Outlines is { Length: 0 }
            ? CaptionEffect.None
            : !selected.EffectExplicit && evidence.Outline is not null ? CaptionEffect.Outline : selected.Effect;
        bool outlined = !selected.EffectExplicit && evidence.Outline is not null;
        var resolved = selected with { Foreground = foreground, Effect = effect, Gradient = gradient,
            SourceForegroundQualified = !selected.ForegroundExplicit && (evidence.Foreground is not null || gradient is not null || measuredPaint is not null),
            EffectRatio = outlined ? evidence.OutlineRatio ?? 0 : 0,
            EffectColor = outlined ? evidence.Outline!.Value : Contrast(foreground) };
        return resolved with { Paint = CaptionPaint.FromSource(resolved, evidence) };
    }

    // Hierarchy needs a measured body: fewer than three scale samples, or a sample without reliable scale, stays Body.
    // Only the measured region changes; unmeasured siblings never inherit a role. Halo thickness never counts as weight.
    internal static CaptionHierarchy[] Hierarchies(IReadOnlyList<SourceStyleEvidence?> evidence)
    {
        var result = new CaptionHierarchy[evidence.Count];
        var heights = evidence.Where(item => item?.LetterHeight is not null).Select(item => item!.LetterHeight!.Value).Order().ToArray();
        if (heights.Length < 3) return result;
        double body = heights[heights.Length / 2];
        var strokes = evidence.Where(item => item is { NormalizedStroke: not null, Outline: null }).Select(item => item!.NormalizedStroke!.Value).Order().ToArray();
        double? bodyStroke = strokes.Length >= 3 ? strokes[strokes.Length / 2] : null;
        for (int i = 0; i < result.Length; i++)
        {
            if (evidence[i]?.LetterHeight is not { } height) continue;
            double ratio = height / body;
            bool heavy = bodyStroke is { } reference && evidence[i] is { NormalizedStroke: { } stroke, Outline: null } && stroke >= reference * 1.5;
            result[i] = ratio >= 1.5 ? heavy ? CaptionHierarchy.Shout : CaptionHierarchy.Title
                : ratio <= 0.7 ? CaptionHierarchy.Aside : CaptionHierarchy.Body;
        }
        return result;
    }

    // Explicit family and weight always win. Aside keeps the readable body face (size floor is the placer's).
    internal static CaptionStyleProfile ForHierarchy(CaptionStyleProfile style, CaptionHierarchy hierarchy, SourceStyleEvidence? evidence,
        IEnumerable<string> installed, string? targetText = null, bool matchFaces = false, double scale = 1, Rect? fallbackBounds = null)
    {
        if (!style.AutoStyling) return style;
        bool rich = evidence?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit
            || ThaiFaceMatcher.MeasuredEmphasis(evidence);
        var matched = matchFaces && rich ? ThaiFaceMatcher.Match(style, evidence, targetText, scale, fallbackBounds) : null;
        var category = (rich ? evidence?.FontCategory : null)
            ?? (hierarchy == CaptionHierarchy.Shout ? ThaiTypefaceCategory.Heavy : ThaiTypefaceCategory.Regular);
        if (matched is not null && rich) return matched;
        if (category == ThaiTypefaceCategory.Regular && style.TypefaceExplicit)
            return matched?.Match?.AbstainReason == "explicit-family" ? matched : style;
        var (family, weight, _) = ThaiTypefaces.Pick(category, installed, targetText);
        var resolved = (matched ?? style) with
        {
            Typeface = style.TypefaceExplicit ? style.Typeface : family,
            Weight = style.WeightExplicit || category == ThaiTypefaceCategory.Regular ? style.Weight : weight
        };
        return resolved.Match is { } match ? resolved with { Match = match with {
            Family = resolved.Typeface, Weight = resolved.Weight.ToOpenTypeWeight(),
            FileSha256 = ThaiFonts.Faces.FirstOrDefault(face => face.Family == resolved.Typeface
                && face.Weight == resolved.Weight.ToOpenTypeWeight())?.Sha256,
            Distance = null, Fit = "hierarchy" } } : resolved;
    }

    // Each passage keeps one readable treatment: differing per-block source treatment is emphasis this path cannot place
    // phrase-by-phrase, so the passage falls back to the shared style and reports it.
    internal static CaptionStyleProfile[] ForPassages(CaptionStyleProfile selected, IReadOnlyList<SourceStyleEvidence?> evidence,
        IReadOnlyList<string?> passages, IReadOnlyList<string?> targets, IReadOnlyCollection<string> installed, out string[] notes,
        IReadOnlyList<CaptionStyleProfile?>? retained = null, bool matchFaces = false, double scale = 1,
        IReadOnlyList<Rect>? fallbackBounds = null, IReadOnlyList<CaptionHierarchy>? hierarchies = null)
    {
        hierarchies ??= Hierarchies(evidence);
        var styles = new CaptionStyleProfile[evidence.Count];
        notes = new string[evidence.Count];
        var bodyWeights = evidence.Where(value => value?.Role == LetteringRole.Body && value.WeightSource != "patch-body")
            .Select(value => value?.StrokeEm is { } stroke ? ThaiFonts.ClassifyWeight(stroke) : value?.WeightClass)
            .Where(value => value.HasValue).Select(value => value switch {
                WeightClass.Thin => 100, WeightClass.Light => 300, WeightClass.Bold => 700, WeightClass.Black => 900, _ => 400 }).Order().ToArray();
        var displayBase = !selected.WeightExplicit && bodyWeights.Length >= 3
            ? selected with { Weight = FontWeight.FromOpenTypeWeight(bodyWeights[bodyWeights.Length / 2]) } : selected;
        for (int i = 0; i < styles.Length; i++)
        {
            var basis = evidence[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit ? displayBase : selected;
            styles[i] = retained?[i] ?? ForHierarchy(FromSource(basis, evidence[i]), hierarchies[i], evidence[i], installed, targets[i], matchFaces, scale, fallbackBounds?[i]);
            notes[i] = hierarchies[i] == CaptionHierarchy.Body ? "body" : "hierarchy:" + hierarchies[i].ToString().ToLowerInvariant();
        }
        foreach (var group in Enumerable.Range(0, styles.Length).Where(i => passages[i] is not null).GroupBy(i => passages[i]))
        {
            var members = group.ToArray();
            if (members.Length > 1 && group.Key!.StartsWith("lettering:", StringComparison.Ordinal)
                && members.All(i => evidence[i]?.GlyphOwnership == true))
            {
                double? Median(Func<SourceStyleEvidence, double?> value)
                {
                    var samples = members.Select(i => value(evidence[i]!)).Where(v => v is not null).Select(v => v!.Value).Order().ToArray();
                    return samples.Length == members.Length ? samples[samples.Length / 2] : null;
                }
                var shared = evidence[members[0]]! with { StrokeEm = Median(e => e.StrokeEm), Weight = Median(e => e.Weight),
                    Contrast = Median(e => e.Contrast), SlantDeg = Median(e => e.SlantDeg), Irregularity = Median(e => e.Irregularity) };
                var vector = FaceVector.FromEvidence(shared with { FaceVector = null });
                shared = shared with { FaceVector = vector with { Brush = Median(e => e.FaceVector?.Brush),
                    Rounded = Median(e => e.FaceVector?.Rounded), Pointed = Median(e => e.FaceVector?.Pointed),
                    Square = Median(e => e.FaceVector?.Square) } };
                var style = ForHierarchy(FromSource(displayBase, shared), hierarchies[members[0]], shared, installed,
                    targets[members[0]], matchFaces, scale, fallbackBounds?[members[0]]);
                foreach (int i in members) { styles[i] = style; notes[i] = "lettering-group"; }
                continue;
            }
            if (members.Length < 2 || members.All(i => Agree(styles[i], styles[members[0]]))) continue;
            foreach (int i in members)
            {
                var match = styles[i].Match;
                styles[i] = selected with { Match = match is null ? null : match with {
                    Family = selected.Typeface, Weight = selected.Weight.ToOpenTypeWeight(),
                    FileSha256 = ThaiFonts.Faces.FirstOrDefault(face => face.Family == selected.Typeface
                        && face.Weight == selected.Weight.ToOpenTypeWeight())?.Sha256,
                    Distance = null, AbstainReason = "passage-style-disagreement", Fit = "uniform-fallback" } };
                notes[i] = "body;emphasis-unreproduced";
            }
        }
        return styles;
    }

    private static bool Agree(CaptionStyleProfile a, CaptionStyleProfile b)
        => a.Typeface == b.Typeface && a.Weight == b.Weight && a.Effect == b.Effect
            && SourceStyleMeasurements.DeltaE(a.Foreground, b.Foreground) < 6
            && SourceStyleMeasurements.DeltaE(a.EffectColor, b.EffectColor) < 6
            && Math.Abs(a.EffectRatio - b.EffectRatio) <= Math.Max(a.EffectRatio, b.EffectRatio) * .2
            && a.Gradient == b.Gradient && CaptionPaint.Agree(a.Paint, b.Paint);

    internal static CaptionStyleProfile OnBackground(CaptionStyleProfile selected, Color? background)
    {
        // An explicit black/no-effect choice remains black; use an opaque readable backing at placement.
        if (!selected.ForegroundExplicit && (!selected.SourceForegroundQualified || selected.Effect == CaptionEffect.None)
            && background is { A: 255 } fill)
            return selected with { Foreground = Contrast(fill), EffectColor = Contrast(Contrast(fill)) };
        return selected;
    }

    internal static bool StructuralInterference(byte[] pixels, int width, int height, Geometry glyphs,
        double scaleX, double scaleY, Color foreground)
    {
        // Only abrupt ground edges beside actual glyphs compete with their strokes; smooth colour changes do not.
        var near = glyphs.GetWidenedPathGeometry(new Pen(Brushes.Black, 4));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(1 / scaleX, 1 / scaleY));
            context.DrawGeometry(Brushes.Black, null, near);
        }
        var raster = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        raster.Render(visual);
        var coverage = new byte[checked(width * height * 4)];
        raster.CopyPixels(coverage, width * 4, 0);
        double ink = .299 * foreground.R + .587 * foreground.G + .114 * foreground.B;
        double Luma(int x, int y) { int at = (y * width + x) * 4; return .299 * pixels[at + 2] + .587 * pixels[at + 1] + .114 * pixels[at]; }
        var edges = new bool[width * height];
        int reachX = Math.Max(1, (int)Math.Ceiling(2 / scaleX)), reachY = Math.Max(1, (int)Math.Ceiling(2 / scaleY));
        for (int y = reachY; y < height - reachY; y++) for (int x = reachX; x < width - reachX; x++)
        {
            if (coverage[(y * width + x) * 4 + 3] == 0) continue;
            double center = Luma(x, y);
            double change = 0;
            for (int step = 0; step < 2; step++)
            {
                int dx = step == 0 ? 1 : reachX, dy = step == 0 ? 1 : reachY;
                change = Math.Max(change, Math.Max(Math.Abs(center - Luma(x - dx, y)), Math.Abs(center - Luma(x + dx, y))));
                change = Math.Max(change, Math.Max(Math.Abs(center - Luma(x, y - dy)), Math.Abs(center - Luma(x, y + dy))));
            }
            edges[y * width + x] = change >= 24 && change >= Math.Abs(ink - center) / 4;
        }
        // A sparse decorative stroke can cross one glyph; do not average it over the whole caption.
        int minimum = Math.Max(3, (int)Math.Ceiling(4 / Math.Min(scaleX, scaleY)));
        var pending = new int[minimum];
        for (int start = 0; start < edges.Length; start++)
        {
            if (!edges[start]) continue;
            int head = 0, tail = 1; pending[0] = start; edges[start] = false;
            while (head < tail)
            {
                int index = pending[head++];
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int next = index + dy * width + dx;
                    if (!edges[next]) continue;
                    edges[next] = false; pending[tail++] = next;
                    if (tail == minimum) return true;
                }
            }
        }
        return false;
    }

    internal static CaptionStyleProfile OnCover(CaptionStyleProfile selected, Color background, bool patchEvidence = false, double backgroundUnevenness = 0, double? minimumContrast = null, bool structuralInterference = false)
    {
        if (selected.RecoveredLettering) return selected;
        if (!selected.AutoStyling || !selected.SourceForegroundQualified || selected.ForegroundExplicit) return selected;
        if (selected.Effect == CaptionEffect.None && selected.Paint is null)
            return OnBackground(selected, background);
        static double Luma(Color c) => .299 * c.R + .587 * c.G + .114 * c.B;
        if (!selected.EffectExplicit && selected.Effect == CaptionEffect.None && selected.Paint is { Inner: null } unoutlined
            && (structuralInterference || (minimumContrast is { } actualContrast ? actualContrast < 60
                : Math.Abs(Luma(selected.Foreground) - Luma(background)) < 60 + 2 * Math.Max(0, backgroundUnevenness))))
        {
            var guardColor = Contrast(selected.Foreground);
            return selected with { Effect = CaptionEffect.Outline, EffectColor = guardColor,
                Paint = unoutlined with { Inner = new Stroke(guardColor, .07) } };
        }
        bool vanishes = Math.Abs(Luma(selected.Foreground) - Luma(background)) < 60
            || selected.Gradient is { } gradient && (Math.Abs(Luma(gradient.Top) - Luma(background)) < 60
                || Math.Abs(Luma(gradient.Bottom) - Luma(background)) < 60)
            || selected.Paint is { } rich && (Math.Abs(Luma(rich.Start) - Luma(background)) < 60
                || rich.Middle is { } middle && Math.Abs(Luma(middle) - Luma(background)) < 60
                || rich.End is { } end && Math.Abs(Luma(end) - Luma(background)) < 60);
        // A ring must span at least one DIP at the 24-DIP body reference and be fully opaque to carry the fill.
        if (selected.Paint is { Inner: { Width: >= 1d / 24, Color.A: 255 } edge } patchPaint
            && Math.Abs(Luma(edge.Color) - Luma(patchPaint.Start)) >= 60
            && (patchPaint.Middle is null || Math.Abs(Luma(edge.Color) - Luma(patchPaint.Middle.Value)) >= 60)
            && (patchPaint.End is null || Math.Abs(Luma(edge.Color) - Luma(patchPaint.End.Value)) >= 60)
            && (patchPaint.Middle is null || (Luma(patchPaint.Start) < Luma(edge.Color)) == (Luma(patchPaint.Middle.Value) < Luma(edge.Color)))
            && (patchPaint.End is null || (Luma(patchPaint.Start) < Luma(edge.Color)) == (Luma(patchPaint.End.Value) < Luma(edge.Color))))
        {
            // Add a guard only where the same local ground can obscure both the core and its ring.
            bool FadeTogether(Color fill)
            {
                double low = Math.Max(Luma(fill), Luma(edge.Color)) - 60;
                double high = Math.Min(Luma(fill), Luma(edge.Color)) + 60;
                double spread = Math.Max(0, backgroundUnevenness);
                return low < high && low < Luma(background) + spread && high > Luma(background) - spread;
            }
            if (!FadeTogether(patchPaint.Start) && !(patchPaint.Middle is { } center && FadeTogether(center))
                && !(patchPaint.End is { } endColor && FadeTogether(endColor))) return selected;
            if (patchPaint.Outer is { Width: > 0, Color.A: 255 } outside
                && Math.Abs(Luma(outside.Color) - Luma(edge.Color)) >= 60
                && Math.Abs(Luma(outside.Color) - Luma(background)) >= 60) return selected;
            if (!selected.EffectExplicit && patchPaint.Outer is null)
            {
                var guard = Luma(edge.Color) <= 195 && Luma(background) <= 195 ? Colors.White : Colors.Black;
                if (Math.Abs(Luma(guard) - Luma(edge.Color)) >= 60 && Math.Abs(Luma(guard) - Luma(background)) >= 60)
                    return selected with { Paint = patchPaint with { Outer = new Stroke(guard, edge.Width) } };
            }
        }
        if (vanishes)
        {
            var ink = Contrast(background);
            return selected with { Foreground = ink, Gradient = null,
                Paint = selected.Paint is { } paint ? paint with { Start = ink, Middle = null, End = null } : null,
                EffectColor = selected.EffectExplicit ? selected.EffectColor
                    : Math.Abs(Luma(ink) - Luma(selected.Foreground)) >= 90 ? selected.Foreground : Contrast(ink) };
        }
        return !selected.EffectExplicit && Math.Abs(Luma(selected.Foreground) - Luma(selected.EffectColor)) < 90
            ? selected with { EffectColor = Contrast(selected.Foreground) } : selected;
    }

    private static Color Contrast(Color foreground)
        => 0.299 * foreground.R + 0.587 * foreground.G + 0.114 * foreground.B < 145
            ? Colors.White : Colors.Black;

    internal static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string hex = value.Trim().TrimStart('#');
        if (hex.Length is not 6 and not 8 || !uint.TryParse(hex, NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out uint packed)) return false;
        color = hex.Length == 6
            ? Color.FromRgb((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed)
            : Color.FromArgb((byte)(packed >> 24), (byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
        return color.A >= 128;
    }
}

internal sealed record PreparedCaptionStyles(SourceStyleEvidence?[] Evidence, CaptionStyleProfile[] Profiles,
    string[] Notes, CaptionHierarchy[] Hierarchies, string[] Targets)
{
    [JsonInclude] internal bool PendingInpaint { get; init; }
    [JsonInclude] internal IReadOnlyList<EmphasisSpan>?[]? Emphasis { get; init; }
    [JsonInclude] internal AccentMappingResult[][]? AccentMappings { get; init; }
    [JsonInclude] internal CaptionStyleProfile[]? LayoutProfiles { get; init; }
    [JsonInclude] internal DisplayFit?[]? AbstainedDisplayFits { get; init; }

    internal JsonElement Export(IReadOnlyList<TextRegion> regions)
        => JsonSerializer.SerializeToElement(new SavedStyling(1, regions.Select(region => region.ContentRevision).ToArray(), this), StorageOptions);

    internal static PreparedCaptionStyles Restore(JsonElement json, IReadOnlyList<TextRegion> regions, IReadOnlyList<string> targets)
    {
        var saved = json.Deserialize<SavedStyling>(StorageOptions);
        var value = saved?.Prepared;
        int count = regions.Count;
        if (saved?.Version != 1 || value is null || saved.Revisions is null
            || !saved.Revisions.SequenceEqual(regions.Select(region => region.ContentRevision))
            || value.Targets is null || !value.Targets.SequenceEqual(targets)
            || value.Evidence?.Length != count || value.Profiles?.Length != count
            || value.Notes?.Length != count || value.Hierarchies?.Length != count
            || value.LayoutProfiles is { } layout && layout.Length != count
            || value.AbstainedDisplayFits is { } fits && fits.Length != count
            || value.Emphasis is { } emphasis && emphasis.Length != count
            || value.AccentMappings is { } mappings && mappings.Length != count)
            throw new InvalidOperationException("Saved styling is missing, incomplete, or belongs to different source/target text.");
        for (int i = 0; i < count; i++)
            if (value.Emphasis?[i] is { Count: > 0 } spans && InlineEmphasis.Verify(regions[i].Text, targets[i], spans) is null)
                throw new InvalidOperationException("Saved accent mapping does not verify against the unchanged source and target.");
        return value;
    }

    private sealed record SavedStyling(int Version, string[] Revisions, PreparedCaptionStyles Prepared);
    private static readonly JsonSerializerOptions StorageOptions = new() {
        IncludeFields = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new StoredColor(), new StoredWeight(), new StoredRect() } };
    private sealed class StoredColor : JsonConverter<Color>
    {
        public override Color Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => (Color)ColorConverter.ConvertFromString(reader.GetString()!);
        public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }
    private sealed class StoredWeight : JsonConverter<FontWeight>
    {
        public override FontWeight Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => FontWeight.FromOpenTypeWeight(reader.GetInt32());
        public override void Write(Utf8JsonWriter writer, FontWeight value, JsonSerializerOptions options) => writer.WriteNumberValue(value.ToOpenTypeWeight());
    }
    private sealed class StoredRect : JsonConverter<Rect>
    {
        public override Rect Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Rect.Parse(reader.GetString()!);
        public override void Write(Utf8JsonWriter writer, Rect value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }
}

internal sealed record AccentMappingResult(string SourceText, string? Translation, EmphasisSpan? Span, string Result);
