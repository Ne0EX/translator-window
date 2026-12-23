#if QA
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace Tsuzuki.Local;

// The writers of page content. They exist only in a build made with -p:Qa=true, which stays on the developer's computer
// (docs/plans/pipeline/run-structure.md, invariant Q13).
public sealed partial class LiveTranslationSession
{
    private Task _fullEvidenceWrite = Task.CompletedTask;

    partial void TryWriteLiveEvidence(Rectangle capture, int generation, string phase, CancellationToken token,
        TranslatedFrame? accepted, bool rendered)
    {
        if (_diagnosticsDirectory is null) return;
        try
        {
            string request = Path.Combine(_diagnosticsDirectory, "request");
            bool fullEvidence = accepted?.Frame is not null && _fullEvidenceWrite.IsCompleted && File.Exists(request);
            bool progressEvidence = rendered && File.Exists(Path.Combine(_diagnosticsDirectory, "progress-request"));
            if ((!fullEvidence && !progressEvidence) || token.IsCancellationRequested || generation != _version
                || _navigation?.IsActive == true || !_overlay.IsVisible) return;
            var utc = DateTime.UtcNow;
            long tickMs = Environment.TickCount64;
            _overlay.Dispatcher.VerifyAccess();
            var canvas = (Canvas)_overlay.Content;
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            var layerBounds = fullEvidence ? desktop : Rectangle.Intersect(desktop, capture);
            const long maximumPixels = 16_000_000;
            if (canvas.Children.Count == 0 || (long)desktop.Width * desktop.Height > maximumPixels
                || capture.Width <= 0 || capture.Height <= 0 || layerBounds.Width <= 0 || layerBounds.Height <= 0
                || (long)capture.Width * capture.Height > maximumPixels
                || fullEvidence && (accepted!.Frame!.PixelWidth != capture.Width || accepted.Frame.PixelHeight != capture.Height)) return;
            _overlay.UpdateLayout();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true
                || !_overlay.IsVisible) return;
            var transform = System.Windows.PresentationSource.FromVisual(_overlay)?.CompositionTarget?.TransformFromDevice
                ?? throw new InvalidOperationException("The live caption display transform is unavailable.");
            double scaleX = transform.M11, scaleY = transform.M22;
            if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY) || scaleX <= 0 || scaleY <= 0) return;
            var layer = new RenderTargetBitmap(desktop.Width, desktop.Height, 96 / scaleX, 96 / scaleY,
                Media.PixelFormats.Pbgra32);
            _overlay.RenderSettledLayer(layer);
            layer.Freeze();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true) return;
            string id = utc.ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N")[..8];
            string prefix = Path.Combine(_diagnosticsDirectory, id);
            string? progressLine = null;
            if (progressEvidence)
            {
                progressLine = JsonSerializer.Serialize(new {
                    id, phase, utc, tickMs, generation, revealMs = _overlay.LastRevealDurationMs,
                    staggerMs = _overlay.LastRevealDurationMs == 0 ? 0 : SubtitleOverlay.RevealStaggerMs,
                    newCaptions = OverlayPageView.Reveals(_overlay),
                    captureBounds = new[] { capture.X, capture.Y, capture.Width, capture.Height },
                    virtualScreen = new[] { desktop.X, desktop.Y, desktop.Width, desktop.Height },
                    layerBounds = new[] { layerBounds.X, layerBounds.Y, layerBounds.Width, layerBounds.Height }
                });
            }
            if (!fullEvidence)
            {
                // A copy owns only the crop's pixels; a CroppedBitmap would keep the whole desktop render alive while queued.
                var cropped = new WriteableBitmap(new CroppedBitmap(layer, new System.Windows.Int32Rect(layerBounds.X - desktop.X,
                    layerBounds.Y - desktop.Y, layerBounds.Width, layerBounds.Height)));
                cropped.Freeze();
                QueueProgressEvidence(cropped, prefix + ".layer.png", progressLine!);
                return;
            }
            var frame = accepted!.Frame!;
            var compositeDrawing = new Media.DrawingVisual();
            using (var drawing = compositeDrawing.RenderOpen())
            {
                drawing.DrawImage(frame, new System.Windows.Rect(0, 0, capture.Width, capture.Height));
                drawing.DrawImage(layer, new System.Windows.Rect(desktop.X - capture.X, desktop.Y - capture.Y,
                    desktop.Width, desktop.Height));
            }
            var composite = new RenderTargetBitmap(capture.Width, capture.Height, 96, 96, Media.PixelFormats.Pbgra32);
            composite.Render(compositeDrawing);
            composite.Freeze();
            if (token.IsCancellationRequested || generation != _version || _navigation?.IsActive == true) return;
            var assembly = typeof(LiveTranslationSession).Assembly;
            var borders = canvas.Children.OfType<Border>().ToArray();
            var contexts = TextRegion.Contexts(accepted.Regions);
            var ready = TextRegion.TranslationReady(accepted.Regions);
            var report = new {
                schemaVersion = 1, id, capturedUtc = DateTime.UtcNow, phase, acceptedGeneration = generation,
                sourceGeneration = accepted.Version,
                preparedStyling = accepted.CaptionStyles?.Export(accepted.Regions),
                // Unset ImmutableArray members (BlockTexts, ProtectedTargetUnits) throw when serialized directly.
                canonicalPassages = accepted.CanonicalPassages?.Select(passage => new {
                    passage.Translation, passage.RegionIndices, passage.SourceOrders, passage.AssociationId,
                    protectedTargetUnits = passage.ProtectedTargetUnits.IsDefault ? null : passage.ProtectedTargetUnits.ToArray(),
                    passage.LayoutEvidenceIdentity,
                    blockTexts = passage.BlockTexts.IsDefault ? null : passage.BlockTexts.ToArray() }).ToArray(),
                assemblyInformationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                assemblyModuleVersionId = assembly.ManifestModule.ModuleVersionId,
                source = id + ".source.png", layer = id + ".layer.png", rendered = id + ".rendered.png",
                sourceSha256 = (string?)null,
                captureBounds = new[] { capture.X, capture.Y, capture.Width, capture.Height },
                virtualScreen = new[] { desktop.X, desktop.Y, desktop.Width, desktop.Height },
                dpi = new[] { 96 / scaleX, 96 / scaleY },
                transformFromDevice = new[] { transform.M11, transform.M12, transform.M21, transform.M22, transform.OffsetX, transform.OffsetY },
                overlayVisible = _overlay.IsVisible, overlayOpacity = _overlay.Opacity,
                canvasClip = canvas.Clip?.GetFlattenedPathGeometry().ToString(System.Globalization.CultureInfo.InvariantCulture),
                regions = accepted.Regions.Select((region, index) => new {
                    id = index.ToString(), bounds = new[] { region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height },
                    recognizedText = region.Text, translation = accepted.Translations[index],
                    titleSubstitution = region.TitleSubstitution, titleUnreadable = region.TitleUnreadable, recognitionScore = region.RecognitionScore,
                    latinDisposition = region.LatinDisposition,
                    scriptEvidence = region.ScriptEvidence,
                    cleaning = region.Cover.Parts.Select(part => part.Cleaning).ToArray(),
                    passageId = region.PassageId, passageOrder = region.PassageOrder, passageCount = region.PassageCount,
                    textCompleteness = region.TextCompleteness.ToString(), containerCompleteness = region.ContainerCompleteness.ToString(),
                    membershipEvidence = region.MembershipEvidence.ToString(), membershipConfidence = region.MembershipConfidence.ToString(),
                    sourceAssociationId = region.SourceAssociationId, contentRevision = region.ContentRevision,
                    sourceEvidenceBounds = region.SourceEvidenceBounds is { } evidence
                        ? new[] { evidence.X, evidence.Y, evidence.Width, evidence.Height } : null,
                    coverOutcome = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].Cover : "unreviewed",
                    coverKind = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CoverKind : "unreviewed",
                    coverReason = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CoverReason : null,
                    coverComplete = index >= _overlay.Outcomes.Count || _overlay.Outcomes[index].CoverComplete,
                    captionBranch = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].CaptionBranch : "none",
                    styleEvidence = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].StyleEvidence : null,
                    maskKind = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].MaskKind : region.MaskKind,
                    ownershipKind = region.Ownership?.Kind, ownershipReason = region.OwnershipReason,
                    measuredStyle = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].MeasuredStyle : null,
                    faceMatch = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].FaceMatch : null,
                    displayFit = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].DisplayFit : null,
                    placementOutcome = index < _overlay.Outcomes.Count ? _overlay.Outcomes[index].Placement : "unreviewed",
                    passageContext = contexts[index], semanticAccuracy = "unreviewed",
                    groupingOutcome = region.TitleUnreadable ? "title-unreadable" : region.KeepOriginal ? "latin-kept" : !ready[index] ? "unresolved-passage" : region.PassageId is null ? "independent"
                        : contexts[index].Length == 0 ? "incomplete-passage" : "ordered-passage"
                }).ToArray(),
                captions = borders.Select(border => {
                    var text = border.Child as TextBlock;
                    var drawn = text is null ? (System.Windows.Rect?)null : SubtitleOverlay.DrawnCaptionBounds(border);
                    int index = border.Tag is int value ? value : -1;
                    return new {
                        kind = border.Uid == "association-badge" ? "association-badge" : text is null ? "cover" : "caption",
                        regionId = index >= 0 && index < accepted.Regions.Count ? index.ToString() : null, uid = border.Uid,
                        bounds = new[] { (int)Math.Round(Canvas.GetLeft(border) / scaleX) + desktop.X - capture.X,
                            (int)Math.Round(Canvas.GetTop(border) / scaleY) + desktop.Y - capture.Y,
                            (int)Math.Round(border.Width / scaleX), (int)Math.Round(border.Height / scaleY) },
                        drawnBounds = drawn is { } actual ? new[] {
                            (int)Math.Round(actual.X / scaleX) + desktop.X - capture.X,
                            (int)Math.Round(actual.Y / scaleY) + desktop.Y - capture.Y,
                            (int)Math.Round(actual.Width / scaleX), (int)Math.Round(actual.Height / scaleY) } : null,
                        text = text?.Text, typeface = text?.FontFamily.Source, fontSize = text?.FontSize,
                        fontWeight = text?.FontWeight.ToString(),
                        fallbackReason = text is not null && border.Uid != "association-badge"
                            && borders.Any(other => other.Uid == "association-badge" && Equals(other.Tag, border.Tag))
                            ? "readable-margin" : null
                    };
                }).ToArray()
            };
            // Snapshot UI-owned metadata before encoding frozen pixels on the ordered evidence queue.
            var snapshot = JsonSerializer.SerializeToNode(report)!;
            _fullEvidenceWrite = _progressWrites = _progressWrites.ContinueWith(_ =>
            {
                try
                {
                    SaveEvidenceImage(frame, prefix + ".source.png");
                    SaveEvidenceImage(layer, prefix + ".layer.png");
                    SaveEvidenceImage(composite, prefix + ".rendered.png");
                    using var sourceFile = File.OpenRead(prefix + ".source.png");
                    snapshot["sourceSha256"] = Convert.ToHexString(SHA256.HashData(sourceFile));
                    File.WriteAllText(prefix + ".json", snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    File.Delete(request);
                    if (progressLine is not null)
                        File.AppendAllText(Path.Combine(_diagnosticsDirectory, "progress-layers.jsonl"), progressLine + Environment.NewLine);
                }
                catch (Exception error) { Debug.WriteLine("Live caption evidence was not saved: " + error.Message); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        catch (Exception error)
        {
            // Optional diagnostics must never end translation or consume a failed request.
            Debug.WriteLine("Live caption evidence was not saved: " + error.Message);
        }
    }

    private void QueueProgressEvidence(BitmapSource? image, string path, string line)
    {
        string log = Path.Combine(_diagnosticsDirectory!, "progress-layers.jsonl");
        // Keep render order even when an earlier PNG takes longer to encode.
        _progressWrites = _progressWrites.ContinueWith(_ =>
        {
            try
            {
                if (image is not null) SaveEvidenceImage(image, path);
                File.AppendAllText(log, line + Environment.NewLine);
            }
            catch (Exception error) { Debug.WriteLine("Progressive caption evidence was not saved: " + error.Message); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void SaveEvidenceImage(BitmapSource image, string path)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(file);
    }
}
#endif
