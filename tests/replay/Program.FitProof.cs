using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using Translumo.Local;

internal static partial class Program
{
    private sealed record FitProofCandidate(string Family, int Weight, string FontSha256, string[] Lines,
        double FontPixels, double Compression, double LetterHeightPixels, double Width, double Height, double ContainedIou)
    {
        public double AnchorOffsetX { get; init; }
        public double AnchorOffsetY { get; init; }
        public double HardCenterBiasX { get; init; }
        public double HardCenterBiasY { get; init; }
        public double PlacementBiasX { get; init; }
        public double PlacementBiasY { get; init; }
        public double? NativeLetterHeightPixels { get; init; }
        public double? NativeFillWidth { get; init; }
        public double? NativeFillHeight { get; init; }
        public double? NativePaintedWidth { get; init; }
        public double? NativePaintedHeight { get; init; }
        public double? NativeSlotWidth { get; init; }
        public double? NativeRequiredWidth { get; init; }
        public double? NativeFormatWidth { get; init; }
        public string? NativeTopology { get; init; }
        public string? NativeFullTopology { get; init; }
    }
    private sealed record FitProofPaint(string SourceSha256, double HardRadiusPerEm, double HardMinimumRadiusPixels,
        bool Miter, double SlantDeg, double BodyFontPixels)
    {
        public FaceMatch? FaceDecision { get; init; }
        public HardFootprint? SourceFootprint { get; init; }
        public FitProofPadding? Padding { get; init; }
        public double CapturePixelsPerDip { get; init; } = 1;
    }
    private sealed record FitProofPadding(double HardPerEm, double GlowRadiusPerEm, double GlowDxPerEm, double GlowDyPerEm,
        double ShadowRadiusPerEm, double ShadowDxPerEm, double ShadowDyPerEm, double LegacyPerEm);
    private sealed record NativeFitProofCandidate(string Family, int Weight, string FontSha256, string[] Lines,
        double WidthPerEm, double HeightPerEm, double LetterHeightPerEm, double FontCapPixels,
        double FontPixels, double Compression, double LetterHeightPixels, double PaintedWidth, double PaintedHeight);
    private sealed record ActualFitSample(double FontPixels, double LetterHeightPixels, double FillWidth, double FillHeight,
        double PlacementBiasX, double PlacementBiasY, double PaintedWidth, double PaintedHeight,
        double SlotWidth, double RequiredWidth, double FormatWidth, string Topology, string FullTopology,
        double SearchWidth, double SearchHeight, bool SearchFits, bool Fits);
    private sealed record ActualFitCandidate(string Family, int Weight, string[] Lines, double FontCapPixels,
        ActualFitSample[] Samples, ActualFitSample? Best);
    private sealed record HardFitProofDomain(double MinimumWidthPerEm, double MaximumWidthPerEm,
        double MinimumHeightPerEm, double MaximumHeightPerEm, double FontCapPixels, double BodyFloorPixels,
        double LetterHeightPerEm, double MinimumFontPixels);
    private sealed record HardOverflowWitness(string Family, int Weight, string FontSha256, string[] Lines,
        double FontPixels, double Compression, double LetterHeightPixels, double Width, double Height, double Iou);
    private sealed record HardFitProofCandidate(string Family, int Weight, string[] Lines, double IouUpperBound,
        FitProofCandidate? ContainedWitness, HardFitProofDomain Domain, bool FitsAtBodyFloor,
        HardOverflowWitness? CenteredOverflowWitness, NativeFitProofCandidate? NativeFit);

    private sealed class FitProofArrangement : IDisposable
    {
        private readonly Canvas canvas = new();
        private readonly Window window;
        internal FitProofArrangement()
        {
            window = new Window { Content = canvas, ShowInTaskbar = false };
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        }
        internal Geometry Shape(Typeface typeface, string[] lines, double fontPixels, double scale,
            Geometry nominal, FormattedText nominalText, FitProofPaint paint, out Point nominalCenter,
            out double nativeLetterHeight, out double slotWidth, out double requiredWidth,
            out double formatWidth, out Geometry fullGeometry)
        {
            double ratio = fontPixels / 100;
            Rect raw = nominal.Bounds;
            var padding = FitProofPaintPadding(fontPixels, paint.Padding!);
            double left = padding.Left - Math.Min(0, raw.Left * ratio);
            double top = padding.Top - Math.Min(0, raw.Top * ratio);
            double right = padding.Right + Math.Max(0, raw.Right - nominalText.WidthIncludingTrailingWhitespace) * ratio;
            double bottom = padding.Bottom + Math.Max(0, raw.Bottom - nominalText.Height) * ratio;
            double textWidth = Math.Max(nominalText.WidthIncludingTrailingWhitespace, raw.Right) * ratio + left + padding.Right;
            double textHeight = Math.Max(nominalText.Height, raw.Bottom) * ratio + top + padding.Bottom;
            nominalCenter = new((raw.X + raw.Width / 2) * ratio + left,
                (raw.Y + raw.Height / 2) * ratio + top);
            var text = new OutlinedTextBlock {
                Text = string.Join("\n", lines), FontFamily = typeface.FontFamily, FontStyle = typeface.Style,
                FontWeight = typeface.Weight, FontStretch = typeface.Stretch, FontSize = fontPixels / scale,
                Foreground = Brushes.Black, Language = XmlLanguage.GetLanguage("th-TH"),
                TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center,
                LineHeight = fontPixels / scale * 1.05, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Padding = new Thickness(left / scale, top / scale, right / scale, bottom / scale),
                Width = textWidth / scale, Height = textHeight / scale
            };
            var source = paint.SourceFootprint!;
            var border = new Border { Width = source.Width / scale, Height = source.Height / scale, Child = text };
            canvas.Children.Clear(); canvas.Children.Add(border);
            var size = new Size(border.Width, border.Height);
            border.Measure(size); border.Arrange(new Rect(size));
            Require(Math.Abs(VisualTreeHelper.GetDpi(text).PixelsPerDip - scale) < 1e-10,
                "Arranged fit-proof visual has a different display DPI.");
            nativeLetterHeight = text.LineLetterHeight() * scale;
            double slot = Math.Max(1, text.ActualWidth - text.Padding.Left - text.Padding.Right);
            slotWidth = slot * scale;
            var full = new FormattedText(string.Join("\n", lines), CultureInfo.GetCultureInfo("th-TH"),
                FlowDirection.LeftToRight, typeface, fontPixels / scale, Brushes.Black, scale) {
                LineHeight = fontPixels / scale * 1.05
            };
            requiredWidth = full.WidthIncludingTrailingWhitespace * scale;
            double formattedWidth = Math.Max(slot, full.WidthIncludingTrailingWhitespace + 1 / scale);
            formatWidth = formattedWidth * scale;
            full.TextAlignment = TextAlignment.Center;
            full.MaxTextWidth = formattedWidth;
            // Match the renderer's single global origin before comparing every contour coordinate.
            fullGeometry = full.BuildGeometry(new Point(text.Padding.Left - (formattedWidth - slot) / 2,
                text.Padding.Top));
            var result = text.BuildTextGeometry();
            if (Environment.GetEnvironmentVariable("T19_FIT_TRACE") == "1")
                Console.WriteLine("T19-PROOF-TRACE " + JsonSerializer.Serialize(new {
                    text.Text, text.FontSize, text.ActualWidth, text.Padding,
                    SlotWidth = text.ActualWidth - text.Padding.Left - text.Padding.Right,
                    Bounds = result.Bounds, NominalCenter = nominalCenter
                }));
            return result;
        }
        public void Dispose() => window.Close();
    }

    // An offline oracle, deliberately independent of DisplayFootprint's search and selected face.
    private static void WriteFitProof(string inputsPath, string outputPath)
    {
        CheckFitProofMath();
        using var arrangement = new FitProofArrangement();
        using var inputs = JsonDocument.Parse(File.ReadAllText(inputsPath));
        var root = inputs.RootElement;
        string labelsPath = root.GetProperty("labelsPath").GetString()!;
        string labelsHash = Hash(labelsPath);
        Require(labelsHash.Equals(root.GetProperty("labelsSha256").GetString(), StringComparison.OrdinalIgnoreCase), "Fit-proof labels changed.");
        using var labels = JsonDocument.Parse(File.ReadAllText(labelsPath));
        string fontRoot = root.GetProperty("fontRoot").GetString()!;
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fontRoot, "manifest.json")));
        var entries = new List<object>();
        string? preparedPath = null;
        Dictionary<string, FitProofPaint>? sourcePaints = null;
        foreach (var target in root.GetProperty("targets").EnumerateArray())
        {
            string viewId = target.GetProperty("view").GetString()!, targetId = target.GetProperty("target").GetString()!;
            var view = labels.RootElement.GetProperty("views").EnumerateArray().Single(v => v.GetProperty("id").GetString() == viewId);
            var label = view.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("id").GetString() == targetId);
            string savedPath = target.GetProperty("savedPath").GetString()!;
            Require(Hash(savedPath).Equals(target.GetProperty("savedSha256").GetString(), StringComparison.OrdinalIgnoreCase), "Fit-proof frozen OCR changed.");
            var footprint = label.GetProperty("footprint");
            double width = footprint.GetProperty("width").GetDouble(), height = footprint.GetProperty("height").GetDouble();
            double sourceHeight = label.GetProperty("letterHeight").GetDouble(), dpi = view.GetProperty("dpi").GetDouble();
            string role = label.GetProperty("role").GetString()!, text = target.GetProperty("text").GetString()!;
            double cap = (role is "Title" or "Banner" ? 160 : 72) * dpi / 96;
            string[] words = SubtitleOverlay.ThaiWords(text);
            Require(string.Concat(words) == text, "Fit-proof segmentation changed the target text.");
            var partitions = new List<string[]> { new[] { text } };
            for (int split = 1; split < words.Length; split++)
            {
                string first = string.Concat(words.Take(split)).TrimEnd(), last = string.Concat(words.Skip(split)).TrimStart();
                if (first.Length > 0 && last.Length > 0) partitions.Add(new[] { first, last });
            }
            var candidates = new List<FitProofCandidate>();
            if (preparedPath != savedPath)
            {
                sourcePaints = PrepareFitProofPaint(savedPath, view);
                preparedPath = savedPath;
            }
            FitProofPaint? paint = sourcePaints!.GetValueOrDefault(target.GetProperty("regionId").GetString()!);
            if (paint is not null)
                Require(paint.SourceSha256.Equals(view.GetProperty("sourceSha256").GetString(), StringComparison.OrdinalIgnoreCase)
                    && double.IsFinite(paint.HardRadiusPerEm) && paint.HardRadiusPerEm >= 0
                    && double.IsFinite(paint.HardMinimumRadiusPixels) && paint.HardMinimumRadiusPixels >= 0
                    && double.IsFinite(paint.BodyFontPixels) && paint.BodyFontPixels > 0
                    && double.IsFinite(paint.CapturePixelsPerDip) && paint.CapturePixelsPerDip > 0
                    && double.IsFinite(paint.SlantDeg) && Math.Abs(paint.SlantDeg) <= 20,
                    "Invalid or mismatched source paint proof.");
            var hardPartitions = new List<string[]>(partitions);
            // Three rows for every target is a permissive superset, including missing frozen orientation flags.
                for (int first = 1; first < words.Length - 1; first++)
                for (int second = first + 1; second < words.Length; second++)
                    hardPartitions.Add(new[] { string.Concat(words.Take(first)).TrimEnd(),
                        string.Concat(words.Skip(first).Take(second - first)).Trim(), string.Concat(words.Skip(second)).TrimStart() });
            var hardCandidates = new List<HardFitProofCandidate>();
            var hardShapes = new List<(string Family, int Weight, string Hash, string[] Lines, Geometry Shape,
                double LetterHeight, double Cap, NativeFitProofCandidate? NativeFit, ActualFitCandidate? ActualFit, Typeface Typeface)>();
            var nativeCandidates = new List<NativeFitProofCandidate>();
            var actualCandidates = new List<ActualFitCandidate>();
            bool abstainedKanit = paint?.FaceDecision is { Family: "Kanit", Weight: 700, AbstainReason: { Length: > 0 } };
            int faces = 0;
            foreach (var face in manifest.RootElement.GetProperty("faces").EnumerateArray())
            {
                string family = face.GetProperty("family").GetString()!, file = Path.GetFullPath(Path.Combine(fontRoot, face.GetProperty("file").GetString()!));
                int weight = face.GetProperty("weight").GetInt32();
                var font = new FontFamily(new Uri(Path.GetDirectoryName(file)! + Path.DirectorySeparatorChar), "./#" + family);
                var typeface = new Typeface(font, FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
                string hash = Hash(file);
                Require(typeface.TryGetGlyphTypeface(out var glyph) && glyph.FontUri.IsFile
                    && Path.GetFullPath(glyph.FontUri.LocalPath).Equals(file, StringComparison.OrdinalIgnoreCase)
                    && hash.Equals(face.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase), "Fit-proof font substitution/hash mismatch.");
                faces++;
                foreach (var lines in hardPartitions)
                {
                    var shapes = lines.Select(line => new FormattedText(line, CultureInfo.GetCultureInfo("th-TH"),
                        FlowDirection.LeftToRight, typeface, 100, Brushes.Black, 1).BuildGeometry(new Point()).Bounds).ToArray();
                    if (shapes.Any(shape => shape.IsEmpty)) continue;
                    var block = new FormattedText(string.Join("\n", lines), CultureInfo.GetCultureInfo("th-TH"),
                        FlowDirection.LeftToRight, typeface, 100, Brushes.Black, 1) { LineHeight = 105 };
                    block.MaxTextWidth = block.WidthIncludingTrailingWhitespace + .001;
                    block.TextAlignment = TextAlignment.Center;
                    var geometry = block.BuildGeometry(new Point());
                    double inkWidth = geometry.Bounds.Width / 100, inkHeight = geometry.Bounds.Height / 100;
                    double letterHeight = shapes.Select(shape => shape.Height / 100).Order().ElementAt(shapes.Length / 2);
                    var fitted = FitProofMaximum(inkWidth, inkHeight, width, height, Math.Min(cap, 1.25 * sourceHeight / letterHeight));
                    NativeFitProofCandidate? nativeFit = null;
                    ActualFitCandidate? actualFit = null;
                    if (abstainedKanit && family == "Kanit" && weight == 700
                        && paint?.SourceFootprint is { } native && paint.Padding is { } padding)
                    {
                        double nativeCap = Math.Min(cap, 1.25 * sourceHeight / letterHeight);
                        var fit = NativePaintedMaximum(inkWidth, inkHeight, native.Width, native.Height,
                            nativeCap, paint.SlantDeg, padding);
                        nativeFit = new(family, weight, hash, lines, inkWidth, inkHeight, letterHeight,
                            nativeCap, fit.Em, .85, fit.Em * letterHeight, fit.Width, fit.Height);
                        if (lines.Length <= 2)
                        {
                            actualFit = ProbeActualFit(family, weight, lines, nativeCap, typeface, geometry, block,
                                paint, arrangement, 1.25 * sourceHeight);
                            actualCandidates.Add(actualFit);
                        }
                    }
                    if (lines.Length <= 2)
                    {
                        candidates.Add(new(family, weight, hash, lines, fitted.Em, fitted.Compression,
                            fitted.Em * letterHeight, fitted.Width, fitted.Height, fitted.Width * fitted.Height / (width * height)));
                        if (nativeFit is not null) nativeCandidates.Add(nativeFit);
                    }
                    if (paint is not null)
                        hardShapes.Add((family, weight, hash, lines, geometry, letterHeight,
                            Math.Min(cap, 1.25 * sourceHeight / letterHeight), nativeFit, actualFit, typeface));
                }
            }
            Require(faces == 12 && candidates.Count == faces * partitions.Count, "Fit-proof did not enumerate the complete bundled domain.");
            var eligible = candidates.Where(candidate => !abstainedKanit || candidate.Family == "Kanit" && candidate.Weight == 700).ToArray();
            FitProofCandidate bestHeight = eligible.MaxBy(candidate => candidate.LetterHeightPixels)!;
            FitProofCandidate bestArea = eligible.MaxBy(candidate => candidate.ContainedIou)!;
            double minimumLetterHeight = Math.Min(.75 * sourceHeight, bestHeight.LetterHeightPixels);
            if (role is "Title" or "Banner") minimumLetterHeight = Math.Min(minimumLetterHeight, cap);
            double? actualMaximumLetterHeight = actualCandidates.Select(candidate => candidate.Best)
                .Where(candidate => candidate is not null).Select(candidate => (double?)candidate!.LetterHeightPixels).Max();
            if (actualMaximumLetterHeight is not null)
                minimumLetterHeight = Math.Min(minimumLetterHeight, actualMaximumLetterHeight.Value);
            // The area and height gates must admit the same candidate, not incompatible optima.
            foreach (var shape in hardShapes)
                hardCandidates.Add(ProbeHardIou(shape.Family, shape.Weight, shape.Hash, shape.Lines,
                    shape.Shape, shape.LetterHeight, width, height, shape.Cap, paint!, minimumLetterHeight, shape.NativeFit,
                    shape.NativeFit is null ? 0 : paint!.SourceFootprint!.X + paint.SourceFootprint.Width / 2 - footprint.GetProperty("x").GetDouble() - width / 2,
                    shape.NativeFit is null ? 0 : paint!.SourceFootprint!.Y + paint.SourceFootprint.Height / 2 - footprint.GetProperty("y").GetDouble() - height / 2,
                    shape.Typeface, arrangement, 1.25 * sourceHeight, shape.ActualFit?.Best));
            var eligibleHard = hardCandidates.Where(candidate => !abstainedKanit || candidate.Family == "Kanit" && candidate.Weight == 700).ToArray();
            entries.Add(new { view = viewId, target = targetId, regionId = target.GetProperty("regionId").GetString(), text,
                textSha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))),
                footprint, sourceLetterHeight = sourceHeight, dpi, role, fontCapPixels = cap,
                faceCount = faces, partitionCount = partitions.Count, lineLimit = 2, words,
                maximumLetterHeightPixels = bestHeight.LetterHeightPixels,
                minimumLetterHeightPixels = minimumLetterHeight,
                maximumContainedIou = bestArea.ContainedIou,
                facePolicy = new { kind = abstainedKanit ? "kanit-bold-abstention" : "all-bundled",
                    family = abstainedKanit ? "Kanit" : null, weight = abstainedKanit ? (int?)700 : null },
                allBundledMaximumLetterHeightPixels = candidates.Max(candidate => candidate.LetterHeightPixels),
                nativeMaximumLetterHeightPixels = nativeCandidates.Count == 0 ? (double?)null : nativeCandidates.Max(candidate => candidate.LetterHeightPixels),
                actualMaximumLetterHeightPixels = actualMaximumLetterHeight, actualCandidates,
                bestNativeHeight = nativeCandidates.MaxBy(candidate => candidate.LetterHeightPixels), nativeCandidates,
                bestHeight, bestArea, candidates,
                sourcePaint = paint, hardPartitionCount = hardPartitions.Count,
                hardIouUpperBound = eligibleHard.Length == 0 ? (double?)null : eligibleHard.Max(candidate => candidate.IouUpperBound),
                hardIouImpossible = eligibleHard.Length == 0 ? (bool?)null : eligibleHard.All(candidate => candidate.IouUpperBound < .6 - 1e-8),
                hardContainedImpossible = eligibleHard.Length == 0 ? (bool?)null : eligibleHard.All(candidate => !candidate.FitsAtBodyFloor),
                bestContainedHardWitness = eligibleHard.Select(candidate => candidate.ContainedWitness)
                    .Where(candidate => candidate is not null).MaxBy(candidate => candidate!.ContainedIou),
                bestCenteredOverflowWitness = eligibleHard.Select(candidate => candidate.CenteredOverflowWitness)
                    .Where(candidate => candidate is not null).MaxBy(candidate => candidate!.Iou),
                hardCandidates, savedPath, savedSha256 = Hash(savedPath) });
            Console.WriteLine($"FIT-PROOF {viewId}/{targetId}: {faces} faces x {partitions.Count} legal partitions; max letter {bestHeight.LetterHeightPixels:F6}px; contained fill IoU {bestArea.ContainedIou:F6}");
        }
        File.WriteAllText(outputPath, JsonSerializer.Serialize(new {
            schemaVersion = 1, method = "bundled-filled-ink-two-line-v1", labelsPath, labelsSha256 = labelsHash,
            inputsPath = Path.GetFullPath(inputsPath), inputsSha256 = Hash(inputsPath),
            applicationAssembly = AssemblyIdentity(typeof(SubtitleOverlay).Assembly),
            replayAssembly = AssemblyIdentity(typeof(Program).Assembly),
            domain = new[] {
                "Every shipped face/weight, verified primary font URI and SHA-256; all exact ThaiWords 1/2-line partitions.",
                "Filled WPF vector ink at em100, normal style/stretch, baseline 1.05em, upper-median per-line ink height; linear scaling.",
                "Compression continuously optimized within [0.85,1], unchanged source orientation, centered contained rectangle.",
                "Title/Banner font cap 160 DIP, other display roles 72 DIP; capture units are DIP*dpi/96. Upper letter-height gate 1.25*source.",
                "No outlines/glow/shadow or readability padding. This filled-ink domain is an optimistic height ceiling for painted fitting.",
                "Maximum contained fill IoU is NOT a universal hard-outline IoU impossibility certificate and must not relax that gate.",
                "Optional sourcePaint is fixed before fitting. Hard IoU certificate enumerates all legal 1/2/3-line partitions for every target, allows arbitrary centering and +/-3-degree angle error, and ignores soft effects/padding.",
                "Hard certificate is a universal upper bound, not the measured optimum; its contained witness is separately body-floor checked and does not claim full glow/shadow containment.",
                "Hard projection bound optimizes the exact IoU denominator continuously across the exported body-floor/cap interval, with arbitrary centering and +/-3-degree angle error.",
                "Only if every bundled hard rectangle fails containment at its body floor may a centered overflow witness be used. Its exact fixed-orientation IoU optimum enumerates continuous compression and em breakpoints; proportional hard paint is required over the whole interval.",
                "Body floor is intentionally not imposed on the ceiling: the consumer must keep its independent strict body floor.",
                "Native hard IoU bounds start at the body floor; actual arranged witnesses must independently meet the accepted letter-height floor.",
                "Kanit Bold abstention keeps the role default; its native painted ceiling includes source-only footprint and frozen paint padding. All raw bundled candidates remain exported.",
                "Contained hard witnesses are independently reshaped at the host display em before capture-pixel conversion, and use the native source anchor; the universal optimistic bound remains separate."
                ,"Actual native bisection follows unbounded complete-shape paint only; its best contained complete sample is finite evidence, not a mathematical global optimum under WPF rounding."
            }, entries
        }, _jsonOptions));

        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private static Dictionary<string, FitProofPaint> PrepareFitProofPaint(string savedPath, JsonElement view)
    {
        string sourcePath = view.GetProperty("sourcePath").GetString()!;
        string sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourcePath)));
        Require(sourceHash.Equals(view.GetProperty("sourceSha256").GetString(), StringComparison.OrdinalIgnoreCase),
            "Fit proof source pixels changed.");
        using var saved = JsonDocument.Parse(File.ReadAllText(savedPath));
        var fixtures = saved.RootElement.GetProperty("regions").Deserialize<RegionFixture[]>(_jsonOptions)!;
        var captions = saved.RootElement.GetProperty("captions").Deserialize<SceneItem[]>(_jsonOptions)!;
        var scene = Read<ProcessingInput>(view.GetProperty("scenePath").GetString()!);
        var observed = TextRegion.ClassifySourceText(fixtures.Select(region => new TextRegion(region.RecognizedText,
            region.Bounds.Drawing, region.PassageId, region.PassageOrder, region.PassageCount, region.TextCompleteness,
            region.ContainerCompleteness, region.MembershipEvidence, region.MembershipConfidence,
            region.SourceAssociationId, region.SourceEvidenceBounds?.Drawing) {
                Cover = new RegionCover((region.CoverParts ?? Array.Empty<CoverPartFixture>()).Select(part => new CoverPart(
                    part.Core.Drawing, part.Lettering.Drawing, part.PatchState switch {
                        "NotNeeded" => (PatchState)new PatchState.NotNeeded(),
                        "Missing" => new PatchState.Missing(Enum.Parse<PatchFailure>(part.Failure!)),
                        "Delivered" => new PatchState.Missing(PatchFailure.ArtUnavailable),
                        _ => throw new InvalidDataException("Unfinished frozen patch state.")
                    })).ToArray())
            }).ToArray(), scene.SourceLanguage).ToArray();
        var targets = fixtures.Select((region, index) => observed[index].KeepOriginal ? "" :
            !string.IsNullOrWhiteSpace(region.Translation) ? region.Translation
            : CaptionText(captions.Single(item => item.Kind == "caption" && item.RegionId == region.Id).Text)
                .Replace("\r", "").Replace("\n", "")).ToArray();
        var decoded = new FormatConvertedBitmap(new BitmapImage(new Uri(Path.GetFullPath(sourcePath))), PixelFormats.Bgra32, null, 0);
        var frame = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, scene.Dpi, scene.Dpi,
            PixelFormats.Bgra32, null, Pixels(decoded), decoded.PixelWidth * 4);
        frame.Freeze();
        var selected = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
        var overlay = new SubtitleOverlay();
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(overlay).EnsureHandle();
            double capturePixelsPerDip = 1 / (System.Windows.Interop.HwndSource.FromHwnd(handle)?.CompositionTarget?.TransformFromDevice.M22
                ?? throw new InvalidOperationException("Fit proof overlay has no display transform."));
            var evidence = overlay.PrepareStyleEvidenceAsync(frame, observed, true, CancellationToken.None).GetAwaiter().GetResult();
            var prepared = overlay.PrepareCaptionStylesAsync(frame, observed, targets, evidence, selected,
                CancellationToken.None).GetAwaiter().GetResult();
            double scale = 96 / scene.Dpi;
            var result = new Dictionary<string, FitProofPaint>();
            for (int index = 0; index < fixtures.Length; index++)
            {
                var profile = prepared.Profiles[index];
                // This scalar is the actual page-body constraint, not fitted candidate geometry.
                // Missing display preparation supplies no hard-paint certificate rather than inventing a floor.
                if (profile.DisplayFit is not { BodySize: > 0 } display) continue;
                var paint = profile.Paint;
                double radius = paint is not null ? (paint.Inner?.Width ?? 0) + (paint.Outer?.Width ?? 0)
                    : profile.Effect == CaptionEffect.Outline ? .035 : 0;
                double minimumRadius = paint is null && profile.Effect == CaptionEffect.Outline ? .6 / scale : 0;
                double slant = prepared.Evidence[index]?.SlantDeg is { } angle && Math.Abs(angle) is >= 6 and <= 20 ? angle : 0;
                var native = prepared.Evidence[index]?.Footprint;
                Halo? glow = paint?.Glow is { Opacity: > 0 } activeGlow ? activeGlow : null;
                Halo? shadow = paint?.Shadow is { Opacity: > 0 } activeShadow ? activeShadow : null;
                result[fixtures[index].Id] = new(sourceHash, radius, minimumRadius,
                    paint?.Terminals is Terminal.Pointed or Terminal.Square, slant, display.BodySize) {
                    FaceDecision = profile.Match,
                    CapturePixelsPerDip = capturePixelsPerDip,
                    Padding = new(paint is null ? 0 : radius * (paint.Terminals is Terminal.Pointed or Terminal.Square ? 2.5 : 1),
                        glow?.Radius ?? 0, glow?.Dx ?? 0, glow?.Dy ?? 0, shadow?.Radius ?? 0, shadow?.Dx ?? 0, shadow?.Dy ?? 0,
                        paint is null && profile.Effect != CaptionEffect.None ? .09 : 0),
                    SourceFootprint = native is { IsEmpty: false } box
                        ? new HardFootprint(box.X, box.Y, box.Width, box.Height, prepared.Evidence[index]?.RotationDeg ?? 0) : null
                };
            }
            return result;
        }
        finally { overlay.Close(); }
    }

    private static (double Em, double Width, double Height) NativePaintedMaximum(double inkWidth, double inkHeight,
        double width, double height, double cap, double slant, FitProofPadding padding)
    {
        double low = 0, high = cap;
        for (int iteration = 0; iteration < 48; iteration++)
        {
            double mid = (low + high) / 2;
            var extent = NativePaintedExtent(inkWidth, inkHeight, mid, slant, padding, .85);
            if (extent.Width <= width && extent.Height <= height) low = mid; else high = mid;
        }
        var fitted = NativePaintedExtent(inkWidth, inkHeight, low, slant, padding, .85);
        return (low, fitted.Width, fitted.Height);
    }

    private static (double Width, double Height) NativePaintedExtent(double inkWidth, double inkHeight,
        double em, double slant, FitProofPadding padding, double compression)
        => NativePaintedExtentFromInk(inkWidth * em, inkHeight * em, em, slant, padding, compression);

    private static (double Width, double Height) NativePaintedExtentFromInk(double inkWidth, double inkHeight,
        double em, double slant, FitProofPadding padding, double compression)
    {
            var pad = FitProofPaintPadding(em, padding);
            double h = inkHeight + 2 * Math.Max(pad.Top, pad.Bottom);
            return ((inkWidth + 2 * Math.Max(pad.Left, pad.Right)) * compression
                + Math.Abs(Math.Tan(slant * Math.PI / 180)) * h, h);
    }

    private static Thickness FitProofPaintPadding(double em, FitProofPadding padding)
    {
            double hard = padding.HardPerEm * em;
            double left = Math.Max(hard, padding.LegacyPerEm * em), right = left, top = left, bottom = left;
            if (padding.GlowRadiusPerEm > 0)
            {
                double radius = hard + padding.GlowRadiusPerEm * em;
                left = Math.Max(left, radius - padding.GlowDxPerEm * em); right = Math.Max(right, radius + padding.GlowDxPerEm * em);
                top = Math.Max(top, radius - padding.GlowDyPerEm * em); bottom = Math.Max(bottom, radius + padding.GlowDyPerEm * em);
            }
            if (padding.ShadowRadiusPerEm > 0)
            {
                double radius = padding.ShadowRadiusPerEm * em;
                left = Math.Max(left, radius - padding.ShadowDxPerEm * em); right = Math.Max(right, radius + padding.ShadowDxPerEm * em);
                top = Math.Max(top, radius - padding.ShadowDyPerEm * em); bottom = Math.Max(bottom, radius + padding.ShadowDyPerEm * em);
            }
            return new Thickness(Math.Ceiling(left), Math.Ceiling(top), Math.Ceiling(right), Math.Ceiling(bottom));
    }

    private static ActualFitCandidate ProbeActualFit(string family, int weight, string[] lines, double cap,
        Typeface typeface, Geometry nominal, FormattedText nominalText, FitProofPaint paint,
        FitProofArrangement arrangement, double maximumLetterHeight)
    {
        var samples = new List<ActualFitSample>();
        double low = 0, high = cap;
        for (int iteration = 0; iteration < 40; iteration++)
        {
            double font = (low + high) / 2, scale = paint.CapturePixelsPerDip;
            Geometry fill = arrangement.Shape(typeface, lines, font, scale, nominal, nominalText, paint,
                out Point center, out double letterHeight, out double slotWidth, out double requiredWidth,
                out double formatWidth, out Geometry full);
            double width = fill.Bounds.Width * scale, height = fill.Bounds.Height * scale;
            double biasX = (fill.Bounds.X + fill.Bounds.Width / 2) * scale - center.X;
            double biasY = (fill.Bounds.Y + fill.Bounds.Height / 2) * scale - center.Y;
            var extent = NativePaintedExtentFromInk(width, height, font, paint.SlantDeg, paint.Padding!, .85);
            string topology = GeometryTopology(fill), fullTopology = GeometryTopology(full);
            var search = NativePaintedExtentFromInk(full.Bounds.Width * scale, full.Bounds.Height * scale,
                font, paint.SlantDeg, paint.Padding!, .85);
            bool searchFits = letterHeight <= maximumLetterHeight && search.Width <= paint.SourceFootprint!.Width
                && search.Height <= paint.SourceFootprint.Height;
            bool fits = topology == fullTopology && letterHeight <= maximumLetterHeight && NativePaintContained(paint.SourceFootprint!,
                extent.Width, extent.Height, biasX, biasY, .85, paint.SlantDeg);
            samples.Add(new(font, letterHeight, width, height, biasX, biasY, extent.Width, extent.Height,
                slotWidth, requiredWidth, formatWidth, topology, fullTopology,
                full.Bounds.Width * scale, full.Bounds.Height * scale, searchFits, fits));
            if (searchFits) low = font; else high = font;
        }
        return new(family, weight, lines, cap, samples.ToArray(),
            samples.Where(sample => sample.Fits).MaxBy(sample => sample.LetterHeightPixels));
    }

    private static HardFitProofCandidate ProbeHardIou(string family, int weight, string hash, string[] lines,
        Geometry geometry, double letterHeight, double width, double height, double cap, FitProofPaint paint,
        double minimumLetterHeight, NativeFitProofCandidate? nativeFit, double anchorOffsetX = 0, double anchorOffsetY = 0,
        Typeface? typeface = null, FitProofArrangement? arrangement = null, double maximumLetterHeight = double.PositiveInfinity,
        ActualFitSample? actualFit = null)
    {
        double skew = Math.Abs(Math.Tan(paint.SlantDeg * Math.PI / 180));
        Rect Hard(double radiusPerEm)
        {
            Rect bounds = radiusPerEm <= 0 ? geometry.Bounds : geometry.GetRenderBounds(new Pen(Brushes.Black, radiusPerEm * 200) {
                LineJoin = paint.Miter ? PenLineJoin.Miter : PenLineJoin.Round, MiterLimit = 2.5 });
            return new Rect(bounds.X / 100, bounds.Y / 100, bounds.Width / 100, bounds.Height / 100);
        }
        Rect minimum = Hard(paint.HardRadiusPerEm);
        if (nativeFit is not null) cap = Math.Min(cap, Math.Max(paint.BodyFontPixels, actualFit?.FontPixels ?? nativeFit.FontPixels));
        double minimumEm = HardMinimumFont(paint.BodyFontPixels, minimumLetterHeight, letterHeight, nativeFit is not null);
        Rect maximum = Hard(Math.Max(paint.HardRadiusPerEm, paint.HardMinimumRadiusPixels / minimumEm));
        var domain = new HardFitProofDomain(.85 * minimum.Width + skew * minimum.Height,
            maximum.Width + skew * maximum.Height, minimum.Height, maximum.Height, cap, paint.BodyFontPixels,
            letterHeight, minimumEm);
        double upper = Math.Min(HardIouUpper(width, height, domain.MinimumWidthPerEm, domain.MaximumWidthPerEm,
                domain.MinimumHeightPerEm, domain.MaximumHeightPerEm, cap),
            HardIouProjectionUpper(width, height, domain.MinimumWidthPerEm, domain.MaximumWidthPerEm,
                domain.MinimumHeightPerEm, domain.MaximumHeightPerEm, minimumEm, cap));
        (double Width, double Height, double Compression) At(double em)
        {
            Rect hard = Hard(Math.Max(paint.HardRadiusPerEm, paint.HardMinimumRadiusPixels / em));
            double h = hard.Height * em;
            double compression = Math.Clamp((width - skew * h) / (hard.Width * em), .85, 1);
            if (nativeFit is not null)
            {
                var extent = NativePaintedExtent(nativeFit.WidthPerEm, nativeFit.HeightPerEm,
                    em, paint.SlantDeg, paint.Padding!, 1);
                double nativeCompression = (paint.SourceFootprint!.Width - skew * extent.Height)
                    / (extent.Width - skew * extent.Height);
                compression = Math.Min(compression, Math.Clamp(nativeCompression, .85, 1));
            }
            return (hard.Width * em * compression + skew * h, h, compression);
        }
        FitProofCandidate? witness = null;
        bool fitsAtBody = false;
        HardOverflowWitness? overflow = null;
        if (cap >= minimumEm)
        {
            var body = At(minimumEm);
            fitsAtBody = body.Width <= width + 1e-8 && body.Height <= height + 1e-8
                && (nativeFit is null || minimumEm <= nativeFit.FontPixels + 1e-8);
            if (fitsAtBody)
            {
                double low = minimumEm, high = cap;
                for (int iteration = 0; iteration < 30; iteration++)
                {
                    double mid = (low + high) / 2; var current = At(mid);
                    if (current.Width <= width && current.Height <= height) low = mid; else high = mid;
                }
                // Use an actual finite sample of the proven interval, avoiding an unattainable limiting endpoint.
                if (nativeFit is not null)
                    low = actualFit?.FontPixels ?? Math.Min(low, FiniteFitSample(paint.BodyFontPixels, cap));
                var fitted = At(low);
                // At the native fit ceiling the proven compression is exactly 0.85.
                bool ceilingCompression = nativeFit is not null && typeface is not null
                    && cap == (actualFit?.FontPixels ?? nativeFit.FontPixels);
                if (ceilingCompression)
                    fitted = (fitted.Width, fitted.Height, .85);
                double centerBiasX = 0, centerBiasY = 0, placementBiasX = 0, placementBiasY = 0;
                double? nativeLetterHeight = null;
                double? nativeFillWidth = null, nativeFillHeight = null, nativePaintedWidth = null, nativePaintedHeight = null;
                double? nativeSlotWidth = null, nativeRequiredWidth = null;
                double? nativeFormatWidth = null;
                string? nativeTopology = null, nativeFullTopology = null;
                for (int refinement = 0; typeface is not null && refinement < 8; refinement++)
                {
                    // WPF's stroked bounds are not scale invariant at subpixel precision; shape the witness at the actual display em.
                    double scale = paint.CapturePixelsPerDip, em = low / scale;
                    var nativeText = new FormattedText(string.Join("\n", lines), CultureInfo.GetCultureInfo("th-TH"),
                        FlowDirection.LeftToRight, typeface, em, Brushes.Black, scale) { LineHeight = em * 1.05 };
                    var nominalText = new FormattedText(string.Join("\n", lines), CultureInfo.GetCultureInfo("th-TH"),
                        FlowDirection.LeftToRight, typeface, 100, Brushes.Black, 1) { LineHeight = 105 };
                    // The renderer's text slot uses the nominal advance, scaled from its em-100 fit.
                    nativeText.MaxTextWidth = Math.Max(1, nominalText.WidthIncludingTrailingWhitespace * em / 100);
                    nativeText.TextAlignment = TextAlignment.Center;
                    Point nominalCenter = new((geometry.Bounds.X + geometry.Bounds.Width / 2) * low / 100,
                        (geometry.Bounds.Y + geometry.Bounds.Height / 2) * low / 100);
                    Geometry nativeGeometry;
                    if (nativeFit is not null && arrangement is not null)
                    {
                        nativeGeometry = arrangement.Shape(typeface, lines, low, scale, geometry, nominalText, paint,
                            out nominalCenter, out double measuredLetterHeight, out double slotWidth, out double requiredWidth,
                            out double formatWidth, out Geometry full);
                        nativeLetterHeight = measuredLetterHeight;
                        nativeSlotWidth = slotWidth;
                        nativeRequiredWidth = requiredWidth;
                        nativeFormatWidth = formatWidth;
                        nativeTopology = GeometryTopology(nativeGeometry);
                        nativeFullTopology = GeometryTopology(full);
                    }
                    else nativeGeometry = nativeText.BuildGeometry(new Point());
                    double radius = Math.Max(paint.HardRadiusPerEm * em, paint.HardMinimumRadiusPixels / scale);
                    Rect nativeHard = radius <= 0 ? nativeGeometry.Bounds : nativeGeometry.GetRenderBounds(new Pen(Brushes.Black, radius * 2) {
                        LineJoin = paint.Miter ? PenLineJoin.Miter : PenLineJoin.Round, MiterLimit = 2.5 });
                    fitted = (nativeHard.Width * scale * fitted.Compression + skew * nativeHard.Height * scale,
                        nativeHard.Height * scale, fitted.Compression);
                    if (nativeFit is not null)
                    {
                        nativeFillWidth = nativeGeometry.Bounds.Width * scale;
                        nativeFillHeight = nativeGeometry.Bounds.Height * scale;
                        var actualPaint = NativePaintedExtentFromInk(nativeFillWidth.Value, nativeFillHeight.Value,
                            low, paint.SlantDeg, paint.Padding!, fitted.Compression);
                        nativePaintedWidth = actualPaint.Width;
                        nativePaintedHeight = actualPaint.Height;
                    }
                    centerBiasX = (nativeHard.X + nativeHard.Width / 2 - nativeGeometry.Bounds.X - nativeGeometry.Bounds.Width / 2) * scale;
                    centerBiasY = (nativeHard.Y + nativeHard.Height / 2 - nativeGeometry.Bounds.Y - nativeGeometry.Bounds.Height / 2) * scale;
                    placementBiasX = (nativeGeometry.Bounds.X + nativeGeometry.Bounds.Width / 2) * scale - nominalCenter.X;
                    placementBiasY = (nativeGeometry.Bounds.Y + nativeGeometry.Bounds.Height / 2) * scale - nominalCenter.Y;
                    double factor = Math.Min(width / fitted.Width, height / fitted.Height);
                    if (nativePaintedWidth is not null)
                    {
                        var actualOffset = HardCenterOffset(0, 0, placementBiasX, placementBiasY, fitted.Compression, paint.SlantDeg);
                        factor = Math.Min(factor, Math.Min(paint.SourceFootprint!.Width / (nativePaintedWidth.Value + 2 * Math.Abs(actualOffset.X)),
                            paint.SourceFootprint.Height / (nativePaintedHeight!.Value + 2 * Math.Abs(actualOffset.Y))));
                    }
                    if (nativeLetterHeight is not null)
                        factor = Math.Min(factor, maximumLetterHeight / nativeLetterHeight.Value);
                    if (factor >= 1) break;
                    double smaller = low * factor * (1 - 1e-10);
                    if (smaller < minimumEm || refinement == 7) break;
                    low = smaller;
                    fitted = At(low);
                    if (ceilingCompression) fitted = (fitted.Width, fitted.Height, .85);
                }
                if (fitted.Width <= width && fitted.Height <= height
                    && (nativeLetterHeight is null || nativeLetterHeight >= minimumLetterHeight && nativeLetterHeight <= maximumLetterHeight)
                    && (nativeTopology is null || nativeTopology == nativeFullTopology)
                    && (nativePaintedWidth is null || NativePaintContained(paint.SourceFootprint!, nativePaintedWidth.Value,
                        nativePaintedHeight!.Value, placementBiasX, placementBiasY, fitted.Compression, paint.SlantDeg)))
                {
                    var offset = HardCenterOffset(anchorOffsetX, anchorOffsetY, centerBiasX + placementBiasX,
                        centerBiasY + placementBiasY, fitted.Compression, paint.SlantDeg);
                    witness = new(family, weight, hash, lines, low, fitted.Compression, low * letterHeight,
                        fitted.Width, fitted.Height, AnchoredHardIou(width, height, fitted.Width, fitted.Height, offset.X, offset.Y))
                        { AnchorOffsetX = offset.X, AnchorOffsetY = offset.Y, HardCenterBiasX = centerBiasX,
                            HardCenterBiasY = centerBiasY, PlacementBiasX = placementBiasX, PlacementBiasY = placementBiasY,
                            NativeLetterHeightPixels = nativeLetterHeight, NativeFillWidth = nativeFillWidth,
                            NativeFillHeight = nativeFillHeight, NativePaintedWidth = nativePaintedWidth,
                            NativePaintedHeight = nativePaintedHeight, NativeSlotWidth = nativeSlotWidth,
                            NativeRequiredWidth = nativeRequiredWidth, NativeFormatWidth = nativeFormatWidth,
                            NativeTopology = nativeTopology, NativeFullTopology = nativeFullTopology };
                }
            }
            if (paint.HardMinimumRadiusPixels <= paint.HardRadiusPerEm * paint.BodyFontPixels)
            {
                var optimum = MaximumCenteredHardIou(minimum.Width, minimum.Height, skew,
                    width, height, minimumEm, cap);
                overflow = new(family, weight, hash, lines, optimum.Em, optimum.Compression,
                    optimum.Em * letterHeight, optimum.Width, optimum.Height, optimum.Iou);
            }
        }
        return new(family, weight, lines, upper, witness, domain, fitsAtBody, overflow, nativeFit);
    }

    private static (double X, double Y) HardCenterOffset(double anchorX, double anchorY, double biasX, double biasY,
        double compression, double slantDeg) =>
        (anchorX + biasX * compression + Math.Tan(slantDeg * Math.PI / 180) * biasY, anchorY + biasY);

    private static double HardMinimumFont(double body, double minimumLetterHeight, double letterHeightPerEm, bool native) =>
        native ? body : Math.Max(body, minimumLetterHeight / letterHeightPerEm);

    private static string GeometryTopology(Geometry geometry)
    {
        var path = PathGeometry.CreateFromGeometry(geometry);
        using var bytes = new MemoryStream();
        using var signature = new BinaryWriter(bytes);
        void Point(Point point)
        {
            Require(double.IsFinite(point.X) && double.IsFinite(point.Y), "Invalid fit-proof contour coordinate.");
            signature.Write(point.X == 0 ? 0 : point.X);
            signature.Write(point.Y == 0 ? 0 : point.Y);
        }
        void Points(PointCollection points)
        {
            signature.Write(points.Count);
            foreach (var point in points) Point(point);
        }
        var transform = path.Transform?.Value ?? Matrix.Identity;
        signature.Write(transform.M11); signature.Write(transform.M12); signature.Write(transform.M21);
        signature.Write(transform.M22); signature.Write(transform.OffsetX); signature.Write(transform.OffsetY);
        signature.Write((int)path.FillRule);
        signature.Write(path.Figures.Count);
        foreach (var figure in path.Figures)
        {
            signature.Write(figure.IsClosed);
            signature.Write(figure.IsFilled);
            Point(figure.StartPoint);
            signature.Write(figure.Segments.Count);
            foreach (var segment in figure.Segments)
            {
                signature.Write(segment.IsStroked);
                signature.Write(segment.IsSmoothJoin);
                switch (segment)
                {
                    case PolyBezierSegment p: signature.Write((byte)1); Points(p.Points); break;
                    case PolyLineSegment p: signature.Write((byte)2); Points(p.Points); break;
                    case PolyQuadraticBezierSegment p: signature.Write((byte)3); Points(p.Points); break;
                    case LineSegment p: signature.Write((byte)4); Point(p.Point); break;
                    case BezierSegment p: signature.Write((byte)5); Point(p.Point1); Point(p.Point2); Point(p.Point3); break;
                    case QuadraticBezierSegment p: signature.Write((byte)6); Point(p.Point1); Point(p.Point2); break;
                    case ArcSegment p:
                        signature.Write((byte)7); Point(p.Point); signature.Write(p.Size.Width); signature.Write(p.Size.Height);
                        signature.Write(p.RotationAngle); signature.Write(p.IsLargeArc); signature.Write((int)p.SweepDirection); break;
                    default: throw new InvalidDataException("Unsupported fit-proof contour segment.");
                }
            }
        }
        signature.Flush();
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }

    private static bool NativePaintContained(HardFootprint source, double width, double height,
        double biasX, double biasY, double compression, double slantDeg)
    {
        var offset = HardCenterOffset(0, 0, biasX, biasY, compression, slantDeg);
        return width + 2 * Math.Abs(offset.X) <= source.Width && height + 2 * Math.Abs(offset.Y) <= source.Height;
    }

    private static double FiniteFitSample(double floor, double cap)
        => floor + (cap - floor) * (1 - 1d / 4294967296d);

    private static double AnchoredHardIou(double width, double height, double inkWidth, double inkHeight, double dx, double dy)
    {
        double overlapX = Math.Max(0, Math.Min(width / 2, dx + inkWidth / 2) - Math.Max(-width / 2, dx - inkWidth / 2));
        double overlapY = Math.Max(0, Math.Min(height / 2, dy + inkHeight / 2) - Math.Max(-height / 2, dy - inkHeight / 2));
        double intersection = overlapX * overlapY;
        return intersection / (width * height + inkWidth * inkHeight - intersection);
    }

    // I>=tA and I<=W*e*(h+s*w), while B<=A/t. Eliminating em yields a conservative cube-root bound.
    private static double HardIouUpper(double width, double height, double minWidth, double maxWidth,
        double minHeight, double maxHeight, double cap)
    {
        double area = width * height, sine = Math.Sin(3 * Math.PI / 180);
        double vertical = maxHeight + sine * maxWidth, horizontal = maxWidth + sine * maxHeight;
        double upper = Math.Min(1, Math.Min(Math.Cbrt(area * vertical * vertical / (height * height * minWidth * minHeight)),
            Math.Min(Math.Cbrt(area * horizontal * horizontal / (width * width * minWidth * minHeight)),
            Math.Min(cap * vertical / height, Math.Min(cap * horizontal / width, maxWidth * maxHeight * cap * cap / area)))));
        return Math.Min(1, upper + 1e-10);
    }

    // At em e, B>=K*e^2 and I<=J=min(A,L*e). Optimizing B as well as I yields
    // IoU<=J/(A+max(K*e^2,J)-J). This bound rises up to sqrt(A/K), then falls
    // (possibly with a plateau at one), so clamping that em proves the whole continuous domain.
    private static double HardIouProjectionUpper(double width, double height, double minWidth, double maxWidth,
        double minHeight, double maxHeight, double body, double cap)
    {
        if (cap < body) return 0;
        double area = width * height, minimumArea = minWidth * minHeight, sine = Math.Sin(3 * Math.PI / 180);
        double projection = Math.Min(width * (maxHeight + sine * maxWidth), height * (maxWidth + sine * maxHeight));
        double em = Math.Clamp(Math.Sqrt(area / minimumArea), body, cap);
        double intersection = Math.Min(area, projection * em);
        double upper = intersection / (area + Math.Max(minimumArea * em * em, intersection) - intersection);
        return Math.Min(1, upper + 1e-10);
    }

    // With proportional hard paint, h=b*em and w=(c*a+skew*b)*em. At fixed em the best
    // width is closest to source width. Each compression branch has only boundary extrema
    // or, for a wide-short/tall-narrow rectangle, the stationary em sqrt(sourceArea/(a*b)).
    private static (double Em, double Compression, double Width, double Height, double Iou) MaximumCenteredHardIou(
        double inkWidth, double inkHeight, double skew, double width, double height, double body, double cap)
    {
        double narrow = .85 * inkWidth + skew * inkHeight, wide = inkWidth + skew * inkHeight;
        var sizes = new[] { body, cap, width / narrow, width / wide, height / inkHeight,
            Math.Sqrt(width * height / (narrow * inkHeight)), Math.Sqrt(width * height / (wide * inkHeight)) };
        (double Em, double Compression, double Width, double Height, double Iou) best = default;
        foreach (double size in sizes)
        {
            double em = Math.Clamp(size, body, cap), h = inkHeight * em;
            double compression = Math.Clamp((width - skew * h) / (inkWidth * em), .85, 1);
            double w = inkWidth * em * compression + skew * h;
            double common = Math.Min(width, w) * Math.Min(height, h);
            double iou = common / (width * height + w * h - common);
            if (iou > best.Iou) best = (em, compression, w, h, iou);
        }
        return best;
    }

    // At fixed em, use the widest fitting compression. Area increases with em both before and after width binds.
    private static (double Em, double Compression, double Width, double Height) FitProofMaximum(
        double inkWidth, double inkHeight, double width, double height, double cap)
    {
        double em = Math.Min(cap, Math.Min(width / (.85 * inkWidth), height / inkHeight));
        double compression = Math.Clamp(width / (inkWidth * em), .85, 1);
        return (em, compression, inkWidth * em * compression, inkHeight * em);
    }

    private static void CheckFitProofMath()
    {
        Require(HardMinimumFont(20, 18.405996322631836, .861985, true) == 20
            && Math.Abs(HardMinimumFont(20, 30, 1, false) - 30) < 1e-12,
            "Native search must use the body floor while nominal-only search retains the letter-height floor.");
        Require(GeometryTopology(new RectangleGeometry(new Rect(0, 0, 10, 10)))
            != GeometryTopology(new EllipseGeometry(new Rect(0, 0, 10, 10))),
            "An incomplete geometry must not match a complete contour topology.");
        Geometry Pair(double x, double secondOffset) => new GeometryGroup { Children = {
            new RectangleGeometry(new Rect(x, 7, 10, 10)),
            new RectangleGeometry(new Rect(x + 20 + secondOffset, 7, 10, 10)) } };
        Require(GeometryTopology(Pair(5, 0)) == GeometryTopology(Pair(5, 0)),
            "The same geometry at a shared translated origin must match exactly.");
        Require(GeometryTopology(Pair(5, 0)) != GeometryTopology(Pair(5, 1)),
            "Equal topology must not hide a displaced contour.");
        Require(FiniteFitSample(0, 4294967296d) == 4294967295d && FiniteFitSample(20, 20) == 20,
            "The finite fit sample must be inside the proven body-to-cap interval.");
        var hardCenter = HardCenterOffset(2, -3, .25, -.5, .85, 45);
        Require(Math.Abs(hardCenter.X - 1.7125) < 1e-12 && hardCenter.Y == -3.5,
            "Native hard-ink center bias must follow compression and signed skew before source anchoring.");
        var placed = HardCenterOffset(2, -3, .25 + .5, -.5 + .25, .85, 45);
        Require(Math.Abs(placed.X - 2.3875) < 1e-12 && placed.Y == -3.25,
            "A native ink displacement from the nominal fit anchor must affect the painted witness.");
        var narrow = FitProofMaximum(4, 2.05, 180, 700, 160);
        Require(AnchoredHardIou(100, 100, 60, 20, 0, 0) == .12
            && Math.Abs(AnchoredHardIou(100, 100, 60, 20, -30, 0) - 5d / 51) < 1e-12,
            "A native source anchor shifted beyond the annotation must reduce its witness IoU.");
        Require(Math.Abs(narrow.Em - 52.94117647058824) < 1e-10 && narrow.Compression == .85
            && Math.Abs(narrow.Width - 180) < 1e-10 && Math.Abs(narrow.Height - 108.5294117647059) < 1e-10,
            "Literal narrow two-line fit proof failed.");
        var cap = FitProofMaximum(1, 1, 200, 200, 160);
        Require(cap.Em == 160 && cap.Compression == 1 && cap.Width == 160 && cap.Height == 160,
            "Literal cap fit proof failed.");
        var height = FitProofMaximum(1, 2, 100, 100, 160);
        Require(height.Em == 50 && height.Compression == 1 && height.Width == 50 && height.Height == 100,
            "Literal footprint-height fit proof failed.");
        Require(HardIouUpper(1, 1, .85, 1, 1, 1, 160) >= 1, "Hard IoU bound rejected a perfect fit.");
        Require(HardIouUpper(100, 100, 127.5, 150, 100, 100, 1) >= 2.0 / 3,
            "Hard IoU bound rejected the literal overflowing two-thirds fit.");
        double column = HardIouUpper(45, 404, 3.4, 4, 2, 2, 160);
        Require(column > .43080719 && column < .43080721, "Literal hard column IoU certificate failed.");
        Require(HardIouProjectionUpper(1, 1, .85, 1, 1, 1, .1, 160) == 1,
            "Projection bound rejected a perfect square fit.");
        Require(HardIouProjectionUpper(100, 100, 127.5, 150, 100, 100, .1, 1) >= 2.0 / 3,
            "Projection bound rejected an overflowing two-thirds fit.");
        double tightColumn = HardIouProjectionUpper(45, 404, 3.4, 4, 2, 2, 1, 160);
        Require(tightColumn > .16466241 && tightColumn < .16466243,
            "Literal continuous hard column IoU projection certificate failed.");
        Require(HardIouProjectionUpper(100, 100, 1, 1, 1, 1, 1, 50) > .249999999
            && HardIouProjectionUpper(100, 100, 1, 1, 1, 1, 1, 50) < .555,
            "A font cap must remain conservative for a literal quarter-area fit.");
        Require(HardIouProjectionUpper(100, 100, 1, 1, 1, 1, 200, 250) >= .25
            && HardIouProjectionUpper(100, 100, 1, 1, 1, 1, 200, 250) < .251,
            "A body floor must remain conservative for a literal quarter-IoU overflowing fit.");
        Require(HardIouProjectionUpper(100, 100, 1, 1, 1, 1, 200, 160) == 0,
            "An empty font-size interval cannot claim a feasible hard fit.");
        var overflow = MaximumCenteredHardIou(4, 2, 0, 45, 404, 20, 160);
        Require(Math.Abs(overflow.Em - 51.70618349641275) < 1e-9 && overflow.Compression == .85
            && overflow.Iou > .14676 && overflow.Iou < .14678,
            "Literal centered overflow optimum failed.");
        var bodyOverflow = MaximumCenteredHardIou(1, 1, 0, 100, 100, 200, 250);
        Require(bodyOverflow.Em == 200 && bodyOverflow.Compression == .85
            && Math.Abs(bodyOverflow.Iou - 10000d / 34000) < 1e-12,
            "Literal body-floor overflow optimum failed.");
        var joint = MaximumCenteredHardIou(4, 2, 0, 45, 404, 60, 160);
        Require(joint.Em == 60 && Math.Abs(joint.Iou - .14492753623188406) < 1e-12,
            "Hard IoU cannot use an optimum below the jointly required letter-height floor.");
        var native = NativePaintedMaximum(4, 2.05, 180, 700, 160, 0, new(0, 0, 0, 0, 0, 0, 0, .09));
        var actualPaint = NativePaintedExtentFromInk(80, 50, 10, 0, new(.1, 0, 0, 0, 0, 0, 0, 0), .85);
        Require(Math.Abs(actualPaint.Width - 69.7) < 1e-12 && actualPaint.Height == 52,
            "Actual fill dimensions must receive paint padding exactly once.");
        Require(Math.Abs(native.Em - 50.44117647058824) < 1e-10 && Math.Abs(native.Width - 180) < 1e-10
            && Math.Abs(native.Height - 113.40441176470588) < 1e-10,
            "Literal native painted ceiling must reserve rounded paint padding.");
        var nativePaint = new FitProofPaint("literal", 0, 0, false, 0, 1) {
            SourceFootprint = new(0, 0, 180, 700, 0), Padding = new(0, 0, 0, 0, 0, 0, 0, .09)
        };
        var nativeCandidate = new NativeFitProofCandidate("Kanit", 700, "literal", new[] { "literal" },
            4, 2.05, 1, 160, native.Em, .85, native.Em, native.Width, native.Height);
        var nativeWitness = ProbeHardIou("Kanit", 700, "literal", new[] { "literal" },
            new RectangleGeometry(new Rect(0, 0, 400, 205)), 1, 2000, 700, 160, nativePaint, 1,
            nativeCandidate).ContainedWitness;
        Require(nativeWitness is not null && Math.Abs(nativeWitness.Compression - .85) < 1e-8,
            "A roomy annotation must not expand a witness beyond the native painted footprint.");
        var witnessPaint = NativePaintedExtent(4, 2.05, nativeWitness!.FontPixels, 0, nativePaint.Padding!, nativeWitness.Compression);
        Require(Math.Abs(witnessPaint.Width - 180) < 1e-7 && witnessPaint.Height <= 113.40441176470588,
            "Native witness compression must preserve literal full-paint containment.");
    }
}
