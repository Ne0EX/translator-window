using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Tsuzuki.Local;

public enum SubtitleStyle { Overlay, Overwrite }
internal sealed record CaptionOutcome(string Cover, string Placement, string Style = "body",
    string CoverKind = "none", string? CoverReason = null, bool CoverComplete = true,
    string CaptionBranch = "none", string? StyleEvidence = null, string MaskKind = "rect", SourceStyleEvidence? MeasuredStyle = null,
    FaceMatch? FaceMatch = null, DisplayFit? DisplayFit = null);

/// <summary>The one cover drawn over a region's source lettering, decided before any caption is placed.</summary>
internal abstract record ResolvedCover
{
    private protected ResolvedCover() { }
    // Source: "eraser" | "paper-mask" | "container" | "display".
    internal sealed record Erased(string Source) : ResolvedCover;
    internal sealed record Inpainted(bool Complete = true) : ResolvedCover;
    internal sealed record Plate(string Reason) : ResolvedCover;
    // A white rectangle fitted to the lettering: the cover failure that hides Japanese no patch rebuilt.
    internal sealed record FallbackSquare(Drawing.Rectangle Bounds, PatchFailure Reason, bool Complete) : ResolvedCover;
    // Reason: "pending" | "no-cover".
    internal sealed record None(string Reason) : ResolvedCover;

    internal string Kind => this switch
    {
        Erased => "erased", Inpainted => "inpainted", Plate => "plate", FallbackSquare => "fallback-square", _ => "none"
    };

    internal string? Cause => this switch
    {
        Erased erased => erased.Source,
        Plate plate => plate.Reason,
        FallbackSquare square => string.Concat(square.Reason.ToString().Select((character, at) =>
            at > 0 && char.IsUpper(character) ? "-" + char.ToLowerInvariant(character) : char.ToLowerInvariant(character).ToString())),
        None none => none.Reason,
        _ => null
    };
}

// None: no erase, or it would touch another region's lettering. Flat: the eraser rebuilt a plain ground.
internal enum EraserVerdict { None, Textured, Flat }

internal static class CoverPolicy
{
    internal static bool PlacementGround(bool letteringComplete, ResolvedCover? cover, bool applied, bool containsSource)
        => applied && (letteringComplete || containsSource && cover is ResolvedCover.Inpainted { Complete: true });

    /// <summary>A missing patch or rejected no-patch classification falls back to the white square; an eraser that rebuilt flat ground (a dark or
    /// grey panel the worker's bright-paper test calls art) is a clean cover and wins over it.</summary>
    internal static ResolvedCover Decide(PatchState patch, bool artFound, EraserVerdict eraser, bool paperMaskAllowed,
        (Drawing.Rectangle Bounds, bool Complete) fallback)
    {
        PatchFailure? failure = patch switch
        {
            PatchState.Delivered when artFound => null,
            PatchState.Delivered => PatchFailure.ArtUnavailable,
            PatchState.Missing missing => missing.Reason,
            _ => null
        };
        if (eraser == EraserVerdict.Flat) return new ResolvedCover.Erased("eraser");
        if (patch is PatchState.Delivered && artFound) return new ResolvedCover.Inpainted();
        if (failure is { } reason)
            return new ResolvedCover.FallbackSquare(fallback.Bounds, reason, fallback.Complete);
        if (eraser != EraserVerdict.None) return new ResolvedCover.Erased("eraser");
        if (paperMaskAllowed) return new ResolvedCover.Erased("paper-mask");
        if (patch is PatchState.NotNeeded)
            return new ResolvedCover.FallbackSquare(fallback.Bounds, PatchFailure.Rejected, fallback.Complete);
        return new ResolvedCover.None(patch is PatchState.Pending ? "pending" : "no-cover");
    }

    /// <summary>The lettering box (outline included) clipped to the capture; for each protected neighbour it still meets,
    /// the facing edge that gives up the least area is pulled back. Complete when it still holds the detected box.</summary>
    internal static (Drawing.Rectangle Bounds, bool Complete) Fallback(Drawing.Rectangle lettering, Drawing.Rectangle core,
        Drawing.Rectangle capture, IReadOnlyList<Drawing.Rectangle> protectedNeighbours)
    {
        var bounds = Drawing.Rectangle.Intersect(lettering, capture);
        foreach (var neighbour in protectedNeighbours)
        {
            if (!bounds.IntersectsWith(neighbour)) continue;
            var r = bounds;
            bounds = new[] {
                Drawing.Rectangle.FromLTRB(r.Left, r.Top, Math.Min(r.Right, neighbour.Left), r.Bottom),
                Drawing.Rectangle.FromLTRB(Math.Max(r.Left, neighbour.Right), r.Top, r.Right, r.Bottom),
                Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, Math.Min(r.Bottom, neighbour.Top)),
                Drawing.Rectangle.FromLTRB(r.Left, Math.Max(r.Top, neighbour.Bottom), r.Right, r.Bottom) }
                .Where(candidate => candidate.Width > 0 && candidate.Height > 0)
                .DefaultIfEmpty(Drawing.Rectangle.Empty).MaxBy(candidate => (long)candidate.Width * candidate.Height);
        }
        return (bounds, !bounds.IsEmpty && bounds.Contains(Drawing.Rectangle.Intersect(core, capture)));
    }

    // The ink of a mark that stays reaches a little past its box. A neighbour's cover leaves that rim too, as far as the middle between them.
    internal static Drawing.Rectangle Kept(Drawing.Rectangle mark, Drawing.Rectangle own)
    {
        const int rim = 6;
        if (mark.Width <= 0 || mark.Height <= 0 || mark.IntersectsWith(own)) return mark;
        return Drawing.Rectangle.FromLTRB(
            mark.Left - (own.Right <= mark.Left ? Math.Min(rim, (mark.Left - own.Right) / 2) : rim),
            mark.Top - (own.Bottom <= mark.Top ? Math.Min(rim, (mark.Top - own.Bottom) / 2) : rim),
            mark.Right + (own.Left >= mark.Right ? Math.Min(rim, (own.Left - mark.Right) / 2) : rim),
            mark.Bottom + (own.Top >= mark.Bottom ? Math.Min(rim, (own.Top - mark.Bottom) / 2) : rim));
    }

    // Preserve all safe patch pixels, including those beyond a shallow overlap at a protected edge.
    internal static (List<Drawing.Rectangle> Parts, bool Complete) PatchParts(Drawing.Rectangle patch, Drawing.Rectangle core,
        Drawing.Rectangle capture, IReadOnlyList<Drawing.Rectangle> protectedNeighbours)
    {
        const int maxParts = 64;
        var bounds = Drawing.Rectangle.Intersect(patch, capture);
        var parts = new List<Drawing.Rectangle>();
        if (bounds.IsEmpty) return (parts, false);
        parts.Add(bounds);
        var visibleCore = Drawing.Rectangle.Intersect(core, capture);
        bool complete = bounds.Contains(visibleCore);
        foreach (var neighbour in protectedNeighbours)
        {
            if (!bounds.IntersectsWith(neighbour)) continue;
            if (visibleCore.IntersectsWith(neighbour)) complete = false;
            int count = parts.Count;
            for (int i = count - 1; i >= 0; i--)
            {
                var part = parts[i];
                var overlap = Drawing.Rectangle.Intersect(part, neighbour);
                if (overlap.IsEmpty) continue;
                parts.RemoveAt(i);
                Add(Drawing.Rectangle.FromLTRB(part.Left, part.Top, part.Right, overlap.Top));
                Add(Drawing.Rectangle.FromLTRB(part.Left, overlap.Bottom, part.Right, part.Bottom));
                Add(Drawing.Rectangle.FromLTRB(part.Left, overlap.Top, overlap.Left, overlap.Bottom));
                Add(Drawing.Rectangle.FromLTRB(overlap.Right, overlap.Top, part.Right, overlap.Bottom));
                if (parts.Count > maxParts)
                {
                    // Complexity cap: the legacy single-rectangle fallback remains conservative.
                    var safe = Fallback(bounds, core, capture, protectedNeighbours);
                    return (safe.Bounds.IsEmpty ? new List<Drawing.Rectangle>() : new List<Drawing.Rectangle> { safe.Bounds }, safe.Complete);
                }
            }
        }
        return (parts, parts.Count > 0 && complete);

        void Add(Drawing.Rectangle rectangle)
        {
            if (rectangle.Width > 0 && rectangle.Height > 0) parts.Add(rectangle);
        }
    }

    // A region reports its worst part, including art clipped into a detected core.
    internal static int Severity(ResolvedCover cover) => cover switch
    {
        ResolvedCover.None => 6,
        ResolvedCover.FallbackSquare { Complete: false } => 5, ResolvedCover.FallbackSquare => 4,
        ResolvedCover.Inpainted { Complete: false } => 3,
        ResolvedCover.Inpainted => 2, ResolvedCover.Erased => 1, _ => 0
    };
}

public sealed class SubtitleLayoutException : InvalidOperationException
{
    public bool BackgroundRejected { get; }
    public string Limit { get; }
    public int? RegionIndex { get; }
    public SubtitleLayoutException(bool backgroundRejected = false, string limit = "readable-placement", int? regionIndex = null)
        : base($"There is not enough space for readable subtitles ({limit}"
            + (regionIndex is { } index ? $", region {index}" : "") + "). Select a smaller set of text or zoom the page out.")
        => (BackgroundRejected, Limit, RegionIndex) = (backgroundRejected, limit, regionIndex);
}

public sealed class SubtitleOverlay : Window
{
    internal sealed class LayoutWork
    {
        public int CandidateFits { get; set; }
        public long BackgroundPixels { get; set; }
        public int BackgroundCalls { get; set; }
        public int WrapCalls { get; set; }
        public int ThaiWordCalls { get; set; }
        public int AutoBlockCalls { get; set; }
        public int ContourFits { get; set; }
        public long BreakPenaltyCalls { get; set; }
        public Dictionary<string, double> Milliseconds { get; } = new();
        internal IDisposable Time(string stage) => new Timer(this, stage);
        private sealed class Timer(LayoutWork work, string stage) : IDisposable
        {
            private readonly long start = System.Diagnostics.Stopwatch.GetTimestamp();
            public void Dispose() => work.Milliseconds[stage] = work.Milliseconds.GetValueOrDefault(stage)
                + System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }
    [ThreadStatic] internal static LayoutWork? MeasuredWork;
    private const int MaxCaptionRegions = 256;
    private const int MaxCaptionLength = 1_024;
    private const long MaxTextLayoutWork = 1_000_000;
    private const long MaxCoverPixels = 4_000_000;
    private const long MaxFloodPixels = 256_000_000;
    private const int MaxPlacementChecks = 16_384;
    private const long MaxBackgroundPixelSamples = 32_000_000;
    private sealed record PlannedCaption(Border Caption, Drawing.Rectangle Bounds, double FontSize, string Text);
    internal sealed class RenderWorkBudget
    {
        private int placementChecks;
        private long backgroundPixelSamples;
        private readonly long maxBackgroundPixelSamples;

        public RenderWorkBudget(long capturePixels, int regionCount = 1)
        {
            // Dense views qualify separate placements; allow one captured-view scan per additional region, capped at 128M.
            maxBackgroundPixelSamples = MaxBackgroundPixelSamples + Math.Min(3 * MaxBackgroundPixelSamples,
                Math.Min(capturePixels, MaxBackgroundPixelSamples) * Math.Clamp(regionCount - 1, 0, MaxCaptionRegions));
        }

        // Contour rows sampled for caption fitting, shared by every size, lobe and distribution tried in this render.
        public Dictionary<(SourceCoverPlan Plan, int Neighbors, int Left, int Width, int Y), bool[]> ContourRows { get; } = new();

        public void CheckPlacement()
        {
            if (MeasuredWork is { } work) work.CandidateFits++;
            if (++placementChecks > MaxPlacementChecks) throw new SubtitleLayoutException(limit: "placement-checks");
        }

        public void SampleBackgroundRow(int width)
        {
            if (MeasuredWork is { } work) work.BackgroundPixels += width;
            backgroundPixelSamples += width;
            if (backgroundPixelSamples > maxBackgroundPixelSamples) throw new SubtitleLayoutException(limit: "background-pixels");
        }
    }
    private readonly Canvas canvas = new() { ClipToBounds = true, IsHitTestVisible = false };
    private UIElement[]? rollbackChildren;
    private IReadOnlyList<CaptionOutcome>? rollbackOutcomes;
    internal const int RevealDurationMs = 200;
    internal const int RevealStaggerMs = 50;
    internal static Func<bool> ClientAreaAnimation = () => SystemParameters.ClientAreaAnimation;
    internal static Func<long> RevealTickCount = () => Environment.TickCount64;
    internal sealed record CaptionReveal(int Index, Drawing.Rectangle Bounds);
    internal IReadOnlyList<CaptionReveal> NewCaptions { get; private set; } = Array.Empty<CaptionReveal>();
    internal int LastRevealDurationMs { get; private set; }
    private Dictionary<(Drawing.Rectangle Source, string Text), long> shown = new();
    private Dictionary<Border, long> revealStarts = new();
    private (Dictionary<(Drawing.Rectangle, string), long> Shown, Dictionary<Border, long> Starts,
        IReadOnlyList<CaptionReveal> Captions, int Duration)? rollbackReveals;
    private BitmapSource? layoutFrame;
    private byte[]? layoutPixels;
    private readonly Dictionary<(string Text, double Size, double Width, string Typeface, FontWeight Weight), string?> wrappedCache = new();
    private BitmapSource? maskFrame;
    private int maskPatchRevision;
    private Drawing.Rectangle maskCapture;
    private readonly Dictionary<Drawing.Rectangle, Brush> maskCache = new();
    private readonly Dictionary<(Drawing.Rectangle Source, Drawing.Rectangle Mask),
        (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool LetteringComplete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer)?> sourceCoverCache = new();
    private readonly Dictionary<Drawing.Rectangle, (ErasedLettering? Value, Brush? Brush)> erasedCache = new();
    private object? erasedFrame;

    // Capture-local lettering bounds; one erase per frame and source box, shared by style evidence, covers and fallbacks.
    private (ErasedLettering? Value, Brush? Brush) ErasedFor(byte[] pixels, Drawing.Rectangle capture, Drawing.Rectangle local,
        object? frame, CancellationToken cancellationToken)
    {
        if (frame is null || !ReferenceEquals(frame, erasedFrame)) { erasedCache.Clear(); erasedFrame = frame; }
        if (erasedCache.TryGetValue(local, out var known)) return known;
        var value = LetteringEraser.Erase(pixels, capture.Width, capture.Height, local, cancellationToken);
        return erasedCache[local] = (value, value is null ? null : PatchBrush(value.Patch, value.Bounds));
    }

    private static Brush PatchBrush(byte[] bgra, Drawing.Rectangle bounds, Drawing.Rectangle? clip = null)
    {
        var image = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32, null, bgra, bounds.Width * 4);
        image.Freeze();
        var brush = new ImageBrush(clip is { } area ? new CroppedBitmap(image,
            new Int32Rect(area.X - bounds.X, area.Y - bounds.Y, area.Width, area.Height)) : image) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }
    private static Brush PatchBrush(BitmapSource image, Drawing.Rectangle bounds, Drawing.Rectangle clip)
    {
        var brush = new ImageBrush(image) {
            Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(clip.X - bounds.X, clip.Y - bounds.Y, clip.Width, clip.Height)
        };
        brush.Freeze();
        return brush;
    }
    internal static string FinalMaskKind(TextRegion region, SourceStyleEvidence? measured)
    {
        foreach (var part in region.Cover.Parts)
            if (part.Cleaning is not null) return region.MaskKind;
        return measured?.GlyphOwnership == true ? "glyph" : measured is not null && region.Ownership?.Kind == "ink" ? "ink" : region.MaskKind;
    }
    private readonly Dictionary<(Drawing.Rectangle Source, Drawing.Rectangle Mask),
        (SourceCoverPlan? Plan, SourceCoverPlan? Footprint)> sourcePlanCache = new();
    private readonly Dictionary<Drawing.Rectangle, DisplayLettering?> displayCache = new();
    private readonly Dictionary<Drawing.Rectangle, double?> letterHeightCache = new();
    private BitmapSource? calibrationFrame;
    private double? bodyCalibration;
    private Dictionary<(Drawing.Rectangle Bounds, string Revision), double> sizeTargets = new();
    private (double? Body, Dictionary<(Drawing.Rectangle, string), double> Targets)? rollbackCalibration;
    // Sizes a verified scroll brought to this frame. A draw inherits nothing else, so a page ends the same however it filled in.
    private (double? Body, Dictionary<(Drawing.Rectangle, string), double> Targets) carried = (null, new());
    private sealed class StylePreparation
    {
        internal readonly SourceStyleCache Cache = new();
        internal readonly Dictionary<(string Pixels, int Width, int Height, Drawing.Rectangle Bounds, bool Vertical,
            int Count, string? Fill, double? Cell, bool Outline, bool RecoverCells, bool Body), SourceStyleEvidence?> LineStyles = new();
        internal (TextRegion[] Regions, SourceStyleEvidence?[] Input,
            (Drawing.Rectangle Bounds, byte[] Bgra)?[] Patches, SourceStyleEvidence?[] Result)? LetteringPage;
        internal BitmapSource? Frame;
        internal byte[]? Pixels;
        internal BitmapSource? MatchFrame;
        internal double MatchPixelsPerDip;
        internal readonly Dictionary<(Drawing.Rectangle Bounds, string Revision, string Target, CaptionStyleProfile Selected), CaptionStyleProfile> Matches = new();
        internal readonly Dictionary<(Drawing.Rectangle Bounds, string Revision, SourceStyleEvidence? Geometry,
            string Target, CaptionStyleProfile Profile, double Body, double Scale, double PixelsPerDip), DisplayFit?> DisplayFits = new();
        internal int DisplayFitCount;
        internal int LineAnalysisCount;
        internal BitmapSource? CueFrame;
        internal readonly Dictionary<Drawing.Rectangle, DisplayLettering.BandColors?> Bands = new();
        internal readonly Dictionary<(Drawing.Rectangle Bounds, SourceStyleEvidence? Evidence, string Reason, byte[]? Clean), TitlePlate?> Plates = new();
        internal readonly Dictionary<(Drawing.Rectangle Source, Drawing.Rectangle Context), SourceStyleEvidence> Geometry = new();
        internal readonly Dictionary<(Drawing.Rectangle Source, string Text, double Height, double Body, bool Balloon), bool> Headings = new();
        internal (Drawing.Rectangle Bounds, bool Kept)[] HeadingRegions = Array.Empty<(Drawing.Rectangle, bool)>();
        internal readonly Dictionary<Drawing.Rectangle, bool?> Containers = new();
        internal readonly Dictionary<Drawing.Rectangle, double?> BodyHeights = new();
        internal (Drawing.Rectangle Bounds, string? Passage)[] CueRegions = Array.Empty<(Drawing.Rectangle, string?)>();
        internal int BandPixels, ContainerChecks, PerimeterPixels;
        internal bool? OpenPaperPerimeter;
    }
    private StylePreparation stylePreparation = new();
    internal int StyleAnalysisThreadId => stylePreparation.Cache.AnalysisThreadId;
    internal int StyleAnalysisCount => stylePreparation.Cache.AnalysisCount;
    internal int StyleDisplayFitCount => stylePreparation.DisplayFitCount;
    internal int StyleLineAnalysisCount => stylePreparation.LineAnalysisCount;
    internal int StyleMatchingThreadId { get; private set; }
    internal int StyleRoleBandPixels => stylePreparation.BandPixels;
    internal int StyleRoleContainerChecks => stylePreparation.ContainerChecks;
    internal int StyleRolePerimeterPixels => stylePreparation.PerimeterPixels;
    internal bool? StyleRoleOpenPaperPerimeter => stylePreparation.OpenPaperPerimeter;
    private Drawing.Rectangle plainMarginCapture;
    private Drawing.Rectangle[]? plainMarginMasks;
    private Drawing.Rectangle[]? plainMargins;
    private BitmapSource? captionFrame;
    private Drawing.Rectangle[]? captionSources;
    private (string? Id, int Order, int Count, string Revision, RegionCover Cover)[]? captionPassages;
    private Dictionary<int, string>? captionWithheld;
    private DisplayLettering?[]? captionDisplays;
    private int captionPadding;
    private (Drawing.Rectangle Capture, SubtitleStyle Style, bool JapaneseToThai,
        double ScaleX, double ScaleY, CaptionStyleProfile CaptionStyle) captionOptions;
    private sealed record CachedCaption(string Translation, string SourceText, Drawing.Rectangle Source,
        Border? Caption, Drawing.Rectangle Bounds, Border? Badge, Drawing.Rectangle BadgeBounds,
        double FontSize, string DisplayText, SourceCoverPlan[]? NeighborCovers = null);
    private readonly Dictionary<(CanonicalTranslation Translation, CaptionStyleProfile Style, double ScaleX, double ScaleY, string? Association, string Evidence), CanonicalDistribution> canonicalDistributions = new();
    internal IReadOnlyList<CanonicalPlacementOutcome> CanonicalOutcomes { get; private set; } = Array.Empty<CanonicalPlacementOutcome>();
    internal sealed record CanonicalPlacementOutcome(string SourceRevision, string CanonicalText, int[] RegionIndices,
        int[] SourceOrders, CanonicalTextSpan[] Spans, int MeasuredDistributions, string Placement, string? Reason,
        string? AssociationId = null);
    private readonly Dictionary<int, CachedCaption> captionCache = new();
    private nint handle;
    private double displayPixelsPerDip = 1;
    public nint ControlsHandle { get; set; }
    internal IReadOnlyList<CaptionOutcome> Outcomes { get; private set; } = Array.Empty<CaptionOutcome>();
    internal Action<string>? PlacementTrace { get; set; }

    // Lift: the translation sheet peels off the page from its bottom-right corner, as tracing paper does, and lies back on release.
    internal static int LiftMs { get; set; } = 280;   // the reader can tune these in Options
    private static int SettleMs => LiftMs * 4 / 5;
    internal static readonly DependencyProperty LiftProgressProperty = DependencyProperty.Register("LiftProgress", typeof(double),
        typeof(SubtitleOverlay), new PropertyMetadata(0.0, (overlay, _) => ((SubtitleOverlay)overlay).ApplyLift()));
    internal bool Lifted { get; private set; }
    private Geometry? exclusion;
    private Rect sheet, watched = Rect.Empty;
    private Peel? peel;
    internal Rect Sheet => sheet;

    // Backlight: the sheet goes faint and frosted, as on a light table, so the page and its translation show together.
    internal static double BacklightOpacity { get; set; } = 0.2;
    internal static double BacklightFrost { get; set; } = 0.1;   // the flat paper veil over the page; grain, cloud and rim stay at any value
    internal static readonly DependencyProperty BacklightProgressProperty = DependencyProperty.Register("BacklightProgress", typeof(double),
        typeof(SubtitleOverlay), new PropertyMetadata(0.0, (overlay, _) => ((SubtitleOverlay)overlay).ApplyBacklight()));
    internal bool Backlit { get; private set; }

    internal void Backlight(bool on)
    {
        Dispatcher.VerifyAccess();
        if (on == Backlit) return;
        Backlit = on;
        // shortcut: the sheet is measured when the gesture starts, so a caption that appears beside the watched area while it is held lies outside the frost, re-measure on a caption change if readers hold it across pages.
        if (on && !Lifted) MeasureSheet();
        double to = on ? 1 : 0;
        if (!ClientAreaAnimation())
        {
            BeginAnimation(BacklightProgressProperty, null);
            SetValue(BacklightProgressProperty, to);
            return;
        }
        BeginAnimation(BacklightProgressProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
    }

    private void ApplyBacklight()
    {
        double fade = (double)GetValue(BacklightProgressProperty);
        canvas.Opacity = fade <= 0 ? 1 : fade >= 1 ? BacklightOpacity : 1 - fade * (1 - BacklightOpacity);
        InvalidateVisual();
    }

    internal void Lift(bool up)
    {
        Dispatcher.VerifyAccess();
        if (up == Lifted) return;
        Lifted = up;
        if (up) MeasureSheet();
        double to = up ? 1 : 0;
        if (!ClientAreaAnimation())
        {
            BeginAnimation(LiftProgressProperty, null);
            SetValue(LiftProgressProperty, to);
            return;
        }
        // Leaving, the sheet speeds up, so the eye sees the corner taken up before the rest sweeps off; coming back it slows into place.
        BeginAnimation(LiftProgressProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(up ? LiftMs : SettleMs))
        { EasingFunction = new QuadraticEase { EasingMode = up ? EasingMode.EaseIn : EasingMode.EaseOut } });
    }

    // The sheet lies over everything Tsuzuki watches and under every caption, so it lifts from the corner of the page.
    private void MeasureSheet()
    {
        sheet = Rect.Empty;
        foreach (var child in canvas.Children.OfType<FrameworkElement>())
        {
            double x = Canvas.GetLeft(child), y = Canvas.GetTop(child);
            if (!double.IsNaN(x) && !double.IsNaN(y)) sheet.Union(new Rect(x, y, child.ActualWidth, child.ActualHeight));
        }
        if (!sheet.IsEmpty) sheet.Inflate(40, 28);
        sheet.Union(watched);
        if (sheet.IsEmpty) sheet = new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
    }

    private void ApplyLift()
    {
        double progress = (double)GetValue(LiftProgressProperty);
        bool peeling = progress > 0 && progress < 1;
        if (peeling && peel is null && AdornerLayer.GetAdornerLayer(canvas) is { } layer) layer.Add(peel = new Peel(this));
        else if (!peeling && peel is not null) { (VisualTreeHelper.GetParent(peel) as AdornerLayer)?.Remove(peel); peel = null; }
        canvas.Clip = LiftClip(progress);
        Repaint();
    }

    // The peel and the frost are drawn, not laid out; they redraw when the lift or the controls window changes.
    private void Repaint()
    {
        peel?.InvalidateVisual();
        if ((double)GetValue(BacklightProgressProperty) > 0) InvalidateVisual();
    }

    // The fold line, as its normal and offset. Its pivot climbs the right edge from the bottom-right corner and then runs
    // left along the top edge while the line turns from 45 degrees toward the horizontal, so the sheet ends rolled along its
    // top. Each step moves the pivot up or left and turns the line one way, so a point once peeled is never covered again.
    private static (Vector Normal, double Offset) Fold(Rect rect, double progress)
    {
        double along = Math.Clamp(progress, 0, 1) * (rect.Width + rect.Height), turn = Math.Clamp((progress - 0.4) / 0.6, 0, 1);
        var pivot = along <= rect.Height ? new Point(rect.Right, rect.Bottom - along) : new Point(rect.Right - (along - rect.Height), rect.Top);
        double angle = Math.PI / 4 * (1 + turn * turn * (3 - 2 * turn));
        var normal = new Vector(Math.Cos(angle), Math.Sin(angle));
        return (normal, normal.X * pivot.X + normal.Y * pivot.Y);
    }

    // One side of the fold: the rectangle cut by the half-plane on the lying or the peeled side of the line.
    private static List<Point> Cut(Rect rect, Vector normal, double offset, bool peeled)
    {
        var corners = new[] { rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft };
        double Keep(Point point) => (peeled ? -1 : 1) * (offset - (normal.X * point.X + normal.Y * point.Y));
        var side = new List<Point>();
        for (int index = 0; index < 4; index++)
        {
            Point from = corners[index], to = corners[(index + 1) % 4];
            double a = Keep(from), b = Keep(to);
            if (a >= 0) side.Add(from);
            if ((a >= 0) != (b >= 0)) side.Add(from + (to - from) * (a / (a - b)));
        }
        return side;
    }

    private static StreamGeometry Shape(IReadOnlyList<Point> points, bool closed)
    {
        var shape = new StreamGeometry();
        using (var context = shape.Open())
        {
            context.BeginFigure(points[0], closed, closed);
            context.PolyLineTo(points.Skip(1).ToList(), true, false);
        }
        shape.Freeze();
        return shape;
    }

    // What still lies on the page: the sheet on the near side of the fold. Null when nothing is lifted.
    private Geometry? Lying(double progress)
    {
        if (progress <= 0) return null;
        if (progress >= 1) return Geometry.Empty;
        var (normal, offset) = Fold(sheet, progress);
        var lying = Cut(sheet, normal, offset, false);
        return lying.Count < 3 ? Geometry.Empty : Shape(lying, true);
    }

    private Geometry? LiftClip(double progress)
    {
        var lying = Lying(progress);
        return lying is null || exclusion is null || lying.IsEmpty() ? lying ?? exclusion : new CombinedGeometry(GeometryCombineMode.Intersect, exclusion, lying);
    }

    private static Pen Line(Color colour, double width)
    {
        var pen = new Pen(new SolidColorBrush(colour), width) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static Brush Gradient(Point from, Point to, params (double At, Color Colour)[] stops)
    {
        var brush = new LinearGradientBrush(new GradientStopCollection(stops.Select(stop => new GradientStop(stop.Colour, stop.At))), from, to)
        { MappingMode = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    // The tracing-paper textures, loaded on first use; none in high contrast.
    private static Brush? grain, cloud;
    private static void LoadTextures()
    {
        if (Paper.HighContrast || grain is not null) return;
        grain = Paper.Tile("Grain", 256);
        cloud = Paper.Tile("Cloud", 640);
    }

    // The frosted sheet under the faint captions: a paper wash, uneven density and grain, and a quiet edge that lets it
    // lie on the page. No blur: the layered window cannot blur the page, and blur would cost the reader the original.
    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        double fade = (double)GetValue(BacklightProgressProperty);
        if (fade <= 0 || sheet.IsEmpty) return;
        LoadTextures();
        int pushed = 0;
        if (exclusion is not null) { context.PushClip(exclusion); pushed++; }
        if (Lying((double)GetValue(LiftProgressProperty)) is { } lying) { context.PushClip(lying); pushed++; }
        var paper = Paper.HighContrast ? SystemColors.WindowColor : Color.FromRgb(0xFA, 0xFA, 0xF7);
        byte Alpha(double amount) => (byte)Math.Round(255 * Math.Clamp(amount * fade, 0, 1));
        for (int ring = 3; ring >= 1; ring--)
            context.DrawRoundedRectangle(null, Line(Color.FromArgb(Alpha(0.05 / ring), 40, 40, 36), ring * 2), sheet, 2, 2);
        // The veil is kept thin: under it the page's own lettering must stay easy to read.
        context.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(Alpha(BacklightFrost), paper.R, paper.G, paper.B)), null, sheet, 2, 2);
        if (cloud is not null && grain is not null)
        {
            context.PushOpacity(fade);
            context.PushOpacity(0.5);
            context.DrawRectangle(cloud, null, sheet);
            context.Pop();
            context.PushOpacity(0.8);
            context.DrawRectangle(grain, null, sheet);
            context.Pop();
            context.Pop();
        }
        var rim = sheet; rim.Inflate(-0.5, -0.5);
        context.DrawRoundedRectangle(null, Line(Color.FromArgb(Alpha(0.6), paper.R, paper.G, paper.B), 1), rim, 2, 2);
        while (pushed-- > 0) context.Pop();
    }

    // The peeled part of the sheet, drawn above the captions: the back of the paper folded over the part still lying flat.
    private sealed class Peel : Adorner
    {
        private readonly SubtitleOverlay owner;

        internal Peel(SubtitleOverlay owner) : base(owner.canvas)
        {
            this.owner = owner;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext context)
        {
            double progress = (double)owner.GetValue(LiftProgressProperty);
            var rect = owner.sheet;
            if (progress <= 0 || progress >= 1 || rect.IsEmpty) return;
            LoadTextures();
            var (normal, offset) = Fold(rect, progress);
            double Beyond(Point point) => normal.X * point.X + normal.Y * point.Y - offset;
            var peeled = Cut(rect, normal, offset, true);
            int count = peeled.Count, seam = Enumerable.Range(0, count).FirstOrDefault(i => Beyond(peeled[i]) < 1e-6 && Beyond(peeled[(i + 1) % count]) < 1e-6, -1);
            if (count < 3 || seam < 0) return;
            // The fold chord runs from one seam vertex to the next; the free edge is everything else, from one end of the chord to the other.
            Point a = peeled[seam], b = peeled[(seam + 1) % count], middle = new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var free = Enumerable.Range(0, count).Select(i => peeled[(seam + 1 + i) % count]).ToList();
            // Lifted toward the viewer the flap looks shorter than the paper it folds from, and shorter the further the peel goes.
            // Its depth follows the sheet's size: a fixed depth turns into a thin blade on a page-sized sheet.
            double reach = peeled.Max(Beyond);
            if (reach <= 0) return;
            double depth = Math.Min(0.6 * reach, (0.46 - 0.36 * progress) * Math.Min(rect.Width, rect.Height)), c = 1 + depth / reach;
            Point Mirror(Point point) => point - c * Beyond(point) * normal;
            var flap = Shape(free.Select(Mirror).ToList(), true);

            if (owner.exclusion is not null) context.PushClip(owner.exclusion);
            double fade = 1 - Math.Clamp((progress - 0.92) / 0.08, 0, 1);
            if (fade < 1) context.PushOpacity(fade);
            // Shadow of the flap's free edge on the sheet and the page, and of the sheet's lifted edge on the page.
            var edge = Shape(free.Select(Mirror).ToList(), false);
            for (int step = 0; step < 9; step++)
                context.DrawGeometry(null, Line(Color.FromArgb(8, 30, 28, 24), 5 + step * 3), edge);
            context.PushClip(new RectangleGeometry(rect));
            context.DrawGeometry(Gradient(middle, middle + 26 * normal, (0, Color.FromArgb(70, 30, 28, 24)), (1, Color.FromArgb(0, 30, 28, 24))), null,
                Shape(new[] { a, b, b + 26 * normal - 0.12 * (b - a), a + 26 * normal + 0.12 * (b - a) }, true));
            context.Pop();
            // The back of the paper: milky, a little darker away from the fold, with grain.
            context.DrawGeometry(Gradient(middle, middle - depth * normal, (0, Color.FromArgb(205, 253, 252, 248)), (1, Color.FromArgb(188, 236, 234, 226))), null, flap);
            if (cloud is not null && grain is not null)
            {
                context.PushClip(flap);
                context.PushOpacity(0.6);
                context.DrawRectangle(cloud, null, rect);
                context.DrawRectangle(grain, null, rect);
                context.Pop();
                context.Pop();
            }
            // The soft crest of the fold, and the crisp free edge.
            context.PushClip(new RectangleGeometry(rect));
            context.DrawGeometry(Gradient(middle - 10 * normal, middle + 3 * normal, (0, Color.FromArgb(0, 255, 255, 255)), (0.55, Color.FromArgb(120, 255, 255, 255)),
                (0.78, Color.FromArgb(200, 255, 255, 255)), (1, Color.FromArgb(0, 255, 255, 255))), null,
                Shape(new[] { a - 10 * normal, b - 10 * normal, b + 3 * normal, a + 3 * normal }, true));
            context.Pop();
            context.DrawGeometry(null, Line(Color.FromArgb(120, 90, 88, 80), 1), edge);
            if (fade < 1) context.Pop();
            if (owner.exclusion is not null) context.Pop();
        }
    }

    public SubtitleOverlay()
    {
        Title = "Local translator subtitles";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        Width = Height = 1;
        Content = canvas;
        Closed += (_, _) => renderGeneration++;
        displayPixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        SourceInitialized += (_, _) => {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            double scale = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1;
            Volatile.Write(ref displayPixelsPerDip, 1 / scale);
            ConfigureNativeWindow();
        };
    }

    internal bool DisplayFitsCurrent(PreparedCaptionStyles? prepared)
        => DisplayFitsCurrent(prepared, Volatile.Read(ref displayPixelsPerDip));

    internal static bool DisplayFitsCurrent(PreparedCaptionStyles? prepared, double pixelsPerDip)
    {
        if (prepared is null) return true;
        foreach (var profile in prepared.Profiles)
            if (profile.DisplayFit is { } fit && fit.PixelsPerDip != pixelsPerDip) return false;
        if (prepared.AbstainedDisplayFits is { } abstentions)
            foreach (var fit in abstentions)
                if (fit is not null && fit.PixelsPerDip != pixelsPerDip) return false;
        return true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Volatile.Write(ref displayPixelsPerDip, newDpi.PixelsPerDip);
    }

    internal Task PrepareThaiLayoutAsync()
    {
        Dispatcher.VerifyAccess();
        // Create the click-through HWND while it is still empty and hidden. Font and WinRT
        // initialization use disposable objects on their own STA; no UI object crosses threads.
        PrepareWindow();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                const string sample = "\u0e20\u0e32\u0e29\u0e32\u0e44\u0e17\u0e22";
                _ = ThaiWords(sample);
                var text = new TextBlock {
                    Text = sample, FontFamily = new FontFamily("Leelawadee UI"), FontSize = 24,
                    Language = XmlLanguage.GetLanguage("th-TH")
                };
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "Thai layout warmup" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private long renderGeneration;
    /// <summary>Rises with every render, rollback and clear.</summary>
    internal long RenderGeneration => renderGeneration;

    public void Clear()
    {
        Dispatcher.VerifyAccess();
        renderGeneration++;
        rollbackChildren = null;
        rollbackOutcomes = null;
        rollbackReveals = null;
        shown.Clear();
        revealStarts.Clear();
        NewCaptions = Array.Empty<CaptionReveal>();
        LastRevealDurationMs = 0;
        canvas.Children.Clear();
        Outcomes = Array.Empty<CaptionOutcome>();
        layoutFrame = maskFrame = null;
        displayCache.Clear();
        letterHeightCache.Clear();
        calibrationFrame = null;
        bodyCalibration = null;
        sizeTargets.Clear();
        carried = (null, new());
        rollbackCalibration = null;
        Interlocked.Exchange(ref stylePreparation, new());
        layoutPixels = null;
        captionFrame = null;
        captionSources = null;
        captionPassages = null;
        captionDisplays = null;
        wrappedCache.Clear();
        maskCache.Clear();
        sourceCoverCache.Clear();
        sourcePlanCache.Clear();
        plainMarginMasks = plainMargins = null;
        captionCache.Clear();
        canonicalDistributions.Clear();
        CanonicalOutcomes = Array.Empty<CanonicalPlacementOutcome>();
        Hide();
    }

    internal int StyledHeadingCount => canvas.Children.OfType<Border>()
        .Count(border => border.Child is TextBlock { Tag: SourceCoverPlan });

    internal void ConfirmRender() { rollbackChildren = null; rollbackOutcomes = null; rollbackCalibration = null; rollbackReveals = null; }

    private void ApplyReveals(Drawing.Rectangle capture, Drawing.Rectangle[] sources,
        IReadOnlyList<string> translations, bool reveal)
    {
        rollbackReveals ??= (shown, revealStarts, NewCaptions, LastRevealDurationMs);
        long now = RevealTickCount();
        bool animate = reveal && ClientAreaAnimation();
        var borders = canvas.Children.OfType<Border>()
            .Where(border => border.Tag is int i && i >= 0 && i < sources.Length).ToArray();
        (Drawing.Rectangle, string) Key(Border border)
        {
            int i = (int)border.Tag;
            return (sources[i], border.Child is null ? "" : translations[i]);
        }
        var added = borders.Where(border => !shown.ContainsKey(Key(border)))
            .Select(border => (int)border.Tag).Distinct()
            .OrderBy(i => (sources[i].Top - capture.Top) / Math.Max(1, capture.Height / 4))
            .ThenByDescending(i => sources[i].Left).ThenBy(i => sources[i].Top).ToArray();
        var starts = added.Select((index, order) => (index, start: now + Math.Min(order * RevealStaggerMs, 150)))
            .ToDictionary(item => item.index, item => item.start);
        NewCaptions = added.Where(i => borders.Any(border => Equals(border.Tag, i)
                && border.Child is TextBlock && border.Uid != "association-badge" && !shown.ContainsKey(Key(border))))
            .Select(i => new CaptionReveal(i, sources[i])).ToArray();
        LastRevealDurationMs = animate && added.Length > 0 ? RevealDurationMs : 0;
        var nextShown = new Dictionary<(Drawing.Rectangle, string), long>();
        var nextStarts = new Dictionary<Border, long>();
        foreach (var border in borders)
        {
            var key = Key(border);
            long start = !animate ? now - RevealDurationMs
                : shown.TryGetValue(key, out long previous) ? previous : starts[(int)border.Tag];
            nextShown[key] = start;
            SettleReveal(border);
            if (now - start < RevealDurationMs)
            {
                BeginReveal(border, now - start);
                nextStarts[border] = start;
            }
        }
        shown = nextShown;
        revealStarts = nextStarts;
    }

    private static void SettleReveal(Border border)
    {
        border.BeginAnimation(OpacityProperty, null);
        border.Opacity = 1;
        border.RenderTransform = Transform.Identity;
    }

    private static void BeginReveal(Border border, long elapsed)
    {
        if (elapsed >= RevealDurationMs) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var opacity = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(RevealDurationMs)) {
            BeginTime = TimeSpan.FromMilliseconds(-elapsed), EasingFunction = ease
        };
        // The base value also hides a caption while its staggered clock has not started.
        border.Opacity = 0;
        border.BeginAnimation(OpacityProperty, opacity);
        if (border.Child is TextBlock)
        {
            var scale = new ScaleTransform(.94, .94);
            border.RenderTransformOrigin = new Point(.5, .5);
            border.RenderTransform = scale;
            var growth = new DoubleAnimation(.94, 1, TimeSpan.FromMilliseconds(RevealDurationMs)) {
                BeginTime = opacity.BeginTime, EasingFunction = ease
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, growth);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, growth);
        }
    }

    internal void RenderSettledLayer(RenderTargetBitmap target)
    {
        Dispatcher.VerifyAccess();
        foreach (var border in revealStarts.Keys) SettleReveal(border);
        try
        {
            ValidateCaptionBounds();
            target.Render(canvas);
        }
        finally
        {
            // No dispatcher yield: the compositor sees the resumed clocks, never the export's settled state.
            long now = RevealTickCount();
            foreach (var (border, start) in revealStarts) BeginReveal(border, now - start);
        }
    }

    // Only the session's verified scroll/OCR handoff may carry calibration to different pixels.
    internal void RetainSizeCalibration(BitmapSource? previous, BitmapSource current,
        IReadOnlyList<TextRegion> before, IReadOnlyList<TextRegion> after)
    {
        Dispatcher.VerifyAccess();
        if (previous is null || !ReferenceEquals(calibrationFrame, previous) || before.Count != after.Count
            || previous.PixelWidth != current.PixelWidth || previous.PixelHeight != current.PixelHeight
            || previous.DpiX != current.DpiX || previous.DpiY != current.DpiY) return;
        var retained = new Dictionary<(Drawing.Rectangle, string), double>();
        for (int i = 0; i < before.Count; i++)
            if (before[i].Bounds.Size == after[i].Bounds.Size && before[i].ContentRevision == after[i].ContentRevision
                && sizeTargets.TryGetValue((before[i].Bounds, before[i].ContentRevision), out double size))
                retained[(after[i].Bounds, after[i].ContentRevision)] = size;
        if (retained.Count == 0) return;
        sizeTargets = retained;
        carried = (bodyCalibration, retained);
        calibrationFrame = current;
    }

    internal Task<bool> UnderlyingVisualPixelsMatchAsync(Drawing.Rectangle capture, BitmapSource? previous,
        BitmapSource? current, CancellationToken token)
    {
        if (!Dispatcher.CheckAccess() || !IsVisible || canvas.Children.Count == 0
            || previous is null || current is null || !previous.IsFrozen || !current.IsFrozen
            || previous.Format != PixelFormats.Bgra32
            || current.Format != PixelFormats.Bgra32 || previous.PixelWidth != capture.Width
            || previous.PixelHeight != capture.Height || current.PixelWidth != capture.Width
            || current.PixelHeight != capture.Height)
            return Task.FromResult(false);

        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        if (transform is null || transform.Value.M11 <= 0 || transform.Value.M22 <= 0
            || transform.Value.M11 != captionOptions.ScaleX || transform.Value.M22 != captionOptions.ScaleY)
            return Task.FromResult(false);
        var desktop = Forms.SystemInformation.VirtualScreen;
        var rectangles = new List<Int32Rect>(canvas.Children.Count);
        foreach (var child in canvas.Children)
        {
            if (child is not Border border || border.Visibility != Visibility.Visible) return Task.FromResult(false);
            double left = Canvas.GetLeft(border), top = Canvas.GetTop(border);
            if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(border.Width)
                || !double.IsFinite(border.Height) || border.Width <= 0 || border.Height <= 0)
                return Task.FromResult(false);
            var pixels = new Drawing.Rectangle(
                (int)Math.Round(left / transform.Value.M11) + desktop.Left,
                (int)Math.Round(top / transform.Value.M22) + desktop.Top,
                (int)Math.Round(border.Width / transform.Value.M11),
                (int)Math.Round(border.Height / transform.Value.M22));
            if (pixels.Width <= 0 || pixels.Height <= 0 || !capture.Contains(pixels))
                return Task.FromResult(false);
            if (border.Child is null && border.Tag is int) pixels.Inflate(14, 12);
            pixels.Intersect(capture);
            pixels.Offset(-capture.X, -capture.Y);
            rectangles.Add(new Int32Rect(pixels.X, pixels.Y, pixels.Width, pixels.Height));
        }
        return Task.Run(() => PixelsMatch(previous, current, rectangles, token), token);

        static bool PixelsMatch(BitmapSource first, BitmapSource second, IReadOnlyList<Int32Rect> regions,
            CancellationToken cancellationToken)
        {
            int capacity = regions.Max(region => checked(region.Width * region.Height * 4));
            var firstPixels = ArrayPool<byte>.Shared.Rent(capacity);
            var secondPixels = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                foreach (var region in regions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int stride = checked(region.Width * 4);
                    int length = checked(stride * region.Height);
                    first.CopyPixels(region, firstPixels, stride, 0);
                    second.CopyPixels(region, secondPixels, stride, 0);
                    if (!firstPixels.AsSpan(0, length).SequenceEqual(secondPixels.AsSpan(0, length))) return false;
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(firstPixels);
                ArrayPool<byte>.Shared.Return(secondPixels);
            }
        }
    }

    internal void Suspend()
    {
        Dispatcher.VerifyAccess();
        Hide();
    }

    internal void ShiftVertical(int pixels, IReadOnlyList<int>? retainedIndices = null)
    {
        Dispatcher.VerifyAccess();
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        double scaleY = transform?.M22 ?? 1;
        Dictionary<int, int>? remap = retainedIndices?.Select((oldIndex, newIndex) => (oldIndex, newIndex))
            .ToDictionary(pair => pair.oldIndex, pair => pair.newIndex);
        if (retainedIndices is not null && retainedIndices.All(index => index >= 0 && index < Outcomes.Count))
            Outcomes = retainedIndices.Select(index => Outcomes[index]).ToArray();
        for (int i = canvas.Children.Count - 1; i >= 0; i--)
        {
            var child = canvas.Children[i];
            if (remap is not null)
            {
                if (child is not Border border || border.Tag is not int oldIndex || !remap.TryGetValue(oldIndex, out int newIndex))
                {
                    canvas.Children.RemoveAt(i);
                    continue;
                }
                border.Tag = newIndex;
            }
            double top = Canvas.GetTop(child);
            Canvas.SetTop(child, (double.IsNaN(top) ? 0 : top) + pixels * scaleY);
        }
    }

    internal void RestorePrevious()
    {
        Dispatcher.VerifyAccess();
        renderGeneration++;
        if (rollbackCalibration is { } calibration)
        {
            bodyCalibration = calibration.Body;
            sizeTargets = calibration.Targets;
            rollbackCalibration = null;
        }
        captionDisplays = null;
        captionCache.Clear();
        if (rollbackChildren is null) return;
        canvas.Children.Clear();
        foreach (var child in rollbackChildren) canvas.Children.Add(child);
        if (rollbackReveals is { } reveals)
        {
            shown = reveals.Shown;
            revealStarts = reveals.Starts;
            NewCaptions = reveals.Captions;
            LastRevealDurationMs = reveals.Duration;
            long now = RevealTickCount();
            foreach (var border in canvas.Children.OfType<Border>())
            {
                SettleReveal(border);
                if (revealStarts.TryGetValue(border, out long start)) BeginReveal(border, now - start);
            }
            rollbackReveals = null;
        }
        if (rollbackOutcomes is not null) Outcomes = rollbackOutcomes;
        rollbackOutcomes = null;
        rollbackChildren = null;
        if (canvas.Children.Count == 0) Hide(); else Show();
    }

    private void FinishDeferredRender(Action render)
    {
        try { render(); ConfirmRender(); }
        catch (SubtitleLayoutException error) { EventLog.WriteFault("item", error); RestorePrevious(); }
        catch (OperationCanceledException) { RestorePrevious(); }
    }

    internal sealed record FrameComparisonMeasurement(long DurationTicks, double DurationMilliseconds,
        long? LogicalCopiedBytes, int RentedCapacityBytes, int OwnedScratchPeakBytes, bool? Equal, bool Canceled);
    internal Action<FrameComparisonMeasurement>? FrameComparisonMeasured { get; set; }

    internal static bool FrozenFramePixelsEqual(BitmapSource frame, byte[] expected, CancellationToken token,
        Action<FrameComparisonMeasurement>? measured = null)
    {
        long started = measured is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        int stride = checked(frame.PixelWidth * 4);
        int rowsPerStrip = Math.Min(frame.PixelHeight, Math.Max(1, 262_144 / stride));
        var comparison = ArrayPool<byte>.Shared.Rent(checked(stride * rowsPerStrip));
        long? copied = 0;
        bool? equal = null;
        bool canceled = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            for (int y = 0; y < frame.PixelHeight; y += rowsPerStrip)
            {
                token.ThrowIfCancellationRequested();
                int rows = Math.Min(rowsPerStrip, frame.PixelHeight - y), length = checked(stride * rows);
                long completed = copied.GetValueOrDefault();
                copied = null; // A throwing CopyPixels call has no exposed partial-copy count.
                converted.CopyPixels(new Int32Rect(0, y, frame.PixelWidth, rows), comparison, stride, 0);
                copied = completed + length;
                bool matches = expected.AsSpan(checked(y * stride), length).SequenceEqual(comparison.AsSpan(0, length));
                token.ThrowIfCancellationRequested();
                if (!matches) { equal = false; return false; }
            }
            token.ThrowIfCancellationRequested(); // Do not commit equality after the final strip was canceled.
            equal = true;
            return true;
        }
        catch (OperationCanceledException) { canceled = true; throw; }
        finally
        {
            ArrayPool<byte>.Shared.Return(comparison);
            if (measured is not null)
            {
                long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                measured(new FrameComparisonMeasurement(ticks, ticks * 1000d / System.Diagnostics.Stopwatch.Frequency,
                    copied, comparison.Length, comparison.Length, equal, canceled));
            }
        }
    }

    public void Render(Drawing.Rectangle captureBounds, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> translations, SubtitleStyle style, int padding = 6, BitmapSource? frame = null,
        bool japaneseToThai = false, bool allowMissingTranslations = false,
        CaptionStyleProfile? captionStyle = null, CancellationToken cancellationToken = default,
        IReadOnlyList<CanonicalPassageResult>? canonicalPassages = null, bool reveal = false)
    {
        Dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(translations);
        if (regions.Count != translations.Count)
            throw new ArgumentException("Each recognized text region needs one translation.");
        TextRegion.ValidatePassages(regions);
        PrepareWindow();
        var profile = captionStyle ?? CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
        if (frame is { IsFrozen: false }) { frame = frame.Clone(); frame.Freeze(); }
        var heldRegions = regions.ToArray(); var heldTranslations = translations.ToArray();
        var heldPassages = canonicalPassages?.ToArray();
        var evidence = new SourceStyleEvidence?[regions.Count];
        RenderPrepared(captureBounds, heldRegions, heldTranslations, style, evidence, padding, frame, japaneseToThai,
            allowMissingTranslations, profile, cancellationToken, heldPassages, reveal, schedulePreparation: false);
        long generation = renderGeneration;
        _ = PrepareAsync().ContinueWith(task => {
            if (task.IsFaulted) { System.Diagnostics.Trace.TraceError("Caption preparation failed: {0}", task.Exception); return; }
            if (task.IsCanceled || cancellationToken.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(new Action(() => {
                if (generation != renderGeneration || cancellationToken.IsCancellationRequested) return;
                FinishDeferredRender(() => RenderPrepared(captureBounds, heldRegions, heldTranslations, style, task.Result.Evidence, padding, frame,
                    japaneseToThai, allowMissingTranslations, profile, cancellationToken, heldPassages, reveal, task.Result));
            }));
        }, TaskScheduler.Default);
        async Task<PreparedCaptionStyles> PrepareAsync()
        {
            var measured = await PrepareStyleEvidenceAsync(frame, heldRegions, profile.AutoStyling, cancellationToken).ConfigureAwait(false);
            return await PrepareCaptionStylesAsync(frame, heldRegions, CaptionTargets(heldRegions, heldTranslations, heldPassages),
                measured, profile, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool SameLetteringSource(TextRegion first, TextRegion second)
        => first == second || first.Cover.Parts.Count == 1 && second.Cover.Parts.Count == 1
            && first.Cover.Parts[0].Core == second.Cover.Parts[0].Core
            && first.Cover.Parts[0].Lettering == second.Cover.Parts[0].Lettering
            && first with { Cover = second.Cover } == second;

    private static bool PatchChangesReadability(CaptionStyleProfile profile, SourceStyleEvidence? evidence)
        => !profile.ForegroundExplicit && evidence is { GlyphOwnership: false, Role: null }
            && evidence is not { WeightSource: "patch-body", Foreground: not null };

    internal IReadOnlySet<int> UnusedInpainting(BitmapSource frame, IReadOnlyList<TextRegion> regions,
        PreparedCaptionStyles? prepared, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        var unused = new HashSet<int>();
        if (!ReferenceEquals(maskFrame, frame) || !ReferenceEquals(captionFrame, frame)
            || captionSources?.Length != regions.Count || captionPassages?.Length != regions.Count
            || prepared?.Evidence.Length != regions.Count) return unused;
        for (int i = 0; i < regions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var region = regions[i];
            var source = region.Bounds; source.Offset(maskCapture.Location);
            if (region.Cover.Parts.All(part => part.Patch is PatchState.NotNeeded)
                && captionSources[i] == source && captionPassages[i] == (region.PassageId, region.PassageOrder,
                    region.PassageCount, region.ContentRevision, region.Cover)
                && sourceCoverCache.Any(pair => pair.Key.Source == source
                    && pair.Value is { Resolved: ResolvedCover.Erased } cover
                    && (cover.LetteringComplete || cover.Bounds.Contains(source))))
            { unused.Add(i); continue; }
            if (captionSources[i] == source && captionPassages[i] == (region.PassageId, region.PassageOrder,
                    region.PassageCount, region.ContentRevision, region.Cover)
                && captionWithheld!.GetValueOrDefault(i) is "title-incomplete-footprint" or "title-incomplete-span" or "credit-unclean-name")
            { unused.Add(i); continue; }
            if (captionSources[i] != source || captionPassages[i] != (region.PassageId, region.PassageOrder,
                    region.PassageCount, region.ContentRevision, region.Cover)
                || prepared.Hierarchies[i] is not (CaptionHierarchy.Body or CaptionHierarchy.Aside)
                || prepared.Evidence[i]?.Role is LetteringRole.Display or LetteringRole.Title or LetteringRole.Heading or LetteringRole.Credit or LetteringRole.Banner
                || PatchChangesReadability(prepared.Profiles[i], prepared.Evidence[i])
                || prepared.Profiles[i].Weight >= FontWeights.Bold) continue;
            foreach (var (key, cover) in sourceCoverCache)
                if (key.Source == source && cover is { LetteringComplete: true,
                        Resolved: ResolvedCover.Erased { Source: "container" }, Plan: { Classification: SourceCoverClass.Plain } plan }
                    && sourcePlanCache.TryGetValue(key, out var original) && original.Plan is not null
                    && !ReferenceEquals(original.Plan, original.Footprint) && plan.IsPlainWhite(token))
                {
                    // This complete closed white cover cannot consume a delivered art patch; styling still measures its ink.
                    unused.Add(i); break;
                }
        }
        return unused;
    }

    // The only limit on measuring a page as a whole: what no draw accepts is not measured either. Every other one belongs to a
    // region, so what is measured never depends on the others or on what was drawn before. Placing still shares its limits.
    private static bool Drawable(IReadOnlyList<TextRegion> regions) => regions.Count <= MaxCaptionRegions
        && regions.Sum(region => (long)region.Bounds.Width * region.Bounds.Height) <= MaxCoverPixels;

    // What one region may flood in search of its balloon: an equal share, the same in every draw.
    private static Func<int, bool> FloodShare(int regions)
    {
        long left = MaxFloodPixels / regions;
        return pixels => (left -= pixels) >= 0;
    }

    internal Task<SourceStyleEvidence?[]> PrepareStyleEvidenceAsync(BitmapSource? frame, IReadOnlyList<TextRegion> regions,
        bool autoStyling, CancellationToken token)
        => PrepareStyleEvidenceCoreAsync(frame, regions, autoStyling, token, false);

    internal Task<SourceStyleEvidence?[]> PrepareRecoveredStyleEvidenceAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions,
        CancellationToken token) => PrepareStyleEvidenceCoreAsync(frame, regions, true, token, true);

    private Task<SourceStyleEvidence?[]> PrepareStyleEvidenceCoreAsync(BitmapSource? frame, IReadOnlyList<TextRegion> regions,
        bool autoStyling, CancellationToken token, bool recoveredGeometry)
    {
        if (!autoStyling || frame is null || !Drawable(regions)) return Task.FromResult(new SourceStyleEvidence?[regions.Count]);
        if (!frame.IsFrozen) { frame = frame.Clone(); frame.Freeze(); }
        var capture = frame;
        var preparation = Volatile.Read(ref stylePreparation);
        var measuredWork = MeasuredWork;
        return Task.Run(() => {
            using var timing = measuredWork?.Time("prepareEvidence");
            lock (preparation)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(preparation.Frame, capture))
                {
                    BitmapSource bgra = capture.Format == PixelFormats.Bgra32 ? capture
                        : new FormatConvertedBitmap(capture, PixelFormats.Bgra32, null, 0);
                    preparation.Pixels = new byte[checked(capture.PixelWidth * capture.PixelHeight * 4)];
                    bgra.CopyPixels(preparation.Pixels, capture.PixelWidth * 4, 0);
                    preparation.Frame = capture;
                }
                // Recovered groups have new, bounded pixels; unchanged regions retain their earlier evidence.
                if (recoveredGeometry) preparation.Cache.BeginFrame(null);
                preparation.Cache.BeginFrame(capture);
                return regions.Select(region => string.IsNullOrWhiteSpace(region.Text) ? null
                    : preparation.Cache.Get(preparation.Pixels!, capture.PixelWidth, capture.PixelHeight, region, token)).ToArray();
            }
        }, token);
    }

    internal Task<PreparedCaptionStyles> PrepareCaptionStylesAsync(BitmapSource? frame, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> targets, IReadOnlyList<SourceStyleEvidence?> evidence, CaptionStyleProfile selected,
        CancellationToken token, IReadOnlyList<TextRegion>? retainedRegions = null, PreparedCaptionStyles? retained = null)
    {
        if (!Drawable(regions)) frame = null;
        if (frame is { IsFrozen: false }) { frame = frame.Clone(); frame.Freeze(); }
        var preparation = Volatile.Read(ref stylePreparation);
        double pixelsPerDip = Volatile.Read(ref displayPixelsPerDip);
        var measuredWork = MeasuredWork;
        return Task.Run(() => {
            using var timing = measuredWork?.Time("prepareCaptions");
            lock (preparation)
            {
                token.ThrowIfCancellationRequested();
                StyleMatchingThreadId = Environment.CurrentManagedThreadId;
                var inpaint = (Contexts: 0, Pixels: 0L, ThreadId: 0, Unproved: 0);
                using (measuredWork?.Time("prepareInpaint"))
                    if (frame is not null) inpaint = InpaintedArt.Prepare(frame, regions, token);
                // Placement reads source geometry even when optional lettering paint is disabled.
                var geometryInput = regions.Select((region, i) => string.IsNullOrWhiteSpace(region.Text) ? null
                    : frame is not null ? SourceStyleEvidence.Unknown
                    : evidence[i] is { } value ? new SourceStyleEvidence(LetterHeight: value.LetterHeight,
                        Footprint: value.Footprint, Vertical: value.Vertical, ScaleIsEstimate: value.ScaleIsEstimate) : SourceStyleEvidence.Unknown).ToArray();
                (SourceStyleEvidence?[] Evidence, CaptionHierarchy[] Hierarchies) roleEvidence;
                using (measuredWork?.Time("prepareRoles"))
                    roleEvidence = PrepareRoleEvidence(preparation, frame, regions, geometryInput, true, token);
                var geometry = roleEvidence.Evidence.Select(value => value is null ? null : new SourceStyleEvidence(
                    LetterHeight: value.LetterHeight, Footprint: value.Footprint, Role: value.Role,
                    RoleCue: value.RoleCue, Vertical: value.Vertical, ScaleIsEstimate: value.ScaleIsEstimate)).ToArray();
                var page = roleEvidence.Evidence.Select((value, i) => value is null ? null
                    : (evidence[i] ?? SourceStyleEvidence.Unknown) with {
                        LetterHeight = value.LetterHeight, Footprint = value.Footprint, Role = value.Role,
                        RoleCue = value.RoleCue, ScaleIsEstimate = value.ScaleIsEstimate,
                        GroupingColor = value.GroupingColor, GroupingStrokeMin = value.GroupingStrokeMin,
                        GroupingStrokeMax = value.GroupingStrokeMax,
                        Foreground = evidence[i]?.Foreground ?? value.Foreground,
                        Outline = evidence[i]?.Outline ?? value.Outline,
                        ForegroundGradient = evidence[i]?.ForegroundGradient ?? value.ForegroundGradient
                    }).ToArray();
                var sourcePage = page;
                var patches = new (Drawing.Rectangle Bounds, byte[] Bgra)?[regions.Count];
                if (selected.AutoStyling && frame is not null)
                    for (int i = 0; i < regions.Count; i++)
                        if (regions[i].Cover.Parts is { Count: 1 } parts && parts[0].Patch is PatchState.Delivered delivered)
                        {
                            var lettering = parts[0].Lettering; lettering.Offset(regions[i].Bounds.Location);
                            if (InpaintedArt.Find(delivered.ArtKey, Array.Empty<byte>(), frame.PixelWidth, frame.PixelHeight, lettering, frame) is { } patch)
                                patches[i] = (patch.Bounds, patch.Bgra);
                        }
                // Translation batches change targets, but source measurements only change with source inputs or delivered pixels.
                var heldLettering = preparation.LetteringPage;
                bool sameNeighbors = heldLettering is { } previous
                    && previous.Regions.Select(region => region.Bounds).SequenceEqual(regions.Select(region => region.Bounds));
                if (!sameNeighbors) preparation.Plates.Clear();
                bool SameLettering(int index) => heldLettering is { } previous && sameNeighbors
                    && previous.Input[index] == sourcePage[index]
                    && SameLetteringSource(previous.Regions[index], regions[index]);
                bool reuseLettering = heldLettering is { } heldPage && sameNeighbors
                    && Enumerable.Range(0, regions.Count).All(SameLettering)
                    && heldPage.Patches.SequenceEqual(patches);
                if (selected.AutoStyling && frame is not null && reuseLettering)
                    page = preparation.LetteringPage!.Value.Result;
                if (selected.AutoStyling && frame is not null && !reuseLettering)
                {
                    using var letteringTimer = measuredWork?.Time("prepareSourceLettering");
                    var patched = page.ToArray();
                    var linePatches = new (byte[] Original, byte[] Clean, bool[] Excluded, Drawing.Rectangle Crop)?[regions.Count];
                    var reusedBodyAccents = new HashSet<int>();
                    var bodyColours = new bool?[regions.Count];
                    bool HasBodyColour(int index)
                    {
                        if (bodyColours[index] is { } known) return known;
                        using var colourTimer = measuredWork?.Time("bodyColourGate");
                        int count = 0; var bounds = regions[index].Bounds;
                        int frameWidth = frame.PixelWidth;
                        var pixels = preparation.Pixels!;
                        for (int y = bounds.Top; y < bounds.Bottom; y++)
                        {
                            token.ThrowIfCancellationRequested();
                            for (int x = bounds.Left; x < bounds.Right; x++)
                            {
                                int at = (y * frameWidth + x) * 4;
                                if (Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2]))
                                    - Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2])) >= 64 && ++count >= 48)
                                    return (bodyColours[index] = true).Value;
                            }
                        }
                        return (bodyColours[index] = false).Value;
                    }
                    for (int i = 0; i < regions.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        bool display = page[i]?.Role is LetteringRole.Display or LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit;
                        // Only coloured body accents depend on LaMa; ordinary emphasis retains its source-only proof.
                        if (!display && SameLettering(i)
                            && (regions[i].AccentLines is not { Length: > 0 } || heldLettering!.Value.Patches[i] == patches[i] || !HasBodyColour(i)))
                        {
                            patched[i] = heldLettering!.Value.Result[i];
                            reusedBodyAccents.Add(i);
                            continue;
                        }
                        void Reason(string reason)
                        {
                            if (patched[i] is { } current) patched[i] = current with {
                                UnknownReasons = (current.UnknownReasons ?? Array.Empty<string>()).Append(reason).ToArray() };
                        }
                        if (regions[i].Cover.Parts.Count != 1)
                        {
                            if (regions[i].Cover.Parts.Any(part => part.Patch is PatchState.Delivered)) Reason("patch:multiple-parts");
                            continue;
                        }
                        if (!display && regions[i].Text.Count(char.IsLetter) < 3) continue;
                        var lettering = regions[i].Cover.Parts[0].Lettering; lettering.Offset(regions[i].Bounds.Location);
                        var patch = display && patches[i] is { } delivered ? SourceStyleMeasurements.DisplayGround(preparation.Pixels!,
                            frame.PixelWidth, frame.PixelHeight, regions[i].Bounds, lettering, regions.Select(region => region.Bounds).ToArray(), delivered,
                            FloodShare(regions.Count), token) : null;
                        if (display && patches[i] is not null && patch?.Bgra != patches[i]!.Value.Bgra)
                            Reason(patch is null ? "patch:ground-unverified" : "patch:container-ground");
                        bool accentOnly = false;
                        if (patch is null && (!display || page[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit))
                        {
                            // Unowned body emphasis requires flat paper; a rectangular art patch alone cannot prove it.
                            using var eraseTimer = measuredWork?.Time("prepareDifferencePatch");
                            var erased = LetteringEraser.Erase(preparation.Pixels!, frame.PixelWidth, frame.PixelHeight, lettering, token, requireFlat: true);
                            if (erased is { FlatBackground: true }) patch = (erased.Bounds, erased.Patch);
                            if (patch is null && !display && regions[i].AccentLines is { Length: > 0 } && HasBodyColour(i))
                            {
                                erased = LetteringEraser.Erase(preparation.Pixels!, frame.PixelWidth, frame.PixelHeight,
                                    regions[i].Bounds, token, requireFlat: true);
                                if (erased is { FlatBackground: true }) { patch = (erased.Bounds, erased.Patch); accentOnly = true; }
                            }
                        }
                        if (patch is null && !display && regions[i].AccentLines is { Length: > 0 } && patches[i] is not null && HasBodyColour(i))
                        { patch = patches[i]; accentOnly = true; }
                        // Paint and accents survive a ground that only fails its margin; weight and rim need a real ground.
                        bool unverifiedGround = patch is null && display && patches[i] is not null;
                        if (unverifiedGround) patch = patches[i];
                        if (patch is null) { Reason("patch:unavailable"); continue; }
                        var crop = Drawing.Rectangle.Intersect(patch.Value.Bounds, Drawing.Rectangle.Inflate(lettering, 6, 6));

                        var supportMask = regions[i].StyleSupport;
                        var supportLabels = supportMask?.ReadLabels();
                        if (supportMask is null || supportLabels is null) Reason("patch:diff-without-support");
                        int stride = 1;
                        while ((long)((crop.Width + stride - 1) / stride) * ((crop.Height + stride - 1) / stride) > SourceStyleCache.MaxRegionPixels) stride++;
                        int sampledWidth = (crop.Width + stride - 1) / stride, sampledHeight = (crop.Height + stride - 1) / stride;
                        int area = sampledWidth * sampledHeight;
                        if (area < 9) { Reason("patch:small"); continue; }
                        if (!ReferenceEquals(preparation.Frame, frame))
                        {
                            BitmapSource bgra = frame.Format == PixelFormats.Bgra32 ? frame
                                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                            preparation.Pixels = new byte[checked(frame.PixelWidth * frame.PixelHeight * 4)];
                            bgra.CopyPixels(preparation.Pixels, frame.PixelWidth * 4, 0); preparation.Frame = frame;
                        }
                        var original = new byte[area * 4]; var clean = new byte[original.Length];
                        bool hasSupport = supportMask is not null && supportLabels is not null;
                        var excluded = new bool[area];
                        var sourcePixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(preparation.Pixels!);
                        var patchPixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(patch.Value.Bgra);
                        // AsSpan: C# 14 would otherwise pick the ReadOnlySpan overload of Cast for an array.
                        var originalPixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(original.AsSpan());
                        var cleanPixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(clean.AsSpan());
                        for (int y = 0; y < sampledHeight; y++)
                        {
                            for (int x = 0; x < sampledWidth; x++)
                            {
                                int px = crop.X + x * stride, py = crop.Y + y * stride, to = y * sampledWidth + x;
                                originalPixels[to] = sourcePixels[py * frame.PixelWidth + px];
                                cleanPixels[to] = patchPixels[(py - patch.Value.Bounds.Y) * patch.Value.Bounds.Width + px - patch.Value.Bounds.X];
                                if (hasSupport && supportMask!.Bounds.Contains(px, py))
                                {
                                    byte label = supportMask.LabelAt(supportLabels!, px - supportMask.Bounds.X, py - supportMask.Bounds.Y);
                                    excluded[y * sampledWidth + x] = label == 5;
                                }
                            }
                        }
                        for (int other = 0; other < regions.Count; other++)
                        {
                            if (other == i) continue;
                            var protectedBounds = Drawing.Rectangle.Intersect(crop, regions[other].Bounds);
                            if (protectedBounds.IsEmpty) continue;
                            int x0 = (protectedBounds.Left - crop.Left + stride - 1) / stride;
                            int y0 = (protectedBounds.Top - crop.Top + stride - 1) / stride;
                            int x1 = (protectedBounds.Right - crop.Left + stride - 1) / stride;
                            int y1 = (protectedBounds.Bottom - crop.Top + stride - 1) / stride;
                            for (int y = y0; y < y1; y++)
                                for (int x = x0; x < x1; x++) excluded[y * sampledWidth + x] = true;
                        }
                        using var lineHash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                        lineHash.AppendData(original); lineHash.AppendData(clean);
                        lineHash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(excluded.AsSpan()));
                        string lineProof = Convert.ToHexString(lineHash.GetHashAndReset());
                        SourceStyleEvidence? Traits(Drawing.Rectangle box, bool vertical, int count,
                            Paint? knownFill = null, double? referenceCellPixels = null, bool recoverFragmentedCells = false)
                        {
                            string? fillKey = knownFill is null ? null : knownFill.AngleDeg.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                                + ":" + string.Join(',', knownFill.Stops.Select(color => color.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                            bool measureOutline = display || page[i]?.Outline is not null || page[i]?.Outlines is { Length: > 0 };
                            var key = (lineProof, sampledWidth, sampledHeight, box, vertical, count, fillKey, referenceCellPixels, measureOutline, recoverFragmentedCells, !display);
                            if (preparation.LineStyles.TryGetValue(key, out var cached)) return cached;
                            preparation.LineAnalysisCount++;
                            var measured = !display ? SourceStyleMeasurements.MeasureBodyTraits(original, clean, sampledWidth, sampledHeight,
                                box, vertical, token, excluded) : SourceStyleMeasurements.MeasureDisplayTraits(original, clean, sampledWidth, sampledHeight,
                                box, vertical, token, excluded, count, knownFill: knownFill, referenceCellPixels: referenceCellPixels,
                                measureOutlineAbsence: measureOutline, recoverFragmentedCells: recoverFragmentedCells);
                            if (preparation.LineStyles.Count >= SourceStyleCache.MaxEntries) preparation.LineStyles.Clear();
                            preparation.LineStyles[key] = measured;
                            return measured;
                        }
                        if (stride == 1 && regions[i].AccentLines is { Length: > 0 })
                            linePatches[i] = (original, clean, excluded, crop);
                        if (accentOnly) continue;
                        var lines = regions[i].AccentLines is { Length: > 0 } supplied ? supplied
                            : new[] { new SourceTextLine(regions[i].Text, new Drawing.Rectangle(0, 0, regions[i].Bounds.Width, regions[i].Bounds.Height),
                                regions[i].Ownership?.Vertical ?? supportMask?.Vertical ?? regions[i].Bounds.Height > regions[i].Bounds.Width) };
                        var lineRidges = new List<double?>();
                        var contrasts = new List<double>();
                        var strokes = new List<double>();
                        var fills = new List<Color>();
                        bool recoveredWeight = false;
                        int absentOutlines = 0;
                        var rims = new List<Stroke>();
                        foreach (var line in lines)
                        {
                            using var lineTimer = measuredWork?.Time("measureDisplayLines");
                            var bounds = line.Bounds; bounds.Offset(regions[i].Bounds.Location);
                            if (!crop.Contains(bounds)) { lineRidges.Add(null); continue; }
                            bounds.Offset(-crop.X, -crop.Y);
                            bounds = Drawing.Rectangle.FromLTRB(bounds.Left / stride, bounds.Top / stride,
                                (bounds.Right + stride - 1) / stride, (bounds.Bottom + stride - 1) / stride);
                            var traits = Traits(bounds, line.Vertical,
                                System.Globalization.StringInfo.ParseCombiningCharacters(line.Text).Length,
                                knownFill: page[i] is { RoleCue: "display-band", Foreground: { } knownInk } band
                                    ? new Paint(band.ForegroundGradient is { } gradient ? new[] { gradient.Top, gradient.Bottom } : new[] { knownInk }, 90) : null,
                                referenceCellPixels: page[i] is { ScaleIsEstimate: false, LetterHeight: { } letterHeight } ? letterHeight / stride : null);
                            // Mixed OCR boxes can contain a smaller credit beside the dominant lettering.
                            if (traits?.StrokeEm is null && (stride > 1 && traits?.UnknownReasons?.Contains("weight:resolution") == true
                                    || traits?.UnknownReasons?.Contains("patch-line:letter-height") == true)
                                && page[i] is { ScaleIsEstimate: false, Footprint: { IsEmpty: false } footprint })
                            {
                                var dominant = Drawing.Rectangle.FromLTRB((int)Math.Floor((footprint.Left - crop.Left) / stride),
                                    (int)Math.Floor((footprint.Top - crop.Top) / stride), (int)Math.Ceiling((footprint.Right - crop.Left) / stride),
                                    (int)Math.Ceiling((footprint.Bottom - crop.Top) / stride));
                                dominant.Intersect(bounds);
                                var resolved = Traits(dominant, line.Vertical,
                                    System.Globalization.StringInfo.ParseCombiningCharacters(line.Text).Length,
                                    referenceCellPixels: Math.Max((page[i]?.LetterHeight ?? 0) / stride,
                                        line.Vertical ? dominant.Width : dominant.Height), recoverFragmentedCells: true);
                                if (resolved?.StrokeEm is not null) traits = (traits ?? SourceStyleEvidence.Unknown) with {
                                    StrokeEm = resolved.StrokeEm, Contrast = resolved.Contrast,
                                    UnknownReasons = (traits?.UnknownReasons ?? Array.Empty<string>()).Where(reason => !reason.StartsWith("weight:", StringComparison.Ordinal)
                                        && reason != "patch-line:letter-height").ToArray() };
                            }
                            lineRidges.Add(traits?.NormalizedStroke);
                            if (traits?.Contrast is { } contrast) contrasts.Add(contrast);
                            if (traits?.StrokeEm is { } stroke) strokes.Add(stroke);
                            recoveredWeight |= traits?.WeightClass is not null;
                            // Paint ownership does not depend on the OCR's reading-axis hint being correct.
                            var paintTraits = traits?.Foreground is not null || line.Vertical == (bounds.Height > bounds.Width) ? traits
                                : Traits(bounds, !line.Vertical,
                                    System.Globalization.StringInfo.ParseCombiningCharacters(line.Text).Length,
                                    referenceCellPixels: page[i] is { ScaleIsEstimate: false, LetterHeight: { } cellHeight } ? cellHeight / stride : null);
                            if (paintTraits?.Foreground is { } fill) fills.Add(fill);
                            if (traits?.Outlines is { Length: 0 }) absentOutlines++;
                            if (traits?.Outlines is [var rim]) rims.Add(rim);
                            foreach (var reason in traits?.UnknownReasons ?? Array.Empty<string>()) Reason(reason);
                        }
                        if (unverifiedGround) { strokes.Clear(); contrasts.Clear(); rims.Clear(); absentOutlines = 0; recoveredWeight = false; }
                        // An unmeasurable secondary line cannot erase consistent, qualified lettering evidence.
                        double? strokeEm = strokes.Count > 0 && (strokes.Max() - strokes.Min()) / strokes.Max() <= .2
                            ? strokes.Order().ElementAt(strokes.Count / 2) : null;
                        if (!display && (strokeEm is null || ThaiFonts.ClassifyWeight(strokeEm.Value) is not (WeightClass.Bold or WeightClass.Black))) continue;
                        patched[i] = (patched[i] ?? SourceStyleEvidence.Unknown) with { LineRidgeRatios = lineRidges.ToArray(),
                            StrokeEm = display ? strokeEm : strokeEm ?? page[i]?.StrokeEm,
                            WeightClass = strokeEm is not null ? !display || recoveredWeight ? ThaiFonts.ClassifyWeight(strokeEm.Value) : null : display ? null : page[i]?.WeightClass,
                            WeightSource = strokeEm is not null ? display ? "patch-columns" : "patch-body" : display ? null : page[i]?.WeightSource,
                            Contrast = contrasts.Count == lines.Length ? contrasts.Order().ElementAt(contrasts.Count / 2) : page[i]?.Contrast,
                            SampleStride = stride };
                        bool ownedFill = fills.Count == lines.Length
                            && fills.All(color => SourceStyleMeasurements.DeltaE(color, fills[0]) <= 10);
                        if (ownedFill && regions[i].TitleSubstitution?.Source != "glyph-components" && (display || absentOutlines == lines.Length))
                        {
                            bool band = page[i]?.RoleCue == "display-band";
                            var fill = band && page[i]?.ForegroundGradient is { } gradient
                                ? new Paint(new[] { gradient.Top, gradient.Bottom }, 90) : new Paint(new[] { fills[0] }, 0);
                            patched[i] = patched[i]! with { Foreground = band ? page[i]!.Foreground : fills[0], Fill = fill,
                                PatchEvidence = display || page[i]?.PatchEvidence == true,
                                Outlines = !band && absentOutlines == lines.Length ? Array.Empty<Stroke>() : patched[i]!.Outlines };
                        }
                        // A rim measured on every line in one colour supplies the outline no ownership mask could.
                        if (display && patched[i]!.Outline is null && rims.Count == lines.Length
                            && rims.All(item => SourceStyleMeasurements.DeltaE(item.Color, rims[0].Color) <= 10))
                        {
                            var rim = rims.OrderBy(item => item.Width).ElementAt(rims.Count / 2);
                            patched[i] = patched[i]! with { Outline = rims[0].Color, OutlineRatio = rim.Width, Outlines = new[] { rims[0] with { Width = rim.Width } } };
                        }
                    }
                    page = patched;
                    if (regions.Any(region => region.AccentLines is { Length: > 0 }))
                    {
                        if (!ReferenceEquals(preparation.Frame, frame))
                        {
                            BitmapSource bgra = frame.Format == PixelFormats.Bgra32 ? frame
                                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                            preparation.Pixels = new byte[checked(frame.PixelWidth * frame.PixelHeight * 4)];
                            bgra.CopyPixels(preparation.Pixels, frame.PixelWidth * 4, 0); preparation.Frame = frame;
                        }
                        for (int i = 0; i < regions.Count; i++)
                        {
                            if (regions[i].TitleSubstitution?.Source == "glyph-components") continue;
                            if (reusedBodyAccents.Contains(i)) continue;
                            if (page[i] is not { } current
                                || regions[i].AccentLines is not { Length: > 0 } lines) continue;
                            if (current.Role is null or LetteringRole.Body && (regions[i].KeepOriginal || !HasBodyColour(i))) continue;
                            using var accentTimer = measuredWork?.Time(current.Role is null or LetteringRole.Body
                                ? "measureBodyAccents" : current.Role == LetteringRole.Aside ? "measureAsideAccents" : "measureDisplayAccents");
                            var cells = new List<SourceStyleMeasurements.AccentCell>();
                            var accentScan = new SourceStyleMeasurements.AccentScan();
                            bool complete = true;
                            foreach (var line in lines)
                            {
                                var bounds = line.Bounds; bounds.Offset(regions[i].Bounds.Location);
                                if (linePatches[i] is not { } patch || !patch.Crop.Contains(bounds))
                                { complete = false; break; }
                                bounds.Offset(-patch.Crop.X, -patch.Crop.Y);
                                var measured = SourceStyleMeasurements.MeasureAccentCells(patch.Original, patch.Crop.Width,
                                    patch.Crop.Height, bounds, line.Text, line.Vertical, token,
                                    scope: new Drawing.Rectangle(0, 0, patch.Crop.Width, patch.Crop.Height),
                                    clean: patch.Clean, excluded: patch.Excluded,
                                    recoverOutline: current.Outlines is not { Length: 0 }
                                        && (current.Role is not (null or LetteringRole.Body)
                                            || current.Outline is not null || current.Outlines is { Length: > 0 }), scan: accentScan);
                                if (measured is null)
                                {
                                    if (current.Role is not (null or LetteringRole.Body)) { complete = false; break; }
                                    var elements = System.Globalization.StringInfo.GetTextElementEnumerator(line.Text);
                                    while (elements.MoveNext()) cells.Add(new(elements.GetTextElement(), default, 0, Known: false));
                                }
                                else cells.AddRange(measured);
                            }
                            // T20 caps and base majority apply to the complete region, never separately to each line.
                            var accents = SourceStyleMeasurements.ClassifyAccents(complete ? cells : null,
                                out var baseFill, out string runsReason,
                                current.Role is null or LetteringRole.Body ? selected.Foreground : null);
                            if (current.Role is null or LetteringRole.Body && accents.Length == 0
                                && !(runsReason == "uniform" && baseFill is { } flatInk
                                    && Math.Max(flatInk.R,Math.Max(flatInk.G,flatInk.B))-Math.Min(flatInk.R,Math.Min(flatInk.G,flatInk.B))>=64))
                                baseFill = null;
                            page[i] = current with {
                                Accents = accents,
                                Foreground = baseFill ?? current.Foreground,
                                Fill = baseFill is { } ink ? new Paint(new[] { ink }, 0) : current.Fill,
                                ForegroundGradient = baseFill is null ? current.ForegroundGradient : null,
                                UnknownReasons = (current.UnknownReasons ?? Array.Empty<string>()).Append("runs:" + runsReason).ToArray() };
                        }
                    }
                    preparation.LetteringPage = (regions.ToArray(), sourcePage, patches, page);
                }
                if (!ReferenceEquals(preparation.MatchFrame, frame) || preparation.MatchPixelsPerDip != pixelsPerDip)
                {
                    preparation.Matches.Clear(); preparation.DisplayFits.Clear();
                    preparation.MatchFrame = frame; preparation.MatchPixelsPerDip = pixelsPerDip;
                }
                foreach (var key in preparation.Matches.Keys.ToArray())
                {
                    bool present = false;
                    for (int i = 0; key.Selected == selected && i < regions.Count; i++)
                        if (key.Bounds == regions[i].Bounds && key.Revision == regions[i].ContentRevision) { present = true; break; }
                    if (!present) preparation.Matches.Remove(key);
                }
                var heldProfiles = new CaptionStyleProfile?[regions.Count];
                for (int i = 0; i < regions.Count && selected.AutoStyling; i++)
                {
                    if (string.IsNullOrWhiteSpace(targets[i])) continue;
                    var key = (regions[i].Bounds, regions[i].ContentRevision, targets[i], selected);
                    if (page[i]?.PatchEvidence == true || page[i]?.LineRidgeRatios is not null) { preparation.Matches.Remove(key); continue; }
                    // A face is held for the role it was chosen for: an early draw can take body lettering for a title. One that a scroll
                    // or a rescan hands over stays, though: that lettering is being read, and the first draws know few heights.
                    bool SameRole(CaptionStyleProfile held) => (held.Match?.Role ?? LetteringRole.Body) == (page[i]?.Role ?? LetteringRole.Body)
                        && (held.Match is null || held.Match.RoleCue == page[i]?.RoleCue);
                    if (preparation.Matches.TryGetValue(key, out var cached) && SameRole(cached)) heldProfiles[i] = cached;
                    else if (retainedRegions is not null && retained is not null)
                        for (int prior = 0; prior < retainedRegions.Count; prior++)
                            if (regions[i].Bounds == retainedRegions[prior].Bounds
                                && regions[i].ContentRevision == retainedRegions[prior].ContentRevision
                                && targets[i] == retained.Targets[prior] && retained.Evidence[prior]?.PatchEvidence != true
                                && retained.Evidence[prior]?.LineRidgeRatios is null)
                            { heldProfiles[i] = retained.Profiles[prior]; break; }
                }
                double scale = frame is null ? 1 : 96 / frame.DpiY;
                CaptionStyleProfile[] profiles;
                string[] notes;
                using (measuredWork?.Time("matchFaces"))
                    profiles = CaptionStyles.ForPassages(selected, page, regions.Select(region => region.PassageId).ToArray(),
                        targets, InstalledFamilies.Value, out notes, heldProfiles, matchFaces: true, scale: scale,
                        fallbackBounds: regions.Select(region => new Rect(region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height)).ToArray(),
                        hierarchies: roleEvidence.Hierarchies);
                for (int i = 0; i < notes.Length; i++)
                    if (notes[i] == "body" || notes[i].StartsWith("hierarchy:", StringComparison.Ordinal))
                        notes[i] = roleEvidence.Hierarchies[i] == CaptionHierarchy.Body ? "body"
                            : "hierarchy:" + roleEvidence.Hierarchies[i].ToString().ToLowerInvariant();
                var layoutProfiles = CaptionStyles.ForPassages(selected with { AutoStyling = true }, geometry,
                    regions.Select(region => region.PassageId).ToArray(), targets, InstalledFamilies.Value, out _,
                    matchFaces: true, scale: scale,
                    fallbackBounds: regions.Select(region => new Rect(region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height)).ToArray(),
                    hierarchies: roleEvidence.Hierarchies);
                PreserveLayoutMetrics(layoutProfiles, geometry, selected);
                bool copiedPlateEvidence = false;
                for (int i = 0; selected.AutoStyling && frame is not null && i < regions.Count; i++)
                {
                    string? failure = regions[i].TitleSubstitution?.Source == "plate-title-unreadable" ? "title-unreadable"
                        : TitleLettering.ReplacementFailure(regions[i], page[i], targets[i]);
                    if (!TitlePlate.Required(failure) || regions[i].KeepOriginal || preparation.Pixels is null) continue;
                    preparation.Bands.TryGetValue(regions[i].Bounds, out var measuredBand);
                    if (measuredBand is null && !(page[i] is { GlyphOwnership: true, Fill.Stops.Length: > 0 } owned
                        && Math.Max(owned.Fill.Stops[0].R, Math.Max(owned.Fill.Stops[0].G, owned.Fill.Stops[0].B))
                            - Math.Min(owned.Fill.Stops[0].R, Math.Min(owned.Fill.Stops[0].G, owned.Fill.Stops[0].B)) >= 64)) continue;
                    // The worker only delivers a glyph-mask patch after the unchanged erase-quality gates pass.
                    var verifiedErase = regions[i].Cover.Parts is { Count: 1 } plateParts
                        && plateParts[0].Cleaning?.MaskKind == "glyph" ? patches[i] : null;
                    var plateKey = (regions[i].Bounds, page[i], failure!, verifiedErase?.Bgra);
                    if (!preparation.Plates.TryGetValue(plateKey, out var plate))
                    {
                        plate = TitlePlate.Measure(preparation.Pixels, frame.PixelWidth, frame.PixelHeight,
                            regions[i].Bounds, page[i], failure!, regions, verifiedErase);
                        preparation.Plates[plateKey] = plate;
                    }
                    if (plate is null) continue;
                    if (!copiedPlateEvidence) { page = page.ToArray(); copiedPlateEvidence = true; }
                    var paint = CaptionPaint.FromSource(profiles[i], page[i]!);
                    if (measuredBand is { } band)
                    {
                        paint = new CaptionPaint(band.Ink, null, band.Highlight, 90,
                            page[i]?.GlyphOwnership == true ? page[i]?.Outlines?.FirstOrDefault() : null, null,
                            new Halo(band.Outline, 0, 1, 0, 0), null, null);
                    }
                    if (paint is null) continue;
                    profiles[i] = profiles[i] with { Plate = plate, Paint = paint, Foreground = paint.Start,
                        Effect = CaptionEffect.None, SourceForegroundQualified = true, RecoveredLettering = false };
                    layoutProfiles[i] = profiles[i];
                    page[i] = page[i]! with { Footprint = plate.SourceSpan, Role = LetteringRole.Title };
                    geometry[i] = page[i]! with { Footprint = plate.CaptionSpan(regions, regions[i]),
                        LetterHeight = page[i]!.LetterHeight ?? measuredBand?.LetterHeight ?? Math.Min(regions[i].Bounds.Width, regions[i].Bounds.Height) };
                }
                var sharedPlates = new HashSet<int>();
                for (int i = 0; i < profiles.Length; i++)
                {
                    if (profiles[i] is not { Plate: not null, Paint: { Glow: not null } first } || sharedPlates.Contains(i)) continue;
                    var group = Enumerable.Range(i, profiles.Length - i).Where(j => profiles[j] is { Plate: not null, Paint: { Glow: not null } paint }
                        && SourceStyleMeasurements.DeltaE(first.Start, paint.Start) <= 6
                        && SourceStyleMeasurements.DeltaE(first.Glow.Color, paint.Glow.Color) <= 6).ToArray();
                    int representative = group.OrderByDescending(j => page[j]?.GlyphOwnership == true)
                        .ThenByDescending(j => page[j]?.WeightClass is not null).First();
                    var shared = profiles[representative];
                    if (frame is not null && preparation.Pixels is not null
                        && preparation.Bands.GetValueOrDefault(regions[representative].Bounds) is { } band)
                    {
                        double height = band.LetterHeight ?? page[representative]?.LetterHeight ?? regions[representative].Bounds.Height;
                        double radius = DisplayLettering.MeasureBandRadius(preparation.Pixels, frame.PixelWidth,
                            frame.PixelHeight, regions[representative].Bounds, band.Ink);
                        shared = shared with { Paint = shared.Paint! with { Glow = new Halo(band.Outline, radius / height, 1, 0, 0) } };
                    }
                    foreach (int j in group)
                    {
                        profiles[j] = profiles[j] with { Paint = shared.Paint, Typeface = shared.Typeface,
                            Weight = shared.Weight, Match = shared.Match, Foreground = shared.Foreground,
                            Gradient = shared.Gradient, Effect = shared.Effect, EffectColor = shared.EffectColor,
                            EffectRatio = shared.EffectRatio };
                        layoutProfiles[j] = profiles[j]; sharedPlates.Add(j);
                    }
                }
                for (int i = 0; i < regions.Count; i++)
                    if (profiles[i].Plate is null && regions[i].TitleSubstitution?.Source == "glyph-components")
                    { geometry[i] = page[i]; profiles[i] = profiles[i] with { RecoveredLettering = true }; layoutProfiles[i] = profiles[i]; }
                double body;
                using (measuredWork?.Time("prepareBody"))
                    body = PrepareBodySize(preparation, frame, regions, true, token);
                var fitIndices = new List<int>();
                var abstainedFits = new DisplayFit?[regions.Count];
                var columnGroups = regions.Select((region, index) => (region, index))
                    .Where(item => item.region.PassageId?.StartsWith("lettering:", StringComparison.Ordinal) == true)
                    .GroupBy(item => item.region.PassageId).Select(group => group.Select(item => item.index).ToArray())
                    .Where(group => frame is not null && group.Length > 1 && group.All(i => regions[i].TitleSubstitution?.Source == "glyph-components"
                        && geometry[i] is { Vertical: true, LetterHeight: > 0 } && regions[i].Bounds.Height > regions[i].Bounds.Width)).ToArray();
                var columnMembers = columnGroups.SelectMany(group => group).ToHashSet();
                for (int i = 0; i < regions.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (columnMembers.Contains(i)) continue;
                    // Do not search layouts for source lettering that cannot be replaced.
                    if (profiles[i].Plate is null && TitleLettering.ReplacementFailure(regions[i], geometry[i], targets[i]) is
                        "title-incomplete-footprint" or "title-incomplete-span" or "credit-unclean-name") continue;
                    if (!string.IsNullOrWhiteSpace(targets[i])
                        && geometry[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                        fitIndices.Add(i);
                }
                using (measuredWork?.Time("displayFits"))
                {
                    foreach (var group in columnGroups)
                    {
                        Rect Box(Drawing.Rectangle box) => new(box.X, box.Y, box.Width, box.Height);
                        var boxes = DisplayFootprint.ColumnBoxes(group.Select(i => Box(regions[i].Bounds)).ToArray(),
                            regions.Where((_, i) => !group.Contains(i)).Select(region => Box(region.Bounds)).ToArray(),
                            new Rect(0, 0, frame!.PixelWidth, frame.PixelHeight));
                        for (int member = 0; member < group.Length; member++)
                        {
                            var column = regions[group[member]].Bounds;
                            var edges = ReadablePlacement.OffPageColumns(preparation.Pixels!, frame.PixelWidth, frame.PixelHeight,
                                Drawing.Rectangle.FromLTRB((int)Math.Floor(boxes[member].Left), column.Top,
                                    (int)Math.Ceiling(boxes[member].Right), column.Bottom));
                            double margin = (boxes[member].Width - column.Width) / 2;
                            // Reserve one four-pixel sampling cell at a qualified local page edge.
                            for (int x = column.Left - 1; x >= boxes[member].Left; x--)
                                if (edges[x / 4]) { margin = Math.Min(margin, Math.Max(0, column.Left - x - 5)); break; }
                            for (int x = column.Right; x < boxes[member].Right; x++)
                                if (edges[x / 4]) { margin = Math.Min(margin, Math.Max(0, x - column.Right - 4)); break; }
                            boxes[member] = new Rect(column.Left - margin, column.Top, column.Width + 2 * margin, column.Height);
                        }
                        var shared = profiles[group[0]] with { DisplayFit = null };
                        var fits = DisplayFootprint.FitColumns(group.Select(i => geometry[i]!).ToArray(), shared,
                            group.Select(i => ThaiWords(targets[i])).ToArray(), boxes, body, scale, pixelsPerDip, token);
                        for (int member = 0; member < group.Length; member++)
                        {
                            int i = group[member];
                            profiles[i] = shared with { DisplayFit = fits?[member], Plate = profiles[i].Plate };
                            layoutProfiles[i] = profiles[i];
                        }
                    }
                    void Fit(int i)
                    {
                        token.ThrowIfCancellationRequested();
                        var bounds = regions[i].Bounds;
                        if (page[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                        {
                            var footprint = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                            // Reserve the standard source outline plus its optional contrast guard in every mode.
                            var fitting = layoutProfiles[i] with { Paint = new CaptionPaint(Colors.Black, null, null, 0,
                                new Stroke(Colors.White, .07), new Stroke(Colors.Black, .07), null, null, null) };
                            bool recovered = regions[i].TitleSubstitution?.Source == "glyph-components";
                            if (recovered || profiles[i].Plate is not null) fitting = layoutProfiles[i];
                            var key = (bounds, regions[i].ContentRevision, geometry[i], targets[i], fitting, body, scale, pixelsPerDip);
                            DisplayFit? fit;
                            bool found;
                            lock (preparation.DisplayFits) found = preparation.DisplayFits.TryGetValue(key, out fit);
                            if (!found)
                            {
                                Interlocked.Increment(ref preparation.DisplayFitCount);
                                var displayWords = ThaiWords(targets[i]);
                                fit = DisplayFootprint.Fit(geometry[i], fitting, targets[i], footprint, body, scale, displayWords, token,
                                    pixelsPerDip, preserveSourceSpan: recovered, boundaryCosts: DisplayBreakCosts(targets[i], displayWords));
                                lock (preparation.DisplayFits)
                                    if (preparation.DisplayFits.Count < SourceStyleCache.MaxEntries) preparation.DisplayFits[key] = fit;
                            }
                            layoutProfiles[i] = layoutProfiles[i] with { DisplayFit = fit };
                        }
                        if (layoutProfiles[i].DisplayFit is { Fits: false } failed)
                        {
                            abstainedFits[i] = failed with { Steps = failed.Steps + ";display-abstain:unfit" };
                            layoutProfiles[i] = selected with { AutoStyling = true };
                        }
                        profiles[i] = profiles[i] with { DisplayFit = layoutProfiles[i].DisplayFit };
                        if (profiles[i].DisplayFit is { Fits: true } fitted
                            && ThaiFaceMatcher.ReadabilityStep(profiles[i], fitted.FontSize) is { } next)
                            profiles[i] = profiles[i] with { Weight = FontWeight.FromOpenTypeWeight(next.Weight),
                                Match = profiles[i].Match is { } match ? match with { Weight = next.Weight,
                                    FileSha256 = next.Sha256, StrokeEm = next.StrokeEm, Fit = "weight-floor" } : null };
                    }
                    if (fitIndices.Count == 1) Fit(fitIndices[0]);
                    else if (fitIndices.Count > 1)
                    {
                        try { Parallel.ForEach(fitIndices, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, Fit); }
                        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
                        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw(); }
                    }
                }
                for (int i = 0; i < regions.Count && selected.AutoStyling; i++)
                    if (page[i]?.PatchEvidence != true && !string.IsNullOrWhiteSpace(targets[i]) && !(heldProfiles[i] is { } held
                            && (held.DisplayFit is null || held.DisplayFit.PixelsPerDip == pixelsPerDip))
                        && preparation.Matches.Count < SourceStyleCache.MaxEntries)
                        preparation.Matches[(regions[i].Bounds, regions[i].ContentRevision, targets[i], selected)] = profiles[i];
                return new PreparedCaptionStyles(page, profiles, notes, roleEvidence.Hierarchies, targets.ToArray())
                { PendingInpaint = inpaint.Unproved > 0 && inpaint.Contexts > 0, LayoutProfiles = layoutProfiles,
                    AbstainedDisplayFits = abstainedFits };
            }
        }, token);
    }

    private static double PrepareBodySize(StylePreparation preparation, BitmapSource? frame,
        IReadOnlyList<TextRegion> regions, bool autoStyling, CancellationToken token)
    {
        double scale = frame is null ? 1 : 96 / frame.DpiY;
        if (!autoStyling || frame is null || preparation.Pixels is null) return 24 / scale;
        var image = new Drawing.Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight);
        var sources = regions.Where(region => region.Disposition != SourceTextDisposition.LatinKept && image.Contains(region.Bounds)
            && preparation.Bands.GetValueOrDefault(region.Bounds) is null).Select(region => region.Bounds).ToArray();
        var added = sources.Where(source => !preparation.BodyHeights.ContainsKey(source)).Distinct().ToArray();
        var measured = new double?[added.Length];
        // The first caption waits for every region of the page here, so two are measured at a time.
        Parallel.For(0, added.Length, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, i =>
        {
            var source = added[i];
            int margin = Math.Max(16, Math.Min(source.Width, source.Height) / 4);
            var area = Drawing.Rectangle.Intersect(image, Drawing.Rectangle.Inflate(source, Math.Max(margin, source.Width / 2), margin));
            if (!SourceCover.IsWithinBudget(area)) return;
            var mask = Drawing.Rectangle.Intersect(image, Drawing.Rectangle.Inflate(source, 6, 6));
            var plan = SourceCover.TryCreate(preparation.Pixels, frame.PixelWidth, frame.PixelHeight, frame.PixelWidth * 4, source, mask, token);
            if (plan?.IsPlainWhite(token) == true)
                measured[i] = SourceCover.EstimateLetterHeight(preparation.Pixels, frame.PixelWidth, frame.PixelHeight, source, token);
        });
        for (int i = 0; i < added.Length; i++) preparation.BodyHeights[added[i]] = measured[i];
        var heights = sources.Select(source => preparation.BodyHeights[source]).OfType<double>().Where(height => height > 0)
            .Select(height => height * scale).ToList();
        heights.Sort();
        double median = heights.Count == 0 ? double.PositiveInfinity : heights[heights.Count / 2];
        return SubtitleLayout.BodySize(heights.Where(height => heights.Count < 3 || height < median * 1.5)) / scale;
    }

    private static (SourceStyleEvidence?[] Evidence, CaptionHierarchy[] Hierarchies) PrepareRoleEvidence(StylePreparation preparation, BitmapSource? frame,
        IReadOnlyList<TextRegion> regions, IReadOnlyList<SourceStyleEvidence?> evidence, bool autoStyling, CancellationToken token)
    {
        var bands = new bool[regions.Count];
        var balloons = new bool[regions.Count];
        SourceStyleEvidence?[]? bandEvidence = null;
        if (!autoStyling || frame is null)
        {
            var unchanged = SourceStyleCache.ForPage(evidence, regions, balloons, bands, frame?.PixelHeight ?? 0);
            return (unchanged, CaptionStyles.Hierarchies(unchanged));
        }
        if (!ReferenceEquals(preparation.CueFrame, frame))
        {
            preparation.CueFrame = frame; preparation.Bands.Clear(); preparation.Plates.Clear(); preparation.Geometry.Clear(); preparation.Containers.Clear();
            preparation.LetteringPage = null;
            preparation.Headings.Clear(); preparation.HeadingRegions = Array.Empty<(Drawing.Rectangle, bool)>();
            preparation.BodyHeights.Clear();
            preparation.CueRegions = Array.Empty<(Drawing.Rectangle, string?)>();
            preparation.BandPixels = preparation.ContainerChecks = 0;
            preparation.PerimeterPixels = 0; preparation.OpenPaperPerimeter = null;
        }
        int width = frame.PixelWidth, height = frame.PixelHeight;
        var image = new Drawing.Rectangle(0, 0, width, height);
        byte[] Pixels()
        {
            if (!ReferenceEquals(preparation.Frame, frame))
            {
                BitmapSource bgra = frame.Format == PixelFormats.Bgra32 ? frame
                    : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                preparation.Pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(preparation.Pixels, width * 4, 0); preparation.Frame = frame;
            }
            return preparation.Pixels!;
        }
        for (int i = 0; i < regions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = regions[i].Bounds;
            if (evidence[i] is null || !DisplayLettering.CanMeasureBand(source) || !image.Contains(source)) continue;
            if (!preparation.Bands.TryGetValue(source, out var colors))
            {
                preparation.BandPixels += source.Width * source.Height;
                preparation.Bands[source] = colors = DisplayLettering.MeasureBand(Pixels(), width, height, source, token, measureGeometry: true);
            }
            if (colors is { } band)
            {
                bands[i] = true;
                bandEvidence ??= evidence.ToArray();
                bandEvidence[i] = evidence[i]! with { Foreground = evidence[i]!.PatchEvidence ? evidence[i]!.Foreground : band.Ink,
                    Outline = evidence[i]!.PatchEvidence ? evidence[i]!.Outline : band.Outline,
                    ForegroundGradient = evidence[i]!.PatchEvidence ? evidence[i]!.ForegroundGradient : (band.Ink, band.Highlight),
                    LetterHeight = evidence[i]!.LetterHeight is null || evidence[i]!.ScaleIsEstimate
                        ? band.LetterHeight ?? evidence[i]!.LetterHeight : evidence[i]!.LetterHeight,
                    Footprint = evidence[i]!.Footprint ?? band.CoreFootprint,
                    ScaleIsEstimate = band.LetterHeight is null && evidence[i]!.ScaleIsEstimate };
            }
        }
        var baseline = bandEvidence ?? evidence;
        SourceStyleEvidence?[]? geometryEvidence = null;
        for (int i = 0; i < regions.Count; i++)
        {
            // Punctuation alone cannot acquire a title role from recovered geometry; keep its legacy paper-qualified scale.
            if (regions[i].Disposition == SourceTextDisposition.LatinKept || bands[i] || evidence[i] is null || !regions[i].Text.Any(char.IsLetter)
                || evidence[i] is { Footprint: not null, ScaleIsEstimate: false }) continue;
            var key = (regions[i].Bounds, regions[i].SourceEvidenceBounds ?? regions[i].Bounds);
            if (!preparation.Geometry.TryGetValue(key, out var geometry))
            {
                preparation.Geometry[key] = geometry = SourceStyleCache.MeasureRegionGeometry(Pixels(), width, height,
                    key.Item1, key.Item2, token: token).Evidence;
            }
            if (geometry.LetterHeight is not { } letterHeight || geometry.Footprint is null) continue;
            geometryEvidence ??= baseline.ToArray();
            geometryEvidence[i] = baseline[i]! with {
                LetterHeight = baseline[i]!.LetterHeight is null || baseline[i]!.ScaleIsEstimate ? letterHeight : baseline[i]!.LetterHeight,
                Footprint = baseline[i]!.Footprint ?? geometry.Footprint,
                GroupingColor = geometry.GroupingColor, GroupingStrokeMin = geometry.GroupingStrokeMin,
                GroupingStrokeMax = geometry.GroupingStrokeMax,
                SampleStride = geometry.SampleStride,
                ScaleIsEstimate = false };
        }
        var measured = geometryEvidence ?? baseline;
        Pixels();
        double bodyReference = PrepareBodySize(preparation, frame, regions, autoStyling, token);
        bool sameHeadingRegions = preparation.HeadingRegions.Length == regions.Count;
        for (int i = 0; sameHeadingRegions && i < regions.Count; i++)
            sameHeadingRegions = preparation.HeadingRegions[i] == (regions[i].Bounds, regions[i].Disposition == SourceTextDisposition.LatinKept);
        if (!sameHeadingRegions)
        {
            preparation.Headings.Clear();
            preparation.HeadingRegions = new (Drawing.Rectangle, bool)[regions.Count];
            for (int i = 0; i < regions.Count; i++) preparation.HeadingRegions[i] = (regions[i].Bounds, regions[i].Disposition == SourceTextDisposition.LatinKept);
        }
        bool sameRegions = preparation.CueRegions.Length == regions.Count;
        for (int i = 0; sameRegions && i < regions.Count; i++)
            sameRegions = preparation.CueRegions[i] == (regions[i].Bounds, regions[i].PassageId);
        if (!sameRegions)
        {
            preparation.Containers.Clear();
            preparation.CueRegions = new (Drawing.Rectangle, string?)[regions.Count];
            for (int i = 0; i < regions.Count; i++) preparation.CueRegions[i] = (regions[i].Bounds, regions[i].PassageId);
        }
        var sources = new Drawing.Rectangle[regions.Count];
        for (int i = 0; i < regions.Count; i++) sources[i] = regions[i].Bounds;
        var page = CandidatePage();
        SourceStyleEvidence?[] CandidatePage(bool containersKnown = false)
        {
            var candidate = SourceStyleCache.ForPage(measured, regions, balloons, bands, height, containersKnown, bodyReference);
            for (int i = 0; i < candidate.Length; i++)
            {
                if (candidate[i] is not { LetterHeight: > 0, ScaleIsEstimate: false } value
                    || value.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Credit or LetteringRole.Heading) continue;
                bool balloon = preparation.Containers.GetValueOrDefault(regions[i].Bounds) == true;
                var key = (regions[i].Bounds, regions[i].Text, value.LetterHeight.Value, bodyReference, balloon);
                if (!preparation.Headings.TryGetValue(key, out bool heading))
                {
                    preparation.Headings[key] = heading = SourceStyleCache.MeasureHeadingContext(Pixels(), width, height, regions, i,
                        value, bodyReference, token: token, knownBalloon: balloon).Heading && Container(regions[i].Bounds) == false;
                }
                if (heading) candidate[i] = value with { Role = LetteringRole.Heading, RoleCue = "isolated-framed-heading" };
            }
            return candidate;
        }
        bool needsAbsence = false;
        for (int i = 0; i < regions.Count; i++)
            needsAbsence |= page[i]?.Role == LetteringRole.Display && regions[i].Bounds.Top < height / 3.0;
        if (!needsAbsence) return Finish();

        (SourceStyleEvidence?[] Evidence, CaptionHierarchy[] Hierarchies) Finish(bool containersKnown = false)
        {
            if (containersKnown) page = CandidatePage(containersKnown: true);
            var unchanged = SourceStyleCache.ForPage(baseline, regions, balloons, bands, height, containersKnown);
            var hierarchies = CaptionStyles.Hierarchies(unchanged);
            var displayHierarchies = CaptionStyles.Hierarchies(page);
            // Geometry may qualify display lettering, but cannot recalibrate body captions.
            for (int i = 0; i < page.Length; i++)
                if (page[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading or LetteringRole.Credit)
                    hierarchies[i] = displayHierarchies[i];
                else page[i] = unchanged[i];
            return (page, hierarchies);
        }

        // A white flood escaping the capture can also be a clipped balloon. Only a uniformly
        // white perimeter permits absence evidence; any visible cut outline keeps it unknown.
        // Cache this bounded scalar once per captured view, before allocating contour work.
        preparation.OpenPaperPerimeter ??= QualifyOpenPaperPerimeter();
        if (preparation.OpenPaperPerimeter != true) return Finish();

        bool QualifyOpenPaperPerimeter()
        {
            var pixels = Pixels();
            byte blue = pixels[0], green = pixels[1], red = pixels[2];
            bool white = true;
            for (int x = 0; x < width; x++)
            {
                token.ThrowIfCancellationRequested();
                white &= WhiteAt(x, 0);
                if (height > 1) white &= WhiteAt(x, height - 1);
            }
            for (int y = 1; y < height - 1; y++)
            {
                token.ThrowIfCancellationRequested();
                white &= WhiteAt(0, y);
                if (width > 1) white &= WhiteAt(width - 1, y);
            }
            return white;

            bool WhiteAt(int x, int y)
            {
                preparation.PerimeterPixels++;
                int at = (y * width + x) * 4;
                int b = pixels[at], g = pixels[at + 1], r = pixels[at + 2];
                int low = Math.Min(b, Math.Min(g, r)), high = Math.Max(b, Math.Max(g, r));
                return pixels[at + 3] == 255 && low >= 232 && high - low <= 8
                    && Math.Abs(b - blue) <= 8 && Math.Abs(g - green) <= 8 && Math.Abs(r - red) <= 8;
            }
        }

        bool? Container(Drawing.Rectangle source)
        {
            if (!image.Contains(source) || !SourceCover.IsWithinBudget(source)) return null;
            if (!preparation.Containers.TryGetValue(source, out bool? balloon))
            {
                var mask = Drawing.Rectangle.Intersect(image, Drawing.Rectangle.Inflate(source, 6, 6));
                preparation.ContainerChecks++;
                var pixels = Pixels();
                var footprint = SourceCover.TryCreate(pixels, width, height, width * 4, source, mask, token);
                int searchX = Math.Max(96, Math.Max(source.Width, source.Height)), searchY = Math.Max(96, source.Height);
                Drawing.Rectangle search;
                do
                {
                    search = Drawing.Rectangle.Intersect(image, Drawing.Rectangle.Inflate(source, searchX, searchY));
                    if (SourceCover.IsWithinBudget(search) || searchX == 0 && searchY == 0) break;
                    searchX /= 2; searchY /= 2;
                } while (true);
                bool denied = false, openPaper = false; var share = FloodShare(regions.Count);
                var container = SourceCover.TryCreateBubble(pixels, width, height, source, search, footprint, sources,
                    count => share(count) || !(denied = true), token,
                    observedOpenPaper: () => openPaper = true);
                balloon = container is { Classification: SourceCoverClass.Plain }
                    ? (long)container.FootprintBounds.Width * container.FootprintBounds.Height < 6L * source.Width * source.Height ? true : null
                    : container is null && !denied && openPaper ? false : null;
                preparation.Containers[source] = balloon;
            }
            return balloon;
        }
        bool containersKnown = true;
        for (int i = 0; i < regions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            if (string.IsNullOrWhiteSpace(regions[i].Text) || !image.Contains(source)
                || !SourceCover.IsWithinBudget(source)) { containersKnown = false; continue; }
            bool? balloon = Container(source);
            if (balloon is null) containersKnown = false;
            else if (balloon.Value) return Finish();
        }
        return Finish(containersKnown);
    }

    // Geometry qualifies a measured closed container; it never establishes a balloon without source-pixel evidence.
    private static bool Balloon(Drawing.Rectangle container, Drawing.Rectangle lettering)
        => (long)container.Width * container.Height < 6L * lettering.Width * lettering.Height
            && lettering.Width <= lettering.Height * 2.5;

    private static void PreserveLayoutMetrics(CaptionStyleProfile[] profiles, IReadOnlyList<SourceStyleEvidence?> geometry,
        CaptionStyleProfile selected)
    {
        // Keep established placement metrics; measured face, weight and paint are applied after placement.
        for (int i = 0; i < profiles.Length; i++)
        {
            if (!selected.WeightExplicit && geometry[i]?.Role is LetteringRole.Title or LetteringRole.Banner or LetteringRole.Heading)
                profiles[i] = profiles[i] with { Weight = FontWeights.Bold };
            if (geometry[i]?.Role == LetteringRole.Credit) profiles[i] = selected with { AutoStyling = true };
            profiles[i] = profiles[i] with { Paint = null, Match = null };
        }
    }

    internal void RenderPrepared(Drawing.Rectangle captureBounds, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> translations, SubtitleStyle style, IReadOnlyList<SourceStyleEvidence?> sourceEvidence,
        int padding = 6, BitmapSource? frame = null, bool japaneseToThai = false, bool allowMissingTranslations = false,
        CaptionStyleProfile? captionStyle = null, CancellationToken cancellationToken = default,
        IReadOnlyList<CanonicalPassageResult>? canonicalPassages = null, bool reveal = false,
        PreparedCaptionStyles? preparedCaptions = null, bool schedulePreparation = true)
    {
        var profile = captionStyle ?? CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
        var targets = CaptionTargets(regions, translations, canonicalPassages);
        long generation = ++renderGeneration;
        bool needsPreparation = preparedCaptions is null || !preparedCaptions.Targets.SequenceEqual(targets);
        if (needsPreparation)
        {
            var geometry = sourceEvidence.Select(value => value is null ? null : new SourceStyleEvidence(
                LetterHeight: value.LetterHeight, Footprint: value.Footprint, Role: value.Role,
                RoleCue: value.RoleCue, Vertical: value.Vertical, ScaleIsEstimate: value.ScaleIsEstimate)).ToArray();
            var hierarchies = CaptionStyles.Hierarchies(geometry);
            var layoutProfiles = CaptionStyles.ForPassages(profile with { AutoStyling = true }, geometry,
                regions.Select(region => region.PassageId).ToArray(), targets, InstalledFamilies.Value, out _,
                matchFaces: true, scale: frame is null ? 1 : 96 / frame.DpiY,
                fallbackBounds: regions.Select(region => new Rect(region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height)).ToArray(),
                hierarchies: hierarchies);
            PreserveLayoutMetrics(layoutProfiles, geometry, profile);
            preparedCaptions = new PreparedCaptionStyles(geometry,
                regions.Select(_ => profile).ToArray(), regions.Select(_ => "body").ToArray(), hierarchies, targets)
                { LayoutProfiles = layoutProfiles };
        }
        if (schedulePreparation && (needsPreparation || preparedCaptions!.PendingInpaint))
        {
            var heldRegions = regions.ToArray(); var heldTranslations = translations.ToArray();
            var heldEvidence = sourceEvidence.ToArray(); var heldPassages = canonicalPassages?.ToArray();
            var held = preparedCaptions!;
            _ = PrepareCaptionStylesAsync(frame, heldRegions, targets, heldEvidence, profile, cancellationToken)
                .ContinueWith(task => {
                    if (task.IsFaulted) { System.Diagnostics.Trace.TraceError("Caption preparation failed: {0}", task.Exception); return; }
                    if (task.IsCanceled || cancellationToken.IsCancellationRequested) return;
                    Dispatcher.BeginInvoke(new Action(() => {
                        if (generation != renderGeneration || cancellationToken.IsCancellationRequested) return;
                        // Accents belong to these same targets, and a preparation never maps them itself.
                        FinishDeferredRender(() => RenderPrepared(captureBounds, heldRegions, heldTranslations, style, heldEvidence, padding, frame,
                            japaneseToThai, allowMissingTranslations, profile, cancellationToken, heldPassages, reveal,
                            task.Result with { Emphasis = held.Emphasis, AccentMappings = held.AccentMappings }));
                    }));
                }, TaskScheduler.Default);
        }
        RenderCore(captureBounds, regions, translations, style, padding, frame,
            japaneseToThai, allowMissingTranslations, profile,
            cancellationToken, canonicalPassages, reveal, preparedCaptions!);
        if (canvas.Children.Count == 0) Hide();
        else if (!IsVisible) Show();
        ValidateCaptionBounds();
    }

    // Canvas coordinates are the export contract; measure the arranged visual too, not just its attached properties.
    internal void ValidateCaptionBounds()
    {
        canvas.UpdateLayout();
        foreach (var border in canvas.Children.OfType<Border>().Where(border => border.Child is TextBlock))
            _ = DrawnCaptionBounds(border);
    }

    internal static Rect DrawnCaptionBounds(Border border)
    {
        // The reveal scales inside this slot; exports settle that animation before drawing.
        var offset = VisualTreeHelper.GetOffset(border);
        var drawn = new Rect(offset.X, offset.Y, border.RenderSize.Width, border.RenderSize.Height);
        var recorded = new Rect(Canvas.GetLeft(border), Canvas.GetTop(border), border.Width, border.Height);
        if (Math.Abs(drawn.X - recorded.X) > .01 || Math.Abs(drawn.Y - recorded.Y) > .01
            || Math.Abs(drawn.Width - recorded.Width) > .01 || Math.Abs(drawn.Height - recorded.Height) > .01)
            throw new InvalidOperationException($"Caption {border.Tag} ({border.Uid}) drawn bounds {drawn} differ from recorded bounds {recorded}.");
        return drawn;
    }

    internal static string[] CaptionTargets(IReadOnlyList<TextRegion> regions, IReadOnlyList<string> translations,
        IReadOnlyList<CanonicalPassageResult>? passages)
    {
        var targets = translations.Select(text => text ?? "").ToArray();   // a page that is read again has none yet
        foreach (var passage in passages ?? Array.Empty<CanonicalPassageResult>())
            foreach (int index in passage.RegionIndices)
                targets[index] = ThaiPassageDistribution.LayoutText(!passage.BlockTexts.IsDefault
                    ? passage.BlockTexts[regions[index].PassageOrder] : passage.Translation.Text);
        return targets;
    }

    private void RenderCore(Drawing.Rectangle captureBounds, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> translations, SubtitleStyle style, int padding, BitmapSource? frame,
        bool japaneseToThai, bool allowMissingTranslations, CaptionStyleProfile captionStyle,
        CancellationToken cancellationToken, IReadOnlyList<CanonicalPassageResult>? canonicalPassages, bool reveal,
        PreparedCaptionStyles preparedCaptions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        var withheld = new Dictionary<int, string>();
        var workBudget = new RenderWorkBudget((long)captureBounds.Width * captureBounds.Height,
            TextRegion.TranslationReady(regions).Count(ready => ready));
        while (true)
        {
            try
            {
                RenderCoreAttempt(captureBounds, regions, translations, style, padding, frame, japaneseToThai,
                    allowMissingTranslations, captionStyle, cancellationToken, canonicalPassages, reveal, preparedCaptions, withheld, workBudget);
                bool retry = false;
                foreach (var group in Enumerable.Range(0, regions.Count)
                    .Where(i => regions[i].MembershipEvidence == PassageMembershipEvidence.SharedLettering)
                    .GroupBy(i => regions[i].PassageId))
                {
                    if (group.All(withheld.ContainsKey) || TitleReplacementComplete(group.Select(i => Outcomes[i]))
                        || group.All(i => Outcomes[i].CoverKind == "none"
                            && !canvas.Children.OfType<Border>().Any(border => border.Tag is int index && index == i))) continue;
                    foreach (int i in group) withheld.TryAdd(i, "title-incomplete-replacement");
                    retry = true;
                }
                if (!retry) return;
                captionCache.Clear();
            }
            catch (SubtitleLayoutException failure) when (failure.RegionIndex is { } index
                && index >= 0 && index < regions.Count && !withheld.ContainsKey(index)
                && failure.Limit is "caption-length" or "readable-placement")
            {
                int rejected = failure.RegionIndex!.Value;
                var rejectedMembers = new HashSet<int> { rejected };
                foreach (var passage in canonicalPassages ?? Array.Empty<CanonicalPassageResult>())
                    if (passage.RegionIndices.Contains(rejected)) rejectedMembers.UnionWith(passage.RegionIndices);
                if (regions[rejected].PassageId is { } id)
                    rejectedMembers.UnionWith(Enumerable.Range(0, regions.Count).Where(i => regions[i].PassageId == id));
                foreach (int member in rejectedMembers) withheld.TryAdd(member, failure.Limit);
                System.Diagnostics.Trace.TraceWarning("Withholding subtitle passage at region {0}: {1}", rejected, failure.Limit);
                // Rebuild before covers: another caption may have borrowed the rejected passage's paper.
                captionCache.Clear();
            }
        }
    }

    internal static bool TitleReplacementComplete(IEnumerable<CaptionOutcome> outcomes)
        => outcomes.All(outcome => outcome is { Placement: "local", CoverComplete: true, CoverKind: "erased" or "inpainted" or "plate" });

    private void RenderCoreAttempt(Drawing.Rectangle captureBounds, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> translations, SubtitleStyle style, int padding, BitmapSource? frame,
        bool japaneseToThai, bool allowMissingTranslations, CaptionStyleProfile captionStyle,
        CancellationToken cancellationToken, IReadOnlyList<CanonicalPassageResult>? canonicalPassages, bool reveal,
        PreparedCaptionStyles preparedCaptions, Dictionary<int, string> rejectedPassages, RenderWorkBudget workBudget)
    {
        using var timing = MeasuredWork?.Time("renderCore");
        Dispatcher.VerifyAccess();
        if (preparedCaptions.LayoutProfiles is not null) captionStyle = captionStyle with { AutoStyling = true };
        var regionEvidence = preparedCaptions.Evidence;
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(translations);
        if (regions.Count != translations.Count)
            throw new ArgumentException("Each recognized text region needs one translation.");
        if (regions.Count != regionEvidence.Length)
            throw new ArgumentException("Each recognized text region needs one style evidence slot.");
        TextRegion.ValidatePassages(regions);
        var canonicalByRegion = new Dictionary<int, CanonicalPassageResult>();
        var canonicalValues = new Dictionary<int, string>();
        var canonicalFallbacks = new Dictionary<int, int[]>();
        var canonicalOutcomes = new List<CanonicalPlacementOutcome>();
        // An over-budget passage is withheld whole: its source stays visible and other passages still publish.
        var withheldReasons = new Dictionary<int, string>(rejectedPassages);
        if (style == SubtitleStyle.Overwrite)
            for (int i = 0; i < regions.Count; i++)
                if (preparedCaptions.Profiles[i].Plate is null && TitleLettering.ReplacementFailure(regions[i], preparedCaptions.Evidence[i], preparedCaptions.Targets[i],
                    preparedCaptions.Profiles[i].DisplayFit) is { } reason)
                    withheldReasons.TryAdd(i, reason);
        var withheld = new HashSet<int>(withheldReasons.Keys);
        foreach (var passage in canonicalPassages ?? Array.Empty<CanonicalPassageResult>())
        {
            passage.Translation.Source.Validate();
            if (passage.Translation.FinishReason != "stop"
                && !(passage.Translation.FinishReason == "fixture-reference" && passage.Translation.ConfigurationIdentity == "recorded-fixture-v1"))
                throw new ArgumentException("Canonical text needs completed worker or explicit recorded-fixture provenance.");
            if (string.IsNullOrWhiteSpace(passage.Translation.Text) || passage.RegionIndices.IsDefaultOrEmpty
                || passage.RegionIndices.Length != passage.SourceOrders.Length
                || passage.SourceOrders.Distinct().Count() != passage.SourceOrders.Length
                || !passage.SourceOrders.SequenceEqual(passage.SourceOrders.Order()))
                throw new ArgumentException("Canonical passage needs nonempty ordered view/source associations.");
            for (int block = 0; block < passage.RegionIndices.Length; block++)
            {
                int index = passage.RegionIndices[block], order = passage.SourceOrders[block];
                if (index < 0 || index >= regions.Count || order < 0 || order >= passage.Translation.Source.Blocks.Length
                    || regions[index].Text != passage.Translation.Source.Blocks[order]
                    || regions[index].PassageCount != passage.Translation.Source.Blocks.Length
                    || regions[index].PassageOrder != order || regions[index].PassageId != passage.AssociationId
                    || canonicalByRegion.ContainsKey(index))
                    throw new ArgumentException("Canonical passage source associations do not match this view.");
                canonicalByRegion[index] = passage;
            }
            var visible = Enumerable.Range(0, regions.Count).Where(index => passage.AssociationId is null
                ? passage.RegionIndices.Contains(index) : regions[index].PassageId == passage.AssociationId)
                .OrderBy(index => regions[index].PassageOrder).ToArray();
            if (!visible.SequenceEqual(passage.RegionIndices))
                throw new ArgumentException("Canonical association must include every visible passage member in source order.");
            if (!passage.ProtectedTargetUnits.IsDefaultOrEmpty && (string.IsNullOrWhiteSpace(passage.LayoutEvidenceIdentity)
                || passage.ProtectedTargetUnits.Length > 32 || passage.ProtectedTargetUnits.Any(unit =>
                    string.IsNullOrWhiteSpace(unit) || unit.Length > 256 || !passage.Translation.Text.Contains(unit, StringComparison.Ordinal))))
                throw new ArgumentException("Protected target units require bounded recorded layout evidence and exact canonical text.");
            if (passage.Translation.Text.Length > MaxCaptionLength || passage.RegionIndices.Any(withheld.Contains))
            {
                string limit = passage.Translation.Text.Length > MaxCaptionLength ? "caption-length"
                    : passage.RegionIndices.Where(withheld.Contains).Select(index => withheldReasons[index]).First();
                foreach (int index in passage.RegionIndices) canonicalByRegion.Remove(index);
                withheld.UnionWith(passage.RegionIndices);
                foreach (int index in passage.RegionIndices) withheldReasons.TryAdd(index, limit);
                canonicalOutcomes.Add(new(passage.Translation.Source.SourceRevision, "", passage.RegionIndices.ToArray(),
                    passage.SourceOrders.ToArray(), Array.Empty<CanonicalTextSpan>(), 0, "layout-failed",
                    limit,
                    passage.AssociationId));
            }
        }

        // A one-block passage has nothing to distribute, and a connected passage with per-block phrases is already
        // distributed; both keep the established per-block cover, heading and index paths, sized together by passage.
        var singleCanonical = canonicalByRegion.Where(item => item.Value.Translation.Source.Blocks.Length == 1 || !item.Value.BlockTexts.IsDefault)
            .ToDictionary(item => item.Key, item => ThaiPassageDistribution.LayoutText(item.Value.BlockTexts.IsDefault
                ? item.Value.Translation.Text : item.Value.BlockTexts[regions[item.Key].PassageOrder]));
        foreach (int index in singleCanonical.Keys) canonicalByRegion.Remove(index);
        var translationReady = TextRegion.TranslationReady(regions);
        foreach (int index in withheld) translationReady[index] = false;
        // Ineligible source is never covered, even when a caller supplies a translation.
        translations = translations.Select((value, index) => !translationReady[index] || canonicalByRegion.ContainsKey(index) ? ""
            : singleCanonical.GetValueOrDefault(index, value)).ToArray();
        long textLayoutWork = 0;
        for (int index = 0; index < translations.Count; index++)
        {
            int length = translations[index]?.Length ?? 0;
            if (length > MaxCaptionLength) throw new SubtitleLayoutException(limit: "caption-length", regionIndex: index);
            if ((textLayoutWork += (long)length * length) > MaxTextLayoutWork)
                throw new SubtitleLayoutException(limit: "text-layout-work");
        }
        foreach (var passage in canonicalByRegion.Values.Distinct())
            if ((textLayoutWork += (long)passage.Translation.Text.Length * passage.Translation.Text.Length) > MaxTextLayoutWork)
                throw new SubtitleLayoutException(limit: "text-layout-work");
        if (regions.Count > MaxCaptionRegions) throw new SubtitleLayoutException(limit: "caption-regions");
        if (captureBounds.Width <= 0 || captureBounds.Height <= 0 || padding < 0 || padding > 100)
            throw new ArgumentOutOfRangeException(nameof(captureBounds));
        if (style is not SubtitleStyle.Overlay and not SubtitleStyle.Overwrite)
            throw new ArgumentOutOfRangeException(nameof(style));
        if (frame is not null && (frame.PixelWidth != captureBounds.Width || frame.PixelHeight != captureBounds.Height))
            throw new ArgumentException("The captured page must match the captured pixel dimensions.", nameof(frame));
        if (regions.Count == 0) { Clear(); return; }
        if (frame?.IsFrozen == true && layoutFrame?.IsFrozen == true && layoutPixels is not null
            && !ReferenceEquals(layoutFrame, frame) && frame.PixelWidth == layoutFrame.PixelWidth
            && frame.PixelHeight == layoutFrame.PixelHeight)
        {
            if (FrozenFramePixelsEqual(frame, layoutPixels, cancellationToken, FrameComparisonMeasured))
            {
                if (ReferenceEquals(calibrationFrame, layoutFrame) && frame.DpiX == layoutFrame.DpiX && frame.DpiY == layoutFrame.DpiY)
                    calibrationFrame = frame;
                if (ReferenceEquals(maskFrame, layoutFrame)) maskFrame = frame;
                if (ReferenceEquals(captionFrame, layoutFrame)) captionFrame = frame;
                layoutFrame = frame;
            }
        }
        if (frame is null || !ReferenceEquals(layoutFrame, frame))
        {
            layoutFrame = frame;
            layoutPixels = null;
            plainMarginMasks = plainMargins = null;
        }

        var (desktop, scaleX, scaleY) = PrepareWindow();
        watched = new Rect((captureBounds.X - desktop.X) * scaleX, (captureBounds.Y - desktop.Y) * scaleY, captureBounds.Width * scaleX, captureBounds.Height * scaleY);
        bool cacheCaptions = frame?.IsFrozen == true;
        var options = (captureBounds, style, japaneseToThai, scaleX, scaleY, captionStyle);
        if (!ReferenceEquals(calibrationFrame, frame) || captionOptions != options)
        {
            bodyCalibration = null;
            sizeTargets.Clear();
            carried = (null, new());
        }
        calibrationFrame = frame;
        double? nextBodyCalibration = carried.Body;
        var nextSizeTargets = new Dictionary<(Drawing.Rectangle, string), double>(carried.Targets);
        var sources = regions.Select(region => {
            var clipped = Drawing.Rectangle.Intersect(region.Bounds,
                new Drawing.Rectangle(0, 0, captureBounds.Width, captureBounds.Height));
            clipped.Offset(captureBounds.Location);
            return clipped;
        }).ToArray();
        // A cover change (a pending patch becoming final) redraws covers without retranslating.
        var passages = regions.Select(region => (region.PassageId, region.PassageOrder, region.PassageCount, region.ContentRevision, region.Cover)).ToArray();
        bool sameCaptionInputs = cacheCaptions && captionSources is not null && captionPassages is not null
            && captionSources.SequenceEqual(sources) && captionPassages.SequenceEqual(passages) && captionOptions == options;
        bool sameCaptionFrame = sameCaptionInputs && captionPadding == padding && ReferenceEquals(captionFrame, frame);
        if (!sameCaptionInputs)
        {
            captionCache.Clear();
            captionDisplays = null;
            wrappedCache.Clear();
            sourceCoverCache.Clear();
            sourcePlanCache.Clear();
            displayCache.Clear();
        }
        captionFrame = cacheCaptions ? frame : null;
        captionSources = cacheCaptions ? (Drawing.Rectangle[])sources.Clone() : null;
        captionPassages = cacheCaptions ? passages : null;
        captionWithheld = withheldReasons;
        captionPadding = padding;
        captionOptions = options;

        var masks = sources.Select(source => {
            if (source.Width <= 0 || source.Height <= 0) return Drawing.Rectangle.Empty;
            source.Inflate(padding, padding);
            return Drawing.Rectangle.Intersect(source, captureBounds);
        }).ToArray();
        if (masks.Sum(mask => (long)mask.Width * mask.Height) > MaxCoverPixels)
            throw new SubtitleLayoutException(limit: "cover-pixels");
        byte[]? backgroundPixels = null;
        if (frame is not null)
        {
            if (frame.IsFrozen && layoutPixels is not null)
                backgroundPixels = layoutPixels;
            else
            {
                BitmapSource background = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                backgroundPixels = new byte[checked(frame.PixelWidth * frame.PixelHeight * 4)];
                background.CopyPixels(backgroundPixels, frame.PixelWidth * 4, 0);
                if (frame.IsFrozen) layoutPixels = backgroundPixels;
            }
        }
        // Behind a site dialog's backdrop the page is dimmed; placement geometry measures it as the undimmed page,
        // while colours (covers, captions, readability) keep the pixels as shown.
        double dim = backgroundPixels is null ? 1 : ReadablePlacement.DimFactor(backgroundPixels, captureBounds.Width,
            captureBounds.Height, sources.Select(source => { source.Offset(-captureBounds.X, -captureBounds.Y); return source; }).ToArray());
        var geometryPixels = backgroundPixels is null ? null : ReadablePlacement.Brightened(backgroundPixels, dim);
        byte[]? greyRuleMemo = null;
        if (dim > 1) PlacementTrace?.Invoke($"page dimmed factor={dim:F2}");
        var regionStyles = preparedCaptions.LayoutProfiles?.ToArray() ?? preparedCaptions.Profiles;
        var appliedProfiles = preparedCaptions.Profiles.ToArray();
        var styleNotes = preparedCaptions.Notes;
        var hierarchies = preparedCaptions.Hierarchies;
        var placed = new List<Drawing.Rectangle>();
        var visuals = new List<(Border Border, Drawing.Rectangle Bounds)>();
        var coverContrast = new HashSet<int>();
        var printLikeCache = new Dictionary<(Drawing.Rectangle Bounds, Color Paper), bool>();
        var mostlyPaperCache = new Dictionary<(Drawing.Rectangle Bounds, Drawing.Rectangle Source, Color Paper), bool>();
        void ApplyEmphasis()
        {
            if (preparedCaptions.LayoutProfiles is not null)
                foreach (var (border, bounds) in visuals)
                    if (border.Tag is int owner && owner >= 0 && owner < preparedCaptions.Profiles.Length
                        && border.Child is OutlinedTextBlock text && border.Uid != "association-badge")
                    {
                        var final = preparedCaptions.Profiles[owner];
                        bool uncertainPatch = final.Plate is null && PatchChangesReadability(final, preparedCaptions.Evidence[owner])
                            && (preparedCaptions.Evidence[owner]!.PatchEvidence
                                || regions[owner].Cover.Parts.Any(part => part.Patch is PatchState.Delivered));
                        // No measured treatment means the already readable placement needs no glyph reconstruction.
                        if (!uncertainPatch && final.Paint is null && preparedCaptions.Emphasis?[owner] is not { Count: > 0 }
                            && (!final.AutoStyling || !final.SourceForegroundQualified && (final.Match is null
                                || final.Match.Fit == "uniform-fallback" && preparedCaptions.Evidence[owner]?.WeightSource == "patch-body")
                                && final.Typeface == regionStyles[owner].Typeface && final.Weight == regionStyles[owner].Weight)) continue;
                        bool contrastAdjusted = false;
                        // An unowned, roleless patch can measure reconstructed art; use neutral ink against its actual underlay.
                        Color? sourceInk = uncertainPatch && final.SourceForegroundQualified ? final.Foreground : null;
                        if (uncertainPatch)
                            final = final with { SourceForegroundQualified = false, Gradient = null, Paint = null };
                        if (final.Plate is null && backgroundPixels is not null && final.AutoStyling && (final.SourceForegroundQualified || uncertainPatch))
                        {
                            var underlay = border.Background is SolidColorBrush { Color.A: 255 } ? null
                                : Patched(visuals, backgroundPixels, captureBounds, bounds, border);
                            var ground = border.Background is SolidColorBrush { Color.A: 255 } plate
                                ? (Mean: .299 * plate.Color.R + .587 * plate.Color.G + .114 * plate.Color.B, Unevenness: 0d)
                                : ReadablePlacement.Underlay(underlay!,
                                    bounds.Width, bounds.Height, new Drawing.Rectangle(0, 0, bounds.Width, bounds.Height));
                            double? minimumContrast = null;
                            bool structuralInterference = false;
                            if (underlay is not null && final.Effect == CaptionEffect.None && final.Paint is { Inner: null })
                            {
                                // A mean can hide narrow art strokes crossing the translated lettering.
                                double ink = .299 * final.Foreground.R + .587 * final.Foreground.G + .114 * final.Foreground.B;
                                minimumContrast = 255;
                                for (int at = 0; at < underlay.Length; at += 4)
                                    minimumContrast = Math.Min(minimumContrast.Value, Math.Abs(ink - (.299 * underlay[at + 2] + .587 * underlay[at + 1] + .114 * underlay[at])));
                            }
                            if (underlay is not null && text is OutlinedTextBlock outlined && final.Effect == CaptionEffect.None)
                            {
                                var groundSlot = new Size(bounds.Width * scaleX, bounds.Height * scaleY);
                                border.Measure(groundSlot);
                                border.Arrange(new Rect(new Point(), groundSlot));
                                var glyphs = new GeometryGroup { Transform = (Transform)outlined.TransformToAncestor(border) };
                                glyphs.Children.Add(outlined.BuildTextGeometry());
                                structuralInterference = CaptionStyles.StructuralInterference(underlay, bounds.Width, bounds.Height,
                                    glyphs, scaleX, scaleY, final.Foreground);
                            }
                            byte shade = (byte)Math.Clamp(Math.Round(ground.Mean), 0, 255);
                            // Neutral ink stays on the light or dark side of the source's own wherever that side can be read on this ground.
                            if (sourceInk is { } sided && .299 * sided.R + .587 * sided.G + .114 * sided.B is var tone && Math.Abs(tone - ground.Mean) >= 60)
                                shade = tone > ground.Mean ? (byte)0 : (byte)255;
                            var contrastInput = final;
                            final = uncertainPatch ? CaptionStyles.OnBackground(final, Color.FromRgb(shade, shade, shade))
                                : CaptionStyles.OnCover(final, Color.FromRgb(shade, shade, shade),
                                    preparedCaptions.Evidence[owner]?.PatchEvidence == true, ground.Unevenness, minimumContrast, structuralInterference);
                            contrastAdjusted = final != contrastInput;
                        }
                        // The placement pass already established readable base colours for unstyled captions.
                        if (!uncertainPatch && !final.SourceForegroundQualified && !final.ForegroundExplicit && text.Foreground is SolidColorBrush readable)
                            final = final with { Foreground = readable.Color,
                                EffectColor = !final.EffectExplicit && text.Stroke is SolidColorBrush edge ? edge.Color : final.EffectColor,
                                Paint = final.Paint is { FollowForeground: true } paint ? paint with { Start = readable.Color } : final.Paint };
                        var slot = new Size(bounds.Width * scaleX, bounds.Height * scaleY);
                        border.Measure(slot);
                        border.Arrange(new Rect(border.Parent == canvas
                            ? new Point(Canvas.GetLeft(border), Canvas.GetTop(border)) : new Point(), slot));
                        appliedProfiles[owner] = ApplyPlacedStyle(border, text, final, regionStyles[owner], slot, out bool contained);
                        var applied = appliedProfiles[owner];
                        if (contrastAdjusted && contained && applied.Foreground == final.Foreground
                            && applied.EffectColor == final.EffectColor && applied.Gradient == final.Gradient
                            && (final.Paint is null || applied.Paint == final.Paint)) coverContrast.Add(owner);
                        if (!contained) styleNotes[owner] += ";reference-paint-outside-slot";
                    }
            foreach (var (border, _) in visuals)
                if (border.Tag is int owner && owner >= 0 && owner < preparedCaptions.Targets.Length
                    && border.Child is TextBlock text)
                {
                    var spans = preparedCaptions.Emphasis is { } emphasis && owner < emphasis.Length ? emphasis[owner] : null;
                    var accents = spans is null ? null : InlineEmphasis.Effects(text.Text, preparedCaptions.Targets[owner], spans);
                    if (accents is not null || text.TextEffects?.Any(effect => effect.Foreground is not null) == true)
                    {
                        var effects = new TextEffectCollection();
                        if (text.TextEffects is not null)
                            foreach (var effect in text.TextEffects)
                                if (effect.Transform is not null) effects.Add(effect);
                        if (accents is not null) foreach (var effect in accents) effects.Add(effect);
                        text.TextEffects = effects;
                    }
                }
            foreach (var (border, bounds) in visuals)
                if (border.Child is OutlinedTextBlock text && border.Uid != "association-badge")
                {
                    var slot = new Size(bounds.Width * scaleX, bounds.Height * scaleY);
                    border.Width = slot.Width;
                    border.Height = slot.Height;
                    border.Measure(slot);
                    border.Arrange(new Rect(border.Parent == canvas
                        ? new Point(Canvas.GetLeft(border), Canvas.GetTop(border)) : new Point(), slot));
                    text.UpdateLayout();
                    var ink = text.TransformToAncestor(border).TransformBounds(text.BuildTextGeometry().Bounds);
                    // Native Thai marks can overhang their line box even when the complete line fits the caption.
                    if (!ink.IsEmpty && ink.Width <= slot.Width && ink.Height <= slot.Height)
                    {
                        double dx = Math.Clamp(0, -ink.Left, slot.Width - ink.Right);
                        double dy = Math.Clamp(0, -ink.Top, slot.Height - ink.Bottom);
                        if (dx != 0 || dy != 0)
                        {
                            var matrix = text.RenderTransform.Value;
                            matrix.Translate(dx, dy);
                            text.RenderTransform = new MatrixTransform(matrix);
                        }
                        text.CaptionInkContained = true;
                        text.UpdateLayout();
                    }
                    else text.CaptionInkContained = false;
                }
        }
        var marginIndices = new List<int>();
        bool autoOverwrite = captionStyle.Role == CaptionRole.Auto && style == SubtitleStyle.Overwrite;
        var unavailableAuto = new HashSet<int>();
        var deferredAuto = new HashSet<int>();
        if (autoOverwrite)
        {
            foreach (var item in regions.Select((region, index) => (Region: region, Index: index)))
                if (!translationReady[item.Index]) unavailableAuto.Add(item.Index);
            foreach (var group in regions.Select((region, index) => (Region: region, Index: index))
                         .Where(item => item.Region.PassageId is not null).GroupBy(item => item.Region.PassageId))
            {
                bool unavailable = group.Any(item => !translationReady[item.Index]);
                if (unavailable || group.Any(item => string.IsNullOrWhiteSpace(translations[item.Index]) && !canonicalByRegion.ContainsKey(item.Index)))
                    foreach (var item in group)
                    {
                        deferredAuto.Add(item.Index);
                        if (unavailable) unavailableAuto.Add(item.Index);
                    }
            }
            deferredAuto.UnionWith(unavailableAuto);
        }
        var passageFollowers = new HashSet<int>();
        var lobeChoices = new Dictionary<int, PlannedCaption?>();
        var stickerPatches = new Dictionary<int, (Border Border, Drawing.Rectangle Bounds)>();
        foreach (var passage in canonicalByRegion.Values.Distinct())
        {
            if (passage.RegionIndices.Any(index => !translationReady[index]))
                deferredAuto.UnionWith(passage.RegionIndices);
            else if (frame is null || !autoOverwrite)
            {
                // Without measured Auto fitting, place the best-ranked natural spans through the per-block path.
                var spans = ThaiPassageDistribution.Propose(passage.Translation.Text, passage.Translation.Source.Blocks.Length,
                    cancellationToken, passage.ProtectedTargetUnits.IsDefault ? null : passage.ProtectedTargetUnits, passage.Translation.Source.Blocks).FirstOrDefault();
                for (int block = 0; block < passage.RegionIndices.Length; block++)
                {
                    int index = passage.RegionIndices[block];
                    if (!spans.IsDefault) canonicalValues[index] = ThaiPassageDistribution.LayoutText(spans[passage.SourceOrders[block]].Slice(passage.Translation.Text));
                    else if (block == 0) canonicalValues[index] = ThaiPassageDistribution.LayoutText(passage.Translation.Text);
                    else passageFollowers.Add(index);
                }
            }
        }
        var sourceCovers = new (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool LetteringComplete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer)?[masks.Length];
        var displayStyles = new DisplayLettering?[sources.Length];
        var sourceDisplayStyles = new DisplayLettering?[sources.Length];
        var letterHeights = new Dictionary<int, double>();

        if (style == SubtitleStyle.Overwrite && backgroundPixels is not null
            && captionStyle.Role is CaptionRole.Auto or CaptionRole.Emphasis)
        {
            if (frame is not null) EnsureMaskCache(frame, captureBounds);
            for (int i = 0; i < sources.Length; i++)
            {
                if (sources[i].Width <= 0 || sources[i].Height <= 0 || unavailableAuto.Contains(i)
                    || !autoOverwrite && string.IsNullOrWhiteSpace(translations[i])) continue;
                DisplayLettering? lettering = null;
                if (frame?.IsFrozen != true || !displayCache.TryGetValue(sources[i], out lettering)
                    || lettering is null && !sameCaptionFrame
                    || lettering is not null && !lettering.Matches(backgroundPixels, captureBounds.Width))
                {
                    var local = sources[i]; local.Offset(-captureBounds.X, -captureBounds.Y);
                    lettering = DisplayLettering.TryCreate(backgroundPixels, captureBounds.Width,
                        captureBounds.Height, local, cancellationToken);
                    if (frame?.IsFrozen == true) displayCache[sources[i]] = lettering;
                }
                sourceDisplayStyles[i] = lettering;
                if (!deferredAuto.Contains(i) && (!string.IsNullOrWhiteSpace(translations[i]) || canonicalByRegion.ContainsKey(i))) displayStyles[i] = lettering;
            }
        }

        bool displayProtectionChanged = sameCaptionFrame && (captionDisplays is null || !captionDisplays.SequenceEqual(displayStyles));
        HashSet<int>? protectionInvalidated = null;
        if (displayProtectionChanged)
        {
            // Pending passages protect their rectangles; ready headings protect their qualified lettering masks.
            var changedAreas = new List<Drawing.Rectangle>();
            for (int i = 0; i < sources.Length; i++)
            {
                if (captionDisplays is not null && ReferenceEquals(captionDisplays[i]?.Cover, displayStyles[i]?.Cover)) continue;
                var changed = sources[i];
                changed.Offset(-captureBounds.X, -captureBounds.Y);
                if (captionDisplays?[i]?.Cover is { } previous) changed = Drawing.Rectangle.Union(changed, previous.FootprintBounds);
                if (displayStyles[i]?.Cover is { } current) changed = Drawing.Rectangle.Union(changed, current.FootprintBounds);
                changedAreas.Add(changed);
            }
            for (int i = 0; i < sources.Length; i++)
            {
                sourcePlanCache.TryGetValue((sources[i], masks[i]), out var plan);
                var local = masks[i]; local.Offset(-captureBounds.X, -captureBounds.Y);
                var area = plan.Plan?.FootprintBounds ?? displayStyles[i]?.Cover.FootprintBounds ?? local;
                if (!changedAreas.Any(area.IntersectsWith)) continue;
                if (captionCache.TryGetValue(i, out var previous)
                    && previous.SourceText == regions[i].Text
                    && previous.Translation == (japaneseToThai && style == SubtitleStyle.Overwrite
                        ? SafeThaiTranslation(translations[i]) : translations[i]))
                    (protectionInvalidated ??= new()).Add(i);
                captionCache.Remove(i);
            }
            sourceCoverCache.Clear();
        }
        captionDisplays = cacheCaptions ? displayStyles : null;

        bool anyKept = regions.Any(region => region.KeepOriginal);
        lenderAwaited = false;
        if (style == SubtitleStyle.Overwrite)
            for (int i = 0; i < masks.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool ready = !deferredAuto.Contains(i) && (!string.IsNullOrWhiteSpace(translations[i]) || canonicalByRegion.ContainsKey(i));
                bool calibrate = autoOverwrite && !unavailableAuto.Contains(i) && sourceDisplayStyles[i] is null;
                if (!ready && !calibrate && masks[i].Width > 0 && masks[i].Height > 0 && !regions[i].KeepOriginal) lenderAwaited = true;
                if (masks[i].Width > 0 && masks[i].Height > 0 && (ready || calibrate))
                {
                    var cover = SourceCoverForFrame(regions[i], sources[i], masks[i], captureBounds, backgroundPixels, frame,
                        !anyKept ? sources : sources.Select((area, j) => j != i && regions[j].KeepOriginal ? CoverPolicy.Kept(area, sources[i]) : area).ToArray(),
                        displayStyles, sourceDisplayStyles, workBudget, cancellationToken, out var sourcePlan, displayStyles[i],
                        regions[i].PassageId is { } passage ? Enumerable.Range(0, regions.Count)
                            .Where(index => regions[index].PassageId == passage).Select(index => sources[index]).ToArray() : null,
                        preparedCaptions.Profiles[i].Plate);
                    if (calibrate && backgroundPixels is not null)
                    {
                        if (!cacheCaptions || !letterHeightCache.TryGetValue(regions[i].Bounds, out var estimate))
                        {
                            estimate = null;
                            if (sourcePlan is not null)
                            {
                                workBudget.SampleBackgroundRow(checked(sourcePlan.PermittedArea.Width * sourcePlan.PermittedArea.Height));
                                if (sourcePlan.IsPlainWhite(cancellationToken))
                                {
                                    workBudget.SampleBackgroundRow(checked(regions[i].Bounds.Width * regions[i].Bounds.Height));
                                    estimate = SourceCover.EstimateLetterHeight(backgroundPixels, captureBounds.Width,
                                        captureBounds.Height, regions[i].Bounds, cancellationToken);
                                }
                            }
                            if (cacheCaptions) letterHeightCache[regions[i].Bounds] = estimate;
                        }
                        if (estimate is { } height) letterHeights[i] = height * scaleY;
                    }
                    // Source evidence is available before translation; only ready covers can be painted or borrowed.
                    if (ready) sourceCovers[i] = cover;
                    if (ready && cover is { } sourceCover
                        && (!autoOverwrite || sourceCover.Plan is null || sourceCover.LetteringComplete)
                        && (!canonicalByRegion.ContainsKey(i) || sourceCover.Plan is not null && sourceCover.LetteringComplete))
                        visuals.Add((new Border { Background = sourceCover.Patch, Tag = i,
                            Uid = sourceCover.Resolved is ResolvedCover.FallbackSquare ? "cover-fallback" : string.Empty }, sourceCover.PaintBounds));
                }
            }

        if (canonicalByRegion.Count == 0 && deferredAuto.Count == 0 && japaneseToThai && style == SubtitleStyle.Overwrite && frame is not null
            && translations.All(translation => !string.IsNullOrWhiteSpace(translation))
            && backgroundPixels is not null && TryRenderVerticalIndex(captureBounds, regions, translations,
                sources, backgroundPixels, desktop, scaleX, scaleY, visuals, regionStyles, cancellationToken))
        {
            ApplyEmphasis();
            rollbackOutcomes ??= Outcomes;
            var measured = PageEvidence();
            Outcomes = regions.Select((region, index) => new CaptionOutcome("specialized-index", "local",
                MaskKind: FinalMaskKind(regions[index], measured[index]), MeasuredStyle: measured[index],
                FaceMatch: appliedProfiles[index].Match, DisplayFit: regionStyles[index].DisplayFit)).ToArray();
            ApplyReveals(captureBounds, sources, translations, reveal);
            return;
        }

        // One page size for every choice below; sparse style samples must not redefine it after a scroll.
        double measuredBody = carried.Body ?? SubtitleLayout.PageSize(letterHeights);
        var displaySizes = Enumerable.Range(0, regions.Count)
            .Where(i => captionStyle.AutoStyling && regionEvidence[i] is { LetterHeight: { } height, ScaleIsEstimate: false }
                && preparedCaptions.AbstainedDisplayFits?[i] is null
                && (measuredBody > 0 ? height * scaleY >= measuredBody * 1.5
                    : hierarchies[i] is CaptionHierarchy.Title or CaptionHierarchy.Shout))
            .ToDictionary(i => i, i => Math.Clamp(Math.Round(regionEvidence[i]!.LetterHeight!.Value * scaleY), 12,
                regionEvidence[i]?.Role is LetteringRole.Title or LetteringRole.Banner ? 160 : 48));
        // Preserve the calibrated paper contract: a tinted/open paper plan cannot establish a larger body size.
        foreach (int index in displaySizes.Keys.ToArray())
            if (sourceCovers[index]?.Plan is { Classification: SourceCoverClass.Plain } paper && !paper.IsPlainWhite(cancellationToken))
                displaySizes.Remove(index);
        var autoPlans = new Dictionary<int, PlannedCaption?>();
        var autoFits = new Dictionary<(int Index, double Size, string? Value), (Drawing.Rectangle[] Reserved, PlannedCaption? Plan)>();
        var plannedSizes = new Dictionary<int, double>();
        var anchorFloors = new Dictionary<int, double>();
        var measuredWidths = new Dictionary<(double Size, string Font, FontWeight Weight, bool Thai), Dictionary<string, double>>();
        Dictionary<string, double> Widths(double size, FontFamily font, FontWeight weight, bool thai)
        {
            var key = (size, font.Source, weight, thai);
            return measuredWidths.TryGetValue(key, out var widths) ? widths : measuredWidths[key] = new();
        }
        var wraps = new Dictionary<(string[] Words, Dictionary<string, double> Widths, double Width), string?>();
        var boundaryPenalties = new Dictionary<IReadOnlyList<string>, double[]>();
        bool Wrap(TextBlock text, string[] words, double width, Dictionary<string, double> widths)
        {
            // Token identity preserves protected-unit boundaries; the width table identifies the font metrics.
            var key = (words, widths, GlyphWidth(text, width));
            if (!wraps.TryGetValue(key, out string? wrapped))
                wraps[key] = wrapped = WrapWords(text, words, width, widths, cancellationToken, boundaryPenalties) ? text.Text : null;
            if (wrapped is null) return false;
            text.Text = wrapped;
            return true;
        }
        var frameLines = new Dictionary<(Drawing.Rectangle Bounds, Drawing.Rectangle Source, Color Paper, bool Grey), bool>();
        var lightGrounds = new Dictionary<int, bool>();
        var outsideRules = new Dictionary<(Drawing.Rectangle Area, Drawing.Rectangle Own), bool>();
        var candidateBackgrounds = new Dictionary<(int Index, Drawing.Rectangle Bounds), Brush?>();
        var lineCoverFits = new Dictionary<(int Index, Drawing.Rectangle Bounds, double Size, string Text, double Height), bool>();
        var paperAreas = new Dictionary<Drawing.Rectangle, (bool OnPaper, int Paper, Drawing.Rectangle Interior)>();
        // Regions whose wider box has a line with less than a word space of paper beside it.
        var crowded = new HashSet<int>();
        bool PaperArea(Drawing.Rectangle local, out int paper, out Drawing.Rectangle interior)
        {
            if (!paperAreas.TryGetValue(local, out var known))
            {
                bool onPaper = ReadablePlacement.OnPaper(geometryPixels!, captureBounds.Width, captureBounds.Height, local, out paper, out interior);
                paperAreas[local] = known = (onPaper, paper, interior);
            }
            (bool result, paper, interior) = known;
            return result;
        }
        var frames = new Dictionary<(int Index, Drawing.Rectangle Area, int Reach), (int Thickness, Color Color, Drawing.Rectangle Outer)?>();
        var boxMeasurements = new Dictionary<(int Index, string Text, int Size, bool Rotate), Size>();
        var autoHeights = new Dictionary<(int Index, double Size, string Text), double>();
        var breakCosts = new Dictionary<(string Value, string Wrapped), double>();
        var thaiWords = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] Words(string value, IReadOnlyList<string>? protectedUnits = null) => protectedUnits is not null
            ? ThaiWords(value, protectedUnits) : thaiWords.TryGetValue(value, out var words) ? words : thaiWords[value] = ThaiWords(value);
        double BreakCost(string value, string wrapped) => breakCosts.TryGetValue((value, wrapped), out double cost)
            ? cost : breakCosts[(value, wrapped)] = LineBreakPenalty(value, wrapped, Words(value), boundaryPenalties);
        bool[]? offPage = null;
        var pageAreas = new Dictionary<int, Drawing.Rectangle>();
        var anchors = new Dictionary<(int Index, Drawing.Rectangle Area), Drawing.Point>();
        Drawing.Point Anchor(int index, Drawing.Rectangle area)
        {
            var key = (index, area);
            if (anchors.TryGetValue(key, out var known)) return known;
            var source = sources[index];
            var center = new Drawing.Point(source.Left + source.Width / 2, source.Top + source.Height / 2);
            var anchor = area != source && sourceCovers[index] is { ClosedContainer: true, Plan: { Classification: SourceCoverClass.Plain } plan }
                ? ContourAnchor(new[] { plan }, area, captureBounds, center, workBudget.SampleBackgroundRow, cancellationToken,
                    maximumShift: Math.Max(source.Width, source.Height) / 4) : center;
            PlacementTrace?.Invoke($"region={index} anchor source={center} contour={sourceCovers[index]?.Plan?.Classification} area={area} target={anchor}");
            return anchors[key] = anchor;
        }
        PlannedCaption[]? CenterPassage(int[] indices, PlannedCaption[]? captions, IReadOnlyList<Drawing.Rectangle> reserved)
        {
            if (captions is null || indices.Length < 2 || regions[indices[0]].SourceEvidenceBounds is null
                || indices.Select(index => regions[index].SourceEvidenceBounds).Distinct().Count() != 1
                || indices.Any(index => sourceCovers[index] is not { ClosedContainer: true, Plan.Classification: SourceCoverClass.Plain })) return captions;
            var covers = indices.Select(index => sourceCovers[index]!.Value.Plan!).ToArray();
            var area = indices.Select(index => sourceCovers[index]!.Value.Bounds).Aggregate(Drawing.Rectangle.Union);
            var union = captions.Select(caption => caption.Bounds).Aggregate(Drawing.Rectangle.Union);
            var center = new Drawing.Point(union.Left + union.Width / 2, union.Top + union.Height / 2);
            var target = ContourAnchor(covers, area, captureBounds, center, workBudget.SampleBackgroundRow, cancellationToken);
            PlacementTrace?.Invoke($"passage={string.Join(',', indices)} union={union} anchor={center} target={target}");
            var obstacles = sources.Where((_, index) => !indices.Contains(index)).ToArray();
            foreach (int index in indices) obstacles = obstacles.SelectMany(other => SubtitleLayout.Excluding(other, masks[index])).ToArray();
            obstacles = obstacles.Concat(sources.Where((_, index) => !indices.Contains(index) && CanHaveBadge(index)).Select(BadgeBounds))
                .Concat(reserved).ToArray();
            // Translate the accepted block group together; every painted line must retain contour clearance.
            for (int step = 16; step > 0; step--)
            {
                int dx = (target.X - center.X) * step / 16, dy = (target.Y - center.Y) * step / 16;
                var moved = captions.Select(caption => { var bounds = caption.Bounds; bounds.Offset(dx, dy); return caption with { Bounds = bounds }; }).ToArray();
                if (moved.Where((caption, at) => !captureBounds.Contains(caption.Bounds)
                    || !BodyStaysOnPage(indices[at], caption.Bounds) || obstacles.Any(caption.Bounds.IntersectsWith)).Any()) continue;
                if (moved.Where((caption, at) => caption.Caption.Child is not TextBlock text
                    || !LinesFitCover(text, caption.Bounds, captureBounds, covers[at], covers.Where((_, other) => other != at).ToArray(),
                        scaleX, scaleY, caption.Caption.Padding.Top, workBudget, cancellationToken,
                        measuredHeight: double.IsNaN(text.LineHeight) ? null : text.LineHeight * text.Text.Split('\n').Length,
                        clearance: 3)).Any()) continue;
                PlacementTrace?.Invoke($"passage={string.Join(',', indices)} centered shift={dx},{dy}");
                return moved;
            }
            return captions;
        }
        if (captionStyle.Role == CaptionRole.Auto && style == SubtitleStyle.Overwrite
            && geometryPixels is not null && frame is not null)
        {
            var body = regions.Select((region, index) => (Region: region, Index: index))
                .Where(item => !deferredAuto.Contains(item.Index) && regionStyles[item.Index].DisplayFit is null
                    && (sourceDisplayStyles[item.Index] is null || canonicalByRegion.ContainsKey(item.Index)) && sources[item.Index].Width > 0
                    && sources[item.Index].Height > 0).ToArray();
            double baseline = measuredBody > 0 ? measuredBody : SubtitleLayout.BodySize(letterHeights.Values);
            if (measuredBody > 0) nextBodyCalibration = measuredBody;
            var clustered = SubtitleLayout.ClusterSizes(letterHeights);
            var reserved = new List<Drawing.Rectangle>();
            foreach (var group in body.GroupBy(item => item.Region.PassageId ?? $"independent:{item.Index}", StringComparer.Ordinal)
                         .OrderBy(group => group.Min(item => item.Region.Bounds.Top))
                         .ThenByDescending(group => group.Max(item => item.Region.Bounds.Right)))
            {
                autoFits.Clear(); // Other groups change the planned obstacles and body-size calibration.
                var indices = group.OrderBy(item => item.Region.PassageOrder).ThenBy(item => item.Region.Bounds.Top)
                    .ThenByDescending(item => item.Region.Bounds.Left).Select(item => item.Index).ToArray();
                if (allowMissingTranslations && indices.Any(index => string.IsNullOrWhiteSpace(translations[index]) && !canonicalByRegion.ContainsKey(index)))
                {
                    foreach (int index in indices) deferredAuto.Add(index);
                    continue;
                }
                double groupSize = indices.All(clustered.ContainsKey)
                    ? SubtitleLayout.BodySize(indices.Select(index => clustered[index])) : baseline;
                var retainedSizes = indices.Where(index => carried.Targets.ContainsKey((regions[index].Bounds, regions[index].ContentRevision)))
                    .Select(index => carried.Targets[(regions[index].Bounds, regions[index].ContentRevision)]).ToArray();
                if (retainedSizes.Length > 0) groupSize = retainedSizes.Order().ElementAt(retainedSizes.Length / 2);
                if (retainedSizes.Length > 0 || indices.All(clustered.ContainsKey)) foreach (int index in indices) plannedSizes[index] = groupSize;
                if (retainedSizes.Length == 0 && indices.Length == 1 && displaySizes.TryGetValue(indices[0], out double displaySize))
                    plannedSizes[indices[0]] = groupSize = Math.Max(groupSize, displaySize);
                foreach (int index in indices) anchorFloors[index] = Math.Max(12, Math.Max(Math.Ceiling(groupSize * .8), groupSize - 2));
                // What is carried over is the size the group aims for, not what it got, and only where lettering was measured:
                // then the next draw of the same page takes the same way.
                void Carry()
                {
                    if (!plannedSizes.ContainsKey(indices[0])) return;
                    foreach (int index in indices) nextSizeTargets[(regions[index].Bounds, regions[index].ContentRevision)] = groupSize;
                }
                var trial = new List<Drawing.Rectangle>();
                // Three sizes or more are too much to pay for one line break, unless the text then grows back into its room.
                bool Worth(PlannedCaption[] largest, PlannedCaption[] smaller)
                    => largest.Sum(caption => caption.Text.Count(character => character == '\n')) > 1
                        || smaller.Select((caption, block) => Roomy(indices[block], caption)).All(roomy => roomy);
                PlannedCaption[]? GrowRoomy(PlannedCaption[]? plan, Func<int, double, PlannedCaption?> fit)
                {
                    return plan is not null && plan[0].FontSize < baseline
                        && plan.Select((caption, block) => Roomy(indices[block], caption)).All(roomy => roomy)
                        ? SubtitleLayout.Grow(indices, plan[0].FontSize, baseline, fit, cancellationToken) ?? plan : plan;
                }
                if (canonicalByRegion.TryGetValue(indices[0], out var canonical))
                {
                    if (!indices.SequenceEqual(canonical.RegionIndices)
                        || canonical.RegionIndices.Any(index => !translationReady[index]))
                    {
                        deferredAuto.UnionWith(canonical.RegionIndices);
                        visuals.RemoveAll(visual => visual.Border.Tag is int index && canonical.RegionIndices.Contains(index));
                        continue;
                    }
                    var key = (canonical.Translation, captionStyle, scaleX, scaleY, canonical.AssociationId,
                        (canonical.LayoutEvidenceIdentity ?? "") + "\n" + string.Join("\n", canonical.ProtectedTargetUnits.IsDefault
                            ? Array.Empty<string>() : canonical.ProtectedTargetUnits));
                    canonicalDistributions.TryGetValue(key, out var previous);
                    CanonicalDistribution? accepted = null;
                    PlannedCaption[]? canonicalPlan = null;
                    int measured = 0;
                    if (indices.Length == canonical.Translation.Source.Blocks.Length)
                        canonicalPlan = ThaiPassageDistribution.Fit(canonical.Translation, indices, groupSize,
                            (index, value, size) => {
                                if (index == indices[0]) trial.Clear();
                                var candidate = FitAutoBlock(index, size, reserved.Concat(trial).ToArray(), value);
                                if (candidate is not null) trial.Add(candidate.Bounds);
                                return candidate;
                            }, cancellationToken, out accepted, out measured, previous, canonical.ProtectedTargetUnits.IsDefault ? null : canonical.ProtectedTargetUnits,
                            Preferred, Worth);
                    else if (previous is not null)
                    {
                        previous.Validate();
                        canonicalPlan = SubtitleLayout.PlanGroup(indices, groupSize, (index, size) => {
                            if (index == indices[0]) { trial.Clear(); measured++; }
                            int at = Array.IndexOf(indices, index), order = canonical.SourceOrders[at];
                            var candidate = FitAutoBlock(index, size, reserved.Concat(trial).ToArray(),
                                ThaiPassageDistribution.LayoutText(previous.Spans[order].Slice(canonical.Translation.Text)));
                            if (candidate is not null) trial.Add(candidate.Bounds);
                            return candidate;
                        }, cancellationToken, Preferred, Worth);
                        if (canonicalPlan is not null) accepted = previous;
                    }
                    if (measured < ThaiPassageDistribution.MaximumMeasuredDistributions)
                    {
                        canonicalPlan = GrowRoomy(canonicalPlan, (index, size) => {
                            if (index == indices[0])
                            {
                                trial.Clear();
                                if (measured == ThaiPassageDistribution.MaximumMeasuredDistributions) return null;
                                measured++;
                            }
                            int order = canonical.SourceOrders[Array.IndexOf(indices, index)];
                            var candidate = FitAutoBlock(index, size, reserved.Concat(trial).ToArray(),
                                ThaiPassageDistribution.LayoutText(accepted!.Spans[order].Slice(canonical.Translation.Text)));
                            if (candidate is not null) trial.Add(candidate.Bounds);
                            return candidate;
                        });
                    }
                    canonicalPlan = CenterPassage(indices, canonicalPlan, reserved);
                    for (int block = 0; block < indices.Length; block++)
                    {
                        int index = indices[block];
                        autoPlans[index] = canonicalPlan?[block];
                        if (accepted is not null) canonicalValues[index] = ThaiPassageDistribution.LayoutText(accepted.Spans[canonical.SourceOrders[block]].Slice(canonical.Translation.Text));
                    }
                    if (canonicalPlan is not null)
                    {
                        Carry();
                        reserved.AddRange(canonicalPlan.Select(caption => caption.Bounds));
                        if (canonicalDistributions.Count >= 32 && !canonicalDistributions.ContainsKey(key)) canonicalDistributions.Clear();
                        canonicalDistributions[key] = accepted!;
                    }
                    else
                    {
                        canonicalFallbacks[indices[0]] = indices;
                        canonicalValues[indices[0]] = ThaiPassageDistribution.LayoutText(canonical.Translation.Text);
                    }
                    canonicalOutcomes.Add(new(canonical.Translation.Source.SourceRevision, canonical.Translation.Text,
                        canonical.RegionIndices.ToArray(), canonical.SourceOrders.ToArray(),
                        accepted?.Spans.ToArray() ?? Array.Empty<CanonicalTextSpan>(), measured,
                        canonicalPlan is null ? "local-placement-failure" : "local",
                        canonicalPlan is null ? previous is null && indices.Length < canonical.Translation.Source.Blocks.Length
                            ? "no-accepted-distribution-for-verified-subset" : "no-safe-readable-distribution" : null,
                        canonical.AssociationId));
                    continue;
                }
                PlannedCaption? Fit(int index, double size)
                {
                    if (index == indices[0]) trial.Clear();
                    var candidate = FitAutoBlock(index, size, reserved.Concat(trial).ToArray());
                    if (candidate is not null) trial.Add(candidate.Bounds);
                    return candidate;
                }
                var plan = CenterPassage(indices, GrowRoomy(SubtitleLayout.PlanGroup(indices, groupSize, Fit, cancellationToken, Preferred, Worth), Fit), reserved);
                for (int block = 0; block < indices.Length; block++)
                    autoPlans[indices[block]] = plan?[block];
                if (plan is not null)
                {
                    reserved.AddRange(plan.Select(caption => caption.Bounds));
                    Carry();
                }
            }
        }

        bool Roomy(int index, PlannedCaption caption)
        {
            if (sourceCovers[index] is not { ClosedContainer: true, Plan.Classification: SourceCoverClass.Plain } cover || !cover.Bounds.Contains(sources[index])) return false;
            var area = SubtitleLayout.ContainerArea(sources[index], cover.Bounds, sources);
            return area != sources[index] && area.Height > area.Width
                && 4L * caption.Bounds.Width * caption.Bounds.Height < (long)area.Width * area.Height;
        }

        bool CanHaveBadge(int index) => style == SubtitleStyle.Overwrite && frame is not null
            && translationReady[index] && !deferredAuto.Contains(index)
            && (canonicalByRegion.ContainsKey(index) || !string.IsNullOrWhiteSpace(translations[index])
                && (autoOverwrite || japaneseToThai || translations[index].Any(character => character is >= '\u0e00' and <= '\u0e7f')));
        Drawing.Rectangle[] OtherPlacementObstacles(int index) => sources.SelectMany((other, at) => at == index
            ? Array.Empty<Drawing.Rectangle>() : SubtitleLayout.PlacementObstacles(other, masks[index], CanHaveBadge(at))).ToArray();

        // Readable source keeps its translation on the page: an opaque paper-colored caption over the whole source
        // lettering, at the source's scale, before any side-text fallback. Other text and captions stay untouched.
        int stickerTier = -1;
        bool AppliedCover(int index) => visuals.Any(visual => visual.Border.Child is null && Equals(visual.Border.Tag, index));
        bool CompleteAppliedCover(int index) => CoverPolicy.PlacementGround(sourceCovers[index]?.LetteringComplete == true,
            sourceCovers[index]?.Resolved, AppliedCover(index), sourceCovers[index]?.PaintBounds.Contains(sources[index]) == true);
        bool ResolvedAppliedCover(int index) => AppliedCover(index) && sourceCovers[index] is { } cover
            && (cover.LetteringComplete || cover.Resolved is ResolvedCover.Inpainted { Complete: true }
                or ResolvedCover.FallbackSquare { Complete: true }
                || cover.Resolved is ResolvedCover.Erased && cover.Bounds.Contains(sources[index]));

        PlannedCaption? Sticker(int index, string value, string[]? breaks = null, Drawing.Rectangle? room = null)
        {
            var source = room ?? sources[index];
            // A fitted fallback square for a missing patch still anchors its caption; a rejected no-patch cover does not.
            var anchor = sourceCovers[index] is { Resolved: ResolvedCover.FallbackSquare } fallback && !UnqualifiedFallback(index)
                ? fallback.Bounds : source;
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxCaptionLength || source.Width <= 0 || source.Height <= 0) return null;
            var appearance = CaptionAppearance(regionStyles[index],
                sourceCovers[index] is { Plan.Classification: SourceCoverClass.Plain } paperCover ? paperCover.Background : null);
            bool thai = value.Any(character => character is >= '฀' and <= '๿');
            var words = breaks ?? (thai ? Words(value) : value.Split(' ').Select((word, at) => at == 0 ? word : " " + word).ToArray());
            // Captions planned for the other blocks (a passage's other lobes) are obstacles too, not only placed ones.
            // A caption in less than its own box stays off the whole of every other lettering box.
            var others = (room is null ? OtherPlacementObstacles(index) : sources.Where((_, at) => at != index)).Concat(placed)
                .Concat(autoPlans.Where(plan => plan.Key != index && plan.Value is not null).Select(plan => plan.Value!.Bounds)).ToArray();
            int maximumWidth = int.MaxValue;
            if (sourceCovers[index]?.Resolved is ResolvedCover.FallbackSquare fitted && (fitted.Complete || !UnqualifiedFallback(index)))
            {
                int centerX = anchor.Left + anchor.Width / 2, centerY = anchor.Top + anchor.Height / 2;
                var minimum = new Drawing.Rectangle(centerX - source.Width / 2, centerY - source.Height / 2, source.Width, source.Height);
                if (!captureBounds.Contains(minimum) || others.Any(other => other.IntersectsWith(minimum))) return null;
                // Every fit contains this minimum-height strip; neighbours bound its width before expensive wrapping.
                maximumWidth = Math.Min(2 * (centerX - captureBounds.Left) + 1, 2 * (captureBounds.Right - centerX));
                foreach (var other in others.Where(other => other.Top < minimum.Bottom && other.Bottom > minimum.Top))
                    maximumWidth = Math.Min(maximumWidth, other.Right <= minimum.Left
                        ? 2 * (centerX - other.Right) + 1 : 2 * (other.Left - centerX));
            }
            // Unmeasured print still sizes its own fallback from its glyphs; the box alone overstates column text.
            double? glyphs = plannedSizes.ContainsKey(index) || letterHeights.ContainsKey(index) || geometryPixels is null
                || !PrintLike(source, Colors.White) ? null : SourceCover.EstimateLetterHeight(geometryPixels, captureBounds.Width,
                    captureBounds.Height, regions[index].Bounds, cancellationToken) * scaleY;
            double sourceScale = plannedSizes.TryGetValue(index, out var planned) ? planned
                : letterHeights.TryGetValue(index, out var measured) ? measured
                : glyphs ?? Math.Min(source.Width, source.Height) * scaleY * 0.8;
            double pageBody = measuredBody > 0 || plannedSizes.Count == 0 ? measuredBody
                : plannedSizes.Values.Order().ElementAt(plannedSizes.Count / 2);
            var evidence = regions[index].SourceEvidenceBounds ?? regions[index].Bounds;
            evidence.Offset(captureBounds.X, captureBounds.Y);
            evidence = Drawing.Rectangle.Intersect(evidence, captureBounds);
            bool largeLabel = sourceCovers[index] is not { Plan.Classification: SourceCoverClass.Plain }
                && pageBody > 0 && sourceScale >= pageBody * 1.2 && evidence.Contains(source) && evidence != source;
            var paperColor = sourceCovers[index]?.Background is { A: > 0 } background ? background : Colors.White;
            var paper = new SolidColorBrush(paperColor);
            paper.Freeze();
            // Confirmed erased lobes keep their outline; open labels and art-backed stickers use clearance instead.
            var localSource = source; localSource.Offset(-captureBounds.X, -captureBounds.Y);
            int paperShade = 0;
            var paperInterior = Drawing.Rectangle.Empty;
            bool onPaper = regions[index].ContainerCompleteness == SourceCompleteness.Complete
                && sourceCovers[index]?.Resolved is ResolvedCover.Erased
                && geometryPixels is not null && PaperArea(localSource, out paperShade, out paperInterior);
            // Each width option fixes the wrap width, so the box only grows with the font: every acceptance rule below is
            // monotone in size and a binary search per width finds the largest fitting size. Measurements are shared by tiers.
            var measurements = new Dictionary<(int Size, double Width, bool Grow), (TextBlock Text, Drawing.Rectangle Bounds)?>();
            // BaseBare's outline reaches size / 8 beyond the glyph; reserve its full paint plus antialiasing.
            double PaintPadding(int size) => Math.Max(4, Math.Ceiling(size / 8d + 1));
            (TextBlock Text, Drawing.Rectangle Bounds)? Measure(int size, double factor, bool grow)
            {
                double widthDip = Math.Min((grow ? evidence.Width : maximumWidth) * scaleX,
                    Math.Max(source.Width * scaleX, Math.Max(source.Width, source.Height) * scaleX * factor / 3));
                if (factor >= 0 && measurements.TryGetValue((size, widthDip, grow), out var cached)) return cached;
                cancellationToken.ThrowIfCancellationRequested();
                workBudget.CheckPlacement();
                var text = new OutlinedTextBlock { Text = value, FontFamily = appearance.Font, FontWeight = appearance.Weight,
                    FontSize = size, Language = XmlLanguage.GetLanguage(thai ? "th-TH" : "en-US"),
                    Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                    TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center }.WithPaint(regionStyles[index]);
                (TextBlock, Drawing.Rectangle)? result = null;
                double paintPadding = PaintPadding(size);
                var localRoom = sourceCovers[index] is { ClosedContainer: true } container
                    ? container.Bounds : PermittedCaptionArea(source, captureBounds);
                if (factor < 0)
                {
                    // A legal Thai word may be wider than every source-column width tried above.
                    widthDip = Math.Ceiling(words.Max(word => new FormattedText(word,
                        text.Language.GetEquivalentCulture(), text.FlowDirection,
                        new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                        size, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace)
                        + RichHorizontalPadding(text)) + 2 * paintPadding;
                    PlacementTrace?.Invoke($"region={index} sticker minimum-word size={size} width={widthDip / scaleX} room={localRoom} words={string.Join('|', words)}");
                    if (widthDip > Math.Min(maximumWidth, localRoom.Width) * scaleX) return null;
                }
                if (measurements.TryGetValue((size, widthDip, grow), out var known)) return known;
                if (Wrap(text, words, Math.Max(1, widthDip - 2 * paintPadding),
                    Widths(size, appearance.Font, appearance.Weight, thai)))
                {
                    text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    int w = Math.Max(source.Width, (int)Math.Ceiling((text.DesiredSize.Width + 2 * paintPadding) / scaleX));
                    int h = Math.Max(source.Height, (int)Math.Ceiling((text.DesiredSize.Height + 2 * paintPadding) / scaleY));
                    var bounds = new Drawing.Rectangle(anchor.Left + anchor.Width / 2 - w / 2, anchor.Top + anchor.Height / 2 - h / 2, w, h);
                    if (grow)
                    {
                        if ((long)w * h > 8L * source.Width * source.Height) return measurements[(size, widthDip, grow)] = null;
                        bounds = SubtitleLayout.Place(source, new Drawing.Size(w, h), evidence, others, false, 6,
                            candidate => candidate.Contains(source) && !CrossesFrameLine(candidate, source, paperColor, grey: false)) ?? Drawing.Rectangle.Empty;
                    }
                    // A neighboring title can block the centered sticker while leaving a local fit at the same size.
                    if (!grow && others.Any(other => other.IntersectsWith(bounds)))
                        bounds = SubtitleLayout.Place(source, new Drawing.Size(w, h), evidence, others, false, 6,
                            candidate => candidate.Contains(source) && StaysInPanel(index, candidate)
                                && BodyStaysOnPage(index, candidate)
                                && !CrossesFrameLine(candidate, source, paperColor, grey: false)) ?? Drawing.Rectangle.Empty;
                    var local = bounds; local.Offset(-captureBounds.X, -captureBounds.Y);
                    if (!bounds.IsEmpty && captureBounds.Contains(bounds) && StaysInPanel(index, bounds)
                        && (factor >= 0 || localRoom.Contains(bounds))
                        && (!onPaper || paperInterior.Contains(local)
                            && ReadablePlacement.PaperEdge(geometryPixels!, captureBounds.Width, captureBounds.Height,
                                local, localSource, paperShade))
                        && (sourceCovers[index]?.Resolved is not ResolvedCover.FallbackSquare || geometryPixels is null
                            || !ReadablePlacement.CoversOffPage(offPage ??= ReadablePlacement.OffPageColumns(
                                geometryPixels, captureBounds.Width, captureBounds.Height), local))
                        && !others.Any(other => other.IntersectsWith(bounds))) result = (text, bounds);
                    if (result is null) PlacementTrace?.Invoke($"region={index} sticker size={size} bounds={bounds} rejected=obstacle-or-panel paper={onPaper} interior={paperInterior}");
                }
                return measurements[(size, widthDip, grow)] = result;
            }
            bool printLike = PrintLike(source, paperColor);
            bool Accept(int tier, Drawing.Rectangle bounds, TextBlock text)
            {
                // Transparent stickers paint only their centred text and outline, not the source-sized allocation.
                var paint = bounds;
                if (ResolvedAppliedCover(index))
                {
                    int w = Math.Min(bounds.Width, (int)Math.Ceiling((text.DesiredSize.Width + 2 * PaintPadding((int)text.FontSize)) / scaleX));
                    int h = Math.Min(bounds.Height, (int)Math.Ceiling((text.DesiredSize.Height + 2 * PaintPadding((int)text.FontSize)) / scaleY));
                    paint = new Drawing.Rectangle(bounds.Left + (bounds.Width - w) / 2, bounds.Top + (bounds.Height - h) / 2, w, h);
                }
                bool accepted = tier switch {
                0 => printLike && (source.Contains(bounds) || MostlyPaper(bounds, source, paperColor))
                    && !CrossesFrameLine(paint, source, paperColor),
                // Over art, first keep the Thai near its lettering, then let it grow; a drawn rule never runs through text.
                1 => Drawing.Rectangle.Inflate(source, source.Width / 8, source.Height / 8).Contains(bounds)
                    && !CrossesFrameLine(paint, source, paperColor),
                2 => !CrossesFrameLine(bounds, source, paperColor, grey: false)
                    && (!CrossesFrameLine(paint, source, paperColor) || SameTextArea(index, bounds)),
                // Last resort: anywhere on the page; the caller weighs a rule through it against other treatments.
                // The last tier never refuses: readable text is translated in place rather than left as Japanese.
                _ => true };
                if (!accepted) PlacementTrace?.Invoke($"region={index} sticker tier={tier} bounds={bounds} rejected=tier-clearance");
                return accepted;
            }
            int largest = (int)Math.Clamp(Math.Round(sourceScale), 12, 40);
            // What a caption of one row at full size does not pay for the blank paper beside its lettering. A smaller one gains nothing
            // by it, and one of several rows would become a tall column.
            double Blank(int size, string text, Drawing.Rectangle bounds)
                => size >= largest && !text.Contains('\n') && MostlyPaper(bounds, OwnGround(index), Colors.White) ? 3 * Spill(index, bounds) : 0;
            // The page's size is a floor first; only when nothing fits at it does the sticker shrink to the old minimum
            // (Shape() then charges for the shrink), so a caption is never lost to the floor.
            int pageFloor = plannedSizes.TryGetValue(index, out var pageSize) ? (int)Math.Max(12, Math.Ceiling(pageSize * .8)) : 12;
            // Clean placements at the page size, then shrunk, before the last-resort tier at either size.
            var attempts = new[] { 0, 1, 2 }.Select(tier => (Floor: pageFloor, Tier: tier, Grow: false))
                .Concat(new[] { 0, 1, 2 }.Select(tier => (12, tier, false))).Append((pageFloor, 3, false)).Append((12, 3, false)).Distinct();
            // Large free labels try page-sized lettering within their evidence before accepting a tiny column.
            if (largeLabel) attempts = attempts.Prepend(((int)Math.Max(12, Math.Round(pageBody)), 2, true));
            PlannedCaption? winner = null;
            TextBlock? winningText = null;
            double winningCost = double.PositiveInfinity;
            int winningTier = -1;
            foreach (var (floor, tier, grow) in attempts)
            {
                largest = Math.Max(largest, floor);
                // A retry in place of a note passes its own breaks; it never takes the anywhere tier, across a panel border.
                if (tier == 0 && !printLike || tier == 3 && breaks is not null) continue;
                (int Size, TextBlock Text, Drawing.Rectangle Bounds)? best = null;
                // Last, the source's own width: a tall column wedged between balloons may only fit inside its footprint.
                foreach (double factor in new[] { 1.0, 1.5, 2.0, 2.5, 3.0, 0.0, -1.0 })
                {
                    if (factor < 0 && (best is not null || winner is not null || !thai)) continue;
                    int low = Math.Max(floor, (best?.Size ?? 11) + 1), high = largest;
                    while (low <= high)
                    {
                        int size = (low + high + 1) / 2;
                        if (Measure(size, factor, grow) is { } candidate && Accept(tier, candidate.Bounds, candidate.Text))
                        {
                            best = (size, candidate.Text, candidate.Bounds);
                            low = size + 1;
                        }
                        else high = size - 1;
                    }
                }
                // The last tier takes any place, so the largest size may leave the caption's own ground: there the sizes are weighed.
                if (tier == 3 && best is { } largestFit && Spill(index, largestFit.Bounds) > 0 && Blank(largestFit.Size, largestFit.Text.Text, largestFit.Bounds) == 0)
                {
                    double least = double.PositiveInfinity;
                    foreach (double factor in new[] { 1.0, 1.5, 2.0, 2.5, 3.0, 0.0 })
                        for (int size = largest; size >= floor; size--)
                            if (Measure(size, factor, grow) is { } option
                                && 4 * Math.Max(0, sourceScale - size) / sourceScale + Leaving(index, option.Bounds)
                                    + Narrow(option.Text.Text) + BreakCost(value, option.Text.Text) is var weighed && weighed < least)
                            { least = weighed; best = (size, option.Text, option.Bounds); }
                }
                if (best is not { } chosen) continue;
                var (chosenSize, text, chosenBounds) = chosen;
                PlacementTrace?.Invoke($"region={index} sticker selected tier={tier} floor={floor} grow={grow} size={chosenSize} bounds={chosenBounds} lines={text.Text.Replace('\n', '|')}");
                var caption = new PlannedCaption(new Border { Tag = index,
                    Background = !ResolvedAppliedCover(index) ? Brushes.White
                        : tier == 0 && sourceCovers[index] is { Plan.Classification: SourceCoverClass.Plain }
                            ? paper : Brushes.Transparent,
                    Padding = new Thickness(PaintPadding(chosenSize)) }, chosenBounds, chosenSize, text.Text);
                double cost = 4 * Math.Max(0, sourceScale - chosenSize) / sourceScale + StickerCost(index, caption, tier) - Blank(chosenSize, text.Text, chosenBounds)
                    // An opaque expansion also paints over unowned source pixels, even when its glyphs clear a rule.
                    + (!ResolvedAppliedCover(index) && !source.Contains(chosenBounds) ? 3 : 0);
                PlacementTrace?.Invoke($"region={index} sticker candidate tier={tier} size={chosenSize} cost={cost}");
                if (cost < winningCost)
                {
                    winner = caption;
                    winningText = text;
                    winningCost = cost;
                    winningTier = tier;
                }
            }
            stickerTier = winningTier;
            if (winner is not null) winner.Caption.Child = winningText;
            return winner;
        }

        // A genuine narration frame is redrawn; free lettering uses the same fit with a transparent background.
        // Forced shapes for a short label from a vertical column (a family tree, a diagram) when no horizontal line fits:
        // stack sets one syllable per line within the column's height; rotate sets one line turned 90° clockwise, read
        // top to bottom, only inside a tall rectangular frame. Never for balloons, including ones whose flood failed.
        (PlannedCaption Caption, (Border Border, Drawing.Rectangle Bounds)? Patch, double Cost)? Box(int index, string value,
            bool rotate = false, bool stack = false, bool fitted = true, double? fittedSize = null,
            double? interiorSize = null, Drawing.Rectangle[]? reserved = null, bool touch = false, bool last = false)
        {
            using var timing = MeasuredWork?.Time("wider");
            var source = sources[index];
            if (geometryPixels is null || string.IsNullOrWhiteSpace(value) || value.Length > MaxCaptionLength
                || source.Width <= 0 || source.Height <= 0) return null;
            var local = source;
            local.Offset(-captureBounds.X, -captureBounds.Y);
            int width = captureBounds.Width, height = captureBounds.Height;
            offPage ??= ReadablePlacement.OffPageColumns(geometryPixels, width, height);
            // A source in a closed container: a rectangular frame is redrawn; a balloon (a container not much larger than its
            // lettering) keeps its own path; a wide open area around the lettering (a white shirt, sky) is free space.
            var seed = local;
            var otherSources = OtherPlacementObstacles(index).Select(other => {
                other.Offset(-captureBounds.X, -captureBounds.Y); return other; }).ToArray();
            var letteringFootprint = masks[index];
            letteringFootprint.Offset(-captureBounds.X, -captureBounds.Y);
            (int Thickness, Color Color, Drawing.Rectangle Outer)? Frame(Drawing.Rectangle area, int reach = 8)
            {
                var key = (index, area, reach);
                if (!frames.TryGetValue(key, out var frame))
                    frames[key] = frame = ReadablePlacement.RectangleFrame(geometryPixels, width, height, area, reach) is { } candidate
                        && ReadablePlacement.IsGenuineFrame(geometryPixels, width, height, candidate, local, otherSources, letteringFootprint)
                        ? candidate : null;
                return frame;
            }
            (int Thickness, Color Color, Drawing.Rectangle Outer)? rule = null;
            // A balloon keeps its own fit, unless its paper reaches well beyond the cover the flood found: an open, sketchy
            // outline stops the flood near the lettering, and that fit wraps the Thai a few letters a line. A balloon with no
            // fit at all (its passage's group plan failed) sets plain Thai within the interior its flood measured.
            Drawing.Rectangle? balloonInterior = null;
            if (sourceCovers[index] is { ClosedContainer: true, Plan: { Classification: SourceCoverClass.Plain } } cover && cover.Bounds.Contains(source)
                && (rule = Frame(
                    new Drawing.Rectangle(cover.Bounds.X - captureBounds.X, cover.Bounds.Y - captureBounds.Y, cover.Bounds.Width, cover.Bounds.Height))) is null
                && Balloon(cover.Bounds, source)
                && !(PaperArea(local, out _, out var reach)
                     && (long)reach.Width * reach.Height >= 2L * cover.Bounds.Width * cover.Bounds.Height))
            {
                if (fitted) return null;
                balloonInterior = new Drawing.Rectangle(cover.Bounds.X - captureBounds.X, cover.Bounds.Y - captureBounds.Y,
                    cover.Bounds.Width, cover.Bounds.Height);
            }
            if (rule is { } framed) seed = Drawing.Rectangle.Inflate(framed.Outer, 1, 1);
            // Free lettering may still sit in a drawn frame the cover flood did not qualify (a thin note box).
            else
            {
                // Only a tight frame counts; a panel border farther out is not this lettering's note box.
                rule = Frame(Drawing.Rectangle.Inflate(local, 3, 3),
                    Math.Max(24, Math.Max(local.Width, local.Height) / 2));
                if (rule is { } found && (long)found.Outer.Width * found.Outer.Height > 4L * local.Width * local.Height) rule = null;
                if (rule is { } note) seed = Drawing.Rectangle.Inflate(note.Outer, 1, 1);
                else seed.Inflate(4, 4);
            }
            // Lettering on paper inside drawn lines (a balloon, even one whose flood failed) never takes a box or glass plate:
            // its Thai is set plain over the erased lettering, growing only within the paper around it.
            int paper = 0;
            var interior = Drawing.Rectangle.Empty;
            bool heading = !rotate && !stack && ChapterHeading.IsMatch(regions[index].Text);
            bool onPaper = !heading && rule is null && PaperArea(local, out paper, out interior);
            if (!onPaper && !heading && balloonInterior is { } flooded && sourceCovers[index]?.Background is { A: 255 } balloonPaper)
            {
                onPaper = true;
                interior = flooded;
                paper = (int)Math.Round(0.299 * balloonPaper.R + 0.587 * balloonPaper.G + 0.114 * balloonPaper.B);
            }
            // A lobe's cover is its share of the joined balloon, however small its lettering: its Thai stays out of the next lobe.
            if (onPaper && sourceCovers[index] is { ClosedContainer: true, Plan.Classification: SourceCoverClass.Plain } qualified
                && qualified.Bounds.Contains(source) && (Balloon(qualified.Bounds, source) || regions[index].PassageCount > 1))
            {
                var qualifiedInterior = qualified.Bounds;
                qualifiedInterior.Offset(-captureBounds.X, -captureBounds.Y);
                interior.Intersect(qualifiedInterior);
            }
            if (interiorSize is not null && !onPaper) return null;
            PlacementTrace?.Invoke($"region={index} wider size={interiorSize} paper={onPaper} interior={interior} framed={rule is not null}");
            seed.Intersect(new Drawing.Rectangle(0, 0, width, height));
            if (rotate && (rule is null || seed.Height < 3 * seed.Width || value.Contains('\n') || Glyphs(value) > 12)) return null;
            var syllables = stack ? ThaiSyllables(value) : [];
            // Like a rotation, a syllable stack is for a label in a ruled frame; in a balloon it reads as scraps (ทำ/ตาม/ใจช).
            if (stack && (rule is null || syllables.Length is < 2 or > 10 || value.Contains('\n'))) return null;
            // The page size, or for display lettering outside the body sizes, the source's own glyph scale.
            // A box replacing a fit keeps the fit's size: a centred box is no excuse to set its block larger.
            double target = plannedSizes.TryGetValue(index, out var planned) ? planned : fittedSize
                ?? (letterHeights.TryGetValue(index, out var measured) ? measured : Math.Min(source.Width, source.Height) * scaleY * 0.8);
            // Unmeasured lettering never outgrows the page's body text by much: a box is a reading aid, not a headline.
            double body = plannedSizes.Count > 0 ? plannedSizes.Values.Order().ElementAt(plannedSizes.Count / 2) : 18;
            // A heading is set larger than the body, from its own glyph scale, but stays a readable heading, not a poster.
            if (heading) target = Math.Min(Math.Min(source.Width, source.Height) * scaleY * 0.8, body * 1.5);
            else if (!plannedSizes.ContainsKey(index)) target = Math.Min(target, body * 1.25);
            target = Math.Clamp(Math.Round(target), 12, 40);
            if (interiorSize is { } sharedSize) target = sharedSize;
            int floor = interiorSize is not null ? (int)target : (int)Math.Max(12, Math.Ceiling(target * .8));
            var appearance = CaptionAppearance(regionStyles[index], onPaper || rule is not null ? Colors.White : null);
            bool automaticStyle = !regionStyles[index].ForegroundExplicit && !regionStyles[index].EffectExplicit;
            bool thai = value.Any(character => character is >= '฀' and <= '๿');
            var words = thai ? Words(value) : value.Split(' ').Select((word, at) => at == 0 ? word : " " + word).ToArray();
            // Captions already placed, and those planned for other blocks of the page but not placed yet.
            var otherPlaced = placed.Concat(autoPlans.Where(plan => plan.Key != index && plan.Value is not null)
                    .Select(plan => plan.Value!.Bounds))
                .Concat(reserved ?? Array.Empty<Drawing.Rectangle>())
                .Select(other => { other.Offset(-captureBounds.X, -captureBounds.Y); return other; }).ToArray();
            // A shorter box may leave the rest of an old frame behind only where paper surrounds it to paint over.
            var seedScreen = seed; seedScreen.Offset(captureBounds.Location);
            // A line nearer to free lettering than the margin of a box counts right up to the lettering. Places flush with it can be clear.
            var margin = Drawing.Rectangle.Inflate(source, Math.Max(4, (48 - source.Width) / 2), Math.Max(4, (48 - source.Height) / 2));
            bool besideLine = rule is null && !onPaper && CrossesNearLine(index, margin);
            bool paintable = rule is not null && MostlyPaper(Drawing.Rectangle.Inflate(seedScreen, 6, 6), seedScreen, Colors.White);
            bool erased = sourceCovers[index] is { } placementCover && placementCover.Bounds.Contains(source)
                && visuals.Any(visual => visual.Border.Child is null && Equals(visual.Border.Tag, index));
            // A complete applied reconstruction supplies placement ground independently of screen dimming.
            if (onPaper && !CompleteAppliedCover(index)) return null;
            if (onPaper) erased = true;
            int rulePixels = rule?.Thickness ?? Math.Max(1, (int)Math.Round(1.5 / scaleX));
            // The Thai centres where the source lettering centred, as the reader asked: a column read from its top left the
            // translation high in its balloon.
            (Drawing.Rectangle Box, int Size, OutlinedTextBlock Text, double Cost)? best = null, touching = null, beside = null;
            bool bestCrowded = false;
            // An off-centre box may give way to a centred one up to two sizes smaller; the cost weighs size against centring.
            int? fitSize = null;
            for (int size = (int)target; size >= floor && (best is null || ReadablePlacement.OffCentre(best.Value.Box, seed) > .1 && size >= fitSize - 2); size--)
            {
                foreach (double measure in rotate || stack ? new[] { double.PositiveInfinity }
                             : new[] { 5.0, 7.0, 9.0, 12.0, 16.0 }.Select(glyphs => size * glyphs * 0.62)
                             .Append(seed.Width * scaleX - (rulePixels + 6) * 2 * scaleX)
                             .Append(onPaper ? (local.Width + 12 - 4) * scaleX : 0)
                             .Append(onPaper ? (2 * Math.Min(local.Left + local.Width / 2 - interior.Left,
                                 interior.Right - local.Left - local.Width / 2) - 4) * scaleX : 0)
                             .Where(measure => measure > size * 2).Distinct())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // No later wrap at this size can beat a centered, unpenalized candidate at the cost floor.
                    if (best is { } minimum && .4 + 4 * (target - size) / target + (rotate ? 1 : 0) >= minimum.Cost) break;
                    workBudget.CheckPlacement();
                    var text = new OutlinedTextBlock { Text = value, FontFamily = appearance.Font, FontWeight = appearance.Weight,
                        FontSize = size, Language = XmlLanguage.GetLanguage(thai ? "th-TH" : "en-US"),
                        TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center }.WithPaint(regionStyles[index]);
                    if (rotate) text.LayoutTransform = new RotateTransform(90);
                    else if (stack) text.Text = string.Join("\n", syllables);
                    else if (!Wrap(text, words, measure, Widths(size, appearance.Font, appearance.Weight, thai))) continue;
                    var measurementKey = (index, text.Text, size, rotate);
                    if (!boxMeasurements.TryGetValue(measurementKey, out var desired))
                    {
                        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        boxMeasurements[measurementKey] = desired = text.DesiredSize;
                    }
                    // A stacked or turned name fills its own narrow frame, as the source column did.
                    int pad = onPaper && automaticStyle && regionStyles[index].EffectRatio == 0 ? 2
                        : rulePixels + (int)Math.Ceiling((stack || rotate ? 2 : 6) / scaleX);
                    int boxWidth = Math.Max(seed.Width, (int)Math.Ceiling(desired.Width / scaleX) + pad * 2);
                    int boxHeight = (int)Math.Ceiling(desired.Height / scaleY) + pad * 2;
                    // Without paper to erase the old frame's remainder, the box keeps the whole frame's height; lettering
                    // that no cover patch erased stays inside the box.
                    if (rule is not null && !paintable) boxHeight = Math.Max(boxHeight, seed.Height);
                    var lettering = erased ? Drawing.Rectangle.Empty : local;
                    if (!erased) boxHeight = Math.Max(boxHeight, local.Height + pad * 2);
                    // A stack stands in for the column: it never grows much past the column's own height.
                    if (stack && boxHeight > Math.Max(seed.Height, local.Height + pad * 2) * 1.2) continue;
                    // A stacked or turned name keeps its own frame's width, leaving the neighbouring frames of a tree free.
                    if ((stack || rotate) && rule is not null && boxWidth > seed.Width) continue;
                    // Break quality belongs to the wrap, not to each position tried for that wrap.
                    double breakCost = stack ? 0 : Narrow(text.Text) + BreakCost(value, text.Text);
                    double[]? rowWidths = null;
                    foreach (int left in new[] { seed.Left, seed.Right - boxWidth, seed.Left + (seed.Width - boxWidth) / 2 }
                                 .Concat(onPaper ? new[] { seed.Left + (seed.Width - boxWidth) / 2 - 6,
                                     seed.Left + (seed.Width - boxWidth) / 2 + 6 } : besideLine ? new[] { local.Left, local.Right - boxWidth } : Array.Empty<int>())
                                 .Select(left => onPaper ? Math.Clamp(left, interior.Left, Math.Max(interior.Left, interior.Right - boxWidth)) : left).Distinct())
                        foreach (int top in Enumerable.Range(0, 7).Select(step => seed.Top + (seed.Height - boxHeight) * step / 6)
                                     .Concat(onPaper ? new[] { seed.Top + (seed.Height - boxHeight) / 2 - 12,
                                         seed.Top + (seed.Height - boxHeight) / 2 + 12 } : besideLine ? new[] { local.Top, local.Bottom - boxHeight }
                                         : Array.Empty<int>()).Distinct())
                        {
                            var box = new Drawing.Rectangle(left, top, boxWidth, boxHeight);
                            // A box never hides far more of the page than its own lettering or frame occupied.
                            if ((long)box.Width * box.Height > 8L * seed.Width * seed.Height) continue;
                            // Even over erased lettering, the Thai stays where the source was: the box covers its center.
                            if (!box.Contains(local.Left + local.Width / 2, local.Top + local.Height / 2)) continue;
                            // A nearby rule alone is insufficient: the measured source-scale caption must cross it.
                            if (interiorSize is null && onPaper && size >= target * .8
                                && CrossesGreyRule(geometryPixels, width, height, box, local,
                                    workBudget.SampleBackgroundRow, cancellationToken, greyRuleMemo ??= new byte[2 * width * height])) floor = 12;
                            if (!lettering.IsEmpty && !box.Contains(lettering) || box.Left < 0 || box.Top < 0 || box.Right > width || box.Bottom > height
                                || otherSources.Any(other => other.IntersectsWith(box)) || otherPlaced.Any(other => other.IntersectsWith(box))
                                || ReadablePlacement.CoversOffPage(offPage, box)) continue;
                            double shared = 4 * (target - size) / target + ReadablePlacement.OffCentre(box, seed)
                                + breakCost + (rotate ? 1 : 0);
                            // Every box costs at least .4 + shared: one that cannot win skips the pixel work.
                            if (best is { } leader && .4 + shared >= leader.Cost || onPaper && !interior.Contains(box)) continue;
                            var screen = box; screen.Offset(captureBounds.Location);
                            // Where every place lies on the line, the caption stays at its source at the price of a line instead of leaving its panel.
                            bool Beside()
                            {
                                if (beside is null || 3.4 + shared < beside.Value.Cost) beside = (box, size, text, 3.4 + shared);
                                return true;
                            }
                            bool sourceBridgedRules = heading && rule is null
                                && !CrossesFrameLine(screen, seedScreen, Colors.White)
                                && ReadablePlacement.SourceBridgesRule(geometryPixels, width, height, local, box,
                                    workBudget.SampleBackgroundRow, cancellationToken);
                            if (!StaysInPanel(index, screen, sourceBridgedRules: sourceBridgedRules)
                                || CrossesFrameLine(screen, seedScreen, Colors.White)
                                || !sourceBridgedRules && RuleThroughOutside(box, seed) || besideLine && CrossesNearLine(index, screen) && Beside())
                            {
                                PlacementTrace?.Invoke($"region={index} wider candidate size={size} bounds={box} rejected=panel-rule");
                                continue;
                            }
                            // A measured paper margin can lack a closed balloon; early non-paper rejection leaves interior == local.
                            bool papered = onPaper || rule is null && paper >= 200 && interior != local;
                            if (papered && (!ReadablePlacement.PaperLines(geometryPixels, width, height, box, pad,
                                    rowWidths ??= text.Text.Split('\n').Select(row => {
                                        var widths = Widths(size, appearance.Font, appearance.Weight, thai);
                                        if (!widths.TryGetValue(row, out double rowWidth))
                                            widths[row] = rowWidth = new FormattedText(row, text.Language.GetEquivalentCulture(),
                                                text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                                                size, Brushes.Black, VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;
                                        return (rowWidth + RichHorizontalPadding(text)) / scaleX;
                                    }).ToArray(),
                                    Drawing.Rectangle.Inflate(local, 3, 3), paper)))
                            {
                                PlacementTrace?.Invoke($"region={index} wider candidate size={size} bounds={box} rows={string.Join(',', rowWidths!)} rejected=artwork");
                                // Where no shape is clear of the outline, one that touches it at a few pixels is better than the last resort over it.
                                if (touch && onPaper && best is null && (touching is null || .4 + shared < touching.Value.Cost)
                                    && ReadablePlacement.PaperContact(geometryPixels, width, height, box, pad, rowWidths!,
                                        Drawing.Rectangle.Inflate(local, 3, 3), paper) <= .02)
                                    touching = (box, size, text, .4 + shared);
                                continue;
                            }
                            double area = (double)box.Width * box.Height - (double)seed.Width * seed.Height;
                            double covered = Math.Max(0, area) / Math.Max(1, (double)seed.Width * seed.Height);
                            // Plain text on paper hides nothing.
                            double cost = .4 + shared + (onPaper ? 0 : Math.Min(3, covered
                                * (0.05 + ReadablePlacement.Detail(geometryPixels, width, height, box, seed))));
                            if (best is { } current && cost >= current.Cost) continue;
                            best = (box, size, text, cost);
                            // A line keeps a word space (a quarter em) of paper between itself and an outline.
                            bestCrowded = papered && !ReadablePlacement.PaperLines(geometryPixels, width, height, box, pad, rowWidths!,
                                Drawing.Rectangle.Inflate(local, 3, 3), paper, side: Math.Max(pad, (int)Math.Ceiling(size / scaleX / 4)));
                            fitSize ??= size;
                        }
                }
            }
            if ((best ?? touching ?? (last ? beside : null)) is not { } won) return null;
            PlacementTrace?.Invoke($"region={index} wider selected size={won.Size} bounds={won.Box} lines={won.Text.Text.Replace('\n', '|')} cost={won.Cost} crowded={bestCrowded}");
            if (bestCrowded) crowded.Add(index); else crowded.Remove(index);
            var bounds = won.Box; bounds.Offset(captureBounds.Location);
            if (onPaper)
            {
                won.Text.Foreground = automaticStyle && !regionStyles[index].SourceForegroundQualified ? Brushes.Black : appearance.Foreground;
                won.Text.Effect = automaticStyle && regionStyles[index].EffectRatio == 0 ? null : appearance.Effect;
                won.Text.VerticalAlignment = VerticalAlignment.Center;
                won.Text.WithPaint(regionStyles[index]);
                return (new PlannedCaption(new Border { Tag = index, Uid = "caption-paper", Background = Brushes.Transparent,
                    Child = won.Text }, bounds, won.Size, won.Text.Text), null, won.Cost);
            }
            if (rule is null)
            {
                var bare = new Border { Tag = index, Background = Brushes.Transparent, Child = won.Text };
                won.Text.VerticalAlignment = VerticalAlignment.Center;
                BaseBare(bare, won.Text, regionStyles[index]);
                return (new PlannedCaption(bare, bounds, won.Size, won.Text.Text), null, won.Cost);
            }
            var ink = new SolidColorBrush(rule.Value.Color);
            ink.Freeze();
            won.Text.Foreground = appearance.Foreground;
            won.Text.Effect = appearance.Effect;
            won.Text.VerticalAlignment = VerticalAlignment.Center;
            won.Text.WithPaint(regionStyles[index]);
            var caption = new Border { Tag = index, Uid = rotate ? "caption-rotated" : stack ? "caption-stack" : "caption-box",
                Background = Brushes.White, BorderBrush = ink, BorderThickness = new Thickness(rulePixels * scaleX), Child = won.Text };
            // The redrawn frame is smaller than the old one: paper over the old frame and its rule first.
            (Border, Drawing.Rectangle)? patch = rule is not null && !won.Box.Contains(seed)
                ? (new Border { Tag = index, Background = Brushes.White }, Drawing.Rectangle.Inflate(seedScreen, 2, 2)) : null;
            return (new PlannedCaption(caption, bounds, won.Size, won.Text.Text), patch, won.Cost);
        }

        // A rule through the part of an area outside the source's own frame or lettering (which the caption replaces).
        bool RuleThroughOutside(Drawing.Rectangle area, Drawing.Rectangle own)
        {
            if (!outsideRules.TryGetValue((area, own), out bool ruled))
                outsideRules[(area, own)] = ruled = ScanOutsideRules(area, own);
            return ruled;
        }

        bool ScanOutsideRules(Drawing.Rectangle area, Drawing.Rectangle own)
        {
            using var timing = MeasuredWork?.Time("rules");
            if (geometryPixels is null) return false;
            int w = captureBounds.Width, h = captureBounds.Height;
            foreach (var part in new[] {
                         Drawing.Rectangle.FromLTRB(area.Left, area.Top, Math.Min(area.Right, own.Left), area.Bottom),
                         Drawing.Rectangle.FromLTRB(Math.Max(area.Left, own.Right), area.Top, area.Right, area.Bottom),
                         Drawing.Rectangle.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, own.Top)),
                         Drawing.Rectangle.FromLTRB(area.Left, Math.Max(area.Top, own.Bottom), area.Right, area.Bottom) })
                if (part.Width > 0 && part.Height > 0 && ReadablePlacement.RuleThrough(geometryPixels, w, h, part)) return true;
            return false;
        }

        bool DisplayConstrained(int index) => displaySizes.ContainsKey(index) || ChapterHeading.IsMatch(regions[index].Text)
            || regionEvidence[index]?.Role is LetteringRole.Heading or LetteringRole.Credit
            || regionStyles[index].DisplayFit?.BodyFallback == true;

        bool BodyStaysOnPage(int index, Drawing.Rectangle bounds)
        {
            var own = sources[index];
            if (DisplayConstrained(index) || style != SubtitleStyle.Overwrite || geometryPixels is null
                || bounds.Left >= own.Left && bounds.Right <= own.Right) return true;
            var local = bounds; local.Offset(-captureBounds.X, -captureBounds.Y);
            var source = own; source.Offset(-captureBounds.X, -captureBounds.Y);
            offPage ??= ReadablePlacement.OffPageColumns(geometryPixels, captureBounds.Width, captureBounds.Height);
            return !ReadablePlacement.GrowsOffPage(offPage, source, local);
        }

        bool StaysInPanel(int index, Drawing.Rectangle bounds, Drawing.Rectangle? ownedFootprint = null,
            bool sourceBridgedRules = false)
        {
            if (!DisplayConstrained(index)) return BodyStaysOnPage(index, bounds);
            if (!captureBounds.Contains(bounds)) return false;
            if (geometryPixels is null) return true;
            var local = bounds; local.Offset(-captureBounds.X, -captureBounds.Y);
            var own = ownedFootprint ?? sources[index];
            var source = own; source.Offset(-captureBounds.X, -captureBounds.Y);
            offPage ??= ReadablePlacement.OffPageColumns(geometryPixels, captureBounds.Width, captureBounds.Height);
            if (!pageAreas.TryGetValue(index, out var page))
                pageAreas[index] = page = ReadablePlacement.PageArea(geometryPixels, captureBounds.Width, captureBounds.Height, source);
            return page.Contains(local) && !CrossesFrameLine(bounds, own, Colors.White)
                && (sourceBridgedRules || !RuleThroughOutside(local, source))
                && !ReadablePlacement.CoversOffPage(offPage, local);
        }

        // Lines of a few visible glyphs read as a broken column.
        bool SameTextArea(int index, Drawing.Rectangle bounds)
        {
            if (sourceCovers[index] is { Plan.Classification: SourceCoverClass.Plain } cover)
                return cover.Bounds.Contains(bounds);
            var area = regions[index].SourceEvidenceBounds ?? regions[index].Bounds;
            area.Offset(captureBounds.Location);
            return area.Contains(bounds);
        }

        static double Narrow(string wrapped)
        {
            var lines = wrapped.Split('\n');
            if (lines.Length < 3) return 0;
            return Math.Clamp((10 - lines.Average(Glyphs)) / 4, 0, 1.5);
        }

        bool Preferred(PlannedCaption caption)
            => Narrow(caption.Text) == 0 && BreakCost(caption.Text.Replace("\r", "").Replace("\n", ""), caption.Text) < .5;

        // Treatment choice for one caption. A fit inside the source's own container is the ideal and is kept. Otherwise
        // the near-source fit (or, without one, the over-art sticker) competes with the box on cost: shrinking below the
        // page size, a cramped or source-unlike line shape, busy art behind bare text, and art a box would cover.
        // Source glyph pitch: the side of the square each recognized character occupies in its box.
        double Pitch(int index)
        {
            int glyphs = regions[index].Text.Count(character => !char.IsWhiteSpace(character));
            return glyphs == 0 ? 0 : Math.Sqrt((double)sources[index].Width * sources[index].Height / glyphs);
        }
        double PagePitch()
        {
            var pitches = Enumerable.Range(0, sources.Length).Select(Pitch).Where(pitch => pitch > 0).Order().ToArray();
            return pitches.Length == 0 ? double.MaxValue : pitches[pitches.Length / 2];
        }
        double? pagePitch = null;

        bool Ruled(int index, PlannedCaption caption)
        {
            if (geometryPixels is null) return false;
            var area = caption.Bounds; area.Offset(-captureBounds.X, -captureBounds.Y);
            var own = sources[index]; own.Offset(-captureBounds.X, -captureBounds.Y);
            offPage ??= ReadablePlacement.OffPageColumns(geometryPixels, captureBounds.Width, captureBounds.Height);
            // The empty margin of a caption may lie on a line beside the lettering, its rows may not.
            var rows = Drawing.Rectangle.Inflate(caption.Bounds, -(int)(caption.Caption.Padding.Left / scaleX), -(int)(caption.Caption.Padding.Top / scaleY));
            return RuleThroughOutside(area, own) || CrossesNearLine(index, rows) || ReadablePlacement.CoversOffPage(offPage, area);
        }

        Drawing.Rectangle OwnGround(int index)
        {
            var evidence = regions[index].SourceEvidenceBounds ?? regions[index].Bounds;
            evidence.Offset(captureBounds.Location);
            return Drawing.Rectangle.Union(sourceCovers[index] is { } cover ? cover.Bounds : evidence, sources[index]);
        }

        // The share of a caption outside its own ground: the cover of its lettering, or without one the lettering itself.
        double Spill(int index, Drawing.Rectangle bounds)
        {
            var inside = Drawing.Rectangle.Intersect(OwnGround(index), bounds);
            return 1 - (double)inside.Width * inside.Height / Math.Max(1L, (long)bounds.Width * bounds.Height);
        }

        // Leaving a closed plain balloon has a fixed price; everywhere the share outside counts, so that the least of several bad places wins.
        double Leaving(int index, Drawing.Rectangle bounds) => 3 * Spill(index, bounds) + (sourceCovers[index] is
            { ClosedContainer: true, Plan.Classification: SourceCoverClass.Plain } && !SameTextArea(index, bounds) ? 3 : 0);

        double StickerCost(int index, PlannedCaption caption, int tier)
        {
            double cost = (tier == 0 ? .2 : .6) + (Ruled(index, caption) ? 3 : 0) + Leaving(index, caption.Bounds);
            if (tier > 0 && geometryPixels is not null)
            {
                var under = caption.Bounds; under.Offset(-captureBounds.X, -captureBounds.Y);
                if (ReadablePlacement.Underlay(geometryPixels, captureBounds.Width, captureBounds.Height, under).Unevenness > 40) cost += 1;
            }
            return cost;
        }

        // V20 turns a rejected "no patch needed" cover into a fallback square. Unlike the square for a missing patch it
        // is clipped by neighbouring boxes and unproven as paper, so it neither centres the caption nor paints unchecked.
        bool UnqualifiedFallback(int index) => sourceCovers[index]?.Resolved is ResolvedCover.FallbackSquare
            && regions[index].Cover.Parts.All(part => part.Patch is PatchState.NotNeeded);

        bool CenteredOnCover(int index, Drawing.Rectangle bounds)
            => sourceCovers[index] is { } cover
                && Math.Abs(bounds.Left + bounds.Width / 2d - cover.Bounds.Left - cover.Bounds.Width / 2d) <= 1
                && Math.Abs(bounds.Top + bounds.Height / 2d - cover.Bounds.Top - cover.Bounds.Height / 2d) <= 1;

        // No place was found: a numbered note, or the Japanese, is next. First a compound word breaks into its parts.
        // Then, where a neighbour's lettering box runs into one side of this one, the neighbour keeps its box and the
        // caption gives up the shared strip.
        PlannedCaption? BeforeNote(int index, string value)
        {
            if (style != SubtitleStyle.Overwrite || canonicalByRegion.ContainsKey(index)
                || !value.Any(character => character is >= '\u0e00' and <= '\u0e7f')) return null;
            var breaks = ThaiWords(value, allowCompoundBreaks: true);
            if (Sticker(index, value, breaks) is { } broken) return broken;
            var own = sources[index];
            for (int at = 0; at < sources.Length; at++)
            {
                var shared = Drawing.Rectangle.Intersect(own, sources[at]);
                if (at == index || shared.IsEmpty || shared.Width * 4 > own.Width) continue;
                if (shared.Left == own.Left) own = Drawing.Rectangle.FromLTRB(shared.Right, own.Top, own.Right, own.Bottom);
                else if (shared.Right == own.Right) own = Drawing.Rectangle.FromLTRB(own.Left, own.Top, shared.Left, own.Bottom);
            }
            return own == sources[index] ? null : Sticker(index, value, breaks, own);
        }

        PlannedCaption? Choose(int index, string value, PlannedCaption? fitted)
        {
            var source = sources[index];
            double target = plannedSizes.TryGetValue(index, out var planned) ? planned : fitted?.FontSize ?? 16;
            // Free lettering set clearly larger than the page's own text (glyph pitch 1.2x the page median) keeps that scale,
            // as the box sets it: a fit that shrank below it pays for the shrink instead of defining the target. Lettering
            // at the page's ordinary pitch keeps its fit.
            if (planned == 0 && sourceCovers[index] is not { Plan.Classification: SourceCoverClass.Plain }
                && Pitch(index) is > 0 and var pitch && pitch >= 1.2 * (pagePitch ??= PagePitch()))
            {
                double body = plannedSizes.Count > 0 ? plannedSizes.Values.Order().ElementAt(plannedSizes.Count / 2) : 18;
                double glyphs = letterHeights.TryGetValue(index, out var measured) ? measured : Math.Min(source.Width, source.Height) * scaleY * 0.8;
                target = Math.Max(target, Math.Clamp(Math.Round(Math.Min(glyphs, body * 1.25)), 12, 40));
            }
            double Shape(PlannedCaption caption)
            {
                int lines = caption.Text.Split('\n').Length;
                double cost = 4 * Math.Max(0, target - caption.FontSize) / target;
                if (lines >= 3 && source.Width > source.Height * 2.5) cost += 1.5;
                cost += Narrow(caption.Text) + BreakCost(value, caption.Text);
                return cost;
            }
            // A fit inside the source's own balloon is the ideal and is kept as is, unless it shrank or broke into a
            // column. A wide open area around lettering (a shirt, the sky) is not a balloon: a fit there competes with a
            // box like any other placement.
            if (fitted is not null && sourceCovers[index] is { ClosedContainer: true, Plan: { Classification: SourceCoverClass.Plain } } own
                && own.Bounds.Contains(source) && Drawing.Rectangle.Inflate(own.Bounds, 2, 2).Contains(fitted.Bounds)
                && Balloon(own.Bounds, source) && Shape(fitted) < .4) return fitted;
            var candidates = new List<(PlannedCaption Caption, (Border Border, Drawing.Rectangle Bounds)? Patch, double Cost)>();
            stickerPatches.Remove(index);
            if (ChapterHeading.IsMatch(regions[index].Text) && Box(index, value, fitted: false) is { } titled)
            {
                if (titled.Patch is { } titledPatch) stickerPatches[index] = titledPatch;
                return titled.Caption;
            }
            // A drawn rule through the text area, or text off the page, costs more than any box: the box wins wherever
            // one fits, and the old placement remains only when nothing else keeps the caption on the page. The source
            // lettering is excluded from the rule test: a column of kanji can align like a rule.
            const double RuledCost = 3;
            if (fitted is not null) candidates.Add((fitted, null, Shape(fitted) + ReadablePlacement.OffCentre(fitted.Bounds, source) + (Ruled(index, fitted) ? RuledCost : 0)));
            else if (Sticker(index, value) is { } sticker)
            {
                (Border, Drawing.Rectangle)? patch = stickerPatches.TryGetValue(index, out var made) ? made : null;
                candidates.Add((sticker, patch, Shape(sticker) + StickerCost(index, sticker, stickerTier)));
            }
            // A box costs at least .4, so a good fit never pays for measuring one.
            if (candidates.Count == 0 || candidates[0].Cost >= .4)
                if (Box(index, value, fitted: fitted is not null && (captionStyle.Role != CaptionRole.Auto || Preferred(fitted)),
                        fittedSize: fitted is null ? null : target,
                        interiorSize: fitted is not null
                            && sourceCovers[index] is { Plan.Classification: SourceCoverClass.Plain } ? fitted.FontSize : null,
                        touch: fitted is null && (candidates.Count == 0 || Spill(index, candidates[0].Caption.Bounds) > 0),
                        last: fitted is null && candidates.Count == 0) is { } box)
                    // Reflow may clear a thin rule, but a tiny block must not displace a readable local caption.
                    if ((candidates.Count == 0 || !SameTextArea(index, candidates[0].Caption.Bounds)
                            || box.Caption.FontSize >= candidates[0].Caption.FontSize * .75
                            || CrossesFrameLine(candidates[0].Caption.Bounds, source, Colors.White, grey: false))
                        // A line may crowd the outline only to keep a word whole or the text larger: a clean fit with
                        // whole words at the same size is not traded for it.
                        && !(crowded.Contains(index) && fitted is not null && fitted.FontSize >= box.Caption.FontSize
                            && BreakCost(value, fitted.Text) < .5 && !Ruled(index, fitted)))
                        candidates.Add(box);
            // Where no box fits either, a sticker of about the same size inside the panel beats a fit of free lettering across its border.
            // In a balloon a line close to the text is its own outline, and the larger text stays.
            if (fitted is not null && candidates.Count == 1 && sourceCovers[index] is not { Plan.Classification: SourceCoverClass.Plain }
                && Ruled(index, fitted) && Sticker(index, value) is { } inside
                && inside.FontSize >= fitted.FontSize * .8 && !Ruled(index, inside))
                candidates.Add((inside, null, Shape(inside) + StickerCost(index, inside, stickerTier)));
            // A short label from a vertical column reads as up to three horizontal lines. When no such fit keeps 80% of
            // the page size clear of rules and the page edge, it is set as a syllable stack within the column's height,
            // or failing that turned 90° inside its frame.
            bool label = Glyphs(value) <= 16 && source.Height >= source.Width * 2 && !value.Contains('\n');
            if (!candidates.Any(candidate => candidate.Caption.FontSize >= target * .8 - .5 && candidate.Cost < RuledCost
                    && (!label || candidate.Caption.Text.Split('\n').Length <= 3))
                && (label ? Box(index, value, stack: true) ?? Box(index, value, rotate: true) : Box(index, value, rotate: true)) is { } forced)
                candidates = [forced];
            stickerPatches.Remove(index);
            if (candidates.Count == 0) return null;
            var best = candidates.MinBy(candidate => candidate.Cost);
            // shortcut: when no centred fit clears neighbours, retain the existing placement until margin policy changes.
            if (sourceCovers[index]?.Resolved is ResolvedCover.FallbackSquare && !UnqualifiedFallback(index)
                && !CenteredOnCover(index, best.Caption.Bounds) && Sticker(index, value) is { } centered) return centered;
            if (best.Patch is { } chosenPatch) stickerPatches[index] = chosenPatch;
            return best.Caption;
        }

        // Panel borders and frame rules are long straight dark runs; a caption growing over art must stay inside its panel.
        bool CrossesFrameLine(Drawing.Rectangle bounds, Drawing.Rectangle source, Color paper, bool grey = true)
        {
            var key = (bounds, source, paper, grey);
            if (!frameLines.TryGetValue(key, out bool crosses))
                frameLines[key] = crosses = ScanFrameLine(bounds, source, paper, grey);
            return crosses;
        }

        // A line counts right up to the lettering. The scan compares with white, and on a dark or coloured ground every row beside the
        // lettering would be a line, so the ground of the lettering must be light: at most half of its box's edge is dark.
        bool CrossesNearLine(int index, Drawing.Rectangle bounds) => LightGround(index) && CrossesFrameLine(bounds, sources[index], Colors.White, grey: false);

        bool LightGround(int index)
        {
            if (lightGrounds.TryGetValue(index, out bool light)) return light;
            if (geometryPixels is null) return false;
            var box = Drawing.Rectangle.Intersect(sources[index], captureBounds);
            box.Offset(-captureBounds.X, -captureBounds.Y);
            var paper = ReadablePlacement.Brightened(Colors.White, dim);
            int dark = 0, all = 0;
            for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right; x += y == box.Top || y == box.Bottom - 1 ? 1 : Math.Max(1, box.Width - 1))
                {
                    int at = (y * captureBounds.Width + x) * 4;
                    all++;
                    if (Math.Max(Math.Abs(geometryPixels[at] - paper.B), Math.Max(Math.Abs(geometryPixels[at + 1] - paper.G),
                        Math.Abs(geometryPixels[at + 2] - paper.R))) >= 140) dark++;
                }
            return lightGrounds[index] = dark * 2 < all;
        }

        bool ScanFrameLine(Drawing.Rectangle bounds, Drawing.Rectangle source, Color paper, bool grey)
        {
            paper = ReadablePlacement.Brightened(paper, dim);
            using var timing = MeasuredWork?.Time("frameLines");
            if (geometryPixels is null) return true;
            int sampled = 0;
            bool Dark(int x, int y)
            {
                int lx = x - captureBounds.X, ly = y - captureBounds.Y;
                if (lx < 0 || ly < 0 || lx >= captureBounds.Width || ly >= captureBounds.Height) return false;
                sampled++;
                int at = (ly * captureBounds.Width + lx) * 4;
                return Math.Max(Math.Abs(geometryPixels[at] - paper.B), Math.Max(Math.Abs(geometryPixels[at + 1] - paper.G),
                    Math.Abs(geometryPixels[at + 2] - paper.R))) >= 140;
            }
            int minimumRow = Math.Max(40, bounds.Width * 6 / 10), minimumColumn = Math.Max(40, bounds.Height * 6 / 10);
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                if (y >= source.Top && y < source.Bottom) continue;
                int run = 0;
                for (int x = bounds.Left; x < bounds.Right && run + bounds.Right - x >= minimumRow; x++)
                    if ((run = Dark(x, y) ? run + 1 : 0) >= minimumRow)
                    { workBudget.SampleBackgroundRow(sampled); return true; }
            }
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                if (x >= source.Left && x < source.Right) continue;
                int run = 0;
                for (int y = bounds.Top; y < bounds.Bottom && run + bounds.Bottom - y >= minimumColumn; y++)
                    if ((run = Dark(x, y) ? run + 1 : 0) >= minimumColumn)
                    { workBudget.SampleBackgroundRow(sampled); return true; }
            }
            workBudget.SampleBackgroundRow(sampled);
            var localBounds = bounds; localBounds.Offset(-captureBounds.X, -captureBounds.Y);
            var localSource = source; localSource.Offset(-captureBounds.X, -captureBounds.Y);
            return grey && CrossesGreyRule(geometryPixels, captureBounds.Width, captureBounds.Height,
                localBounds, localSource, workBudget.SampleBackgroundRow, cancellationToken,
                greyRuleMemo ??= new byte[2 * captureBounds.Width * captureBounds.Height]);
        }

        // Printed lettering on paper is bimodal (paper or ink): its only midtones are antialiasing beside ink strokes.
        // Midtones away from ink (hatching, gradients, tone) inside the box are artwork.
        bool PrintLike(Drawing.Rectangle box, Color paper)
        {
            paper = ReadablePlacement.Brightened(paper, dim);
            if (geometryPixels is null) return false;
            if (printLikeCache.TryGetValue((box, paper), out bool cached)) return cached;
            int Distance(int x, int y)
            {
                int lx = x - captureBounds.X, ly = y - captureBounds.Y;
                if (lx < 0 || ly < 0 || lx >= captureBounds.Width || ly >= captureBounds.Height) return -1;
                int at = (ly * captureBounds.Width + lx) * 4;
                return Math.Max(Math.Abs(geometryPixels[at] - paper.B), Math.Max(Math.Abs(geometryPixels[at + 1] - paper.G),
                    Math.Abs(geometryPixels[at + 2] - paper.R)));
            }
            int isolated = 0, total = 0, paperLike = 0;
            for (int y = box.Top; y < box.Bottom; y += 2)
                for (int x = box.Left; x < box.Right; x += 2)
                {
                    int distance = Distance(x, y);
                    if (distance < 0) continue;
                    total++;
                    if (distance < 24) paperLike++;
                    if (distance < 24 || distance >= 140) continue;
                    bool besideInk = false;
                    for (int dy = -2; dy <= 2 && !besideInk; dy++)
                        for (int dx = -2; dx <= 2 && !besideInk; dx++) besideInk = Distance(x + dx, y + dy) >= 140;
                    if (!besideInk) isolated++;
                }
            workBudget.SampleBackgroundRow(total);
            // Lettering sits on paper: a box that is mostly ink is solid artwork, not print.
            return printLikeCache[(box, paper)] = total > 0 && isolated <= total / 40 && paperLike * 2 >= total;
        }

        bool MostlyPaper(Drawing.Rectangle bounds, Drawing.Rectangle source, Color paper)
        {
            if (geometryPixels is null) return false;
            paper = ReadablePlacement.Brightened(paper, dim);
            var key = (bounds, source, paper);
            if (mostlyPaperCache.TryGetValue(key, out bool cached)) return cached;
            int near = 0, total = 0, ink = 0;
            for (int y = bounds.Top; y < bounds.Bottom; y += 2)
                for (int x = bounds.Left; x < bounds.Right; x += 2)
                {
                    if (source.Contains(x, y)) continue;
                    int lx = x - captureBounds.X, ly = y - captureBounds.Y;
                    if (lx < 0 || ly < 0 || lx >= captureBounds.Width || ly >= captureBounds.Height) continue;
                    int at = (ly * captureBounds.Width + lx) * 4;
                    total++;
                    int distance = Math.Max(Math.Abs(geometryPixels[at] - paper.B), Math.Max(Math.Abs(geometryPixels[at + 1] - paper.G),
                        Math.Abs(geometryPixels[at + 2] - paper.R)));
                    if (distance < 24) near++;
                    else if (distance >= 40) ink++;
                    if (distance >= 140)
                    {
                        workBudget.SampleBackgroundRow(total);
                        return mostlyPaperCache[key] = false;
                    }
                }
            workBudget.SampleBackgroundRow(total);
            // Clean paper: light noise is fine, but any real stroke or mark (art line, screentone, solid ink) is not.
            return mostlyPaperCache[key] = total > 0 && near >= total * 0.97 && ink <= total / 200;
        }

        PlannedCaption? FitAutoBlock(int index, double size, Drawing.Rectangle[] reserved, string? canonicalValue = null)
        {
            var key = (index, size, canonicalValue);
            if (autoFits.TryGetValue(key, out var known) && known.Reserved.AsSpan().SequenceEqual(reserved)) return known.Plan;
            var plan = MeasureAutoBlock(index, size, reserved, canonicalValue);
            autoFits[key] = (reserved, plan);
            return plan;
        }

        PlannedCaption? MeasureAutoBlock(int index, double size, Drawing.Rectangle[] reserved, string? canonicalValue)
        {
            using var timing = MeasuredWork?.Time("autoBlock");
            if (MeasuredWork is { } work) work.AutoBlockCalls++;
            var source = sources[index];
            var sourceCover = sourceCovers[index];
            if ((canonicalValue ?? translations[index]).Length > MaxCaptionLength
                || string.IsNullOrWhiteSpace(canonicalValue ?? translations[index]) || sourceCover is null
                || canonicalValue is not null && sourceCover.Value.Plan is null
                || sourceCover is { Plan: not null, LetteringComplete: false }) return null;
            var plan = sourceCover?.Plan;
            string value = canonicalValue ?? (japaneseToThai ? SafeThaiTranslation(translations[index]) : translations[index]);
            var area = sourceCover is { ClosedContainer: true } && plan?.Classification == SourceCoverClass.Plain && sourceCover!.Value.Bounds.Contains(source)
                ? SubtitleLayout.ContainerArea(source, sourceCover.Value.Bounds, sources) : source;
            bool container = area != source;
            var anchor = Anchor(index, area);
            var permitted = container ? area : PermittedCaptionArea(source, captureBounds);
            var neighbors = container ? sourceCovers.Where((candidate, other) => other != index
                    && candidate is { Background: var fill, Plan.Classification: SourceCoverClass.Plain }
                    && fill == Colors.White && candidate.Value.Bounds.IntersectsWith(area))
                .Select(candidate => candidate!.Value.Plan!).ToArray() : Array.Empty<SourceCoverPlan>();
            var blockers = OtherPlacementObstacles(index).Concat(reserved).ToArray();
            PlacementTrace?.Invoke($"region={index} fit size={size} source={source} permitted={permitted} cover={sourceCover?.Bounds}");
            // A lobe's kept caption already carries its passage's shift; feeding it back as the fit would shift it again.
            if (regions[index].PassageCount <= 1 && sameCaptionFrame && captionCache.TryGetValue(index, out var cached)
                && cached.Translation == value && cached.SourceText == regions[index].Text
                && cached.Source == source && cached.FontSize == size && cached.Caption is not null
                && cached.Badge is null && permitted.Contains(cached.Bounds)
                && BodyStaysOnPage(index, cached.Bounds)
                && !blockers.Any(other => other.IntersectsWith(cached.Bounds)))
                return new(cached.Caption, cached.Bounds, size, cached.DisplayText);
            var appearance = CaptionAppearance(regionStyles[index], container ? sourceCover?.Background : null);
            bool thai = value.Any(character => character is >= '\u0e00' and <= '\u0e7f');
            var words = thai ? Words(value, canonicalByRegion.TryGetValue(index, out var owner)
                && !owner.ProtectedTargetUnits.IsDefault ? owner.ProtectedTargetUnits : null) : null;
            var widths = Widths(size, appearance.Font, appearance.Weight, thai);
            TextBlock Text() => new OutlinedTextBlock { Text = value, FontFamily = appearance.Font, FontWeight = appearance.Weight,
                FontSize = size, Language = XmlLanguage.GetLanguage(thai ? "th-TH" : "en-US"),
                Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                TextWrapping = thai ? TextWrapping.NoWrap : TextWrapping.Wrap, TextAlignment = TextAlignment.Center }.WithPaint(regionStyles[index]);
            PlannedCaption? contour = null;
            if (container && words is not null && plan is not null && regionStyles[index].Paint is null)
            {
                // A connected lobe centres on its own lettering, not on the whole joined balloon: the source steps down
                // lobe by lobe, and two lobes centred on the balloon read as one line side by side.
                var lobe = regions[index].PassageCount > 1 ? Drawing.Rectangle.Intersect(area, Drawing.Rectangle.FromLTRB(area.Left,
                    source.Top - source.Height / 2, area.Right, source.Bottom + source.Height / 2)) : area;
                var protectedWords = canonicalByRegion.TryGetValue(index, out var passage) && !passage.ProtectedTargetUnits.IsDefault
                    ? passage.ProtectedTargetUnits : (IReadOnlyList<string>?)null;
                IEnumerable<string[]> ContourWords()
                {
                    yield return words;
                    var relaxed = ThaiWords(value, protectedWords, allowCompoundBreaks: true);
                    if (relaxed.SequenceEqual(words)) yield break;
                    int end = 0;
                    var ordinary = words.Select(word => end += word.Length).ToHashSet();
                    var penalties = BreakPenalties(relaxed, boundaryPenalties);
                    end = 0;
                    for (int at = 0; at < relaxed.Length - 1; at++)
                        if (!ordinary.Contains(end += relaxed[at].Length)) penalties[at] = Math.Max(.5, penalties[at]);
                    yield return relaxed;
                }
                foreach (var fitWords in ContourWords())
                foreach (var fitArea in lobe == area || lobe.IsEmpty ? new[] { area } : new[] { lobe, area })
                {
                    var text = Text();
                    if (FitBubbleLines(text, fitWords, fitArea, captureBounds, plan, neighbors, blockers, scaleX, scaleY,
                            widths, workBudget, cancellationToken, out var bounds,
                            contiguousFirst: neighbors.Length == 0 && regions[index].PassageCount == 1,
                            anchor: Anchor(index, fitArea), penaltyCache: boundaryPenalties)
                        && BodyStaysOnPage(index, bounds))
                    {
                        if (contour is null || !NearAnchor(contour.Bounds, anchor, size, scaleY)
                            || NearAnchor(bounds, anchor, size, scaleY)
                                && Narrow(text.Text) + BreakCost(value, text.Text) < Narrow(contour.Text) + BreakCost(value, contour.Text))
                            contour = new(new Border { Tag = index, Background = CaptionBacking(regionStyles[index], Brushes.Transparent), Child = text }, bounds, size, text.Text);
                        if (Preferred(contour) && NearAnchor(contour.Bounds, anchor, size, scaleY)) return contour;
                        break;
                    }
                }
            }
            double maxWidth = container ? area.Width * scaleX : Math.Min(320, Math.Max(80, source.Width * scaleX * 2.5));
            PlannedCaption? best = null;
            double bestScore = double.PositiveInfinity;
            foreach (double widthDip in new[] { source.Width * scaleX, (source.Width + 12) * scaleX,
                         source.Width * scaleX * 1.5, source.Width * scaleX * 2, permitted.Width * scaleX,
                         maxWidth, maxWidth * .8, maxWidth * .65 }.Select(width => Math.Min(width, maxWidth)).Distinct().Order())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = Text();
                double inset = (container ? 2 : 6) * scaleX, insetY = (container ? 2 : 6) * scaleY;
                if (words is not null && !Wrap(text, words, Math.Max(1, widthDip - inset * 2), widths)) continue;
                if (words is null)
                {
                    double glyphWidth = GlyphWidth(text, widthDip - inset * 2);
                    if (glyphWidth <= 0) continue;
                    var measured = new FormattedText(value, text.Language.GetEquivalentCulture(), text.FlowDirection,
                        new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), size,
                        text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip) {
                        MaxTextWidth = glyphWidth, Trimming = TextTrimming.None
                    };
                    if (measured.WidthIncludingTrailingWhitespace > glyphWidth) continue;
                }
                // Thai has explicit line breaks and NoWrap, so its height is independent of the candidate width.
                var heightKey = (index, size, text.Text);
                if (words is null || !autoHeights.TryGetValue(heightKey, out double textHeight))
                {
                    text.Measure(new Size(Math.Max(1, widthDip - inset * 2), double.PositiveInfinity));
                    textHeight = text.DesiredSize.Height;
                    if (words is not null) autoHeights[heightKey] = textHeight;
                }
                var dimensions = new Drawing.Size((int)Math.Ceiling(widthDip / scaleX),
                    (int)Math.Ceiling((textHeight + insetY * 2) / scaleY));
                if (dimensions.Height > (container ? area.Height : Math.Max(72, source.Height * 1.8))) continue;
                double aspectCost = Math.Abs((double)dimensions.Width / dimensions.Height - TargetRatio(source)) * 100;
                double breakCost = 20 * BreakCost(value, text.Text);
                // A short name or cry stays whole wherever it fits; movement only adds to these costs.
                double splitCost = Glyphs(value) < 8 && text.Text.Contains('\n') ? 1000 : 0;
                if (aspectCost + breakCost + splitCost >= bestScore) continue;
                Brush? background = null;
                bool Accepts(Drawing.Rectangle candidate)
                {
                    workBudget.CheckPlacement();
                    if (!permitted.Contains(candidate)) return false;
                    if (container && size > anchorFloors.GetValueOrDefault(index, 12)
                        && !NearAnchor(candidate, anchor, size, scaleY)) return false;
                    if (!StaysInPanel(index, candidate)) return false;
                    if (!candidateBackgrounds.TryGetValue((index, candidate), out background))
                        candidateBackgrounds[(index, candidate)] = background = BackgroundBrush(candidate, masks[index], captureBounds, backgroundPixels, frame,
                            style, sourceCover?.Caption, sourceCover?.Bounds, sourceCover?.Background,
                            workBudget, cancellationToken, plan);
                    if (background is null && thai && plan?.Classification == SourceCoverClass.Plain)
                    {
                        var key = (index, candidate, size, text.Text, textHeight);
                        if (!lineCoverFits.TryGetValue(key, out bool fits))
                            lineCoverFits[key] = fits = LinesFitCover(text, candidate, captureBounds, plan, neighbors, scaleX, scaleY,
                                insetY, workBudget, cancellationToken,
                                plainLine: container ? null : line => BackgroundBrush(line, masks[index], captureBounds, backgroundPixels, frame,
                                    style, sourceCover?.Caption, sourceCover?.Bounds, sourceCover?.Background,
                                    workBudget, cancellationToken, plan) is not null, measuredHeight: textHeight, widths: widths);
                        if (fits) background = Brushes.Transparent;
                    }
                    return background is not null;
                }
                var position = SubtitleLayout.Place(new Drawing.Rectangle(anchor.X - source.Width / 2, anchor.Y - source.Height / 2, source.Width, source.Height), dimensions,
                    permitted, blockers, false, 6, Accepts);
                if (position is null)
                {
                    PlacementTrace?.Invoke($"region={index} rectangle width={widthDip} height={dimensions.Height} rejected=placement-or-paper");
                    continue;
                }
                double dx = position.Value.Left + dimensions.Width / 2d - anchor.X;
                double dy = position.Value.Top + dimensions.Height / 2d - anchor.Y;
                double score = dx * dx + dy * dy + aspectCost + breakCost + splitCost;
                if (score >= bestScore) continue;
                PlacementTrace?.Invoke($"region={index} rectangle width={widthDip} bounds={position} lines={text.Text.Replace('\n', '|')} breaks={BreakCost(value, text.Text)} score={score}");
                bestScore = score;
                best = new(new Border { Tag = index, Background = container ? CaptionBacking(regionStyles[index], background) : Brushes.Transparent,
                    Padding = new Thickness(inset, insetY, inset, insetY), Child = text }, position.Value, size, text.Text);
            }
            var rectangle = best;
            if (contour is not null && PreferContour(best?.Bounds, best is not null && Preferred(best),
                contour.Bounds, anchor, size, scaleY)) best = contour;
            if ((best is null || !Preferred(best))
                && Box(index, value, fitted: false, interiorSize: size, reserved: reserved) is { } wider
                && (!container || NearAnchor(wider.Caption.Bounds, anchor, size, scaleY)
                    || size <= anchorFloors.GetValueOrDefault(index, 12) && (best is null || !NearAnchor(best.Bounds, anchor, size, scaleY)))
                && (best is null || Narrow(wider.Caption.Text) + BreakCost(value, wider.Caption.Text)
                    < Narrow(best.Text) + BreakCost(value, best.Text)))
            {
                // A line may crowd the outline only to keep a word whole: a fit with whole words is not traded for it.
                var whole = !crowded.Contains(index) ? null
                    : new[] { best, rectangle }.FirstOrDefault(fit => fit is not null && BreakCost(value, fit.Text) < .5);
                if (whole is not null) PlacementTrace?.Invoke($"region={index} wider rejected=crowded kept={whole.Text.Replace('\n', '|')}");
                best = whole ?? wider.Caption;
            }
            return container && best is not null && !NearAnchor(best.Bounds, anchor, size, scaleY)
                && size > anchorFloors.GetValueOrDefault(index, 12) ? null : best;
        }

        // In-place display lettering reserves its source footprint before movable body captions.
        foreach (int i in Enumerable.Range(0, regions.Count).OrderByDescending(index => regionStyles[index].DisplayFit?.Fits == true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sources[i].Width <= 0 || sources[i].Height <= 0 || !translationReady[i]) continue;
            if (deferredAuto.Contains(i) || passageFollowers.Contains(i)) continue;
            if (string.IsNullOrWhiteSpace(translations[i]) && !canonicalByRegion.ContainsKey(i))
            {
                if (allowMissingTranslations || string.IsNullOrWhiteSpace(regions[i].Text)) continue;
                throw new InvalidOperationException("The local model returned an empty translation; subtitles were not shown.");
            }
            var source = sources[i];
            var cover = masks[i];
            var permittedLocalArea = PermittedCaptionArea(source, captureBounds);
            var placementArea = sourceCovers[i] is { ClosedContainer: true, Plan: { Classification: SourceCoverClass.Plain } } interior
                && interior.Bounds.Contains(source) ? interior.Bounds : source;
            bool hasContainer = placementArea != source;
            if (hasContainer)
            {
                // Divide the empty neck between clauses while retaining the qualified contour.
                placementArea = SubtitleLayout.ContainerArea(source, placementArea, sources);
                permittedLocalArea = placementArea;
            }
            var captionAnchor = Anchor(i, placementArea);
            double anchorFloor = anchorFloors.GetValueOrDefault(i, Math.Max(12, (measuredBody > 0 ? measuredBody : 16) - 2));
            // Borrow only pixels already painted as the same solid white paper. Bounds alone are not coverage.
            var neighborCovers = hasContainer && sourceCovers[i] is
                { Background: var ownBackground, Plan.Classification: SourceCoverClass.Plain }
                && ownBackground == Colors.White
                ? sourceCovers.Where((candidate, index) => index != i && candidate is
                    { Background: var background, Plan.Classification: SourceCoverClass.Plain } other
                    && background == Colors.White && other.Bounds.IntersectsWith(placementArea))
                    .Select(candidate => candidate!.Value.Plan!).ToArray()
                : Array.Empty<SourceCoverPlan>();
            var appearance = CaptionAppearance(regionStyles[i], hasContainer ? sourceCovers[i]?.Background : null);
            string translation = canonicalValues.TryGetValue(i, out var canonicalValue) ? canonicalValue
                : japaneseToThai && style == SubtitleStyle.Overwrite ? SafeThaiTranslation(translations[i]) : translations[i];
            if (deferredAuto.Contains(i)) continue;
            if (regionStyles[i].DisplayFit is { } fittedDisplay && (fittedDisplay.Fits || fittedDisplay.BodyFallback))
            {
                if (fittedDisplay.BodyFallback && regionStyles[i].Plate is null)
                    regionStyles[i] = captionStyle with { Match = regionStyles[i].Match, DisplayFit = fittedDisplay };
                var footprint = fittedDisplay.Footprint;
                var bounds = Drawing.Rectangle.FromLTRB((int)Math.Floor(footprint.Left) + captureBounds.Left,
                    (int)Math.Floor(footprint.Top) + captureBounds.Top, (int)Math.Ceiling(footprint.Right) + captureBounds.Left,
                    (int)Math.Ceiling(footprint.Bottom) + captureBounds.Top);
                var extent = new RotateTransform(fittedDisplay.Rotation).TransformBounds(fittedDisplay.PaintedExtent);
                if (fittedDisplay.BodyFallback && regionStyles[i].Paint is null && regionStyles[i].Effect != CaptionEffect.None)
                {
                    double actualPad = regionStyles[i].Effect == CaptionEffect.Outline
                        ? Math.Max(1.2 / scaleY, fittedDisplay.FontSize * .07) / 2 + 2 / scaleY : 4 / scaleY;
                    double extra = Math.Max(0, actualPad - Math.Ceiling(fittedDisplay.FontSize * .09));
                    extent.Inflate(extra, extra);
                }
                extent.Offset(bounds.Left + bounds.Width / 2.0, bounds.Top + bounds.Height / 2.0);
                var painted = Drawing.Rectangle.FromLTRB((int)Math.Floor(extent.Left), (int)Math.Floor(extent.Top),
                    (int)Math.Ceiling(extent.Right), (int)Math.Ceiling(extent.Bottom));
                bool stays = StaysInPanel(i, painted, bounds)
                    && (fittedDisplay.Rotation == 0 || bounds.Contains(painted));
                bool overlaps = placed.Any(painted.IntersectsWith);
                bool crossesSource = sources.Where((_, index) => index != i).Any(painted.IntersectsWith);
                if (stays && !overlaps && !crossesSource)
                {
                    var border = DisplayCaption(i, regionStyles[i], fittedDisplay, bounds, scaleX, scaleY,
                        regionEvidence[i]?.Role is LetteringRole.Heading or LetteringRole.Credit);
                    placed.Add(painted); visuals.Add((border, bounds));
                    continue;
                }
                PlacementTrace?.Invoke($"display={i} refused footprint={bounds} paint={painted} panel={stays} placed={overlaps} source={crossesSource}");
                if (fittedDisplay.LineHeight is > 0) throw new SubtitleLayoutException(regionIndex: i);
                regionStyles[i] = regionStyles[i] with { DisplayFit = fittedDisplay with {
                    Fits = false, Steps = fittedDisplay.Steps + ";display-unfit:placement" } };
            }
            if (regionStyles[i].DisplayFit is { Fits: false } unfit)
            {
                regionStyles[i] = (regionStyles[i].Plate is null ? captionStyle : regionStyles[i])
                    with { DisplayFit = unfit, Match = regionStyles[i].Match };
                appearance = CaptionAppearance(regionStyles[i], hasContainer ? sourceCovers[i]?.Background : null);
                styleNotes[i] += ";" + unfit.Steps;
            }
            if (autoPlans.TryGetValue(i, out var planned))
            {
                // A lobe whose group plan failed is placed like any block (its sticker competes with the paper or box treatment
                // inside its own lobe, so an open balloon is not wrapped to the width of the Japanese column), but only when
                // every lobe of its passage is placed that way; otherwise all keep the sticker path (atomic publication).
                if (!canonicalByRegion.ContainsKey(i))
                {
                    if (planned is null && regions[i].PassageCount > 1)
                    {
                        if (!lobeChoices.ContainsKey(i))
                        {
                            var members = Enumerable.Range(0, regions.Count).Where(other => regions[other].PassageId == regions[i].PassageId
                                && autoPlans.TryGetValue(other, out var memberPlan) && memberPlan is null).ToArray();
                            // Each lobe's choice is an obstacle for the next, so two lobes never take the same paper.
                            int reservedFrom = placed.Count;
                            var chosen = new PlannedCaption?[members.Length];
                            for (int at = 0; at < members.Length; at++)
                            {
                                int other = members[at];
                                chosen[at] = Choose(other, canonicalValues.TryGetValue(other, out var memberText) ? memberText
                                    : japaneseToThai && style == SubtitleStyle.Overwrite ? SafeThaiTranslation(translations[other]) : translations[other],
                                    null);
                                if (chosen[at] is { } choice) placed.Add(choice.Bounds);
                            }
                            placed.RemoveRange(reservedFrom, placed.Count - reservedFrom);
                            bool all = members.Length == regions[i].PassageCount && chosen.All(choice => choice is not null);
                            for (int at = 0; at < members.Length; at++) lobeChoices[members[at]] = all ? chosen[at] : null;
                        }
                        planned = lobeChoices[i] ?? Sticker(i, translation);
                    }
                    else planned = Choose(i, translation, planned);
                }
                // Later blocks avoid this block's chosen caption, not the fit it superseded (kj 3/27: a box replacing a fit
                // left the fit's paper blocked, and the narrow column between had no room).
                autoPlans[i] = planned ??= BeforeNote(i, translation);
                if (planned is null) marginIndices.Add(i);
                else
                {
                    if (stickerPatches.TryGetValue(i, out var autoPatch)) visuals.Add(autoPatch);
                    placed.Add(planned.Bounds);
                    visuals.Add((planned.Caption, planned.Bounds));
                    // A placement without a qualified container only fits this frame's pixels; never reuse it on another.
                    if (cacheCaptions && sourceCovers[i]?.Plan is not null && !stickerPatches.ContainsKey(i)
                        && planned.Caption.Uid is not ("caption-box" or "caption-rotated" or "caption-stack" or "caption-paper"))
                        captionCache[i] = new CachedCaption(translation, regions[i].Text, source,
                            planned.Caption, planned.Bounds, null, Drawing.Rectangle.Empty, planned.FontSize, planned.Text);
                    else captionCache.Remove(i);
                }
                continue;
            }
            if (regionStyles[i].DisplayFit is null && displayStyles[i] is { } display && sourceCovers[i] is not null)
            {
                if (sameCaptionInputs && captionCache.TryGetValue(i, out var headingCache)
                    && headingCache.Translation == translation && headingCache.SourceText == regions[i].Text
                    && headingCache.Source == source && headingCache.Caption?.Child is TextBlock cachedHeading
                    && ReferenceEquals(cachedHeading.Tag, display.Cover)
                    && !placed.Any(other => other.IntersectsWith(headingCache.Bounds)))
                {
                    placed.Add(headingCache.Bounds); visuals.Add((headingCache.Caption, headingCache.Bounds));
                    continue;
                }
                var headingStyle = regionStyles[i];
                if (captionStyle.AutoStyling && preparedCaptions.Evidence[i] is not { PatchEvidence: true }
                    && preparedCaptions.Evidence[i]?.RoleCue != "display-band")
                {
                    var paint = headingStyle.Paint;
                    headingStyle = CaptionStyles.FromSource(headingStyle, DisplayLettering.Evidence(display));
                    if (paint is not null)
                        headingStyle = headingStyle with { Paint = headingStyle.ForegroundExplicit ? paint
                            : paint with { Start = display.Ink, Middle = null, End = display.Highlight, Angle = 90, FollowForeground = false } };
                }
                double displaySize = captionStyle.AutoStyling ? Math.Min(72, Math.Floor(source.Height * scaleY * 0.72))
                    : SubtitleLayout.BodySize(letterHeights.Values);
                for (double size = displaySize; size >= 12; size--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var text = display.CreateText(translation, headingStyle, size);
                    double width = Math.Max(1, source.Width * scaleX - 4);
                    text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (text.DesiredSize.Width > width || text.DesiredSize.Height > source.Height * scaleY - 4) continue;
                    int height = (int)Math.Ceiling((text.DesiredSize.Height + 4) / scaleY);
                    var bounds = new Drawing.Rectangle(source.Left, source.Top + (source.Height - height) / 2,
                        source.Width, height);
                    if (!StaysInPanel(i, bounds)) continue;
                    if (sources.Where((_, index) => index != i).Concat(placed).Any(other => other.IntersectsWith(bounds))) continue;
                    var heading = new Border { Tag = i, Uid = captionStyle.AutoStyling ? "caption-display" : "caption-outline", Background = Brushes.Transparent,
                        Padding = new Thickness(2), Child = text };
                    placed.Add(bounds); visuals.Add((heading, bounds));
                    if (cacheCaptions) captionCache[i] = new CachedCaption(translation, regions[i].Text, source,
                        heading, bounds, null, Drawing.Rectangle.Empty, size, translation);
                    break;
                }
                if (visuals.Any(visual => Equals(visual.Border.Tag, i) && visual.Border.Child is TextBlock)) continue;
            }
            if (cacheCaptions && captionCache.TryGetValue(i, out var previous)
                && previous.Translation == translation && previous.SourceText == regions[i].Text
                && previous.Source == source
                && (previous.Caption is null || !placed.Concat(OtherPlacementObstacles(i)).Any(other => other.IntersectsWith(previous.Bounds)))
                && (style != SubtitleStyle.Overwrite || previous.Caption is null || previous.Badge is not null
                    || BodyStaysOnPage(i, previous.Bounds))
                && neighborCovers.SequenceEqual(previous.NeighborCovers ?? Array.Empty<SourceCoverPlan>()))
            {
                if (sameCaptionFrame && (previous.Caption is null || displayProtectionChanged && previous.Badge is not null))
                {
                    marginIndices.Add(i);
                    continue;
                }
                else if (sameCaptionFrame)
                {
                    placed.Add(previous.Bounds);
                    visuals.Add((previous.Caption!, previous.Bounds));
                    if (previous.Badge is not null) visuals.Add((previous.Badge, previous.BadgeBounds));
                    continue;
                }
                else if (previous.Caption is not null && previous.Badge is null
                    && StaysInPanel(i, previous.Bounds)
                    && (!hasContainer || placementArea.Contains(previous.Bounds)))
                {
                    var cachedBackground = BackgroundBrush(previous.Bounds, cover, captureBounds, backgroundPixels,
                        frame, style, sourceCovers[i]?.Caption, sourceCovers[i]?.Bounds,
                        sourceCovers[i]?.Background, workBudget, cancellationToken, sourceCovers[i]?.Plan);
                    if (cachedBackground is not null)
                    {
                        var cachedText = new OutlinedTextBlock {
                            Text = previous.DisplayText, FontFamily = appearance.Font,
                            FontWeight = appearance.Weight, FontSize = previous.FontSize,
                            Language = XmlLanguage.GetLanguage(translation.Any(character => character is >= '\u0e00' and <= '\u0e7f')
                                ? "th-TH" : "en-US"),
                            Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                            TextWrapping = translation.Any(character => character is >= '\u0e00' and <= '\u0e7f')
                                ? TextWrapping.NoWrap : TextWrapping.Wrap,
                            TextAlignment = TextAlignment.Center,
                            TextEffects = ((TextBlock)previous.Caption!.Child).TextEffects,
                            LineHeight = ((TextBlock)previous.Caption!.Child).LineHeight,
                            LineStackingStrategy = ((TextBlock)previous.Caption.Child).LineStackingStrategy,
                            TextTrimming = TextTrimming.None
                        }.WithPaint(regionStyles[i]);
                        var cachedCaption = new Border { Tag = i, Background = hasContainer ? CaptionBacking(regionStyles[i], cachedBackground) : Brushes.Transparent,
                            Padding = previous.Caption!.Padding,
                            Child = cachedText };
                        placed.Add(previous.Bounds);
                        visuals.Add((cachedCaption, previous.Bounds));
                        captionCache[i] = previous with { Caption = cachedCaption, Badge = null,
                            BadgeBounds = Drawing.Rectangle.Empty };
                        continue;
                    }
                }
            }
            if (cacheCaptions)
            {
                if (protectionInvalidated?.Contains(i) == true) captionCache.Remove(i);
                else foreach (int stale in captionCache.Keys.Where(index => index >= i).ToArray())
                    captionCache.Remove(stale);
            }
            var blockers = OtherPlacementObstacles(i).Concat(placed).ToArray();
            Border? caption = null;
            bool stickered = false;
            Drawing.Rectangle? position = null;
            double selectedFontSize = 0;
            string displayText = translation;
            bool backgroundRejected = false;
            bool thai = translation.Any(character => character is >= '\u0e00' and <= '\u0e7f');
            var words = thai ? Words(translation) : null;
            int largestFont = hasContainer
                ? Math.Max(24, (int)Math.Min(72, placementArea.Height * scaleY / 2)) : 24;
            // Keep caption layout independent from source-cover padding.
            foreach (double fontSize in regionStyles[i].DisplayFit is { Fits: false } fallback
                         ? new[] { fallback.BodySize * scaleY }
                         : Enumerable.Range(0, largestFont - 7).Select(step => (double)(largestFont - step))
                             .Where(size => !japaneseToThai && !thai || size >= 12))
            {
                cancellationToken.ThrowIfCancellationRequested();
                double bestScore = double.PositiveInfinity;
                double maxWidthDip = Math.Min(captureBounds.Width * scaleX,
                    hasContainer ? placementArea.Width * scaleX
                        : Math.Min(320, Math.Max(80, source.Width * scaleX * 2.5)));
                var lineWidths = Widths(fontSize, appearance.Font, appearance.Weight, thai);
                if (hasContainer && words is not null && regionStyles[i].Paint is null && sourceCovers[i]?.Plan is { } bubblePlan)
                {
                    var bubbleText = new OutlinedTextBlock {
                        Text = translation, FontFamily = appearance.Font, FontWeight = appearance.Weight,
                        FontSize = fontSize, Language = XmlLanguage.GetLanguage("th-TH"),
                        Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                        TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center
                    }.WithPaint(regionStyles[i]);
                    if (FitBubbleLines(bubbleText, words, placementArea, captureBounds, bubblePlan, neighborCovers, blockers,
                            scaleX, scaleY, lineWidths, workBudget, cancellationToken, out var bubbleBounds,
                            contiguousFirst: neighborCovers.Length == 0 && regions[i].PassageCount == 1,
                            anchor: captionAnchor, penaltyCache: boundaryPenalties)
                        && BodyStaysOnPage(i, bubbleBounds))
                    {
                        caption = new Border { Tag = i, Background = CaptionBacking(regionStyles[i], Brushes.Transparent), Child = bubbleText };
                        position = bubbleBounds;
                        selectedFontSize = fontSize;
                        displayText = bubbleText.Text;
                    }
                    // Keep the contour fit unless a centered paragraph fits at the same readable size.
                    if (caption is not null && !NearAnchor(position!.Value, captionAnchor, fontSize, scaleY) && fontSize > anchorFloor)
                    { caption = null; position = null; }
                    if (fontSize > 24 && caption is null) continue;
                }
                foreach (double widthDip in new[] { source.Width * scaleX, (source.Width + 12) * scaleX,
                    source.Width * scaleX * 1.5, source.Width * scaleX * 2,
                    permittedLocalArea.Width * scaleX, maxWidthDip,
                    maxWidthDip * 0.65,
                    maxWidthDip * 0.8 }
                    .Select(width => Math.Min(width, maxWidthDip)).Distinct().Order())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var text = new OutlinedTextBlock {
                        Text = translation, FontFamily = appearance.Font, FontWeight = appearance.Weight, FontSize = fontSize,
                        Language = XmlLanguage.GetLanguage(thai ? "th-TH" : "en-US"),
                        Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                        TextWrapping = thai ? TextWrapping.NoWrap : TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.None
                    }.WithPaint(regionStyles[i]);
                    int width = Math.Min(captureBounds.Width, (int)Math.Ceiling(widthDip / scaleX));
                    double insetX = (hasContainer ? 2 : 6) * scaleX, insetY = (hasContainer ? 2 : 6) * scaleY;
                    double contentWidth = Math.Max(1, width * scaleX - insetX * 2);
                    if (words is not null)
                    {
                        var key = (translation, fontSize, GlyphWidth(text, contentWidth), appearance.Font.Source, appearance.Weight);
                        if (!wrappedCache.TryGetValue(key, out string? wrapped))
                        {
                            wrapped = Wrap(text, words, contentWidth, lineWidths) ? text.Text : null;
                            wrappedCache[key] = wrapped;
                        }
                        if (wrapped is null) continue;
                        text.Text = wrapped;
                    }
                    else
                    {
                        double glyphWidth = GlyphWidth(text, contentWidth);
                        if (glyphWidth <= 0) continue;
                        var measured = new FormattedText(translation, text.Language.GetEquivalentCulture(),
                            text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                            fontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip) {
                            MaxTextWidth = glyphWidth, Trimming = TextTrimming.None
                        };
                        // TextBlock clamps DesiredSize to its constraint even when a single glyph overflows.
                        if (measured.WidthIncludingTrailingWhitespace > glyphWidth) continue;
                    }
                    text.Measure(new Size(contentWidth, double.PositiveInfinity));
                    int height = (int)Math.Ceiling((text.DesiredSize.Height + insetY * 2) / scaleY);
                    double maxHeight = Math.Min(captureBounds.Height,
                        hasContainer ? placementArea.Height
                            : Math.Max(72, source.Height * (style == SubtitleStyle.Overlay ? 2.4 : 1.8)));
                    if (height > maxHeight || !hasContainer && height > width * 1.6) continue;
                    Brush? candidateBackground = backgroundPixels is null ? Brushes.White : null;
                    Func<Drawing.Rectangle, bool>? accepts = frame is null ? null
                            : candidate => {
                                workBudget.CheckPlacement();
                                if (style == SubtitleStyle.Overwrite && !permittedLocalArea.Contains(candidate))
                                    return false;
                                if (hasContainer && fontSize > anchorFloor && !NearAnchor(candidate, captionAnchor, fontSize, scaleY)) return false;
                                if (style == SubtitleStyle.Overwrite && !StaysInPanel(i, candidate)) return false;
                                if (style == SubtitleStyle.Overwrite
                                    && !hasContainer
                                    && Math.Abs(candidate.Left + candidate.Width / 2 - (source.Left + source.Width / 2)) > Math.Max(32, source.Width / 2))
                                    return false;
                                candidateBackground = BackgroundBrush(candidate, cover, captureBounds, backgroundPixels,
                                    frame, style, sourceCovers[i]?.Caption, sourceCovers[i]?.Bounds,
                                    sourceCovers[i]?.Background, workBudget, cancellationToken, sourceCovers[i]?.Plan);
                                if (candidateBackground is null && thai
                                    && sourceCovers[i]?.Plan is { Classification: SourceCoverClass.Plain } containerPlan
                                    && LinesFitCover(text, candidate, captureBounds, containerPlan, neighborCovers,
                                        scaleX, scaleY, insetY, workBudget, cancellationToken,
                                        hasContainer ? null : line => BackgroundBrush(line, cover, captureBounds,
                                            backgroundPixels, frame, style, sourceCovers[i]?.Caption,
                                            sourceCovers[i]?.Bounds, sourceCovers[i]?.Background, workBudget,
                                            cancellationToken, containerPlan) is not null, widths: lineWidths))
                                    candidateBackground = Brushes.Transparent;
                                return candidateBackground is not null;
                            };
                    var candidatePosition = SubtitleLayout.Place(hasContainer
                            ? new Drawing.Rectangle(captionAnchor.X - source.Width / 2, captionAnchor.Y - source.Height / 2, source.Width, source.Height) : placementArea,
                            new Drawing.Size(width, height), captureBounds, blockers,
                            style == SubtitleStyle.Overlay, 6, accepts);
                    if (candidatePosition is null && style == SubtitleStyle.Overwrite && backgroundPixels is not null)
                        backgroundRejected = true;
                    if (candidatePosition is null) continue;

                    double sourceRatio = TargetRatio(source);
                    double candidateRatio = (double)width / Math.Max(1, height);
                    double centerX = candidatePosition.Value.Left + candidatePosition.Value.Width / 2d
                        - captionAnchor.X;
                    double centerY = candidatePosition.Value.Top + candidatePosition.Value.Height / 2d
                        - captionAnchor.Y;
                    double score = centerX * centerX + centerY * centerY
                        + Math.Abs(candidateRatio - sourceRatio) * 100;
                    if (score >= bestScore) continue;
                    bestScore = score;
                    caption = new Border {
                        Tag = i,
                        Background = hasContainer ? CaptionBacking(regionStyles[i], candidateBackground ?? Brushes.White) : Brushes.Transparent,
                        Padding = new Thickness(insetX, insetY, insetX, insetY),
                        Child = text
                    };
                    position = candidatePosition;
                    selectedFontSize = fontSize;
                    displayText = text.Text;
                }
                if (caption is not null) break;
            }
            // A fit broken into a narrow column (an open balloon whose flood stopped near the lettering) competes with the
            // other treatments, like an auto fit; a roomy fit stays as it is.
            if (style == SubtitleStyle.Overwrite && sourceCovers[i]?.Resolved is ResolvedCover.FallbackSquare && !UnqualifiedFallback(i)
                && !canonicalByRegion.ContainsKey(i) && (position is not { } currentBounds || !CenteredOnCover(i, currentBounds))
                && Sticker(i, translation) is { } centeredFallback)
            {
                caption = centeredFallback.Caption; position = centeredFallback.Bounds;
                selectedFontSize = centeredFallback.FontSize; displayText = centeredFallback.Text;
                stickered = true;
            }
            if (caption is not null && position is { } fitBounds && style == SubtitleStyle.Overwrite && thai
                && !canonicalByRegion.ContainsKey(i) && Narrow(displayText) > 0
                && sourceCovers[i] is { Plan.Classification: SourceCoverClass.Plain } fitCover && Balloon(fitCover.Bounds, source)
                && Choose(i, translation, new PlannedCaption(caption, fitBounds, selectedFontSize, displayText)) is { } better
                && (regionStyles[i].DisplayFit is not { Fits: false } failedFit || better.FontSize >= failedFit.BodySize * scaleY)
                && !ReferenceEquals(better.Caption, caption))
            {
                caption = better.Caption; position = better.Bounds; selectedFontSize = better.FontSize; displayText = better.Text;
                stickered = true;
            }
            if ((caption is null || position is null) && style == SubtitleStyle.Overwrite
                && !canonicalByRegion.ContainsKey(i) && (Choose(i, translation, null) ?? BeforeNote(i, translation)) is { } sticker)
            {
                caption = sticker.Caption; position = sticker.Bounds; selectedFontSize = sticker.FontSize; displayText = sticker.Text;
                stickered = true;
            }
            if (caption is null || position is null)
            {
                if ((thai || japaneseToThai) && style == SubtitleStyle.Overwrite && frame is not null)
                {
                    marginIndices.Add(i);
                    if (cacheCaptions) captionCache[i] = new CachedCaption(translation, regions[i].Text, source,
                        null, Drawing.Rectangle.Empty, null, Drawing.Rectangle.Empty, 0, string.Empty, neighborCovers);
                    continue;
                }
                throw new SubtitleLayoutException(backgroundRejected, regionIndex: i);
            }
            if (stickered && stickerPatches.TryGetValue(i, out var patch)) visuals.Add(patch);
            placed.Add(position.Value);
            visuals.Add((caption, position.Value));
            // A sticker is this frame's fallback; a changed frame must refit rather than reuse its geometry.
            // An erase cover (no qualified container) only fits this frame's pixels; its placement is never reused.
            bool erasedCover = sourceCovers[i] is { Plan: null } legacy && ReferenceEquals(legacy.Caption, Brushes.Transparent);
            if (erasedCover) captionCache.Remove(i);
            if (cacheCaptions && !stickered && !erasedCover) captionCache[i] = new CachedCaption(translation, regions[i].Text, source,
                caption, position.Value, null, Drawing.Rectangle.Empty, selectedFontSize, displayText, neighborCovers);
            else captionCache.Remove(i);
        }

        // Even an existing margin fit stays unchanged; only a failed final placement unlocks balloon overflow.
        var existingMargins = marginIndices.Where(index => !canonicalFallbacks.Values.Any(members => members.Contains(index)))
            .Concat(canonicalFallbacks.Keys).ToArray();
        bool existingMarginFits = existingMargins.Length > 0
            && TryRenderThaiMargin(captureBounds, masks, sources,
                translations.Select((value, index) => canonicalValues.GetValueOrDefault(index, value)).ToArray(), existingMargins,
                backgroundPixels!, frame, desktop, scaleX, scaleY, visuals, regionStyles, regions,
                workBudget, cancellationToken, out _, canonicalFallbacks, canonicalByRegion, dryRun: true);
        foreach (int index in existingMarginFits ? Array.Empty<int>() : marginIndices.ToArray())
        {
            if (canonicalByRegion.ContainsKey(index) || style != SubtitleStyle.Overwrite || frame is null
                || sourceCovers[index] is not { ClosedContainer: true, Plan.Classification: SourceCoverClass.Plain }) continue;
            string value = japaneseToThai ? SafeThaiTranslation(translations[index]) : translations[index];
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxCaptionLength) continue;
            var source = sources[index];
            bool thai = value.Any(character => character is >= '\u0e00' and <= '\u0e7f');
            var words = thai ? Words(value) : value.Split(' ').Select((word, at) => at == 0 ? word : " " + word).ToArray();
            if (words.Length == 0) continue;
            // Use the existing default body target (16 DIP), never the 12-DIP emergency size over art. A lobe of a joined
            // balloon stands on paper beside its neighbours: the smallest size there, and lines that keep to its own lettering.
            bool lobe = regions[index].PassageCount > 1;
            double size = lobe ? Math.Max(12, Math.Ceiling(12 * scaleY)) : Math.Max(16, Math.Ceiling(16 * scaleY));
            var foreground = regionStyles[index].Foreground;
            var bareStyle = regionStyles[index] with { Effect = CaptionEffect.Outline,
                EffectColor = .299 * foreground.R + .587 * foreground.G + .114 * foreground.B < 145 ? Colors.White : Colors.Black, EffectRatio = 0,
                Paint = null, Gradient = null };
            var appearance = CaptionAppearance(bareStyle);
            double pad = Math.Ceiling(size / 8 + 1);
            double MeasureWord(string word) => new FormattedText(word,
                System.Globalization.CultureInfo.GetCultureInfo(thai ? "th-TH" : "en-US"), FlowDirection.LeftToRight,
                new Typeface(appearance.Font, FontStyles.Normal, appearance.Weight, FontStretches.Normal),
                size, appearance.Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;
            double minimum = words.Max(MeasureWord), total = words.Sum(MeasureWord);
            var blockers = sources.Where((_, at) => at != index).Concat(placed).ToArray();
            PlannedCaption? best = null;
            (long Overlap, bool Shifted, double Primary, double Secondary, double Distance) bestCost = (long.MaxValue, true, double.MaxValue, double.MaxValue, double.MaxValue);
            foreach (double width in Enumerable.Range(1, words.Length).Select(lines => Math.Ceiling(Math.Max(minimum, total / lines)))
                         .Append(Math.Ceiling(minimum)).Append(captureBounds.Width * scaleX - 2 * pad).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                workBudget.CheckPlacement();
                var text = new OutlinedTextBlock { FontFamily = appearance.Font, FontWeight = appearance.Weight,
                    FontSize = size, Language = XmlLanguage.GetLanguage(thai ? "th-TH" : "en-US"),
                    Foreground = appearance.Foreground, TextWrapping = TextWrapping.NoWrap,
                    TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var border = new Border { Tag = index, Child = text, Padding = new Thickness(pad) };
                BaseBare(border, text, bareStyle);
                if (!Wrap(text, words, width, Widths(size, appearance.Font, appearance.Weight, thai))) continue;
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                int w = (int)Math.Ceiling((text.DesiredSize.Width + 2 * pad) / scaleX);
                int h = (int)Math.Ceiling((text.DesiredSize.Height + 2 * pad) / scaleY);
                if (w > captureBounds.Width || h > captureBounds.Height) continue;
                int x = source.Left + (source.Width - w) / 2, y = source.Top + (source.Height - h) / 2;
                // Both axes matter: two neighbors can leave only a diagonal opening beside the source.
                var xs = blockers.SelectMany(other => new[] { other.Left - w, other.Right }).Prepend(x)
                    .Select(left => Math.Clamp(left, captureBounds.Left, captureBounds.Right - w))
                    .Where(left => left < source.Right && left + w > source.Left).Distinct();
                var ys = blockers.SelectMany(other => new[] { other.Top - h, other.Bottom }).Prepend(y)
                    .Select(top => Math.Clamp(top, captureBounds.Top, captureBounds.Bottom - h))
                    .Where(top => top < source.Bottom && top + h > source.Top).Distinct();
                foreach (var point in xs.SelectMany(left => ys.Select(top => new Drawing.Point(left, top))))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    workBudget.CheckPlacement();
                    var bounds = new Drawing.Rectangle(point.X, point.Y, w, h);
                    if (!bounds.IntersectsWith(source)) continue;
                    long overlap = blockers.Sum(other => { var intersection = Drawing.Rectangle.Intersect(other, bounds);
                        return (long)intersection.Width * intersection.Height; });
                    var local = bounds; local.Offset(-captureBounds.X, -captureBounds.Y);
                    var own = source; own.Offset(-captureBounds.X, -captureBounds.Y);
                    double art = geometryPixels is null ? 0 : ReadablePlacement.Detail(geometryPixels,
                        captureBounds.Width, captureBounds.Height, local, own) * w * h;
                    var container = sourceCovers[index] is { ClosedContainer: true } closed ? closed.Bounds : source;
                    if (lobe) container.Intersect(Drawing.Rectangle.Inflate(source, (int)(2 * size / scaleX), (int)(2 * size / scaleY)));
                    var inside = Drawing.Rectangle.Intersect(container, bounds);
                    long spill = (long)w * h - (long)inside.Width * inside.Height;
                    bool shifted = point.X != x || point.Y != y;
                    var cost = (overlap, shifted, shifted ? art : spill, shifted ? spill : art,
                        Math.Pow(point.X - x, 2) + Math.Pow(point.Y - y, 2));
                    if (cost.CompareTo(bestCost) >= 0) continue;
                    bestCost = cost;
                    best = new PlannedCaption(border, bounds, size, text.Text);
                }
            }
            if (best is null) continue;
            regionStyles[index] = bareStyle;
            styleNotes[index] += bestCost.Overlap == 0 ? ";local-overflow" : ";local-overflow:unavoidable-text-overlap";
            PlacementTrace?.Invoke($"region={index} local-overflow size={size} bounds={best.Bounds} overlap={bestCost.Overlap} shifted={bestCost.Shifted} lines={best.Text.Replace('\n', '|')}");
            placed.Add(best.Bounds);
            visuals.Add((best.Caption, best.Bounds));
            marginIndices.Remove(index);
            captionCache.Remove(index);
        }

        bool OnPaper(int index, Drawing.Rectangle bounds) => sourceCovers[index] is
            { Plan.Classification: SourceCoverClass.Plain } own && Drawing.Rectangle.Inflate(own.Bounds, 2, 2).Contains(bounds);
        var nearBlackGround = new HashSet<int>();
        var patchContrastPreserved = new HashSet<int>();
        foreach (var (border, bounds) in visuals)
            if (style == SubtitleStyle.Overwrite && border.Tag is int index && border.Child is OutlinedTextBlock text
                && border.Uid != "association-badge")
            {
                bool bare = border.Uid is not ("caption-box" or "caption-rotated" or "caption-stack" or "caption-paper" or "caption-display" or "caption-display-fit")
                    && (border.Uid == "caption-outline" || !OnPaper(index, bounds));
                var bareStyle = regionStyles[index];
                if (bare && backgroundPixels is not null && !bareStyle.ForegroundExplicit && !bareStyle.SourceForegroundQualified)
                {
                    // A new caption has no size yet, and a kept one was measured with room for its outline: both must meet the same ground.
                    if (!text.IsMeasureValid) text.Measure(new Size(bounds.Width * scaleX, bounds.Height * scaleY));
                    int textWidth = Math.Min(bounds.Width, (int)Math.Ceiling(Math.Max(0, text.DesiredSize.Width - text.Padding.Left - text.Padding.Right) / scaleX));
                    int textHeight = Math.Min(bounds.Height, (int)Math.Ceiling(Math.Max(0, text.DesiredSize.Height - text.Padding.Top - text.Padding.Bottom) / scaleY));
                    if (ReadablePlacement.NearBlackGround(Patched(visuals, backgroundPixels, captureBounds, bounds, border),
                            bounds.Width, bounds.Height,
                            new Drawing.Rectangle((bounds.Width - textWidth) / 2, (bounds.Height - textHeight) / 2, textWidth, textHeight)))
                    {
                        bareStyle = bareStyle with { Foreground = Colors.White, EffectColor = Colors.Black };
                        nearBlackGround.Add(index);
                    }
                    else bareStyle = bareStyle with { Foreground = Colors.Black,
                        EffectColor = bareStyle.EffectExplicit ? bareStyle.EffectColor : Colors.White };
                }
                if (backgroundPixels is not null && bareStyle.AutoStyling && bareStyle.SourceForegroundQualified)
                {
                    var ground = border.Background is SolidColorBrush { Color.A: 255 } plate
                        ? .299 * plate.Color.R + .587 * plate.Color.G + .114 * plate.Color.B
                        : ReadablePlacement.Underlay(Patched(visuals, backgroundPixels, captureBounds, bounds, border),
                            bounds.Width, bounds.Height, new Drawing.Rectangle(0, 0, bounds.Width, bounds.Height)).Mean;
                    var shade = (byte)Math.Clamp(Math.Round(ground), 0, 255);
                    var background = Color.FromRgb(shade, shade, shade);
                    if (sourceCovers[index]?.Resolved is ResolvedCover.FallbackSquare square)
                    {
                        var fallback = square.Bounds; fallback.Offset(captureBounds.Location);
                        if (fallback.IntersectsWith(bounds)) background = Colors.White;
                    }
                    var adjusted = CaptionStyles.OnCover(bareStyle, background, regionEvidence[index]?.PatchEvidence == true);
                    if (regionEvidence[index]?.PatchEvidence == true && adjusted.Foreground == bareStyle.Foreground)
                    {
                        patchContrastPreserved.Add(index);
                        adjusted = adjusted with { EffectColor = bareStyle.EffectColor };
                    }
                    if (adjusted != bareStyle)
                    {
                        coverContrast.Add(index);
                        if (!bare)
                        {
                            text.Foreground = CaptionAppearance(adjusted).Foreground;
                            var fittedPadding = text.Padding;
                            text.WithPaint(adjusted);
                            if (border.Uid == "caption-display-fit") text.Padding = fittedPadding;
                            if (!adjusted.EffectExplicit)
                            {
                                if (text.StrokeWidth > 0) text.SetStroke(new SolidColorBrush(adjusted.EffectColor), text.StrokeWidth);
                                if (text.Effect is DropShadowEffect effect)
                                { var corrected = effect.Clone(); corrected.Color = adjusted.EffectColor; corrected.Freeze(); text.Effect = corrected; }
                            }
                        }
                    }
                    bareStyle = adjusted;
                }
                if (bare) BaseBare(border, text, bareStyle);
                // Styling cannot turn an unresolved source cover into bare Thai over the original lettering.
                if (!ResolvedAppliedCover(index) && regions[index].Cover.Parts.Count > 0
                    && regions[index].Cover.Parts.All(part => part.Patch is PatchState.NotNeeded)) border.Background = Brushes.White;
            }
        if (backgroundPixels is not null) EnsureReadable(visuals, backgroundPixels, captureBounds, scaleX, scaleY,
            (index, bounds) => index >= 0 && index < regionStyles.Length && !regionStyles[index].ForegroundExplicit
                && !regionStyles[index].EffectExplicit && !patchContrastPreserved.Contains(index), cancellationToken);

        if (marginIndices.Count > 0)
        {
            foreach (var fallback in canonicalFallbacks)
            {
                marginIndices.RemoveAll(index => fallback.Value.Contains(index));
                marginIndices.Add(fallback.Key);
            }
            var marginValues = translations.Select((value, index) => canonicalValues.GetValueOrDefault(index, value)).ToArray();
            if (TryRenderThaiMargin(captureBounds, masks, sources, marginValues, marginIndices,
                    backgroundPixels!, frame, desktop, scaleX, scaleY, visuals, regionStyles, regions,
                    workBudget, cancellationToken, out int failedMarginIndex, canonicalFallbacks, canonicalByRegion))
            {
                ApplyEmphasis();
                UpdateOutcomes();
                ApplyReveals(captureBounds, sources, marginValues, reveal);
                return;
            }
            throw new SubtitleLayoutException(regionIndex: failedMarginIndex);
        }


        ApplyEmphasis();
        // A plain container cover replaces only its lettering and caption area; surrounding paper stays source pixels.
        if (backgroundPixels is not null)
            for (int v = 0; v < visuals.Count; v++)
            {
                var (border, bounds) = visuals[v];
                if (border.Child is not null || border.Tag is not int index
                    || sourceCovers[index] is not { Plan: { Classification: SourceCoverClass.Plain } plan,
                        Patch: ImageBrush { ImageSource: BitmapSource texture } patch, Resolved: ResolvedCover.Erased }
                    || !ReferenceEquals(border.Background, patch)) continue;
                var needed = plan.ChangedBounds(backgroundPixels, captureBounds.Width, workBudget.SampleBackgroundRow, cancellationToken);
                needed.Offset(captureBounds.Location);
                foreach (var caption in visuals)
                    if (caption.Border.Child is TextBlock && caption.Bounds.IntersectsWith(bounds))
                        needed = needed.IsEmpty ? caption.Bounds : Drawing.Rectangle.Union(needed, caption.Bounds);
                if (needed.IsEmpty) continue;
                needed.Inflate(4, 4);
                var cropped = Drawing.Rectangle.Intersect(bounds, needed);
                if (cropped == bounds || cropped.IsEmpty) continue;
                var brush = new ImageBrush(texture) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(cropped.X - bounds.X, cropped.Y - bounds.Y, cropped.Width, cropped.Height) };
                brush.Freeze();
                visuals[v] = (new Border { Background = brush, Tag = index }, cropped);
            }

        cancellationToken.ThrowIfCancellationRequested();
        UpdateOutcomes();
        // Commit the accepted passages together.
        rollbackCalibration ??= (bodyCalibration, sizeTargets);
        bodyCalibration = nextBodyCalibration;
        sizeTargets = nextSizeTargets;
        rollbackChildren ??= canvas.Children.Cast<UIElement>().ToArray();
        canvas.Children.Clear();
        foreach (var (border, bounds) in visuals)
        {
            border.Width = bounds.Width * scaleX;
            border.Height = bounds.Height * scaleY;
            Canvas.SetLeft(border, (bounds.X - desktop.X) * scaleX);
            Canvas.SetTop(border, (bounds.Y - desktop.Y) * scaleY);
            canvas.Children.Add(border);
        }
        ApplyReveals(captureBounds, sources,
            translations.Select((value, index) => canonicalValues.GetValueOrDefault(index, value)).ToArray(), reveal);

        SourceStyleEvidence?[] PageEvidence() => regionEvidence;
        void UpdateOutcomes()
        {
            CanonicalOutcomes = canonicalOutcomes;
            rollbackOutcomes ??= Outcomes;
            var measured = PageEvidence();
            foreach (var visual in visuals)
                if (visual.Border.Tag is int index && visual.Border.Child is OutlinedTextBlock { Tag: null } text
                    && regionStyles[index].DisplayFit is { Fits: false } fallback)
                    text.Tag = fallback with { Compression = 1, Rotation = 0, Skew = 0, BodyFallback = false,
                        Steps = fallback.Steps.Contains("placement", StringComparison.Ordinal) ? fallback.Steps
                            : fallback.Steps + ";fit-limited:body-floor" };
            Outcomes = Enumerable.Range(0, regions.Count).Select(index => {
                if (withheld.Contains(index)) return new CaptionOutcome("visible-source",
                    withheldReasons[index].StartsWith("title-", StringComparison.Ordinal)
                        || withheldReasons[index].StartsWith("credit-", StringComparison.Ordinal) ? "source-preserved" : "layout-failed",
                    CoverReason: withheldReasons[index],
                    MaskKind: FinalMaskKind(regions[index], measured[index]), MeasuredStyle: measured[index], FaceMatch: appliedProfiles[index].Match);
                if (regions[index].KeepOriginal) return new CaptionOutcome("visible-source", regions[index].KeptReason, CoverReason: regions[index].KeptReason);
                if (!translationReady[index]) return new CaptionOutcome("visible-source", allowMissingTranslations ? "pending" : "incomplete-source",
                    MaskKind: FinalMaskKind(regions[index], measured[index]), MeasuredStyle: measured[index], FaceMatch: appliedProfiles[index].Match);
                // The leader carries the complete passage; this member is an explicit local-placement failure.
                if (passageFollowers.Contains(index)) return new CaptionOutcome("visible-source", "passage-fallback",
                    MaskKind: FinalMaskKind(regions[index], measured[index]), MeasuredStyle: measured[index], FaceMatch: appliedProfiles[index].Match);
                bool pending = deferredAuto.Contains(index) || string.IsNullOrWhiteSpace(translations[index]) && !canonicalByRegion.ContainsKey(index);
                int associatedLeader = canonicalFallbacks.FirstOrDefault(group => group.Value.Contains(index)).Key;
                bool passageMargin = canonicalFallbacks.ContainsKey(associatedLeader) && canonicalFallbacks[associatedLeader].Contains(index)
                    && visuals.Any(visual => Equals(visual.Border.Tag, associatedLeader) && visual.Border.Child is TextBlock
                        && visual.Border.Uid != "association-badge");
                bool caption = passageMargin || visuals.Any(visual => Equals(visual.Border.Tag, index) && visual.Border.Child is TextBlock
                    && visual.Border.Uid != "association-badge");
                // An opaque paper caption over the whole source lettering covers it as well as a separate patch does.
                bool covered = visuals.Any(visual => Equals(visual.Border.Tag, index) && (visual.Border.Child is null
                    || visual.Border.Background is SolidColorBrush { Color.A: 255 } && visual.Bounds.Contains(sources[index])));
                string cover = style != SubtitleStyle.Overwrite ? "not-applicable" : pending ? "pending"
                    : sourceCovers[index] is { Plan: not null, LetteringComplete: false } ? "incomplete-footprint"
                    : !covered ? "unresolved" : sourceCovers[index] is { Plan: not null, LetteringComplete: true }
                        ? "qualified-lettering-covered" : sourceCovers[index]?.Plan is null ? "legacy-neutral" : "incomplete-footprint";
                string placement = pending ? "pending" : !caption ? "unresolved"
                    : passageMargin || marginIndices.Contains(index) ? "margin" : "local";
                var decided = sourceCovers[index] is { } drawn
                    && visuals.Any(visual => Equals(visual.Border.Tag, index) && visual.Border.Child is null) ? drawn.Resolved : null;
                var rendered = visuals.FirstOrDefault(visual => Equals(visual.Border.Tag, passageMargin ? associatedLeader : index)
                    && visual.Border.Child is TextBlock && visual.Border.Uid != "association-badge");
                string branch = "none";
                var evidence = new List<string>();
                if (rendered.Border?.Child is TextBlock text)
                {
                    branch = rendered.Border.Uid switch {
                        "caption-box" or "caption-rotated" or "caption-stack" => "framed",
                        "caption-paper" => "balloon-paper",
                        "caption-outline" or "caption-display" or "caption-display-fit" => "base-bare",
                        _ => OnPaper(index, rendered.Bounds) || placement == "margin" ? "balloon-paper" : "base-bare"
                    };
                    if (captionStyle.AutoStyling)
                    {
                        bool display = rendered.Border.Uid is "caption-display" or "caption-display-fit" || displaySizes.ContainsKey(index);
                        var used = appliedProfiles[index];
                        var expected = CaptionAppearance(used);
                        if (used.SourceForegroundQualified && text.Foreground.ToString() == expected.Foreground.ToString()
                            && text.Foreground.ToString() != CaptionAppearance(captionStyle).Foreground.ToString())
                            evidence.Add("foreground:" + text.Foreground);
                        if (!used.EffectExplicit && (used.EffectColor != captionStyle.EffectColor || used.EffectRatio > 0)
                            && (text.Effect is DropShadowEffect shadow && shadow.Color == used.EffectColor
                                || text is OutlinedTextBlock { Stroke: SolidColorBrush stroke, StrokeWidth: > 0 } && stroke.Color == used.EffectColor))
                            evidence.Add("outline:" + used.EffectColor);
                        if (!used.TypefaceExplicit && text.FontFamily.Source != captionStyle.Typeface)
                            evidence.Add("typeface:" + text.FontFamily.Source);
                        if (!used.WeightExplicit && text.FontWeight != captionStyle.Weight)
                            evidence.Add("weight:" + text.FontWeight);
                        if (display) evidence.Add("display-scale");
                        if (coverContrast.Contains(index)) evidence.Add("cover-contrast");
                        if (evidence.Count > 0) branch = "auto:" + (display ? "display" : branch == "framed"
                            ? "framed-narration" : branch == "balloon-paper" ? "dialogue" : "free");
                    }
                    if (nearBlackGround.Contains(index)) evidence.Add("near-black-ground");
                }
                return new CaptionOutcome(cover, placement, styleNotes[index], decided?.Kind ?? "none", decided?.Cause,
                    decided is not (null or ResolvedCover.None or ResolvedCover.FallbackSquare { Complete: false } or ResolvedCover.Inpainted { Complete: false }), branch,
                    evidence.Count == 0 ? null : string.Join(";", evidence), FinalMaskKind(regions[index], measured[index]), measured[index], appliedProfiles[index].Match,
                    regionStyles[index].DisplayFit);
            }).ToArray();
        }
    }

    // The caller arranges the accepted border first and supplies its already contrast-corrected final profile.
    // A false containment result is an explicit placement failure; do not publish it as a successful style match.
    private static CaptionStyleProfile ApplyPlacedStyle(Border border, OutlinedTextBlock text,
        CaptionStyleProfile requested, CaptionStyleProfile reference, Size borderSlot, out bool contained)
    {
        // The effective child clip must see the final border size while its layout is measured.
        border.Width = borderSlot.Width;
        border.Height = borderSlot.Height;
        text.UpdateLayout();
        // Reapplying paint recreates WPF text runs; reuse the completed placement while its inputs and output survive.
        if (text.PlacedStyle is { } cached && Equals(cached.Key, CacheKey()))
        {
            contained = cached.Contained;
            return cached.Profile;
        }
        // Cached captions retain the layout reference before the first style is applied.
        double size = text.LayoutReference?.Size ?? text.FontSize;
        text.LayoutReference ??= (text.FontFamily, text.FontWeight, text.FontSize, text.BuildTextGeometry().Bounds,
            text.Paint ?? LayerPaint(text.Foreground, text.Stroke as SolidColorBrush,
                text.StrokeWidth, text.Effect as DropShadowEffect));
        var (referenceFont, referenceWeight, _, referenceInk, referencePaint) = text.LayoutReference.Value;
        var padding = text.Padding;
        text.ClearPaint();
        double width = text.ActualWidth, height = text.ActualHeight;
        var originalTransform = text.RenderTransform;
        var originalOrigin = text.RenderTransformOrigin;
        string value = text.Text;
        var breaks = new List<int>();
        double previous = double.NaN, naturalLineHeight = double.NaN;
        if (text.IsArrangeValid && (text.TextWrapping != TextWrapping.NoWrap || !(text.LineHeight > 0) && value.Contains('\n')))
        {
            // TextBlock quantizes natural line advances differently from a separate FormattedText.
            var start = text.ContentStart;
            while (start is not null && start.CompareTo(text.ContentEnd) < 0
                && start.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text)
                start = start.GetNextContextPosition(LogicalDirection.Forward);
            if (start?.GetLineStartPosition(1) is { } nextLine)
                naturalLineHeight = nextLine.GetCharacterRect(LogicalDirection.Forward).Top
                    - start.GetCharacterRect(LogicalDirection.Forward).Top;
            if (text.TextWrapping != TextWrapping.NoWrap)
            foreach (int at in System.Globalization.StringInfo.ParseCombiningCharacters(value))
            {
                if (value[at] is '\r' or '\n') { previous = double.NaN; continue; }
                var bounds = start?.GetPositionAtOffset(at)?.GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
                if (bounds.IsEmpty) continue;
                if (double.IsFinite(previous) && bounds.Top > previous + .5)
                {
                    breaks.Add(at);
                    if (!double.IsFinite(naturalLineHeight)) naturalLineHeight = bounds.Top - previous;
                }
                previous = bounds.Top;
            }
            foreach (int at in breaks.AsEnumerable().Reverse()) value = value.Insert(at, "\n");
        }
        // Layout-owned transforms and accents retain their original character ranges when wrapping is frozen.
        if (breaks.Count > 0 && text.TextEffects is { Count: > 0 } effects)
        {
            var shifted = new TextEffectCollection();
            foreach (var effect in effects)
            {
                var copy = effect.Clone();
                int start = effect.PositionStart, end = start + effect.PositionCount;
                copy.PositionStart += breaks.Count(at => at <= start);
                copy.PositionCount += breaks.Count(at => at > start && at < end);
                shifted.Add(copy);
            }
            text.TextEffects = shifted;
        }
        text.Text = value;
        text.TextWrapping = TextWrapping.NoWrap;
        if (width > 0) text.Width = width;
        if (height > 0) text.Height = height;
        // Keep automatic reference line spacing when the replacement family has different metrics.
        if (!(text.LineHeight > 0) && value.Contains('\n'))
            text.LineHeight = double.IsFinite(naturalLineHeight) ? naturalLineHeight : referenceFont.LineSpacing * size;
        var appearance = CaptionAppearance(requested);
        var wantedPaint = requested.Paint ?? LayerPaint(appearance.Foreground,
            requested.Effect == CaptionEffect.Outline ? new SolidColorBrush(requested.EffectColor) : null,
            requested.Effect == CaptionEffect.Outline ? referencePaint.Inner?.Width * 2 * size ?? Math.Max(1.2, size * .07) : 0,
            appearance.Effect as DropShadowEffect);
        var applied = requested with { Paint = wantedPaint };
        if (TryApply(appearance.Font, requested.Weight, applied)) { contained = true; return Remember(applied, true); }

        if (requested.Weight.ToOpenTypeWeight() >= 700 && requested.Weight != referenceWeight)
        {
            var heavyReference = Abstain(applied with { Typeface = reference.Typeface, Weight = FontWeights.Bold }, "face-outside-slot");
            if (TryApply(referenceFont, FontWeights.Bold, heavyReference)) { contained = true; return Remember(heavyReference, true); }
            // Reuse the body fit's two-point/80% readability floor for a heavier face that narrowly exceeds its slot.
            double floor = Math.Min(size, Math.Max(12, Math.Max(Math.Ceiling(size * .8), size - 2)));
            for (double fitted = Math.Floor(size - 1); fitted >= floor; fitted--)
                if (TryApply(referenceFont, FontWeights.Bold, heavyReference, fitted))
                { contained = true; return Remember(heavyReference, true); }
        }

        // Face metrics may change the ink footprint; retry the reference face before discarding the intended paint.
        applied = Abstain(applied with { Typeface = reference.Typeface, Weight = referenceWeight }, "face-outside-slot");
        if (TryApply(referenceFont, referenceWeight, applied)) { contained = true; return Remember(applied, true); }
        var fallbackPaint = referencePaint;
        // A qualified flat fill can keep its colour without expanding the reference paint envelope.
        if (requested.AutoStyling && requested.SourceForegroundQualified && !requested.ForegroundExplicit
            && wantedPaint is { Start.A: 255, Middle: null, End: null }
            && referencePaint is { Middle: null, End: null, Inner: { Width: > 0, Color.A: 255 } ring }
            && Math.Abs(.299 * (wantedPaint.Start.R - ring.Color.R)
                + .587 * (wantedPaint.Start.G - ring.Color.G) + .114 * (wantedPaint.Start.B - ring.Color.B)) >= 60)
            fallbackPaint = referencePaint with { Start = wantedPaint.Start };
        applied = Abstain(reference with { Weight = referenceWeight, Paint = fallbackPaint,
            Foreground = fallbackPaint.Start, Gradient = fallbackPaint.End is { } lastColor ? (fallbackPaint.Start, lastColor) : null,
            Match = requested.Match }, "paint-outside-slot");
        contained = TryApply(referenceFont, referenceWeight, applied);
        return Remember(contained ? applied : Abstain(applied, "reference-paint-outside-slot"), contained);

        object CacheKey() => (requested, reference, borderSlot, text.BuildTextGeometry(), text.Paint,
            text.Foreground?.ToString(), text.Stroke, text.StrokeWidth, text.Effect, text.Background,
            text.ActualHeight, text.RenderTransform.Value, text.RenderTransformOrigin,
            text.TransformToAncestor(border).TransformBounds(new Rect(0, 0, 1, 1)));

        CaptionStyleProfile Remember(CaptionStyleProfile profile, bool fits)
        {
            text.PlacedStyle = (CacheKey(), profile, fits);
            return profile;
        }

        bool TryApply(FontFamily family, FontWeight weight, CaptionStyleProfile profile, double? fittedSize = null)
        {
            text.ClearPaint();
            text.GlyphOffset = default;
            text.FontFamily = family;
            text.FontWeight = weight;
            text.FontSize = fittedSize ?? size;
            text.Foreground = new SolidColorBrush(profile.Paint!.Start);
            text.SetStroke(null, 0);
            text.WithPaint(profile);
            text.Padding = padding;
            border.Measure(borderSlot);
            border.Arrange(new Rect(border.Parent is Canvas
                ? new Point(Canvas.GetLeft(border), Canvas.GetTop(border)) : new Point(), borderSlot));
            text.UpdateLayout();
            var ink = text.BuildTextGeometry().Bounds;
            if (!referenceInk.IsEmpty && !ink.IsEmpty)
                text.GlyphOffset = new Vector(referenceInk.X + referenceInk.Width / 2 - ink.X - ink.Width / 2,
                    referenceInk.Y + referenceInk.Height / 2 - ink.Y - ink.Height / 2);
            // GlyphOffset affects only the rendered paths; the placed border and line breaks stay invariant.
            System.Diagnostics.Debug.Assert(ReferenceEquals(text.RenderTransform, originalTransform)
                && text.RenderTransformOrigin == originalOrigin);
            var painted = PlacedPaintBounds(text);
            if (painted.IsEmpty) return string.IsNullOrWhiteSpace(text.Text);
            var transformed = text.TransformToAncestor(border).TransformBounds(painted);
            var accepted = new Rect(new Point(), borderSlot);
            var glyphs = text.TransformToAncestor(border).TransformBounds(text.BuildTextGeometry().Bounds);
            if (!accepted.Contains(glyphs) && glyphs.Width <= accepted.Width && glyphs.Height <= accepted.Height
                && text.TransformToAncestor(border).Inverse is { } inverse)
            {
                var shift = inverse.Transform(new Point(Math.Clamp(0, -glyphs.Left, accepted.Right - glyphs.Right),
                    Math.Clamp(0, -glyphs.Top, accepted.Bottom - glyphs.Bottom))) - inverse.Transform(new Point());
                text.GlyphOffset += shift;
                transformed = text.TransformToAncestor(border).TransformBounds(PlacedPaintBounds(text));
                glyphs = text.TransformToAncestor(border).TransformBounds(text.BuildTextGeometry().Bounds);
            }
            bool completeGlyphs = accepted.Contains(glyphs);
            // Preserve the existing antialias allowance for outward paint, never for the glyphs themselves.
            accepted.Inflate(1 / VisualTreeHelper.GetDpi(text).PixelsPerDip, 1 / VisualTreeHelper.GetDpi(text).PixelsPerDip);
            return double.IsFinite(transformed.X) && double.IsFinite(transformed.Y)
                && double.IsFinite(transformed.Width) && double.IsFinite(transformed.Height) && completeGlyphs && accepted.Contains(transformed);
        }

        CaptionPaint LayerPaint(Brush fill, SolidColorBrush? stroke, double strokeWidth, DropShadowEffect? effect)
        {
            Color start = fill is SolidColorBrush solid ? solid.Color : reference.Foreground;
            Color? middle = null, end = null;
            double angle = 90;
            if (fill is LinearGradientBrush gradient && gradient.GradientStops.Count > 0)
            {
                var stops = gradient.GradientStops.OrderBy(stop => stop.Offset).ToArray();
                start = stops[0].Color;
                if (stops.Length > 1) end = stops[^1].Color;
                if (stops.Length == 3) middle = stops[1].Color;
                angle = Math.Atan2(gradient.EndPoint.Y - gradient.StartPoint.Y,
                    gradient.EndPoint.X - gradient.StartPoint.X) * 180 / Math.PI;
            }
            Halo? halo = null;
            if (effect is not null)
            {
                double radians = effect.Direction * Math.PI / 180;
                halo = new Halo(effect.Color, effect.BlurRadius / size, effect.Opacity,
                    Math.Cos(radians) * effect.ShadowDepth / size, -Math.Sin(radians) * effect.ShadowDepth / size);
            }
            return new CaptionPaint(start, middle, end, angle,
                stroke is not null && strokeWidth > 0 ? new Stroke(stroke.Color, strokeWidth / (2 * size)) : null,
                null, effect?.ShadowDepth == 0 ? halo : null, effect?.ShadowDepth > 0 ? halo : null, null,
                fill is SolidColorBrush);
        }

        CaptionStyleProfile Abstain(CaptionStyleProfile profile, string reason)
            => profile with { Match = profile.Match is { } match ? match with {
                Family = profile.Typeface, Weight = profile.Weight.ToOpenTypeWeight(), Distance = null,
                FileSha256 = ThaiFonts.Faces.FirstOrDefault(face => face.Family == profile.Typeface
                    && face.Weight == profile.Weight.ToOpenTypeWeight())?.Sha256,
                AbstainReason = reason, Fit = "fixed-slot-fallback" } : null };
    }

    internal static bool CrossesGreyRule(byte[] pixels, int width, int height, Drawing.Rectangle bounds,
        Drawing.Rectangle source, Action<int> sample, CancellationToken token, byte[]? memo = null)
    {
        // memo: per-page answer for each pixel and direction (0 unknown, 1 not a thin rule, 2 thin rule), so the many
        // candidate boxes tried over the same area sample the page once instead of once per candidate.
        if (memo is not null && memo.Length != 2 * width * height) memo = null;
        bounds.Intersect(new Drawing.Rectangle(7, 7, width - 14, height - 14));
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        int sampled = 0;
        int Shade(int x, int y)
        {
            sampled++;
            int at = (y * width + x) * 4;
            return (pixels[at] + pixels[at + 1] + pixels[at + 2]) / 3;
        }
        try
        {
            foreach (bool vertical in new[] { true, false })
            {
                int first = vertical ? bounds.Left : bounds.Top, last = vertical ? bounds.Right : bounds.Bottom;
                int start = vertical ? bounds.Top : bounds.Left, end = vertical ? bounds.Bottom : bounds.Right;
                int need = Math.Max(Math.Max(40, 2 * Math.Min(source.Width, source.Height)), (end - start) * 6 / 10);
                if (end - start < need) continue;
                for (int across = first; across < last; across++)
                {
                    token.ThrowIfCancellationRequested();
                    if (vertical ? across >= source.Left && across < source.Right : across >= source.Top && across < source.Bottom) continue;
                    int count = 0, span = 0, gap = 0;
                    for (int along = start; along < end; along++)
                    {
                        int key = (vertical ? 0 : width * height) + (vertical ? along * width + across : across * width + along);
                        bool thin;
                        if (memo is not null && memo[key] != 0) thin = memo[key] == 2;
                        else
                        {
                        int At(int offset) => vertical ? Shade(across + offset, along) : Shade(along, across + offset);
                        // Measure the whole thin stroke against both paper flanks, including its antialiased edges.
                        int before = At(-7), after = At(7), ink = At(0), left = 0, right = 0;
                        // Nearby lettering can contaminate a far flank; look for paper between it and the rule.
                        if (Math.Max(before, after) - ink >= 48)
                            for (int offset = 1; offset < 7 && Math.Min(before, after) - ink < 48; offset++)
                            {
                                before = Math.Max(before, At(-offset)); after = Math.Max(after, At(offset));
                            }
                        int paper = Math.Min(before, after);
                        if (paper - ink >= 48)
                        {
                            while (left > -6 && paper - At(left - 1) >= 24) left--;
                            while (right < 6 && paper - At(right + 1) >= 24) right++;
                        }
                        thin = paper - ink >= 48 && right - left < 6;
                        if (memo is not null) memo[key] = (byte)(thin ? 2 : 1);
                        }
                        if (thin)
                        {
                            count++; span += gap + 1; gap = 0;
                            if (count >= need && count >= span * .85) return true;
                        }
                        else if (++gap > 3) { count = span = gap = 0; }
                    }
                }
            }
            return false;
        }
        finally { sample(sampled); }
    }

    // Use the same outward radii, joins and halo offsets as OutlinedTextBlock.DrawLayers.
    private static Rect PlacedPaintBounds(OutlinedTextBlock text)
    {
        var geometry = text.BuildTextGeometry();
        var ink = geometry.Bounds;
        if (ink.IsEmpty || text.Paint is not { } paint) return ink;
        double outer = ((paint.Inner?.Width ?? 0) + (paint.Outer?.Width ?? 0)) * text.FontSize;
        var bounds = outer > 0 ? geometry.GetRenderBounds(Pen(outer)) : ink;
        Extend(paint.Shadow, 0);
        Extend(paint.Glow, outer);
        return bounds;

        Pen Pen(double radius) => new Pen(Brushes.Black, 2 * radius) {
            LineJoin = text.LayerJoin, MiterLimit = 2.5
        };
        void Extend(Halo? halo, double stroke)
        {
            if (halo is null || halo.Opacity <= 0) return;
            var extent = stroke > 0 ? geometry.GetRenderBounds(Pen(stroke)) : ink;
            extent.Inflate(halo.Radius * text.FontSize, halo.Radius * text.FontSize);
            extent.Offset(halo.Dx * text.FontSize, halo.Dy * text.FontSize);
            bounds = Rect.Union(bounds, extent);
        }
    }


    private static Border DisplayCaption(int index, CaptionStyleProfile fitStyle, DisplayFit fittedDisplay,
        Drawing.Rectangle bounds, double scaleX, double scaleY, bool clip = false)
    {
        var appearance = CaptionAppearance(fitStyle);
        var text = new OutlinedTextBlock {
            Text = fittedDisplay.Text, FontFamily = appearance.Font, FontWeight = appearance.Weight,
            FontSize = fittedDisplay.FontSize * scaleY, Foreground = appearance.Foreground, Effect = appearance.Effect,
            Language = XmlLanguage.GetLanguage("th-TH"), TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Center, LineHeight = fittedDisplay.LineHeight is { } lineHeight
                ? lineHeight * scaleY : fittedDisplay.FontSize * scaleY * 1.05,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            ClipToBounds = clip || fittedDisplay.BodyFallback
        }.WithPaint(fitStyle);
        if (!text.HasPaint && fitStyle.Effect == CaptionEffect.Outline)
            text.SetStroke(new SolidColorBrush(fitStyle.EffectColor), Math.Max(1.2, text.FontSize * .07));
        text.Padding = new Thickness(fittedDisplay.PadLeft * scaleX, fittedDisplay.PadTop * scaleY,
            fittedDisplay.PadRight * scaleX, fittedDisplay.PadBottom * scaleY);
        text.Width = fittedDisplay.Width * scaleX; text.Height = fittedDisplay.Height * scaleY;
        var transform = new TransformGroup();
        transform.Children.Add(new TranslateTransform(-fittedDisplay.Ink.X * scaleX - fittedDisplay.Ink.Width * scaleX / 2,
            -fittedDisplay.Ink.Y * scaleY - fittedDisplay.Ink.Height * scaleY / 2));
        transform.Children.Add(new ScaleTransform(fittedDisplay.Compression, 1));
        transform.Children.Add(new SkewTransform(fittedDisplay.Skew, 0));
        transform.Children.Add(new RotateTransform(fittedDisplay.Rotation));
        transform.Children.Add(new TranslateTransform(bounds.Width * scaleX / 2, bounds.Height * scaleY / 2));
        transform.Freeze(); text.RenderTransform = transform; text.Tag = fittedDisplay;
        return new Border { Tag = index, Uid = "caption-display-fit", Background = Brushes.Transparent, Child = text };
    }

    private bool TryRenderVerticalIndex(Drawing.Rectangle capture, IReadOnlyList<TextRegion> regions,
        IReadOnlyList<string> translations, Drawing.Rectangle[] sources, byte[] pixels, Drawing.Rectangle desktop,
        double scaleX, double scaleY, List<(Border Border, Drawing.Rectangle Bounds)> visuals,
        IReadOnlyList<CaptionStyleProfile> regionStyles, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (regions.Count < 12 || regions.Count(region => region.Bounds.Width <= capture.Width / 35
            && region.Bounds.Height >= region.Bounds.Width * 4) < regions.Count * 3 / 4)
            return false;
        var panel = Drawing.Rectangle.FromLTRB(
            Math.Max(capture.Left, sources.Min(source => source.Left) - 80),
            Math.Max(capture.Top, sources.Min(source => source.Top) - 80),
            Math.Min(capture.Right, sources.Max(source => source.Right) + 80),
            Math.Min(capture.Bottom, sources.Max(source => source.Bottom) - 60));
        if (panel.Width < 700 || panel.Height < 500) return false;
        int samples = 0, white = 0;
        for (int y = panel.Top; y < panel.Bottom; y += 24)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = panel.Left; x < panel.Right; x += 24)
            {
                int offset = ((y - capture.Top) * capture.Width + x - capture.Left) * 4;
                if (pixels[offset] >= 232 && pixels[offset + 1] >= 232 && pixels[offset + 2] >= 232) white++;
                samples++;
            }
        }
        if (white < samples * 0.72) return false;

        int title = Enumerable.Range(0, regions.Count).FirstOrDefault(i => regions[i].Text.Contains("目次"), -1);
        var order = Enumerable.Range(0, regions.Count).Where(i => i != title)
            .OrderByDescending(i => sources[i].Left + sources[i].Width / 2).ToArray();
        int split = -1, largestGap = 0;
        for (int i = 5; i <= order.Length - 5; i++)
        {
            int gap = sources[order[i - 1]].Left + sources[order[i - 1]].Width / 2
                - sources[order[i]].Left - sources[order[i]].Width / 2;
            if (gap > largestGap) { largestGap = gap; split = i; }
        }
        if (split < 0 || largestGap < panel.Width / 15) return false;
        int columnWidth = panel.Width / 2 - 28;
        int bodyTop = panel.Top + (title >= 0 ? 80 : 20);
        // Only ink connected to the last recognized row may continue below its bounds; detached ink limits reflow.
        int bodyBottom = panel.Bottom;
        foreach (int index in order.OrderBy(index => sources[index].Bottom))
        {
            var source = sources[index];
            int left = Math.Max(panel.Left, source.Left), right = Math.Min(panel.Right, source.Right);
            int top = Math.Max(capture.Top, source.Bottom);
            if (right <= left || top >= bodyBottom) continue;
            bool Ink(int x, int y)
            {
                int offset = ((y - capture.Top) * capture.Width + x - capture.Left) * 4;
                return pixels[offset] < 232 || pixels[offset + 1] < 232 || pixels[offset + 2] < 232;
            }
            // SourceCover.ContainsLettering likewise ignores 8-connected ink components smaller than four pixels.
            bool HasLettering(int firstX, int firstY)
            {
                Span<Drawing.Point> component = stackalloc Drawing.Point[4];
                component[0] = new Drawing.Point(firstX, firstY);
                int count = 1;
                for (int next = 0; next < count; next++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int x = component[next].X + dx, y = component[next].Y + dy;
                            if (x < left || x >= right || y < top || y >= bodyBottom || !Ink(x, y)) continue;
                            bool seen = false;
                            for (int i = 0; i < count; i++) seen |= component[i].X == x && component[i].Y == y;
                            if (seen) continue;
                            if (count == 3) return true;
                            component[count++] = new Drawing.Point(x, y);
                        }
                return false;
            }
            var previous = new bool[right - left];
            var current = new bool[previous.Length];
            if (top > capture.Top)
                for (int x = left; x < right; x++) previous[x - left] = Ink(x, top - 1);
            for (int y = top; y < bodyBottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Clear(current);
                for (int x = left; x < right;)
                {
                    if (!Ink(x, y)) { x++; continue; }
                    int start = x++;
                    while (x < right && Ink(x, y)) x++;
                    bool connected = false;
                    for (int adjacent = Math.Max(0, start - left - 1);
                        adjacent < Math.Min(previous.Length, x - left + 1); adjacent++)
                        connected |= previous[adjacent];
                    if (!connected)
                    {
                        if (x - start >= 4 || HasLettering(start, y)) { bodyBottom = y; break; }
                        continue;
                    }
                    Array.Fill(current, true, start - left, x - start);
                }
                (previous, current) = (current, previous);
            }
        }
        int rowHeight = (bodyBottom - bodyTop - 12) / Math.Max(split, order.Length - split);
        if (rowHeight < 38) return false;
        var captions = new List<(Border Border, Drawing.Rectangle Bounds)>();
        for (int position = -1; position < order.Length; position++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int i = position < 0 ? title : order[position];
            if (i < 0 || string.IsNullOrWhiteSpace(translations[i])) continue;
            if (i == title && regionStyles[i].DisplayFit is { Fits: true } fit)
            {
                var footprint = fit.Footprint;
                var fittedBounds = Drawing.Rectangle.FromLTRB((int)Math.Floor(footprint.Left) + capture.Left,
                    (int)Math.Floor(footprint.Top) + capture.Top, (int)Math.Ceiling(footprint.Right) + capture.Left,
                    (int)Math.Ceiling(footprint.Bottom) + capture.Top);
                captions.Add((DisplayCaption(i, regionStyles[i], fit, fittedBounds, scaleX, scaleY), fittedBounds));
                continue;
            }
            string value = title == i ? "สารบัญ" : SafeThaiTranslation(translations[i]);
            var appearance = CaptionAppearance(regionStyles[i]);
            var box = position < 0
                ? new Drawing.Rectangle(panel.Left + 20, panel.Top + 10, panel.Width - 40, 58)
                : new Drawing.Rectangle(panel.Left + (position < split ? panel.Width / 2 + 8 : 20),
                    bodyTop + (position < split ? position : position - split) * rowHeight,
                    columnWidth, rowHeight);
            TextBlock? text = null;
            foreach (double fontSize in position < 0 ? new[] { 24d } : new[] { 18d, 17d, 16d, 15d, 14d, 13d, 12d })
            {
                var candidate = new OutlinedTextBlock { FontFamily = appearance.Font, FontWeight = appearance.Weight,
                    FontSize = fontSize, Language = XmlLanguage.GetLanguage("th-TH"),
                    Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                    TextAlignment = position < 0 ? TextAlignment.Center : TextAlignment.Left }.WithPaint(regionStyles[i]);
                double width = (box.Width - 16) * scaleX;
                if (!WrapWords(candidate, ThaiWords(value), width,
                        cancellationToken: cancellationToken)) continue;
                candidate.Measure(new Size(width, double.PositiveInfinity));
                if (candidate.DesiredSize.Height <= (box.Height - 4) * scaleY) { text = candidate; break; }
            }
            if (text is null) return false;
            box.Width = Math.Min(box.Width, (int)Math.Ceiling(text.DesiredSize.Width / scaleX) + 16);
            captions.Add((new Border { Tag = i, Background = CaptionBacking(regionStyles[i], Brushes.Transparent),
                Padding = new Thickness(8 * scaleX, 2 * scaleY, 8 * scaleX, 2 * scaleY), Child = text }, box));
        }

        // Per-region erasers own the Japanese; an index-wide fill would erase unrecognized page numbers.
        visuals.Add((new Border { Uid = "index-panel", Background = Brushes.Transparent, Child = new Grid() }, panel));
        foreach (var source in sources.Where(source => source.Bottom > panel.Bottom))
        {
            var tail = Drawing.Rectangle.Intersect(capture, Drawing.Rectangle.FromLTRB(
                source.Left - 24, panel.Bottom, source.Right + 24, source.Bottom + 8));
            if (tail.Width > 0 && tail.Height > 0)
                visuals.Add((new Border { Uid = "index-tail", Background = Brushes.Transparent, Child = new Grid() }, tail));
        }
        visuals.AddRange(captions);
        rollbackChildren ??= canvas.Children.Cast<UIElement>().ToArray();
        canvas.Children.Clear();
        foreach (var (border, box) in visuals)
        {
            border.Width = box.Width * scaleX;
            border.Height = box.Height * scaleY;
            Canvas.SetLeft(border, (box.X - desktop.X) * scaleX);
            Canvas.SetTop(border, (box.Y - desktop.Y) * scaleY);
            canvas.Children.Add(border);
        }
        return true;
    }

    private bool TryRenderThaiMargin(Drawing.Rectangle capture, Drawing.Rectangle[] masks,
        Drawing.Rectangle[] sources, IReadOnlyList<string> translations, IReadOnlyList<int> overflow, byte[] pixels,
        BitmapSource? frame, Drawing.Rectangle desktop, double scaleX, double scaleY,
        List<(Border Border, Drawing.Rectangle Bounds)> visuals,
        IReadOnlyList<CaptionStyleProfile> regionStyles, IReadOnlyList<TextRegion> regions,
        RenderWorkBudget workBudget, CancellationToken cancellationToken, out int failedIndex,
        IReadOnlyDictionary<int, int[]>? canonicalGroups = null,
        IReadOnlyDictionary<int, CanonicalPassageResult>? canonicalOwners = null, bool dryRun = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        failedIndex = overflow[0];
        var margins = PlainMarginsForFrame(capture, masks, pixels, frame, workBudget, cancellationToken);
        if (margins.Length == 0) return false;
        // PlainMarginsForFrame already checks every pixel with BackgroundBrush before accepting a margin.
        var placed = new List<(Border Border, Drawing.Rectangle Bounds)>();
        var readingOrder = overflow
            .OrderByDescending(i => sources[i].Left + sources[i].Width / 2)
            .ThenBy(i => sources[i].Top).ToArray();
        var numbers = Enumerable.Range(0, sources.Length)
            .OrderByDescending(i => sources[i].Left + sources[i].Width / 2)
            .ThenBy(i => sources[i].Top)
            .Select((sourceIndex, rank) => (sourceIndex, number: rank + 1))
            .ToDictionary(pair => pair.sourceIndex, pair => pair.number);
        int furthestFailure = -1;
        foreach (double fontSize in new[] { 18d, 16d, 14d, 12d })
        // ponytail: fill columns by measured height; arbitrary obstacle packing needs a richer layout.
        foreach (int firstColumn in Enumerable.Range(0, margins.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            placed.Clear();
            int[] tops = margins.Select(margin => visuals
                .Where(visual => visual.Border.Child is TextBlock && margin.IntersectsWith(visual.Bounds))
                .Select(visual => visual.Bounds.Bottom + 1).DefaultIfEmpty(margin.Top).Max()).ToArray();
            bool fits = true;
            int column = firstColumn;
            int orderIndex;
            for (orderIndex = 0; orderIndex < readingOrder.Length; orderIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int i = readingOrder[orderIndex];
                var appearance = CaptionAppearance(regionStyles[i]);
                var margin = margins[column];
                string value = canonicalOwners?.ContainsKey(i) == true ? translations[i] : SafeThaiTranslation(translations[i]);
                if (value.Length > MaxCaptionLength) { failedIndex = i; return false; }
                string translation = $"{numbers[i]}. {value}";
                var text = new OutlinedTextBlock {
                    Text = translation, FontFamily = appearance.Font, FontWeight = appearance.Weight,
                    FontSize = fontSize, Language = XmlLanguage.GetLanguage("th-TH"),
                    Foreground = appearance.Foreground, Effect = appearance.Effect, Padding = appearance.Padding,
                    TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Left
                }.WithPaint(regionStyles[i]);
                double insetX = 6 * scaleX, insetY = scaleY;
                double contentWidth = margin.Width * scaleX - insetX * 2;
                var key = (translation, fontSize, GlyphWidth(text, contentWidth), appearance.Font.Source, appearance.Weight);
                if (!wrappedCache.TryGetValue(key, out string? wrapped))
                {
                    wrapped = WrapWords(text, ThaiWords(translation, canonicalOwners?.TryGetValue(i, out var owner) == true
                        && !owner.ProtectedTargetUnits.IsDefault ? owner.ProtectedTargetUnits : null), contentWidth,
                        cancellationToken: cancellationToken) ? text.Text : null;
                    wrappedCache[key] = wrapped;
                }
                if (wrapped is null) { fits = false; break; }
                text.Text = wrapped;
                text.Measure(new Size(contentWidth, double.PositiveInfinity));
                int height = (int)Math.Ceiling((text.DesiredSize.Height + insetY * 2) / scaleY);
                if (tops[column] + height > margin.Bottom)
                {
                    if (++column < margins.Length) { orderIndex--; continue; }
                    fits = false;
                    break;
                }
                var bounds = new Drawing.Rectangle(margin.Left, tops[column], margin.Width, height);
                if (visuals.Any(visual => visual.Border.Child is TextBlock
                    && visual.Bounds.IntersectsWith(bounds))) { fits = false; break; }
                placed.Add((new Border { Tag = i, Background = CaptionBacking(regionStyles[i], Brushes.White),
                    Padding = new Thickness(insetX, insetY, insetX, insetY), Child = text }, bounds));
                tops[column] += height + 1;
            }
            if (!fits)
            {
                // Preserve the captions that fit in the best attempt; retry without its actual overflow.
                if (orderIndex > furthestFailure) { furthestFailure = orderIndex; failedIndex = readingOrder[orderIndex]; }
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var badges = new List<(Border Border, Drawing.Rectangle Bounds)>();
            foreach (int leader in readingOrder)
            foreach (int i in canonicalGroups?.GetValueOrDefault(leader) ?? new[] { leader })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = sources[i];
                var badge = Badge(numbers[leader], i);
                var badgePosition = PlaceBadge(source, capture,
                    visuals.Concat(badges).Where(item => item.Border.Uid == "association-badge").Select(item => item.Bounds).ToArray());
                if (badgePosition is not { } badgeBounds) { fits = false; failedIndex = i; break; }
                badges.Add((badge, badgeBounds));
            }
            if (!fits) continue;
            if (dryRun) return true;
            foreach (var (badge, badgeBounds) in badges)
            {
                int i = (int)badge.Tag;
                if (readingOrder.Contains(i) && captionCache.TryGetValue(i, out var cached))
                {
                    var marginCaption = placed.Single(item => Equals(item.Border.Tag, i));
                    captionCache[i] = cached with { Caption = marginCaption.Border, Bounds = marginCaption.Bounds,
                        Badge = badge, BadgeBounds = badgeBounds, FontSize = fontSize,
                        DisplayText = ((TextBlock)marginCaption.Border.Child).Text };
                }
            }
            visuals.AddRange(placed);
            visuals.AddRange(badges);
            rollbackChildren ??= canvas.Children.Cast<UIElement>().ToArray();
            canvas.Children.Clear();
            foreach (var (border, bounds) in visuals) canvas.Children.Add(Positioned(border, bounds));
            return true;
        }
        return false;

        Border Positioned(Border border, Drawing.Rectangle bounds)
        {
            border.Width = bounds.Width * scaleX;
            border.Height = bounds.Height * scaleY;
            Canvas.SetLeft(border, (bounds.X - desktop.X) * scaleX);
            Canvas.SetTop(border, (bounds.Y - desktop.Y) * scaleY);
            return border;
        }
    }

    private Drawing.Rectangle[] PlainMarginsForFrame(Drawing.Rectangle capture, Drawing.Rectangle[] masks,
        byte[] pixels, BitmapSource? frame, RenderWorkBudget workBudget, CancellationToken cancellationToken)
    {
        if (frame?.IsFrozen == true && plainMargins is not null && plainMarginMasks is not null
            && plainMarginCapture == capture && plainMarginMasks.SequenceEqual(masks))
            return plainMargins;

        var margins = SubtitleLayout.FindPlainMargins(capture, masks, pixels, cancellationToken,
            candidate => BackgroundBrush(candidate, Drawing.Rectangle.Empty, capture, pixels, null,
                SubtitleStyle.Overwrite, null, null, null, workBudget, cancellationToken) is not null);
        if (frame?.IsFrozen == true)
        {
            plainMarginCapture = capture;
            plainMarginMasks = (Drawing.Rectangle[])masks.Clone();
            plainMargins = margins;
        }
        else plainMarginMasks = plainMargins = null;
        return margins;
    }

    private static readonly Lazy<string[]> InstalledFamilies = new(() => Fonts.SystemFontFamilies.Select(font => font.Source).ToArray());

    private static Drawing.Rectangle BadgeBounds(Drawing.Rectangle source) => new(source.Left, source.Top,
        Math.Min(source.Width, 24), Math.Min(source.Height, 24));

    internal static Drawing.Rectangle? PlaceBadge(Drawing.Rectangle source, Drawing.Rectangle capture,
        Drawing.Rectangle[] reserved)
    {
        var anchor = BadgeBounds(source);
        if (capture.Contains(anchor) && !reserved.Any(anchor.IntersectsWith)) return anchor;
        return SubtitleLayout.Place(source, anchor.Size, capture, reserved, false, 1)
            ?? SubtitleLayout.Place(source, anchor.Size, capture, reserved, true, 1);
    }

    private static Border Badge(int number, int sourceIndex)
    {
        var text = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), FontSize = 11,
            FontWeight = FontWeights.Bold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        return new Border { Tag = sourceIndex, Uid = "association-badge",
            Background = new SolidColorBrush(Color.FromRgb(35, 75, 120)), CornerRadius = new CornerRadius(8),
            Child = text, IsHitTestVisible = false };
    }

    // Whatever placed a see-through caption, the reader sees it over the page as patched: measure exactly that and fix
    // what does not read: bare text inverted to the ground (see Bare), with a heavier outline on busy art or a steep gradient.
    // Horizontal Thai reads as a block at least as wide as tall; copying the shape of vertical Japanese columns squeezed
    // it into two or three letters a line. A wide source keeps its own shape.
    // Japanese chapter headings: 第3話, 第十二章, 第2回, 第1巻, その一, or a bare 3話 followed by its title quote
    // (3話「甘くないあの頃と」); an opening quote or space may precede them. 3話目 in dialogue is not one.
    internal static readonly System.Text.RegularExpressions.Regex ChapterHeading = SourceStyleCache.ChapterHeading;

    private static double TargetRatio(Drawing.Rectangle source) => Math.Max(1, (double)source.Width / Math.Max(1, source.Height));

    private static void EnsureReadable(List<(Border Border, Drawing.Rectangle Bounds)> visuals, byte[] pixels,
        Drawing.Rectangle capture, double scaleX, double scaleY, Func<int, Drawing.Rectangle, bool> automatic, CancellationToken cancellationToken)
    {
        foreach (var (border, bounds) in visuals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (border.Child is not TextBlock text || border.Tag is not int owner || border.Uid == "association-badge"
                || border.Background is ImageBrush || border.Uid is "caption-outline" or "caption-display" or "caption-display-fit"
                || !automatic(owner, bounds)) continue;
            static double Luma(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            // Source colours are copied from the lettering, but the caption may sit on other ground: on its own plate,
            // in its balloon or in a box, a fill that vanishes into the ground becomes black or white with the opposite
            // outline (no white-on-white, no black-on-black).
            bool plate = border.Background is SolidColorBrush { Color.A: > 0 };
            if (plate || automatic(owner, bounds))
            {
                double ground;
                if (border.Background is SolidColorBrush { Color: { A: > 0 } fill }) ground = Luma(fill);
                else
                {
                    var paper = Drawing.Rectangle.Intersect(bounds, capture);
                    if (paper.Width < 4 || paper.Height < 4) continue;
                    ground = ReadablePlacement.Underlay(Patched(visuals, pixels, capture, paper, border), paper.Width, paper.Height,
                        new Drawing.Rectangle(0, 0, paper.Width, paper.Height)).Mean;
                }
                // Only a fill that vanishes is replaced; dark lettering on mid-grey paper is the source style and stays.
                var paint = (text as OutlinedTextBlock)?.Paint;
                bool vanishes = paint is not null
                    ? Math.Abs(Luma(paint.Start) - ground) < 60
                        || paint.Middle is { } middle && Math.Abs(Luma(middle) - ground) < 60
                        || paint.End is { } end && Math.Abs(Luma(end) - ground) < 60
                    : text.Foreground is SolidColorBrush current && Math.Abs(Luma(current.Color) - ground) < 60;
                if (!vanishes)
                {
                    // The mean of the box hides a corner of dark art under the end of a row: such text gets the outline of free lettering.
                    if (!plate && paint is null && text.Effect is null && text is OutlinedTextBlock plain
                        && text.Foreground is SolidColorBrush ink && capture.Contains(bounds))
                    {
                        bool crosses = CrossesOwnTone(border, plain, ink.Color,
                            Patched(visuals, pixels, capture, bounds, border), bounds, scaleX, scaleY);
                        plain.SetStroke(crosses ? Luma(ink.Color) < 145 ? Brushes.White : Brushes.Black : null, crosses ? plain.FontSize * .25 : 0);
                    }
                    continue;
                }
                bool darkGround = ground < 128;
                text.Foreground = darkGround ? Brushes.White : Brushes.Black;
                if (plate) text.Effect = null;
                else
                {
                    var edge = new DropShadowEffect { Color = darkGround ? Colors.Black : Colors.White, BlurRadius = 4, ShadowDepth = 0, Opacity = 1 };
                    edge.Freeze();
                    text.Effect = edge;
                }
                if (text is OutlinedTextBlock layered) layered.ApplyReadability();
                continue;
            }
        }
    }

    // Whether glyphs cross an edge of art that comes near their own tone.
    private static bool CrossesOwnTone(Border border, OutlinedTextBlock text, Color ink, byte[] under, Drawing.Rectangle bounds,
        double scaleX, double scaleY)
    {
        double tone = .299 * ink.R + .587 * ink.G + .114 * ink.B;
        bool near = false;
        for (int at = 0; at < under.Length && !near; at += 4)
            near = Math.Abs(tone - (.299 * under[at + 2] + .587 * under[at + 1] + .114 * under[at])) < 60;
        if (!near) return false;
        var slot = new Size(bounds.Width * scaleX, bounds.Height * scaleY);
        border.Measure(slot);
        border.Arrange(new Rect(border.Parent is Canvas
            ? new Point(Canvas.GetLeft(border), Canvas.GetTop(border)) : new Point(), slot));
        var glyphs = new GeometryGroup { Transform = (Transform)text.TransformToAncestor(border) };
        glyphs.Children.Add(text.BuildTextGeometry());
        return CaptionStyles.StructuralInterference(under, bounds.Width, bounds.Height, glyphs, scaleX, scaleY, ink);
    }

    private static void BaseBare(Border border, OutlinedTextBlock text, CaptionStyleProfile style)
    {
        var appearance = CaptionAppearance(style);
        text.Foreground = appearance.Foreground;
        text.Effect = style.Effect == CaptionEffect.Outline ? null : appearance.Effect;
        double stroke = style.Effect == CaptionEffect.Outline
            ? text.FontSize * (style.EffectRatio > 0 ? Math.Min(style.EffectRatio * 2, .25) : .25) : 0;
        text.Padding = new Thickness(text.Padding.Left, stroke / 2, text.Padding.Right, stroke / 2);
        text.SetStroke(stroke > 0 ? new SolidColorBrush(style.EffectColor) : null, stroke);
        border.Effect = null;
        border.Background = Brushes.Transparent;
        border.BorderThickness = new Thickness(0);
        border.CornerRadius = new CornerRadius(0);
        border.Uid = "caption-outline";
        text.WithPaint(style);
    }

    // The page as the reader will see it inside area (screen coordinates): capture pixels with every cover patch drawn
    // before stopAt painted over them, in order. Bgra32, area-sized.
    private static byte[] Patched(List<(Border Border, Drawing.Rectangle Bounds)> visuals, byte[] pixels,
        Drawing.Rectangle capture, Drawing.Rectangle area, Border? stopAt = null)
    {
        int w = area.Width, h = area.Height;
        var under = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(pixels, ((area.Y - capture.Y + y) * capture.Width + area.X - capture.X) * 4, under, y * w * 4, w * 4);
        foreach (var (cover, coverBounds) in visuals)
        {
            if (ReferenceEquals(cover, stopAt)) break;
            if (cover.Child is not null || !coverBounds.IntersectsWith(area)) continue;
            var overlap = Drawing.Rectangle.Intersect(coverBounds, area);
            if (cover.Background is SolidColorBrush { Color: var fill })
            {
                for (int y = overlap.Top; y < overlap.Bottom; y++)
                    for (int x = overlap.Left; x < overlap.Right; x++)
                        Blend(under, ((y - area.Y) * w + x - area.X) * 4, fill.B, fill.G, fill.R, fill.A);
            }
            else if (cover.Background is ImageBrush { ImageSource: BitmapSource texture, ViewboxUnits: BrushMappingMode.RelativeToBoundingBox } brush
                     && brush.Viewbox == new Rect(0, 0, 1, 1) && texture.PixelWidth == coverBounds.Width && texture.PixelHeight == coverBounds.Height)
            {
                var source = texture.Format == PixelFormats.Bgra32 || texture.Format == PixelFormats.Pbgra32 ? texture
                    : new FormatConvertedBitmap(texture, PixelFormats.Bgra32, null, 0);
                var strip = new byte[overlap.Width * overlap.Height * 4];
                source.CopyPixels(new Int32Rect(overlap.X - coverBounds.X, overlap.Y - coverBounds.Y, overlap.Width, overlap.Height),
                    strip, overlap.Width * 4, 0);
                bool premultiplied = source.Format == PixelFormats.Pbgra32;
                for (int y = 0; y < overlap.Height; y++)
                    for (int x = 0; x < overlap.Width; x++)
                    {
                        int at = (y * overlap.Width + x) * 4;
                        byte alpha = strip[at + 3];
                        if (premultiplied && alpha > 0)
                            for (int c = 0; c < 3; c++) strip[at + c] = (byte)Math.Min(255, strip[at + c] * 255 / alpha);
                        Blend(under, ((overlap.Y - area.Y + y) * w + overlap.X - area.X + x) * 4, strip[at], strip[at + 1], strip[at + 2], alpha);
                    }
            }
            else if (cover.Background is { } background)
            {
                // Delivered covers can be cropped images or composite drawings; sample the brush the reader sees.
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                    drawing.DrawRectangle(background, null, new Rect(coverBounds.X - overlap.X, coverBounds.Y - overlap.Y,
                        coverBounds.Width, coverBounds.Height));
                var rendered = new RenderTargetBitmap(overlap.Width, overlap.Height, 96, 96, PixelFormats.Pbgra32);
                rendered.Render(visual);
                var strip = new byte[overlap.Width * overlap.Height * 4];
                rendered.CopyPixels(strip, overlap.Width * 4, 0);
                for (int y = 0; y < overlap.Height; y++)
                    for (int x = 0; x < overlap.Width; x++)
                    {
                        int from = (y * overlap.Width + x) * 4;
                        int to = ((overlap.Y - area.Y + y) * w + overlap.X - area.X + x) * 4;
                        for (int channel = 0; channel < 3; channel++)
                            under[to + channel] = (byte)Math.Min(255,
                                under[to + channel] * (255 - strip[from + 3]) / 255 + strip[from + channel]);
                    }
            }
        }
        return under;

        static void Blend(byte[] target, int at, byte b, byte g, byte r, byte alpha)
        {
            target[at] = (byte)((target[at] * (255 - alpha) + b * alpha) / 255);
            target[at + 1] = (byte)((target[at + 1] * (255 - alpha) + g * alpha) / 255);
            target[at + 2] = (byte)((target[at + 2] * (255 - alpha) + r * alpha) / 255);
        }
    }

    private static Brush? CaptionBacking(CaptionStyleProfile style, Brush? acceptedBackground)
    {
        if (style.Effect != CaptionEffect.None || !style.ForegroundExplicit) return acceptedBackground;
        // Existing placement/cover checks already accepted this caption rectangle.
        return 0.299 * style.Foreground.R + 0.587 * style.Foreground.G + 0.114 * style.Foreground.B < 145
            ? Brushes.White : Brushes.Black;
    }

    private static (FontFamily Font, FontWeight Weight, Brush Foreground, Effect? Effect, Thickness Padding)
        CaptionAppearance(CaptionStyleProfile style, Color? background = null)
    {
        style = CaptionStyles.OnBackground(style, background);
        Brush foreground = style.Gradient is { } pair && !style.ForegroundExplicit
            ? new LinearGradientBrush(pair.Top, pair.Bottom, 90) : new SolidColorBrush(style.Foreground);
        foreground.Freeze();
        // A measured source halo sets the glow radius; the same radius pads the block so fitting sees the painted extent.
        double glow = style.EffectRatio > 0 ? Math.Clamp(style.EffectRatio * 36, 2, 4.5) : 2;
        Effect? effect = style.Effect switch
        {
            CaptionEffect.Outline => new DropShadowEffect {
                Color = style.EffectColor, BlurRadius = glow, ShadowDepth = 0, Opacity = 1
            },
            CaptionEffect.Shadow => new DropShadowEffect {
                Color = style.EffectColor, BlurRadius = 3, ShadowDepth = 1, Opacity = 1
            },
            _ => null
        };
        effect?.Freeze();
        var padding = style.Effect == CaptionEffect.Outline && style.EffectRatio > 0 ? new Thickness(Math.Ceiling(glow)) : new Thickness();
        return (ThaiFonts.Family(style.Typeface), style.Weight, foreground, effect, padding);
    }

    private static string SafeThaiTranslation(string value)
    {
        static bool IsJapanese(char character) => (character is >= '\u3040' and <= '\u30ff'
            or >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff') && !char.IsPunctuation(character);
        bool removedJapanese = value.Any(IsJapanese);
        var text = new string(value.Where(character => !IsJapanese(character)).ToArray()).Trim();
        return text.Length > 0 && (text.Any(char.IsLetterOrDigit) || !removedJapanese)
            ? text : "\u0e41\u0e1b\u0e25\u0e44\u0e21\u0e48\u0e2a\u0e33\u0e40\u0e23\u0e47\u0e08";
    }

    internal static IEnumerable<double> CaptionFontSizes()
    {
        for (double size = 24; size >= 8; size -= 1) yield return size;
    }

    internal static string[] ThaiWords(string value, IReadOnlyList<string>? protectedUnits = null, bool allowCompoundBreaks = false)
    {
        using var timing = MeasuredWork?.Time("thaiWords");
        if (MeasuredWork is { } work) work.ThaiWordCalls++;
        const int IcuWordBreakIterator = 1;
        const int IcuBreakDone = -1;
        const int IcuWordStatusMinimum = 100;
        if (value.Length == 0) return [value];
        GCHandle pinned = default;
        nint iterator = 0;
        try
        {
            pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
            int status = 0;
            // Supported Windows versions ship ICU; negative status codes are success warnings.
            iterator = IcuBreakOpen(IcuWordBreakIterator, "th", pinned.AddrOfPinnedObject(), value.Length, ref status);
            if (iterator == 0 || status > 0) return [value];

            var breakPositions = StringInfo.ParseCombiningCharacters(value).ToHashSet();
            // ICU and Uniscribe both split compounds into their parts (เผย|แพร่, ตัว|เอง, ครอง|ราชย์, เหมาะ|สม); Windows' own
            // Thai dictionary keeps them whole, so no line break falls inside one of its words.
            var dictionaryWords = WindowsThaiWords(value).ToArray();
            var wordEnds = dictionaryWords.Select(word => word.End).ToHashSet();
            var glued = allowCompoundBreaks ? new HashSet<int>()
                : dictionaryWords.SelectMany(word => Enumerable.Range(word.Start + 1, word.End - word.Start - 1)).ToHashSet();
            // ICU's Thai dictionary sometimes cuts inside a syllable (แล้วก|ลับ, วา|ดมัง). Its break stands where Uniscribe's
            // dictionary or the spelling's own syllables agree (ความ|สามารถ, ซา|รา|เมะ), never where both reject it.
            var agreed = UniscribeSoftBreaks(value);
            if (agreed is not null)
            {
                var syllables = SyllableBreaks(value);
                // A syllable break a letter or two from Uniscribe's word break is ICU misreading a name (ดูเหมือ|นว่าเร|นก็);
                // Uniscribe's break replaces it (below, once ICU's own breaks are known).
                breakPositions.RemoveWhere(at => !agreed.Contains(at)
                    && (!syllables.Contains(at) || agreed.Any(word => word != 0 && Math.Abs(word - at) <= 2)));
            }
            // The repeat mark ๆ belongs to the word before it, even after a space (ตรง ๆ).
            breakPositions.RemoveWhere(at => at < value.Length && value[at] == 'ๆ');
            var tiers = ThaiWordSegmenter.Tiers(value);
            var heads = new List<int>();
            // ponytail: protect observed common-word splits (both dictionaries cut ต่อ|ไป, มัง|งะ); other gaps remain.
            foreach (string particle in new[] { "เหรอ", "ดังนั้น", "ต่อไป", "มังงะ", "โอตาคุ", "มัธยมปลาย", "ตามตรง", "ฝ่าบาท" })
            for (int at = value.IndexOf(particle, StringComparison.Ordinal); at >= 0;
                 at = value.IndexOf(particle, at + particle.Length, StringComparison.Ordinal))
            {
                int end = at + particle.Length;
                // Where the dictionaries glue the word's head to the word before (ทำมัง|งะ), LATTE's word boundary sets it off.
                bool head = !breakPositions.Contains(at) && tiers?[at] == ThaiWordSegmenter.LongBoundary;
                if (!head && !breakPositions.Contains(at) || end < value.Length && !breakPositions.Contains(end)) continue;
                if (head) { breakPositions.Add(at); heads.Add(at); }
                for (int inside = at + 1; inside < end; inside++) breakPositions.Remove(inside);
            }
            const string numbers = @"(?:\p{Nd}+(?:[.,:/\-]\p{Nd}+)*|(?:ศูนย์|หนึ่ง|สอง|ยี่|สาม|สี่|ห้า|หก|เจ็ด|แปด|เก้า|สิบ|ร้อย|พัน|หมื่น|แสน|ล้าน|เอ็ด)+)";
            const string units = @"(?:กิโลเมตร|เซนติเมตร|มิลลิเมตร|เมตร|กิโลกรัม|กรัม|บาท|ปี|เดือน|วัน|ชั่วโมง|นาที|วินาที|คน|ครั้ง|ชิ้น|เปอร์เซ็นต์|%|จุด|เท่า|สัปดาห์|ศตวรรษ|ชั้น|ข้อ|รอบ|เล่ม|มกราคม|กุมภาพันธ์|มีนาคม|เมษายน|พฤษภาคม|มิถุนายน|กรกฎาคม|สิงหาคม|กันยายน|ตุลาคม|พฤศจิกายน|ธันวาคม)";
            foreach (Match match in Regex.Matches(value, @"(?:พี่|น้อง|ลูก|หลาน)(?:ชาย|สาว)|ตั้งแต่|[A-Za-z][A-Za-z0-9_-]*|(?<number>" + numbers + @")(?<unit>\s*" + units + @")?"))
            {
                var number = match.Groups["number"];
                var unit = match.Groups["unit"];
                int end = match.Index + match.Length;
                bool complete = end == value.Length || char.IsWhiteSpace(value[end]) || char.IsPunctuation(value[end])
                    || wordEnds.Contains(end);
                int protectedEnd = number.Success && (!unit.Success || !complete) ? number.Index + number.Length : end;
                breakPositions.RemoveWhere(at => at > match.Index && at < protectedEnd);
            }
            foreach (string unit in protectedUnits ?? Array.Empty<string>())
                for (int at = value.IndexOf(unit, StringComparison.Ordinal); at >= 0;
                     at = value.IndexOf(unit, at + unit.Length, StringComparison.Ordinal))
                    breakPositions.RemoveWhere(inside => inside > at && inside < at + unit.Length);
            // LATTE: never inside a morpheme (graders' splits had no accepted break there); its softer tiers are BreakPenalty costs.
            // A caption that is one morpheme alone (a title, name or sound like โค|ชิกิ, โอ|ซาก้า) may still stack by syllable,
            // as its vertical source does, instead of shrinking onto one line.
            bool stack = ThaiWordSegmenter.OneMorpheme(value);
            if (!stack && tiers is not null)
                breakPositions.RemoveWhere(at => at > 0 && at < value.Length && tiers[at] == ThaiWordSegmenter.InsideMorpheme);
            // A consonant silenced by the thanthakhat closes the syllable before it; it never opens a line (ฮัม|ม์, คัน|ท์คู).
            breakPositions.RemoveWhere(at => at > 0 && Silenced(value, at));
            var starts = new List<int> { 0 };
            int previous = IcuBreakFirst(iterator);
            bool sawWord = false;
            var dropped = new List<int>();
            for (int end; (end = IcuBreakNext(iterator)) != IcuBreakDone; previous = end)
            {
                if (previous < 0 || end <= previous || end > value.Length) return [value];
                if (IcuBreakRuleStatus(iterator) < IcuWordStatusMinimum) continue;
                if (sawWord && previous > 0 && breakPositions.Contains(previous)) { if (!glued.Contains(previous)) starts.Add(previous); }
                else if (sawWord && previous > 0) dropped.Add(previous);
                sawWord = true;
            }
            // The Uniscribe breaks that replace a misread one; never one that leaves a lone letter (แฮ่|ก).
            foreach (int at in dropped.SelectMany(icu => agreed?.Where(word => Math.Abs(word - icu) is > 0 and <= 2) ?? []).Distinct())
                if (at > 1 && at < value.Length - 1 && !starts.Contains(at) && breakPositions.Contains(at) && !glued.Contains(at)
                    && Enumerable.Range(at - 2, 4).All(near => value[near] is >= '\u0e01' and <= '\u0e5b')
                    && !starts.Any(start => Math.Abs(start - at) <= 1)
                    && (agreed!.Where(next => next > at).DefaultIfEmpty(value.Length).Min() - at > 1))
                    starts.Add(at);
            foreach (int at in heads)
                if (breakPositions.Contains(at) && !starts.Contains(at)) starts.Add(at);
            // One stacked morpheme breaks only between its syllables (โอ|ฮาย|โย, never โอฮา|ยโย), wherever ICU's words fall,
            // and never before a mark or vowel that cannot open a syllable (ยายา|าาา).
            if (stack)
            {
                int first = 0, last = value.Length;
                while (first < last && !char.IsLetter(value[first])) first++;
                while (last > first && !char.IsLetter(value[last - 1])
                       && CharUnicodeInfo.GetUnicodeCategory(value[last - 1]) != UnicodeCategory.NonSpacingMark) last--;
                starts.RemoveAll(at => at > 0 && at < value.Length);
                starts.AddRange(SyllableBreaks(value).Where(at => at > first && at < last
                    && !ThaiWordSegmenter.NoStart(value[at]) && !Silenced(value, at)));
            }
            // A long drawn-out tail (แฮ่ก~~~...) may wrap onto its own line; ICU counts it as no word and glues it on.
            foreach (Match tail in Regex.Matches(value, @"(?<=[\u0e01-\u0e4c])[~\uff5e\u301c.\u2026]{3,}"))
                if (!starts.Contains(tail.Index)) starts.Add(tail.Index);
            // ICU glues an opening quote or bracket to the word before it (ว่า “|ยามาโตะ, ครองราชย์ (|); it starts the term it
            // opens instead. A straight quote opens only after a space.
            for (int at = 1; at < value.Length - 1; at++)
                if ((value[at] is '“' or '‘' or '(' or '「' or '『' or '[' || value[at] == '"' && char.IsWhiteSpace(value[at - 1]))
                    && !char.IsPunctuation(value[at - 1]) && !char.IsWhiteSpace(value[at + 1]))
                {
                    if (!starts.Contains(at)) starts.Add(at);
                    starts.Remove(at + 1);
                }
            starts.Sort();
            return starts.Select((start, index) => value[start..(index + 1 < starts.Count
                ? starts[index + 1] : value.Length)]).ToArray();
        }
        catch (DllNotFoundException) { return [value]; }
        catch (EntryPointNotFoundException) { return [value]; }
        finally
        {
            if (iterator != 0) IcuBreakClose(iterator);
            if (pinned.IsAllocated) pinned.Free();
        }
    }

    // Windows.Data.Text needs the optional Thai language feature; without it ThaiWords keeps ICU's and Uniscribe's breaks.
    private static readonly Lazy<Windows.Data.Text.WordsSegmenter?> ThaiDictionary = new(() =>
    {
        try
        {
            var segmenter = new Windows.Data.Text.WordsSegmenter("th");
            return segmenter.ResolvedLanguage == "und" ? null : segmenter;
        }
        catch (Exception exception) when (exception is COMException or TypeLoadException or PlatformNotSupportedException) { return null; }
    });

    // The all-Thai words of Windows' Thai dictionary as [start, end) spans, or none when it is unavailable.
    private static IEnumerable<(int Start, int End)> WindowsThaiWords(string value)
    {
        IReadOnlyList<Windows.Data.Text.WordSegment> tokens;
        try { tokens = ThaiDictionary.Value?.GetTokens(value) ?? []; }
        catch (COMException) { return []; }
        return tokens.Where(token => token.Text.All(character => character is >= 'ก' and <= '๎')).Select(token =>
            ((int)token.SourceTextSegment.StartPosition, (int)(token.SourceTextSegment.StartPosition + token.SourceTextSegment.Length)));
    }

    // Uniscribe's soft-break positions (where a line may start), or null when Uniscribe is unavailable.
    private static HashSet<int>? UniscribeSoftBreaks(string value)
    {
        try
        {
            var items = new ScriptItem[value.Length + 2];
            if (ScriptItemize(value, value.Length, items.Length - 1, 0, 0, items, out int count) != 0) return null;
            var breaks = new HashSet<int>();
            for (int item = 0; item < count; item++)
            {
                int start = items[item].CharPosition, length = items[item + 1].CharPosition - start;
                var attributes = new byte[length];
                var analysis = items[item].Analysis;
                if (ScriptBreak(value.Substring(start, length), length, ref analysis, attributes) != 0) return null;
                for (int at = 0; at < length; at++)
                    if ((attributes[at] & 1) != 0) breaks.Add(start + at);  // fSoftBreak
            }
            return breaks;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScriptItem { public int CharPosition; public uint Analysis; }

    [DllImport("usp10.dll", CharSet = CharSet.Unicode)]
    private static extern int ScriptItemize(string text, int length, int maxItems, nint control, nint state,
        [Out] ScriptItem[] items, out int count);
    [DllImport("usp10.dll", CharSet = CharSet.Unicode)]
    private static extern int ScriptBreak(string text, int length, ref uint analysis, [Out] byte[] attributes);

    // Spoken syllables of a Thai label (a transliterated name the dictionary does not know), for a stack of one syllable
    // per line: นา/กา/ดา/โน, อา/ริค/โบ/เค. A unit is a consonant with its marks; a leading vowel opens a unit, a
    // following vowel closes one. A unit with a vowel opens a syllable; a bare consonant closes the open syllable as
    // its final, or joins one still without a vowel (มอง, คน); a lone bare consonant before a vowel unit is a hidden-
    // vowel onset and joins it (กษัต). Silent consonants (์) and repeat marks stay with what precedes them.
    internal static string[] ThaiSyllables(string value)
    {
        static bool Consonant(char c) => c is >= 'ก' and <= 'ฮ';
        static bool Leading(char c) => c is >= 'เ' and <= 'ไ';
        static bool Following(char c) => c is 'ะ' or 'า' or 'ำ' or 'ๅ';
        static bool Mark(char c) => c is 'ั' or >= 'ิ' and <= 'ฺ' or >= '็' and <= '๎';
        static bool Vowel(char c) => Leading(c) || Following(c) || c is 'ั' or >= 'ิ' and <= 'ู' or '็';
        // ใ, ไ and ำ syllables carry their own final sound: the next consonant opens a new syllable (ใจ|ชอบ, not ใจช|อบ).
        static bool Closed(string unit) => unit.Any(c => c is 'ใ' or 'ไ' or 'ำ');
        var units = new List<string>();
        for (int at = 0; at < value.Length;)
        {
            int start = at;
            while (at < value.Length && Leading(value[at])) at++;
            if (at < value.Length) at++;
            while (at < value.Length && (Mark(value[at]) || Following(value[at]))) at++;
            units.Add(value[start..at]);
        }
        var syllables = new List<(string Text, bool Vowel, bool Final, bool Bare)>();
        foreach (string unit in units)
        {
            bool thai = Consonant(unit[^1]) || unit.Any(Mark) || unit.Any(Vowel);
            bool vowel = unit.Any(Vowel), silent = unit.Contains('์');
            if (syllables.Count > 0 && (!thai && !char.IsWhiteSpace(unit[0]) || silent || unit == "ๆ"))
            {
                var last = syllables[^1]; syllables[^1] = (last.Text + unit, last.Vowel, last.Final, false);
            }
            else if (char.IsWhiteSpace(unit[0])) continue;
            else if (!vowel && !Leading(unit[0]) && syllables.Count > 0 && (!syllables[^1].Vowel || !syllables[^1].Final))
            {
                var last = syllables[^1];
                syllables[^1] = (last.Text + unit, last.Vowel || unit == "อ", last.Vowel, false);
            }
            else if (vowel && !Leading(unit[0]) && syllables.Count > 0 && syllables[^1].Bare)
            {
                var last = syllables[^1]; syllables[^1] = (last.Text + unit, true, Closed(unit), false);
            }
            else syllables.Add((unit, vowel, Closed(unit), !vowel));
        }
        return syllables.Select(syllable => syllable.Text).ToArray();
    }

    // Positions between the spelling's syllables (ซา|รา|เมะ).
    private static HashSet<int> SyllableBreaks(string value)
    {
        var syllables = new HashSet<int>();
        int cursor = 0;
        foreach (string syllable in ThaiSyllables(value))
        {
            int at = value.IndexOf(syllable, cursor, StringComparison.Ordinal);
            if (at < 0) break;
            syllables.Add(at);
            syllables.Add(cursor = at + syllable.Length);
        }
        return syllables;
    }

    // The thanthakhat silences the consonant it sits on, or a cluster ending there (จัน|ทร์, ศาส|ตร์); no word starts so.
    private static bool Silenced(string value, int at)
    {
        if (at + 1 < value.Length && value[at] is >= 'ก' and <= 'ฮ' && value[at + 1] is >= 'ก' and <= 'ฮ') at++;
        for (int next = at + 1; next < value.Length && CharUnicodeInfo.GetUnicodeCategory(value[next]) == UnicodeCategory.NonSpacingMark; next++)
            if (value[next] == '์') return true;
        return false;
    }

    internal static double LineBreakPenalty(string value, string wrapped, string[]? words = null,
        Dictionary<IReadOnlyList<string>, double[]>? penaltyCache = null)
    {
        if (!wrapped.Contains('\n')) return 0;
        words ??= ThaiWords(value);
        var penalties = penaltyCache is null ? null : BreakPenalties(words, penaltyCache);
        var boundaries = new HashSet<int>();
        int end = 0;
        foreach (string line in wrapped.Split('\n').SkipLast(1))
        {
            end += line.Count(character => !char.IsWhiteSpace(character));
            boundaries.Add(end);
        }
        double penalty = 0;
        end = 0;
        for (int i = 0; i < words.Length - 1; i++)
        {
            end += words[i].Count(character => !char.IsWhiteSpace(character));
            if (boundaries.Remove(end)) penalty += penalties?[i] ?? SubtitleLayout.BreakPenalty(words, i);
        }
        if (boundaries.Count > 0 && !ThaiWordSegmenter.OneMorpheme(value))
        {
            int letters = 0;
            for (int offset = 0; offset < value.Length; offset++)
                if (!char.IsWhiteSpace(value[offset]) && boundaries.Remove(++letters))
                    penalty += Math.Max(.5, ThaiWordSegmenter.BreakCost(value, offset + 1));
        }
        return penalty;
    }

    private static double[] BreakPenalties(IReadOnlyList<string> words, Dictionary<IReadOnlyList<string>, double[]>? cache)
    {
        if (cache is not null && cache.TryGetValue(words, out var known)) return known;
        var penalties = Enumerable.Range(0, Math.Max(0, words.Count - 1))
            .Select(end => SubtitleLayout.BreakPenalty(words, end)).Append(0).ToArray();
        if (cache is not null) cache[words] = penalties;
        return penalties;
    }

    // Rich paint owns padding inside the TextBlock; border insets are reserved by its callers.
    // Keep the legacy body width calculation exact.
    private static double RichHorizontalPadding(TextBlock text)
        => text is OutlinedTextBlock { HasPaint: true } ? text.Padding.Left + text.Padding.Right : 0;

    private static double GlyphWidth(TextBlock text, double width) => width - RichHorizontalPadding(text);

    internal static double[] DisplayBreakCosts(string value, string[] words) => ThaiWordSegmenter.OneMorpheme(value)
        ? new double[Math.Max(0, words.Length - 1)]
        : Enumerable.Range(0, Math.Max(0, words.Length - 1)).Select(at => SubtitleLayout.BreakPenalty(words, at)).ToArray();

    internal static bool WrapWords(TextBlock text, IReadOnlyList<string> words, double width,
        Dictionary<string, double>? lineWidths = null, CancellationToken cancellationToken = default,
        Dictionary<IReadOnlyList<string>, double[]>? penaltyCache = null)
    {
        using var timing = MeasuredWork?.Time("wrap");
        if (MeasuredWork is { } work) work.WrapCalls++;
        width = GlyphWidth(text, width);
        if (width <= 0) return false;
        var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        var culture = text.Language.GetEquivalentCulture();
        var flowDirection = text.FlowDirection;
        double fontSize = text.FontSize;
        var foreground = text.Foreground;
        var numberSubstitution = new NumberSubstitution(NumberSubstitution.GetCultureSource(text),
            NumberSubstitution.GetCultureOverride(text), NumberSubstitution.GetSubstitution(text));
        var formattingMode = TextOptions.GetTextFormattingMode(text);
        double pixelsPerDip = VisualTreeHelper.GetDpi(text).PixelsPerDip;
        // Minimize line count first, then balance the lines so a short final word is not stranded.
        var counts = Enumerable.Repeat(int.MaxValue, words.Count + 1).ToArray();
        var costs = new double[words.Count + 1];
        var nameSplits = new int[words.Count + 1];
        var internalNames = Enumerable.Range(0, Math.Max(0, words.Count - 1))
            .Select(at => SubtitleLayout.InternalNameSplit(words[at], words[at + 1])).Append(false).ToArray();
        var next = new int[words.Count];
        var penalties = BreakPenalties(words, penaltyCache);
        counts[words.Count] = 0;
        for (int start = words.Count - 1; start >= 0; start--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string line = "";
            for (int end = start; end < words.Count; end++)
            {
                line += words[end];
                if (lineWidths is null || !lineWidths.TryGetValue(line, out double measured))
                {
                    using var widthTiming = MeasuredWork?.Time("measureWidth");
                    measured = new FormattedText(line, culture, flowDirection, typeface, fontSize,
                        foreground, numberSubstitution, formattingMode, pixelsPerDip).WidthIncludingTrailingWhitespace;
                    if (lineWidths is not null) lineWidths[line] = measured;
                }
                double remaining = width - measured;
                if (remaining < 0) break;
                if (counts[end + 1] == int.MaxValue) continue;
                // A bad break (a particle opening a line, a linking word closing one, a word split in two) counts as an
                // extra line, so one more line is preferred over breaking a word.
                double penalty = penalties[end];
                int count = counts[end + 1] + 1 + (penalty >= 1 ? 1 : 0);
                int names = nameSplits[end + 1] + (internalNames[end] ? 1 : 0);
                double cost = remaining * remaining + costs[end + 1] + penalty * width * width;
                if (count < counts[start] || count == counts[start]
                    && (names < nameSplits[start] || names == nameSplits[start] && cost < costs[start]))
                {
                    counts[start] = count;
                    nameSplits[start] = names;
                    costs[start] = cost;
                    next[start] = end + 1;
                }
            }
        }
        if (counts[0] == int.MaxValue) return false;
        var lines = new StringBuilder();
        for (int start = 0; start < words.Count; start = next[start])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lines.Length > 0) lines.AppendLine();
            lines.Append(string.Concat(words.Skip(start).Take(next[start] - start)));
        }
        text.Text = lines.ToString();
        return true;
    }

    private static Brush? BackgroundBrush(Drawing.Rectangle caption, Drawing.Rectangle mask,
        Drawing.Rectangle capture, byte[]? pixels, BitmapSource? frame, SubtitleStyle style,
        Brush? qualifiedSourceCover, Drawing.Rectangle? qualifiedFootprint, Color? qualifiedBackground,
        RenderWorkBudget workBudget, CancellationToken cancellationToken = default, SourceCoverPlan? coveredPlan = null)
    {
        using var timing = MeasuredWork?.Time("background");
        if (MeasuredWork is { } work) work.BackgroundCalls++;
        if (!capture.Contains(caption)) return style == SubtitleStyle.Overlay ? Brushes.White : null;
        if (style == SubtitleStyle.Overlay && frame is not null)
        {
            var imageBrush = new ImageBrush(frame) {
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(caption.X - capture.X, caption.Y - capture.Y, caption.Width, caption.Height),
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewport = new Rect(0, 0, 1, 1)
            };
            imageBrush.Freeze();
            return imageBrush;
        }
        if (pixels is null) return Brushes.White;
        bool transparentQualifiedCover = ReferenceEquals(qualifiedSourceCover, Brushes.Transparent);
        if (mask.Contains(caption) && !transparentQualifiedCover) return qualifiedSourceCover;
        var protectedArea = transparentQualifiedCover && qualifiedFootprint.HasValue
            ? qualifiedFootprint.Value : qualifiedSourceCover is not null ? mask : Drawing.Rectangle.Empty;
        int samples = 0, minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
        long totalR = 0, totalG = 0, totalB = 0;
        Color? target = transparentQualifiedCover ? qualifiedBackground : null;
        for (int y = caption.Top; y < caption.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Covered rows contribute no background samples; test the mask once instead of visiting every covered pixel.
            if (coveredPlan is not null
                ? coveredPlan.CoversRow(caption.Left - capture.X, y - capture.Y, caption.Width)
                : protectedArea.Left <= caption.Left && protectedArea.Right >= caption.Right
                    && y >= protectedArea.Top && y < protectedArea.Bottom) continue;
            workBudget.SampleBackgroundRow(caption.Width);
            for (int x = caption.Left; x < caption.Right; x++)
            {
                if (coveredPlan is not null ? coveredPlan.Covers(x - capture.X, y - capture.Y)
                    : protectedArea.Contains(x, y)) continue;
                int offset = ((y - capture.Y) * capture.Width + x - capture.X) * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                minR = Math.Min(minR, r); minG = Math.Min(minG, g); minB = Math.Min(minB, b);
                maxR = Math.Max(maxR, r); maxG = Math.Max(maxG, g); maxB = Math.Max(maxB, b);
                totalR += r; totalG += g; totalB += b; samples++;
                if (maxR - minR > 32 || maxG - minG > 32 || maxB - minB > 32) return null;
                // Pixels stay within 32 of each other, so one 80 from the reference puts the mean past the 48 allowed below:
                // even ground of another colour (a dimmed panel) is rejected at once instead of after a full scan.
                if (target is { } near && (Math.Abs(r - near.R) > 80 || Math.Abs(g - near.G) > 80 || Math.Abs(b - near.B) > 80))
                    return null;
            }
        }
        if (samples == 0) return transparentQualifiedCover ? Brushes.Transparent : Brushes.White;
        int averageR = (int)(totalR / samples), averageG = (int)(totalG / samples), averageB = (int)(totalB / samples);
        if (transparentQualifiedCover)
        {
            if (qualifiedBackground is not Color reference
                || Math.Abs(averageR - reference.R) > 48
                || Math.Abs(averageG - reference.G) > 48
                || Math.Abs(averageB - reference.B) > 48) return null;
            // ponytail: reconstructed-color compatibility handles qualified fills/gradients; artwork needs segmentation.
            return Brushes.Transparent;
        }
        // ponytail: only neutral flat space is a safe automatic fallback; semantic artwork needs a real segmenter.
        if (Math.Max(averageR, Math.Max(averageG, averageB)) - Math.Min(averageR, Math.Min(averageG, averageB)) > 24)
            return null;
        if (averageR >= 232 && averageG >= 232 && averageB >= 232) return Brushes.White;
        var brush = new SolidColorBrush(Color.FromRgb((byte)averageR, (byte)averageG, (byte)averageB));
        brush.Freeze();
        return brush;
    }

    private bool lenderAwaited;   // In this draw, a line before the one being covered waits for its translation.
    private Brush MaskBrushForFrame(Drawing.Rectangle mask, Drawing.Rectangle capture,
        byte[]? pixels, BitmapSource? frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frame is null || !frame.IsFrozen) return MaskBrush(mask, capture, pixels, cancellationToken);
        EnsureMaskCache(frame, capture);
        if (!maskCache.TryGetValue(mask, out var brush))
            maskCache[mask] = brush = MaskBrush(mask, capture, pixels, cancellationToken);
        return brush;
    }

    private (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool LetteringComplete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer)? SourceCoverForFrame(
        TextRegion region, Drawing.Rectangle source, Drawing.Rectangle mask, Drawing.Rectangle capture,
        byte[]? pixels, BitmapSource? frame, Drawing.Rectangle[] sources,
        DisplayLettering?[] displayStyles, DisplayLettering?[] sourceDisplayStyles, RenderWorkBudget workBudget, CancellationToken cancellationToken,
        out SourceCoverPlan? sourcePlan, DisplayLettering? display = null, Drawing.Rectangle[]? passageSources = null, TitlePlate? plate = null)
    {
        using var timing = MeasuredWork?.Time("sourceCover");
        if (plate is not null && pixels is not null)
        {
            sourcePlan = plate.Cover(pixels, capture.Width, capture.Height);
            var area = sourcePlan.FootprintBounds;
            var bitmap = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgra32, null,
                sourcePlan.CreatePatch(cancellationToken), area.Width * 4);
            bitmap.Freeze(); var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill }; brush.Freeze();
            area.Offset(capture.Location);
            return (brush, area, Brushes.Transparent, plate.Top, sourcePlan, true, new ResolvedCover.Plate(plate.Reason), area, false);
        }
        var key = (source, mask);
        SourceCoverPlan? originalPlan = null;
        if (frame?.IsFrozen == true)
        {
            EnsureMaskCache(frame, capture);
            if (sourceCoverCache.TryGetValue(key, out var cached))
            {
                sourcePlanCache.TryGetValue(key, out var cachedSource);
                sourcePlan = display?.Cover ?? cachedSource.Plan;
                return cached;
            }
        }

        bool lenderMayCome = false;
        var result = Create();
        sourcePlan = originalPlan;
        if (frame?.IsFrozen == true && !lenderMayCome) sourceCoverCache[key] = result;
        return result;

        (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool LetteringComplete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer)? Create()
        {
            if (pixels is null)
            {
                var plain = MaskBrushForFrame(mask, capture, null, frame, cancellationToken);
                return (plain, mask, plain, Colors.Transparent, null, false, new ResolvedCover.Erased("paper-mask"), mask, false);
            }

            var localSource = source;
            var localMask = mask;
            localSource.Offset(-capture.X, -capture.Y);
            localMask.Offset(-capture.X, -capture.Y);
            if (display is not null && region.Cover.Parts.Count > 0)
            {
                var patches = new List<(Brush Brush, Drawing.Rectangle Bounds)>();
                var deliveredPatches = DeliveredPatches();
                if (deliveredPatches is { } delivered)
                {
                    foreach (var part in delivered.Parts)
                        patches.Add((PatchBrush(part.Image, part.Bounds, part.Safe), part.Safe));
                    var area = patches[0].Bounds;
                    for (int i = 1; i < patches.Count; i++) area = Drawing.Rectangle.Union(area, patches[i].Bounds);
                    Brush displayBrush = patches.Count == 1 ? patches[0].Brush : CompositeBrush(patches, area);
                    area.Offset(capture.Location);
                    return (displayBrush, area, Brushes.Transparent, Colors.Transparent, null, delivered.Complete, new ResolvedCover.Inpainted(delivered.Complete), area, false);
                }
            }

            (List<(BitmapSource Image, Drawing.Rectangle Bounds, Drawing.Rectangle Safe)> Parts, bool Complete)? DeliveredPatches()
            {
                var patches = new List<(BitmapSource Image, Drawing.Rectangle Bounds, Drawing.Rectangle Safe)>();
                var protectedSources = new List<Drawing.Rectangle>(sources.Length * 2);
                for (int i = 0; i < sources.Length; i++)
                {
                    if (sources[i] == source) continue;
                    var other = sources[i]; other.Offset(-capture.X, -capture.Y);
                    protectedSources.Add(other);
                    if (sourceDisplayStyles[i]?.Cover.FootprintBounds is { } otherFootprint)
                        protectedSources.Add(otherFootprint);
                }
                bool complete = true;
                foreach (var part in region.Cover.Parts)
                {
                    var lettering = part.Lettering; lettering.Offset(region.Bounds.Location);
                    var core = part.Core; core.Offset(region.Bounds.Location);
                    var art = part.Patch is PatchState.Delivered delivered
                        ? InpaintedArt.Find(delivered.ArtKey, pixels, capture.Width, capture.Height, lettering, frame) : null;
                    if (art is not { } displayPatch) return null;
                    var safe = CoverPolicy.PatchParts(displayPatch.Bounds, core,
                        new Drawing.Rectangle(0, 0, capture.Width, capture.Height), protectedSources);
                    if (safe.Parts.Count == 0) return null;
                    complete &= safe.Complete;
                    foreach (var safePart in safe.Parts)
                        patches.Add((displayPatch.Image, displayPatch.Bounds, safePart));
                }
                return patches.Count > 0 ? (patches, complete) : null;
            }
            var plan = display?.Cover;
            var footprint = display?.Cover;
            (SourceCoverPlan? Plan, SourceCoverPlan? Footprint) cached = default;
            bool cachedPlan = frame?.IsFrozen == true && sourcePlanCache.TryGetValue(key, out cached);
            if (display is null && cachedPlan) { plan = cached.Plan; footprint = cached.Footprint; }
            if (display is null && !cachedPlan)
            {
                workBudget.SampleBackgroundRow(checked(localMask.Width * localMask.Height));
                footprint = SourceCover.TryCreate(pixels, capture.Width, capture.Height, capture.Width * 4,
                    localSource, localMask, cancellationToken, region);
                // A small child may not reach its joined contour; retry the confirmed passage after local search fails.
                var share = FloodShare(sources.Length);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var containerSource = source;
                    if (footprint is null || attempt != 0)
                        foreach (var block in passageSources ?? Array.Empty<Drawing.Rectangle>())
                            containerSource = Drawing.Rectangle.Union(containerSource, block);
                    containerSource.Offset(-capture.X, -capture.Y);
                    int searchX = Math.Max(96, Math.Max(containerSource.Width, containerSource.Height));
                    int searchY = Math.Max(96, containerSource.Height);
                    Drawing.Rectangle search;
                    do
                    {
                        search = containerSource;
                        search.Inflate(searchX, searchY);
                        search.Intersect(new Drawing.Rectangle(0, 0, capture.Width, capture.Height));
                        if (SourceCover.IsWithinBudget(search) || searchX == 0 && searchY == 0) break;
                        // Keep the detected text intact while reducing oversized search padding, not the flood budget.
                        searchX /= 2;
                        searchY /= 2;
                    } while (true);
                    plan = SourceCover.TryCreateBubble(pixels, capture.Width, capture.Height,
                        containerSource, search, footprint, Array.ConvertAll(sources, area => {
                            area.Offset(-capture.X, -capture.Y); return area;
                        }), share, cancellationToken, region: region);
                    if (plan is not null || footprint is null || passageSources is not { Length: > 1 }) break;
                }
                if (plan is not null && footprint is not null)
                    plan = plan.IncludeFootprint(footprint, localSource, workBudget.SampleBackgroundRow, cancellationToken);
                plan ??= footprint;
                // Neighbor readiness changes clipping, not the source pixels or their qualified bubble contour.
                if (frame?.IsFrozen == true) sourcePlanCache[key] = (plan, footprint);
            }
            originalPlan = plan;
            // A short line in a tall plate cannot flood it from its own window; a sibling's qualified container, flooded
            // with this line's glyphs as owned holes, is the same ground. The out plan stays the line's own (calibration).
            // shortcut: only siblings earlier in the list can lend, the first of them first, or a second draw would find
            // lenders that the first had not measured yet; add a pre-pass if a census shows misses.
            if (display is null && passageSources is not { Length: > 1 } && frame?.IsFrozen == true
                && (plan is not { Classification: SourceCoverClass.Plain } || ReferenceEquals(plan, footprint)))
            {
                // A cover made while an earlier sibling still waits for its translation is not kept: that sibling may lend in a later draw.
                lenderMayCome = lenderAwaited;
                foreach (var (otherKey, other) in sourcePlanCache.OrderBy(entry => Array.IndexOf(sources, entry.Key.Source)))
                    if (Array.IndexOf(sources, otherKey.Source, 0, Array.IndexOf(sources, source)) >= 0
                        && other.Plan is { Classification: SourceCoverClass.Plain } lent
                        && !ReferenceEquals(lent, other.Footprint) && lent.FootprintBounds.Contains(localSource)
                        && lent.ContainsLettering(pixels, capture.Width, localSource, workBudget.SampleBackgroundRow,
                            cancellationToken, contour: true))
                    {
                        int fringe = Math.Clamp(Math.Min(localSource.Width, localSource.Height) / 8, 6, 16);
                        plan = lent.Within(Drawing.Rectangle.Inflate(localSource, fringe, fringe),
                            workBudget.SampleBackgroundRow, cancellationToken) ?? plan;
                        lenderMayCome = false;
                        break;
                    }
            }
            bool closedContainer = plan is { Classification: SourceCoverClass.Plain } && !ReferenceEquals(plan, footprint);
            Drawing.Rectangle? lobe = null;
            if (plan is not null)
            {
                if (passageSources is { Length: > 1 })
                {
                    var blockSources = Array.ConvertAll(passageSources, area => {
                        area.Offset(-capture.X, -capture.Y); return area;
                    });
                    lobe = SubtitleLayout.ContainerArea(localSource, plan, blockSources,
                        workBudget.SampleBackgroundRow, cancellationToken);
                    plan = plan.Within(lobe.Value, workBudget.SampleBackgroundRow, cancellationToken);
                    if (plan is null) return null;
                }
                var bubble = plan.FootprintBounds;
                List<(Drawing.Rectangle Area, SourceCoverPlan? Cover)>? exclusions = null;
                for (int i = 0; i < sources.Length; i++)
                {
                    if (sources[i] == source) continue;
                    var otherCover = displayStyles[i]?.Cover;
                    var other = sources[i];
                    other.Offset(-capture.X, -capture.Y);
                    // Without assessed lettering or a detector extent, an overlap cannot authorize an expanded erase.
                    if (closedContainer && otherCover is null && region.Cover.Parts.Count == 0
                        && (region.SourceEvidenceBounds is not { } extent || extent == region.Bounds || !extent.Contains(region.Bounds))
                        && other.IntersectsWith(localSource) && Conflicts(other, null)) return null;
                    foreach (var protectedArea in otherCover is not null ? new[] { otherCover.FootprintBounds } : new[] { other })
                    {
                        if (!Conflicts(protectedArea, otherCover)) continue;
                        if (display is not null) return null;
                        // Our OCR footprint may include a neighbour's still-visible lettering.
                        (exclusions ??= new()).Add((protectedArea, otherCover));
                    }
                }
                if (exclusions is not null)
                {
                    plan = plan.Excluding(exclusions, workBudget.SampleBackgroundRow, cancellationToken);
                }

                bool Conflicts(Drawing.Rectangle other, SourceCoverPlan? otherCover)
                {
                    var overlap = Drawing.Rectangle.Intersect(bubble, other);
                    if (overlap.IsEmpty) return false;
                    // A cover's transparent bounding-box fringe can overlap the next OCR region.
                    for (int y = overlap.Top; y < overlap.Bottom; y++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        workBudget.SampleBackgroundRow(overlap.Width);
                        for (int x = overlap.Left; x < overlap.Right; x++)
                            if (plan.Covers(x, y) && (otherCover is null || otherCover.Covers(x, y))) return true;
                    }
                    return false;
                }
            }
            bool letteringComplete = plan is not null && (footprint is not null
                && plan.ContainsFootprint(footprint, workBudget.SampleBackgroundRow, cancellationToken)
                || plan.ContainsLettering(pixels, capture.Width, localSource, workBudget.SampleBackgroundRow, cancellationToken, closedContainer, lobe));
            // A qualified closed container protects its outline even when the worker requested a rectangular art patch.
            if (region.Cover.Parts.Count > 0 && (!letteringComplete || region.Cover.Parts.Any(part => part.Patch is not PatchState.NotNeeded)
                && display is null
                && !closedContainer
                && ErasedFor(pixels, capture, localSource, frame, cancellationToken).Value is not { FlatBackground: true }))
                plan = null;
            if (plan is null)
            {
                var others = sources.Where(other => other != source).Select(other => {
                    other.Offset(-capture.X, -capture.Y); return other;
                }).ToArray();
                var whole = localSource;
                whole.Offset(-region.Bounds.X, -region.Bounds.Y);
                // Unassessed (native OCR, fixtures): the source box itself, as lettering that needs no patch.
                var parts = region.Cover.Parts.Count > 0 ? region.Cover.Parts
                    : new[] { new CoverPart(whole, whole, new PatchState.NotNeeded()) };
                var fills = new List<(Brush Brush, Drawing.Rectangle Bounds)>();
                var decisions = new List<ResolvedCover>();
                Brush? paperMask = null;
                var paperArea = CoverPolicy.Fallback(localMask, localSource,
                    new Drawing.Rectangle(0, 0, capture.Width, capture.Height), others);
                foreach (var part in parts)
                {
                    var core = part.Core; core.Offset(region.Bounds.Location);
                    var lettering = part.Lettering; lettering.Offset(region.Bounds.Location);
                    var erased = ErasedFor(pixels, capture, core, frame, cancellationToken);
                    // Never erase another region's lettering; it may still be waiting for its own translation.
                    var eraser = erased.Value is not { } value || others.Any(value.Bounds.IntersectsWith) ? EraserVerdict.None
                        : value.FlatBackground ? EraserVerdict.Flat : EraserVerdict.Textured;
                    var art = part.Patch is PatchState.Delivered delivered
                        ? InpaintedArt.Find(delivered.ArtKey, pixels, capture.Width, capture.Height, lettering, frame) : null;
                    // A neighbouring box may touch only the patch's fringe; keep the safe art instead of discarding it all.
                    var artArea = art is { } reach ? CoverPolicy.Fallback(reach.Bounds, core,
                        new Drawing.Rectangle(0, 0, capture.Width, capture.Height), others) : default;
                    if (artArea.Bounds.IsEmpty) art = null;
                    var decision = CoverPolicy.Decide(part.Patch, art is not null, eraser,
                        eraser == EraserVerdict.None && paperArea.Complete
                            && CanUseLegacyMonochromeCover(source, mask, capture, pixels, cancellationToken),
                        CoverPolicy.Fallback(lettering, core, new Drawing.Rectangle(0, 0, capture.Width, capture.Height), others));
                    if (decision is ResolvedCover.Inpainted) decision = new ResolvedCover.Inpainted(artArea.Complete);
                    // Rejection is not paper evidence; only the qualified lettering mask may conceal source pixels.
                    if (decision is ResolvedCover.FallbackSquare square && part.Patch is PatchState.NotNeeded)
                    {
                        var safe = footprint is { Classification: SourceCoverClass.Plain }
                            ? footprint.Within(square.Bounds, workBudget.SampleBackgroundRow, cancellationToken)
                                ?.Excluding(others.Select(other => (other, (SourceCoverPlan?)null)).ToArray(),
                                    workBudget.SampleBackgroundRow, cancellationToken) : null;
                        if (safe is not null)
                        {
                            var safePatch = BitmapSource.Create(safe.FootprintBounds.Width, safe.FootprintBounds.Height, 96, 96,
                                PixelFormats.Bgra32, null, safe.CreatePatch(cancellationToken), safe.FootprintBounds.Width * 4);
                            safePatch.Freeze();
                            fills.Add((new ImageBrush(safePatch) { Stretch = Stretch.Fill }, safe.FootprintBounds));
                        }
                        decision = new ResolvedCover.None("unsafe-fallback");
                    }
                    decisions.Add(decision);
                    switch (decision)
                    {
                        case ResolvedCover.Erased { Source: "eraser" }: fills.Add((erased.Brush!, erased.Value!.Bounds)); break;
                        case ResolvedCover.Erased when paperMask is null:
                            var safeMask = paperArea.Bounds; safeMask.Offset(capture.Location);
                            fills.Add((paperMask = MaskBrushForFrame(safeMask, capture, pixels, frame, cancellationToken), paperArea.Bounds)); break;
                        case ResolvedCover.Inpainted: fills.Add((PatchBrush(art!.Value.Image, art.Value.Bounds, artArea.Bounds), artArea.Bounds)); break;
                        case ResolvedCover.FallbackSquare { Bounds.IsEmpty: false } fallback: fills.Add((Brushes.White, fallback.Bounds)); break;
                    }
                }
                if (fills.Count == 0) return null;
                var coverBounds = fills.Select(fill => fill.Bounds).Aggregate(Drawing.Rectangle.Union);
                Brush coverBrush = fills.Count == 1 ? fills[0].Brush : CompositeBrush(fills, coverBounds);
                coverBounds.Offset(capture.Location);
                // The caption keeps its own source colors; a rebuilt background is not a backing to contrast with.
                return (coverBrush, coverBounds, paperMask ?? Brushes.Transparent, Colors.Transparent, null, false,
                    decisions.MaxBy(CoverPolicy.Severity)!, coverBounds, false);
            }

            if (display is not null && ReferenceEquals(plan, display.Cover))
            {
                var headingBounds = plan.FootprintBounds;
                headingBounds.Offset(capture.Location);
                return (display.Patch(cancellationToken), headingBounds, Brushes.Transparent, display.Outline, plan, true,
                    new ResolvedCover.Erased("display"), headingBounds, false);
            }
            byte[] patch = plan.CreatePatch(cancellationToken);
            if (ErasedFor(pixels, capture, localSource, frame, cancellationToken).Value is { FlatBackground: true } paper)
            {
                var protectedAreas = new List<Drawing.Rectangle>(sources.Length * 2);
                for (int i = 0; i < sources.Length; i++)
                {
                    if (sources[i] == source) continue;
                    var other = sources[i]; other.Offset(-capture.X, -capture.Y);
                    protectedAreas.Add(other);
                    // Repair can make transparent pixels opaque; retain the expanded neighbor exclusions above.
                    if (displayStyles[i]?.Cover.FootprintBounds is { } otherFootprint)
                        protectedAreas.Add(otherFootprint);
                }
                patch = LetteringEraser.RepairResidue(pixels, capture.Width, localSource, plan.FootprintBounds,
                    patch, paper, preserveUnchanged: false, protectedAreas, cancellationToken);
            }
            long backgroundB = 0, backgroundG = 0, backgroundR = 0;
            int backgroundSamples = 0;
            for (int offset = 0; offset < patch.Length; offset += 4)
            {
                if ((offset & 65535) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (patch[offset + 3] == 0) continue;
                backgroundB += patch[offset]; backgroundG += patch[offset + 1]; backgroundR += patch[offset + 2];
                backgroundSamples++;
            }
            if (backgroundSamples == 0) return null;
            var background = Color.FromRgb((byte)(backgroundR / backgroundSamples),
                (byte)(backgroundG / backgroundSamples), (byte)(backgroundB / backgroundSamples));
            if (display is null && region.Cover.Parts.Count == 1 && !closedContainer && letteringComplete && !plan.IsPlainWhite(cancellationToken)
                && DeliveredPatches() is { Complete: true } deliveredBackground)
            {
                var replacement = new byte[patch.Length];
                foreach (var part in deliveredBackground.Parts)
                {
                    var area = Drawing.Rectangle.Intersect(part.Safe, plan.FootprintBounds);
                    if (area.IsEmpty) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    workBudget.SampleBackgroundRow(checked(area.Width * area.Height));
                    part.Image.CopyPixels(new Int32Rect(area.X - part.Bounds.X, area.Y - part.Bounds.Y, area.Width, area.Height),
                        replacement, plan.FootprintBounds.Width * 4,
                        ((area.Y - plan.FootprintBounds.Y) * plan.FootprintBounds.Width + area.X - plan.FootprintBounds.X) * 4);
                }
                bool covered = true;
                for (int y = 0; y < plan.FootprintBounds.Height && covered; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    workBudget.SampleBackgroundRow(plan.FootprintBounds.Width);
                    for (int x = 0; x < plan.FootprintBounds.Width; x++)
                    {
                        int offset = (y * plan.FootprintBounds.Width + x) * 4;
                        if (replacement[offset + 3] == 255) continue;
                        covered = false; break;
                    }
                }
                if (covered)
                {
                    var fills = deliveredBackground.Parts.Select(part =>
                        (Brush: PatchBrush(part.Image, part.Bounds, part.Safe), Bounds: part.Safe)).ToList();
                    var paintBounds = fills.Select(fill => fill.Bounds).Aggregate(Drawing.Rectangle.Union);
                    var deliveredBrush = fills.Count == 1 ? fills[0].Brush : CompositeBrush(fills, paintBounds);
                    paintBounds.Offset(capture.Location);
                    var placementBounds = plan.FootprintBounds;
                    placementBounds.Offset(capture.Location);
                    return (deliveredBrush, placementBounds, Brushes.Transparent, background, plan, letteringComplete,
                        new ResolvedCover.Inpainted(true), paintBounds, false);
                }
            }
            var texture = BitmapSource.Create(plan.FootprintBounds.Width, plan.FootprintBounds.Height,
                96, 96, PixelFormats.Bgra32, null, patch, plan.FootprintBounds.Width * 4);
            texture.Freeze();
            var patchBrush = new ImageBrush(texture) { Stretch = Stretch.Fill };
            patchBrush.Freeze();
            var bounds = plan.FootprintBounds;
            bounds.Offset(capture.Location);
            return (patchBrush, bounds, Brushes.Transparent, background, plan, letteringComplete,
                new ResolvedCover.Erased("container"), bounds, closedContainer);
        }
    }

    // Several cover parts (merged reads) draw as one visual over their union.
    private static Brush CompositeBrush(List<(Brush Brush, Drawing.Rectangle Bounds)> fills, Drawing.Rectangle union)
    {
        var group = new DrawingGroup();
        foreach (var (brush, area) in fills)
            group.Children.Add(new GeometryDrawing(brush, null,
                new RectangleGeometry(new Rect(area.X - union.X, area.Y - union.Y, area.Width, area.Height))));
        var composite = new DrawingBrush(group) { Stretch = Stretch.Fill };
        composite.Freeze();
        return composite;
    }

    // Visible glyphs; Thai vowel and tone marks do not count.
    private static int Glyphs(string line) => line.Count(character => !char.IsWhiteSpace(character)
        && character is not ('\u0e31' or >= '\u0e34' and <= '\u0e3a' or >= '\u0e47' and <= '\u0e4e'));

    internal static void IntersectContourRows(Span<bool> common, ReadOnlySpan<bool> row)
    {
        // Eight independent boolean pixels per word, with a scalar tail for arbitrary contour widths.
        var chunks = MemoryMarshal.Cast<bool, ulong>(common);
        var other = MemoryMarshal.Cast<bool, ulong>(row);
        for (int x = 0; x < chunks.Length; x++) chunks[x] &= other[x];
        for (int x = chunks.Length * sizeof(ulong); x < common.Length; x++) common[x] &= row[x];
    }

    internal static bool PreferContour(Drawing.Rectangle? best, bool preferred, Drawing.Rectangle contour,
        Drawing.Point anchor, double size, double scaleY) => best is null
        || (!NearAnchor(best.Value, anchor, size, scaleY) || NearAnchor(contour, anchor, size, scaleY))
            && (!preferred || !NearAnchor(best.Value, anchor, size, scaleY) && NearAnchor(contour, anchor, size, scaleY));

    private static bool NearAnchor(Drawing.Rectangle bounds, Drawing.Point anchor, double size, double scaleY)
        => Math.Max(Math.Abs(bounds.Left + bounds.Width / 2d - anchor.X),
            Math.Abs(bounds.Top + bounds.Height / 2d - anchor.Y)) <= size * 1.6 / scaleY;

    internal static Drawing.Point ContourAnchor(SourceCoverPlan[] plans, Drawing.Rectangle area, Drawing.Rectangle capture,
        Drawing.Point source, Action<int> sampleRow, CancellationToken token, int maximumShift = int.MaxValue)
    {
        bool Covered(int x, int y) => plans.Any(plan => plan.Covers(x - capture.X, y - capture.Y));
        double sumX = 0, sumY = 0, count = 0;
        for (int y = area.Top; y < area.Bottom; y += 4)
        {
            token.ThrowIfCancellationRequested();
            sampleRow((area.Width + 3) / 4);
            for (int x = area.Left; x < area.Right; x += 4)
                if (Covered(x, y)) { sumX += x; sumY += y; count++; }
        }
        if (count == 0) return source;
        // A tiny OCR seed cannot justify a large shift inside a shared contour.
        int reach = Math.Min(maximumShift, Math.Max(4, Math.Min(area.Width, area.Height) / 4));
        var target = new Drawing.Point((int)Math.Round(Math.Clamp(sumX / count, source.X - reach, source.X + reach)),
            (int)Math.Round(Math.Clamp(sumY / count, source.Y - reach, source.Y + reach)));
        // A group's centre can lie in the gap between its blocks; the caller checks each moved line instead.
        if (plans.Length > 1) return target;
        var accepted = source;
        int steps = Math.Max(Math.Abs(target.X - source.X), Math.Abs(target.Y - source.Y));
        bool horizontal = Math.Abs(target.X - source.X) >= Math.Abs(target.Y - source.Y);
        int Span(int x, int y)
        {
            int span = 1;
            for (int direction = -1; direction <= 1; direction += 2)
                for (int distance = 1; ; distance++)
                {
                    token.ThrowIfCancellationRequested();
                    sampleRow(1);
                    if (!Covered(x + (horizontal ? 0 : direction * distance),
                        y + (horizontal ? direction * distance : 0))) break;
                    span++;
                }
            return span;
        }
        int previousSpan = Span(source.X, source.Y);
        // Do not cross an outline or neck to reach the centroid of a distant lobe.
        for (int step = 1; step <= steps; step++)
        {
            int x = source.X + (target.X - source.X) * step / steps, y = source.Y + (target.Y - source.Y) * step / steps;
            sampleRow(5);
            if (!Covered(x, y) || !Covered(x - 3, y) || !Covered(x + 3, y) || !Covered(x, y - 3) || !Covered(x, y + 3)) break;
            int span = Span(x, y);
            if (span < previousSpan) break;
            previousSpan = span;
            accepted = new(x, y);
        }
        return accepted;
    }

    internal static bool FitBubbleLines(TextBlock text, string[] words, Drawing.Rectangle bubble,
        Drawing.Rectangle capture, SourceCoverPlan plan, SourceCoverPlan[] neighbors,
        Drawing.Rectangle[] blockers, double scaleX, double scaleY,
        Dictionary<string, double> widths, RenderWorkBudget budget, CancellationToken cancellationToken,
        out Drawing.Rectangle bounds, bool allowGaps = true, bool contiguousFirst = false, Drawing.Point? anchor = null,
        Dictionary<IReadOnlyList<string>, double[]>? penaltyCache = null)
    {
        using var timing = MeasuredWork?.Time("contour");
        // The body contour fitter emits glyph-advance bounds. Rich layers use the padded rectangular fitter.
        if (text is OutlinedTextBlock { HasPaint: true }) { bounds = Drawing.Rectangle.Empty; return false; }
        if (contiguousFirst)
        {
            // One block keeps its words together: a fit that splits them around empty rows (artwork crossing the middle
            // of a box) is replaced by a contiguous top- or bottom-anchored fit when one exists; a narrow waist keeps it.
            string original = text.Text;
            if (!FitBubbleLines(text, words, bubble, capture, plan, neighbors, blockers, scaleX, scaleY, widths, budget,
                    cancellationToken, out bounds, anchor: anchor, penaltyCache: penaltyCache)) return false;
            var fitted = text.Text.Split('\n');
            int first = Array.FindIndex(fitted, row => row.Length > 0), last = Array.FindLastIndex(fitted, row => row.Length > 0);
            if (first < 0 || !fitted[first..last].Any(row => row.Length == 0)) return true;
            var split = (text.Text, text.TextEffects, Bounds: bounds, LineHeight: text.LineHeight,
                Stacking: text.LineStackingStrategy);
            text.Text = original;
            text.TextEffects = null;
            if (FitBubbleLines(text, words, bubble, capture, plan, neighbors, blockers, scaleX, scaleY, widths, budget,
                    cancellationToken, out bounds, allowGaps: false, anchor: anchor, penaltyCache: penaltyCache)) return true;
            (text.Text, text.TextEffects, bounds, text.LineHeight, text.LineStackingStrategy) = split;
            return true;
        }
        bounds = Drawing.Rectangle.Empty;
        // ponytail: bound contour search for dialogue; long passages retain the existing paragraph fitter.
        if (words.Length > 64 || text.Text.Contains('\n')) return false;
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int lineHeight = Math.Max(1, (int)Math.Ceiling(text.DesiredSize.Height / scaleY));
        string originalText = text.Text;
        if (!WrapWords(text, words, Math.Max(0, bubble.Width - 4) * scaleX, widths, cancellationToken, penaltyCache)) return false;
        int minimumLines = text.Text.Count(character => character == '\n') + 1;
        text.Text = originalText;
        var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        double Width(string value)
        {
            if (!widths.TryGetValue(value, out double width))
                widths[value] = width = new FormattedText(value, text.Language.GetEquivalentCulture(),
                    text.FlowDirection, typeface, text.FontSize, text.Foreground,
                    VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;
            return width;
        }
        // Each pixel row of the contour is sampled once per render; every position, line count and size reuses it.
        int neighborKey = neighbors.Aggregate(17, (hash, neighbor) => hash * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(neighbor));
        bool[] Row(int y)
        {
            var key = (plan, neighborKey, bubble.Left, bubble.Width, y);
            if (budget.ContourRows.TryGetValue(key, out var row)) return row;
            budget.SampleBackgroundRow(bubble.Width);
            row = new bool[bubble.Width];
            for (int x = 0; x < row.Length; x++)
                row[x] = CoveredForCaption(bubble.Left + x - capture.X, y - capture.Y, plan, neighbors, budget);
            return budget.ContourRows[key] = row;
        }
        // Each line uses a contiguous strip contained by the contour throughout its full height.
        var strips = new Dictionary<int, (double Width, double Center)>();
        (double Width, double Center) Strip(int rowTop)
        {
            if (strips.TryGetValue(rowTop, out var strip)) return strip;
            var common = new bool[bubble.Width];
            Array.Fill(common, true);
            for (int y = rowTop; y < rowTop + lineHeight; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = Row(y);
                IntersectContourRows(common, row);
            }
            int bestLeft = 0, bestWidth = 0;
            for (int x = 0, start = 0; x <= common.Length; x++)
            {
                if (x < common.Length && common[x]) continue;
                if (x - start > bestWidth) { bestLeft = start; bestWidth = x - start; }
                start = x + 1;
            }
            return strips[rowTop] = (Math.Max(0, bestWidth - 4) * scaleX, bestLeft + bestWidth / 2d);
        }
        // Covered pixels in a straight run from (x, y), up to the cap: how far the outline is in that direction.
        int Run(int x, int y, int dx, int dy, int cap)
        {
            int run = 0;
            for (x += dx, y += dy; run < cap && x >= 0 && x < bubble.Width && y >= bubble.Top && y < bubble.Bottom && Row(y)[x];
                 x += dx, y += dy) run++;
            return run;
        }
        // The contour's centre of area, where a letterer sets the text: the body of a lobe, not the neck to its neighbour.
        double centroid = 0, area = 0;
        for (int y = bubble.Top; y < bubble.Bottom; y += 4)
        {
            int covered = Row(y).Count(inside => inside);
            centroid += (double)covered * y;
            area += covered;
        }
        centroid = area > 0 ? centroid / area : bubble.Top + bubble.Height / 2d;
        // The reader's rule: the Thai centres on the source lettering's centre wherever the contour admits it.
        if (anchor is { } target) centroid = target.Y;
        var penalties = BreakPenalties(words, penaltyCache);
        var internalNames = Enumerable.Range(0, Math.Max(0, words.Length - 1))
            .Select(at => SubtitleLayout.InternalNameSplit(words[at], words[at + 1])).Append(false).ToArray();
        var spans = new (double Width, bool Scrap)?[words.Length, words.Length];
        (double Width, bool Scrap) Span(int start, int end)
        {
            if (spans[start, end] is { } known) return known;
            string value = string.Concat(words.Skip(start).Take(end - start + 1));
            var measured = (Width(value), Glyphs(value) <= 2);
            spans[start, end] = measured;
            return measured;
        }

        (string[] Lines, double[] Centers, Drawing.Rectangle Box, bool Aligned, double Spread, int Clearance, double Breaks, int Names)? Fit(int count, int top)
        {
            if (MeasuredWork is { } work) work.ContourFits++;
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckPlacement();
            var candidateBounds = new Drawing.Rectangle(bubble.Left, top, bubble.Width, count * lineHeight);
            if (!bubble.Contains(candidateBounds) || blockers.Any(other => other.IntersectsWith(candidateBounds))) return null;
            var available = new double[count];
            var centers = new double[count];
            for (int line = 0; line < count; line++)
                (available[line], centers[line]) = Strip(top + line * lineHeight);
            var costs = new double[count + 1, words.Length + 1];
            var breaks = new int[count, words.Length];
            var names = new int[count + 1, words.Length + 1];
            for (int line = 0; line <= count; line++)
            for (int start = 0; start <= words.Length; start++) costs[line, start] = double.PositiveInfinity;
            costs[count, words.Length] = 0;
            for (int line = count - 1; line >= 0; line--)
            for (int start = words.Length - 1; start >= 0; start--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A narrow neck can remain empty while complete words use the adjoining lobes. One block's own
                // words never straddle artwork with an empty line between them; empty rows above them only skip a
                // narrow top of the contour.
                costs[line, start] = allowGaps || start == 0
                    ? available[line] * available[line] + costs[line + 1, start] : double.PositiveInfinity;
                breaks[line, start] = start;
                names[line, start] = names[line + 1, start];
                for (int end = start; end < words.Length; end++)
                {
                    var (width, scrap) = Span(start, end);
                    if (width > available[line]) break;
                    double remaining = available[line] - width;
                    // A line of one or two glyphs (ก็, ๆ) is a scrap beside its neighbours.
                    double cost = remaining * remaining + costs[line + 1, end + 1]
                        + (count > 1 && scrap ? available[line] * available[line] : 0)
                        + penalties[end] * available[line] * available[line];
                    if (double.IsPositiveInfinity(cost)) continue;
                    int splits = names[line + 1, end + 1] + (internalNames[end] ? 1 : 0);
                    if (!double.IsPositiveInfinity(costs[line, start])
                        && (splits > names[line, start] || splits == names[line, start] && cost >= costs[line, start])) continue;
                    names[line, start] = splits;
                    costs[line, start] = cost;
                    breaks[line, start] = end + 1;
                }
            }
            if (double.IsPositiveInfinity(costs[0, 0])) return null;
            var lines = new string[count];
            double breakCost = 0;
            for (int line = 0, start = 0; line < count; line++)
            {
                int end = breaks[line, start];
                lines[line] = string.Concat(words.Skip(start).Take(end - start));
                if (end > start && end < words.Length) breakCost += penalties[end - 1];
                start = end;
            }
            double sharedLeft = double.NegativeInfinity, sharedRight = double.PositiveInfinity;
            for (int line = 0; line < lines.Length; line++)
            {
                if (lines[line].Length == 0) continue;
                double slack = Math.Max(0, available[line] - widths[lines[line]]) / (2 * scaleX);
                sharedLeft = Math.Max(sharedLeft, centers[line] - slack);
                sharedRight = Math.Min(sharedRight, centers[line] + slack);
            }
            // Align the paragraph when every occupied strip admits the same center at this font.
            if (sharedLeft <= sharedRight)
                Array.Fill(centers, anchor is { } target ? Math.Clamp(target.X - bubble.Left, sharedLeft, sharedRight) : (sharedLeft + sharedRight) / 2);
            else
                for (int line = 0; line < lines.Length; line++)
                {
                    if (lines[line].Length == 0) continue;
                    double slack = Math.Max(0, available[line] - widths[lines[line]]) / (2 * scaleX);
                    // Use remaining space to minimize stagger without leaving any row's safe strip.
                    centers[line] = Math.Clamp((sharedLeft + sharedRight) / 2, centers[line] - slack, centers[line] + slack);
                }
            // Clearance: the nearest outline from either end of every line, across and up or down, capped at a line.
            int clearance = lineHeight;
            for (int line = 0; line < lines.Length; line++)
            {
                if (lines[line].Length == 0) continue;
                int half = (int)Math.Ceiling(widths[lines[line]] / (2 * scaleX));
                int middle = top + line * lineHeight + lineHeight / 2;
                // Measured from this line's own edges: a wider line under a narrower one is not near the outline.
                int above = lineHeight / 2, below = lineHeight / 2;
                foreach (int end in new[] { (int)Math.Floor(centers[line]) - half, (int)Math.Ceiling(centers[line]) + half })
                {
                    int x = Math.Clamp(end, 0, bubble.Width - 1), outward = end < centers[line] ? -1 : 1;
                    clearance = Math.Min(clearance, Math.Min(Run(x, middle, outward, 0, lineHeight),
                        Math.Min(Run(x, middle, 0, -1, above + lineHeight) - above, Run(x, middle, 0, 1, below + lineHeight) - below)));
                }
            }
            return (lines, centers, candidateBounds, sharedLeft <= sharedRight, sharedLeft - sharedRight, clearance, breakCost, names[0, 0]);
        }

        // Positions near the centre are tried for every line count holding the fewest lines of text and up to two more
        // (further rows are empty, across a neck), and the cheapest fit kept. Costs, in
        // pixels: each pixel of margin short of enough (a tenth of the contour's smaller side, at most half a line) 3; a
        // block far from the balloon's shape (a long line across a round balloon) 3 per unit past the tolerance; each
        // line between the block's centre and the contour's centre of area 2; each extra line of text 4; a break between words
        // without a space 1, before a particle or inside a name 20; an empty line (a gap across a neck) 5. Stagger only
        // stands in when nothing aligns. Extra lines must neither leave a scrap of under four glyphs nor, past two lines, average under
        // seven glyphs a line (a small balloon keeps two full lines, not a stack), unless the whole text is that short
        // (ไป มา parted across a neck).
        // The contour and the text's grapheme count bound useful rows; no corpus-sized line cap.
        int maxCount = Math.Min(Glyphs(text.Text), (bubble.Height - 4) / lineHeight);
        int step = Math.Max(1, lineHeight / 3);
        int enough = Math.Clamp(Math.Min(bubble.Width, bubble.Height) / 10, 3, Math.Max(3, lineHeight / 2));
        var fits = new List<(bool Centred, int Clearance, string[] Lines, double[] Centers, Drawing.Rectangle Box, double Cost, int Names, bool Aligned)>();
        for (int count = minimumLines; count <= maxCount; count++)
        {
            // The bounds' centre, positions around the contour's centre of area (the body of a lobe, not its neck), and
            // for a block that must not straddle a gap, the top and bottom.
            int centered = bubble.Top + (bubble.Height - count * lineHeight) / 2;
            int anchored = anchor is { } anchorAt ? (int)Math.Round(anchorAt.Y - count * lineHeight / 2d) : centered;
            var tops = new List<int> { centered, anchored };
            if (!allowGaps) tops.AddRange(new[] { bubble.Bottom - count * lineHeight - 2, bubble.Top + 2 });
            int reach = Math.Max(lineHeight, bubble.Height * 15 / 100);
            for (int top = bubble.Top + 2; top <= bubble.Bottom - count * lineHeight - 2; top += step)
                if (Math.Abs(top + count * lineHeight / 2d - centroid) <= reach) tops.Add(top);
            foreach (int top in tops.Distinct())
            {
                if (Fit(count, top) is not { } fit) continue;
                int occupied = fit.Lines.Count(row => row.Length > 0);
                // Moving off the bounds' centre must buy room: a cramped block there waits for a smaller size instead.
                if (occupied > minimumLines + 2 || occupied > minimumLines && Glyphs(text.Text) >= 8
                    && (fit.Lines.Any(row => row.Length > 0 && Glyphs(row) < 4) || occupied > 2 && Glyphs(text.Text) < 7 * occupied)
                    || allowGaps && top != centered && !(top == anchored && occupied == count) && fit.Clearance < enough / 2) continue;
                double blockWidth = fit.Lines.Max(row => row.Length > 0 ? widths[row] : 0) / scaleX;
                double shape = Math.Max(0, Math.Abs(Math.Log(blockWidth / (occupied * lineHeight)
                    / (1.4 * bubble.Width / bubble.Height))) - .7);
                double cost = 3 * Math.Max(0, enough - fit.Clearance) + 3 * shape
                    + 2 * Math.Abs(top + count * lineHeight / 2d - centroid) / lineHeight + 4 * (occupied - minimumLines)
                    + 20 * fit.Breaks + (occupied < count ? 5 : 0) + (fit.Aligned ? 0 : 1000 + fit.Spread);
                // Centred: every line set, aligned, within a few pixels of the source's centre.
                bool centred = anchor is { } source && top == anchored && occupied == count && fit.Aligned
                    && Math.Abs(bubble.Left + fit.Centers[0] - source.X) <= 4;
                fits.Add((centred, fit.Clearance, fit.Lines, fit.Centers, fit.Box, cost, fit.Names, fit.Aligned));
            }
        }
        if (fits.Count == 0) return false;
        var chosen = fits[SubtitleLayout.CentredFit(fits.ConvertAll(fit => (fit.Centred, fit.Clearance, fit.Cost)), enough)];
        int room = Math.Min(enough / 2, fits.Max(fit => fit.Clearance));
        bool held = fits.Any(fit => fit.Centred && fit.Clearance >= room);
        chosen = fits.Where(fit => (!held || fit.Centred && fit.Clearance >= room)
                && fit.Aligned == chosen.Aligned
                && fit.Lines.Count(row => row.Length > 0) == chosen.Lines.Count(row => row.Length > 0))
            .OrderBy(fit => fit.Names).ThenBy(fit => fit.Cost).First();
        // Empty rows that skip a narrow top of the contour are space above the block, not blank lines of the caption.
        int lead = Array.FindIndex(chosen.Lines, row => row.Length > 0), trail = Array.FindLastIndex(chosen.Lines, row => row.Length > 0);
        var chosenLines = chosen.Lines[lead..(trail + 1)];
        var chosenCenters = chosen.Centers[lead..(trail + 1)];
        text.Text = string.Join("\n", chosenLines);
        text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        text.LineHeight = lineHeight * scaleY;
        // Allocate only the occupied line extents; an empty contour strip is not caption area.
        double occupiedLeft = double.PositiveInfinity, occupiedRight = double.NegativeInfinity;
        for (int line = 0; line < chosenLines.Length; line++)
        {
            if (chosenLines[line].Length == 0) continue;
            var ink = new FormattedText(chosenLines[line], text.Language.GetEquivalentCulture(), text.FlowDirection,
                typeface, text.FontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip);
            double lineLeft = chosenCenters[line] - ink.WidthIncludingTrailingWhitespace / (2 * scaleX);
            // Thai marks can paint outside the advance width.
            occupiedLeft = Math.Min(occupiedLeft, lineLeft + Math.Min(0, ink.OverhangLeading) / scaleX);
            occupiedRight = Math.Max(occupiedRight, lineLeft
                + Math.Max(ink.WidthIncludingTrailingWhitespace, ink.Width - ink.OverhangTrailing) / scaleX);
        }
        int boxLeft = Math.Max(0, (int)Math.Floor(occupiedLeft) - 2);
        int boxRight = Math.Min(bubble.Width, (int)Math.Ceiling(occupiedRight) + 2);
        double boxCenter = (boxLeft + boxRight) / 2d;
        var effects = new TextEffectCollection();
        for (int line = 0, start = 0; line < chosenLines.Length; start += chosenLines[line++].Length + 1)
            if (chosenLines[line].Length > 0 && chosenCenters[line] != boxCenter)
                effects.Add(new TextEffect { PositionStart = start, PositionCount = chosenLines[line].Length,
                    Transform = new TranslateTransform((chosenCenters[line] - boxCenter) * scaleX, 0) });
        effects.Freeze();
        text.TextEffects = effects;
        bounds = new Drawing.Rectangle(bubble.Left + boxLeft, chosen.Box.Top + lead * lineHeight, boxRight - boxLeft, chosenLines.Length * lineHeight);
        return true;
    }

    private static bool LinesFitCover(TextBlock text, Drawing.Rectangle bounds, Drawing.Rectangle capture,
        SourceCoverPlan plan, SourceCoverPlan[] neighbors, double scaleX, double scaleY, double insetY,
        RenderWorkBudget workBudget, CancellationToken cancellationToken,
        Func<Drawing.Rectangle, bool>? plainLine = null, double? measuredHeight = null, Dictionary<string, double>? widths = null,
        int clearance = 0)
    {
        // Rich layers must keep their complete padded rectangle inside the qualified ground.
        // The per-line body shortcut does not account for outlines, miter joins or offset shadow.
        if (text is OutlinedTextBlock { HasPaint: true })
        {
            var painted = Drawing.Rectangle.Inflate(bounds, clearance, clearance);
            if (plainLine is not null) return plainLine(painted);
            for (int y = painted.Top; y < painted.Bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workBudget.SampleBackgroundRow(painted.Width);
                if (plan.CoversRow(painted.Left - capture.X, y - capture.Y, painted.Width)) continue;
                for (int x = painted.Left; x < painted.Right; x++)
                    if (!CoveredForCaption(x - capture.X, y - capture.Y, plan, neighbors, workBudget)) return false;
            }
            return true;
        }
        // A bubble's rounded corners need not contain the empty corners of a centered text block.
        var lines = text.Text.Replace("\r", "").Split('\n');
        double lineHeight = (measuredHeight ?? text.DesiredSize.Height) / lines.Length;
        var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        for (int line = 0, start = 0; line < lines.Length; start += lines[line++].Length + 1)
        {
            if (widths is null || !widths.TryGetValue(lines[line], out double measured))
            {
                measured = new FormattedText(lines[line], text.Language.GetEquivalentCulture(),
                    text.FlowDirection, typeface, text.FontSize, text.Foreground,
                    VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;
                if (widths is not null) widths[lines[line]] = measured;
            }
            int width = (int)Math.Ceiling(measured / scaleX) + 2;
            double offset = text.TextEffects?.Where(effect => effect.PositionStart <= start
                && effect.PositionStart + effect.PositionCount > start).Sum(effect => effect.Transform?.Value.OffsetX ?? 0) ?? 0;
            int left = bounds.Left + (bounds.Width - width) / 2 + (int)Math.Round(offset / scaleX);
            int top = bounds.Top + (int)Math.Floor((insetY + line * lineHeight) / scaleY);
            int bottom = bounds.Top + (int)Math.Ceiling((insetY + (line + 1) * lineHeight) / scaleY);
            left -= clearance;
            width += 2 * clearance;
            top -= clearance;
            bottom += clearance;
            if (plainLine is not null)
            {
                if (!plainLine(new Drawing.Rectangle(left, top, width, bottom - top))) return false;
                continue;
            }
            for (int y = top; y < bottom; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workBudget.SampleBackgroundRow(width);
                if (plan.CoversRow(left - capture.X, y - capture.Y, width)) continue;
                for (int x = left; x < left + width; x++)
                    if (!CoveredForCaption(x - capture.X, y - capture.Y, plan, neighbors, workBudget)) return false;
            }
        }
        return true;
    }

    private static bool CoveredForCaption(int x, int y, SourceCoverPlan plan,
        SourceCoverPlan[] neighbors, RenderWorkBudget budget)
    {
        if (plan.Covers(x, y)) return true;
        foreach (var neighbor in neighbors)
        {
            budget.SampleBackgroundRow(1);
            if (neighbor.Covers(x, y)) return true;
        }
        return false;
    }

    internal static Drawing.Rectangle PermittedCaptionArea(Drawing.Rectangle source, Drawing.Rectangle capture)
    {
        if (source.Width <= 0 || source.Height <= 0) return Drawing.Rectangle.Empty;
        var permitted = source;
        permitted.Inflate(Math.Max(48, (int)Math.Ceiling(source.Width * 0.75)),
            Math.Max(36, (int)Math.Ceiling(source.Height * 0.4)));
        return Drawing.Rectangle.Intersect(permitted, capture);
    }

    private void EnsureMaskCache(BitmapSource frame, Drawing.Rectangle capture)
    {
        int patchRevision = InpaintedArt.PreparedRevision(frame);
        if (ReferenceEquals(maskFrame, frame) && maskCapture == capture && maskPatchRevision == patchRevision) return;
        maskPatchRevision = patchRevision;
        maskFrame = frame;
        maskCapture = capture;
        maskCache.Clear();
        sourceCoverCache.Clear();
        sourcePlanCache.Clear();
        letterHeightCache.Clear();
    }

    private static bool CanUseLegacyMonochromeCover(Drawing.Rectangle source, Drawing.Rectangle mask,
        Drawing.Rectangle capture, byte[] pixels, CancellationToken cancellationToken)
    {
        if (!SourceCover.IsWithinBudget(mask)) return false;
        int samples = 0, min = 255, max = 0;
        for (int y = mask.Top; y < mask.Bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = mask.Left; x < mask.Right; x++)
            {
                if (source.Contains(x, y)) continue;
                int offset = ((y - capture.Top) * capture.Width + x - capture.Left) * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                if (Math.Max(Math.Abs(r - g), Math.Max(Math.Abs(r - b), Math.Abs(g - b))) > 12)
                    return false;
                int shade = (r + g + b) / 3;
                min = Math.Min(min, shade);
                max = Math.Max(max, shade);
                samples++;
            }
        }
        if (samples < 4 || max - min > 32) return false;
        // The fill comes from the ring, so the ground inside must be the ring's too. Mostly lighter ground inside is a
        // balloon the box overlaps (lobes merged with a sound effect on screentone); a flat ring-grey slab buries it.
        var inside = Drawing.Rectangle.Intersect(source, capture);
        long lighter = 0, total = 0;
        for (int y = inside.Top; y < inside.Bottom; y += 2)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = inside.Left; x < inside.Right; x += 2, total++)
            {
                int offset = ((y - capture.Top) * capture.Width + x - capture.Left) * 4;
                if ((pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3 > max + 24) lighter++;
            }
        }
        return lighter * 5 <= total * 2;
    }

    internal static Brush MaskBrush(Drawing.Rectangle mask, Drawing.Rectangle capture, byte[]? pixels,
        CancellationToken cancellationToken = default)
    {
        if (pixels is null) return Brushes.White;
        cancellationToken.ThrowIfCancellationRequested();
        if (!SourceCover.IsWithinBudget(mask)) throw new SubtitleLayoutException(limit: "mask-brush-pixels");
        var fill = new byte[checked(mask.Width * mask.Height * 4)];
        var above = Sample(mask.Left + mask.Width / 2 - 6, mask.Left + mask.Width / 2 + 6, mask.Top - 8);
        var below = Sample(mask.Left + mask.Width / 2 - 6, mask.Left + mask.Width / 2 + 6, mask.Bottom + 8);
        for (int y = 0; y < mask.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sourceY = Math.Clamp(mask.Top + y, capture.Top, capture.Bottom - 1);
            var left = Sample(mask.Left - 14, mask.Left - 2, sourceY);
            var right = Sample(mask.Right + 2, mask.Right + 14, sourceY);
            if (left is null && right is null)
            {
                left = above ?? below ?? Colors.White;
                right = below ?? above ?? Colors.White;
            }
            else { left ??= right; right ??= left; }
            if (above is Color top && below is Color bottom && Similar(top, bottom)
                && left is Color leftColor && right is Color rightColor)
            {
                bool leftMatches = Similar(leftColor, top) && Similar(leftColor, bottom);
                bool rightMatches = Similar(rightColor, top) && Similar(rightColor, bottom);
                if (leftMatches && !rightMatches) right = leftColor;
                else if (rightMatches && !leftMatches) left = rightColor;
            }
            for (int x = 0; x < mask.Width; x++)
            {
                double t = (x + 0.5) / mask.Width;
                int offset = (y * mask.Width + x) * 4;
                fill[offset] = (byte)Math.Round(left!.Value.B * (1 - t) + right!.Value.B * t);
                fill[offset + 1] = (byte)Math.Round(left.Value.G * (1 - t) + right.Value.G * t);
                fill[offset + 2] = (byte)Math.Round(left.Value.R * (1 - t) + right.Value.R * t);
                fill[offset + 3] = 255;
            }
        }
        var texture = BitmapSource.Create(mask.Width, mask.Height, 96, 96, PixelFormats.Bgra32, null, fill, mask.Width * 4);
        texture.Freeze();
        var brush = new ImageBrush(texture) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;

        static bool Similar(Color first, Color second) => Math.Abs(first.R - second.R) <= 32
            && Math.Abs(first.G - second.G) <= 32 && Math.Abs(first.B - second.B) <= 32;

        Color? Sample(int startX, int endX, int centerY)
        {
            startX = Math.Max(startX, capture.Left);
            endX = Math.Min(endX, capture.Right);
            if (startX >= endX || centerY < capture.Top - 4 || centerY >= capture.Bottom + 4) return null;
            int top = Math.Max(capture.Top, centerY - 4), bottom = Math.Min(capture.Bottom, centerY + 5);
            int brightest = 0;
            for (int sy = top; sy < bottom; sy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int sx = startX; sx < endX; sx++)
                {
                    int offset = ((sy - capture.Top) * capture.Width + sx - capture.Left) * 4;
                    brightest = Math.Max(brightest, (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3);
                }
            }
            long b = 0, g = 0, r = 0;
            int count = 0;
            for (int sy = top; sy < bottom; sy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int sx = startX; sx < endX; sx++)
                {
                    int offset = ((sy - capture.Top) * capture.Width + sx - capture.Left) * 4;
                    if ((pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3 < brightest - 24) continue;
                    b += pixels[offset]; g += pixels[offset + 1]; r += pixels[offset + 2]; count++;
                }
            }
            return count == 0 ? null : Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
        }
    }

    internal static Brush ForegroundBrush(Brush background)
    {
        Color? color = background is SolidColorBrush solid ? solid.Color : null;
        if (background is ImageBrush { ImageSource: BitmapSource image })
        {
            var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            bgra.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), pixel, 4, 0);
            color = Color.FromRgb(pixel[2], pixel[1], pixel[0]);
        }
        if (color is { } sampled)
        {
            double luminance = (0.299 * sampled.R) + (0.587 * sampled.G) + (0.114 * sampled.B);
            if (luminance < 145) return Brushes.White;
        }
        return Brushes.Black;
    }
    public void RefreshControlExclusion()
    {
        Dispatcher.VerifyAccess();
        if (handle == 0) return;
        var desktop = Forms.SystemInformation.VirtualScreen;
        var transform = HwndSource.FromHwnd(handle)?.CompositionTarget?.TransformFromDevice;
        if (transform is null) return;
        var clip = new RectangleGeometry(new Rect(0, 0, desktop.Width * transform.Value.M11, desktop.Height * transform.Value.M22));
        if (ControlsHandle != 0 && IsWindowVisible(ControlsHandle) && !IsIconic(ControlsHandle)
            && GetWindowRect(ControlsHandle, out var controls))
        {
            var hole = new RectangleGeometry(new Rect((controls.Left - desktop.X) * transform.Value.M11,
                (controls.Top - desktop.Y) * transform.Value.M22,
                (controls.Right - controls.Left) * transform.Value.M11, (controls.Bottom - controls.Top) * transform.Value.M22));
            exclusion = new CombinedGeometry(GeometryCombineMode.Exclude, clip, hole);
        }
        else exclusion = clip;
        canvas.Clip = LiftClip((double)GetValue(LiftProgressProperty));
        Repaint();
    }
    private (Drawing.Rectangle Desktop, double ScaleX, double ScaleY) PrepareWindow()
    {
        new WindowInteropHelper(this).EnsureHandle();
        // A tight area selection may have no room beside its text. Let captions use its monitor.
        var desktop = Forms.SystemInformation.VirtualScreen;
        if (!SetWindowPos(handle, new nint(-1), desktop.X, desktop.Y, desktop.Width, desktop.Height, 0x0010 | 0x0200))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot position the subtitle overlay.");

        var transform = HwndSource.FromHwnd(handle)?.CompositionTarget?.TransformFromDevice
            ?? throw new InvalidOperationException("Subtitle overlay has no display transform.");
        double scaleX = transform.M11, scaleY = transform.M22;
        canvas.Width = desktop.Width * scaleX;
        canvas.Height = desktop.Height * scaleY;

        RefreshControlExclusion();
        return (desktop, scaleX, scaleY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rectangle);
    private void ConfigureNativeWindow()
    {
        handle = new WindowInteropHelper(this).Handle;
        // Layered + transparent makes clicks pass through to other applications, including scrolling.
        const int index = -20;
        int style = GetWindowLong(handle, index) | 0x00000020 | 0x00000080 | 0x08000000;
        Marshal.SetLastPInvokeError(0);
        if (SetWindowLong(handle, index, style) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot make subtitles click-through.");
        HwndSource.FromHwnd(handle)?.AddHook((nint _, int message, nint wParam, nint lParam, ref bool handled) => {
            if (message == 0x0084) { handled = true; return new nint(-1); } // HTTRANSPARENT
            if (message == 0x0021) { handled = true; return new nint(3); } // MA_NOACTIVATE
            return nint.Zero;
        });
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            || !SetWindowDisplayAffinity(handle, 0x00000011)
            || !GetWindowDisplayAffinity(handle, out uint affinity) || affinity != 0x00000011)
            throw new InvalidOperationException("Windows cannot exclude the subtitle overlay from capture. Windows 10 version 2004 or newer and desktop composition are required; translation was stopped to prevent OCR feedback.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("icu.dll", EntryPoint = "ubrk_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint IcuBreakOpen(int type, [MarshalAs(UnmanagedType.LPStr)] string locale,
        nint text, int length, ref int status);
    [DllImport("icu.dll", EntryPoint = "ubrk_first", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakFirst(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_next", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakNext(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_getRuleStatus", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IcuBreakRuleStatus(nint iterator);
    [DllImport("icu.dll", EntryPoint = "ubrk_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void IcuBreakClose(nint iterator);
}
