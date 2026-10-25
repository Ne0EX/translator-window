using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Translumo.Local;

const int width = 640, height = 480, offset = 120;
using var previous = new Bitmap(width, height, PixelFormat.Format32bppArgb);
var random = new Random(17);
for (int y = 0; y < height; y++)
    for (int x = 0; x < width; x++)
    {
        int value = random.Next(2) == 0 ? 20 : 235;
        previous.SetPixel(x, y, Color.FromArgb(value, value, value));
    }
var region = new TextRegion("unchanged dialogue", new Rectangle(220, 120, 100, 50));
using (var graphics = Graphics.FromImage(previous))
{
    graphics.FillRectangle(Brushes.White, region.Bounds);
    graphics.DrawRectangle(Pens.Black, region.Bounds);
    graphics.DrawLine(Pens.Black, 230, 130, 300, 130);
    graphics.DrawLine(Pens.Black, 230, 145, 290, 145);
}

using var scrolled = new Bitmap(width, height, PixelFormat.Format32bppArgb);
using (var graphics = Graphics.FromImage(scrolled))
{
    graphics.Clear(Color.White);
    graphics.DrawImageUnscaled(previous, 0, offset);
}
if (!ScrollAlignment.TryEstimateVerticalShift(previous, scrolled, out int detected) || detected != offset
    || !ScrollAlignment.RegionsMatchAfterShift(previous, scrolled, new[] { region }, detected))
    throw new InvalidOperationException($"Unchanged dialogue scroll was not verified (shift {detected}).");
Bitmap? negativePrevious = null, negativeScrolled = null;
IntPtr negativePreviousMemory = IntPtr.Zero, negativeScrolledMemory = IntPtr.Zero;
try
{
    negativePrevious = NegativeStrideCopy(previous, out negativePreviousMemory);
    negativeScrolled = NegativeStrideCopy(scrolled, out negativeScrolledMemory);
    if (!ScrollAlignment.TryEstimateVerticalShift(negativePrevious, negativeScrolled, out int negativeShift)
        || negativeShift != offset)
        throw new InvalidOperationException($"Negative-stride scroll was not verified (shift {negativeShift}).");
}
finally
{
    negativePrevious?.Dispose();
    negativeScrolled?.Dispose();
    if (negativePreviousMemory != IntPtr.Zero) Marshal.FreeHGlobal(negativePreviousMemory);
    if (negativeScrolledMemory != IntPtr.Zero) Marshal.FreeHGlobal(negativeScrolledMemory);
}
var edgeRegion = new TextRegion("leaving view", new Rectangle(220, 430, 100, 40));
if (!ScrollAlignment.TryMatchRegionsAfterShift(previous, scrolled, new[] { region, edgeRegion }, detected,
        out var retained, out var retainedIndices) || retained.Length != 1 || retainedIndices.Length != 1
    || retainedIndices[0] != 0 || retained[0].Bounds.Y != region.Bounds.Y + offset)
    throw new InvalidOperationException("Scrolling out an old region rejected a retained in-frame region.");
var initialProofs = ScrollAlignment.FingerprintOcrInputs(previous, new[] { region, edgeRegion });
var shiftedProofs = ScrollAlignment.ShiftOcrProofs(previous, scrolled, new[] { region, edgeRegion }, initialProofs,
    retainedIndices, retained);
if (ScrollAlignment.ValidateOcrProofs(scrolled, retained, shiftedProofs).Length != 1)
    throw new InvalidOperationException("Unchanged padded OCR input did not retain its recognition proof.");

// A matching fragment cannot prove the missing text outside its original OCR crop.
var cutAtLeft = region with { Bounds = new Rectangle(8, 120, 100, 50) };
var cutEvidence = region with { SourceEvidenceBounds = new Rectangle(8, 110, 330, 70) };
foreach (var fragment in new[] { cutAtLeft, cutEvidence })
    if (!ScrollAlignment.TryMatchRegionsAfterShift(previous, scrolled, new[] { region, fragment }, detected,
            out _, out var safeIndices) || !safeIndices.SequenceEqual(new[] { 0 }))
        throw new InvalidOperationException("An edge-cut OCR fragment was restored beside a safe caption.");

using var changedPadding = (Bitmap)scrolled.Clone();
changedPadding.SetPixel(region.Bounds.Right + 4, region.Bounds.Top + offset + 5, Color.Red);
if (!ScrollAlignment.RegionsMatchAfterShift(previous, changedPadding, new[] { region }, detected))
    throw new InvalidOperationException("A padding-only change should not invalidate the visible caption region.");
var paddingProof = ScrollAlignment.ShiftOcrProofs(previous, changedPadding, new[] { region },
    new[] { initialProofs[0] }, new[] { 0 }, new[] { retained[0] });
if (ScrollAlignment.ValidateOcrProofs(changedPadding, retained, paddingProof).Length != 0)
    throw new InvalidOperationException("A changed glyph in the recognizer padding retained stale OCR proof.");
using var changedAgain = (Bitmap)changedPadding.Clone();
var invalidProof = ScrollAlignment.ShiftOcrProofs(changedPadding, changedAgain, retained, paddingProof,
    new[] { 0 }, retained);
if (ScrollAlignment.ValidateOcrProofs(changedAgain, retained, invalidProof).Length != 0)
    throw new InvalidOperationException("Refreshing the frame manufactured a new OCR proof after padding changed.");
using var changedBeforeRequest = (Bitmap)scrolled.Clone();
changedBeforeRequest.SetPixel(region.Bounds.Right + 3, region.Bounds.Top + offset + 4, Color.Blue);
if (ScrollAlignment.ValidateOcrProofs(changedBeforeRequest, retained, shiftedProofs).Length != 0)
    throw new InvalidOperationException("OCR proof was not revalidated against the actual requested frame.");

using var changedDialogue = (Bitmap)scrolled.Clone();
changedDialogue.SetPixel(region.Bounds.Left + 5, region.Bounds.Top + offset + 5, Color.Red);
if (ScrollAlignment.RegionsMatchAfterShift(previous, changedDialogue, new[] { region }, detected))
    throw new InvalidOperationException("Changed dialogue passed shifted-region verification.");

using var sparsePrevious = new Bitmap(600, 400, PixelFormat.Format32bppArgb);
using var sparseCurrent = new Bitmap(600, 400, PixelFormat.Format32bppArgb);
using (var graphics = Graphics.FromImage(sparsePrevious))
{
    graphics.Clear(Color.White);
    for (int i = 0; i < 7; i++) graphics.FillRectangle(Brushes.Black, 35 + i * 25, 20 + i * 55, 80 + i * 7, 6);
    graphics.FillRectangle(Brushes.Black, 230, 80, 100, 50);
    graphics.FillRectangle(Brushes.White, 235, 84, 90, 42);
    graphics.DrawString("dialogue", SystemFonts.DefaultFont, Brushes.Black, 240, 90);
}
using (var graphics = Graphics.FromImage(sparseCurrent))
{
    graphics.Clear(Color.White);
    graphics.DrawImageUnscaled(sparsePrevious, 0, offset);
}
var sparseRegion = new TextRegion("dialogue", new Rectangle(230, 80, 100, 50));
if (!ScrollAlignment.TryEstimateVerticalShift(sparsePrevious, sparseCurrent, out int sparseShift)
    || sparseShift != offset || !ScrollAlignment.RegionsMatchAfterShift(sparsePrevious, sparseCurrent, new[] { sparseRegion }, sparseShift))
    throw new InvalidOperationException($"Sparse page scroll was not verified (shift {sparseShift}).");

using var largePrevious = new Bitmap(3840, 2160, PixelFormat.Format32bppArgb);
using var largeCurrent = new Bitmap(3840, 2160, PixelFormat.Format32bppArgb);
const int largeOffset = 300;
var noise = new byte[largePrevious.Width * largePrevious.Height * 4];
new Random(29).NextBytes(noise);
for (int i = 3; i < noise.Length; i += 4) noise[i] = 255;
var largeData = largePrevious.LockBits(new Rectangle(0, 0, largePrevious.Width, largePrevious.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
try { Marshal.Copy(noise, 0, largeData.Scan0, noise.Length); }
finally { largePrevious.UnlockBits(largeData); }
var shiftedNoise = new byte[noise.Length];
int largeRow = largePrevious.Width * 4;
for (int y = 0; y < largePrevious.Height - largeOffset; y++)
    Array.Copy(noise, y * largeRow, shiftedNoise, (y + largeOffset) * largeRow, largeRow);
var shiftedData = largeCurrent.LockBits(new Rectangle(0, 0, largeCurrent.Width, largeCurrent.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
try { Marshal.Copy(shiftedNoise, 0, shiftedData.Scan0, shiftedNoise.Length); }
finally { largeCurrent.UnlockBits(shiftedData); }
var timer = Stopwatch.StartNew();
if (!ScrollAlignment.TryEstimateVerticalShift(largePrevious, largeCurrent, out int largeShift) || largeShift != largeOffset)
    throw new InvalidOperationException($"4K page scroll was not verified (shift {largeShift}).");
timer.Stop();
Console.WriteLine($"4K shift estimator: {timer.ElapsedMilliseconds} ms.");

new Random(43).NextBytes(shiftedNoise);
for (int i = 3; i < shiftedNoise.Length; i += 4) shiftedNoise[i] = 255;
shiftedData = largeCurrent.LockBits(new Rectangle(0, 0, largeCurrent.Width, largeCurrent.Height),
    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
try { Marshal.Copy(shiftedNoise, 0, shiftedData.Scan0, shiftedNoise.Length); }
finally { largeCurrent.UnlockBits(shiftedData); }
if (ScrollAlignment.TryEstimateVerticalShift(largePrevious, largeCurrent, out int pageFlipShift))
    throw new InvalidOperationException($"An unrelated 4K page was accepted as a scroll (shift {pageFlipShift}).");

const int frameWidth = 640, frameHeight = 800, headerRows = 80, footerRows = 20, wheelShift = 450;
using var chromeTop = NoiseBitmap(frameWidth, headerRows, 61);
using var chromeBottom = NoiseBitmap(frameWidth, footerRows, 62);
using var page = NoiseBitmap(frameWidth, 1500, 63);
using var otherPage = NoiseBitmap(frameWidth, 1500, 64);
using var beforeWheel = ChromeFrame(page, 0);
using var afterWheel = ChromeFrame(page, wheelShift);
if (!ScrollAlignment.TryEstimateVerticalShift(beforeWheel, afterWheel, out int chromeShift) || chromeShift != -wheelShift)
    throw new InvalidOperationException($"Scroll under fixed browser chrome was not verified (shift {chromeShift}).");
var visibleRegion = new TextRegion("stays", new Rectangle(200, 600, 100, 50));
var underChromeRegion = new TextRegion("lands under header", new Rectangle(200, 520, 100, 50));
var leavingRegion = new TextRegion("scrolled away", new Rectangle(200, 100, 100, 50));
if (!ScrollAlignment.TryMatchRegionsAfterShift(beforeWheel, afterWheel, new[] { visibleRegion, underChromeRegion, leavingRegion },
        chromeShift, out var chromeRetained, out var chromeIndices)
    || chromeIndices.Length != 1 || chromeIndices[0] != 0 || chromeRetained[0].Bounds.Y != 150)
    throw new InvalidOperationException("Regions touching fixed chrome were not skipped while the visible region was retained.");
var cutContainer = visibleRegion with { SourceEvidenceBounds = new Rectangle(180, 580, 140, 200) };
var landsAtChrome = visibleRegion with { SourceEvidenceBounds = new Rectangle(180, 538, 140, 150) };
foreach (var fragment in new[] { cutContainer, landsAtChrome })
    if (!ScrollAlignment.TryMatchRegionsAfterShift(beforeWheel, afterWheel, new[] { visibleRegion, fragment },
            chromeShift, out _, out var safeIndices) || !safeIndices.SequenceEqual(new[] { 0 }))
        throw new InvalidOperationException("A cut source container was restored because its lettering box was inside the scrolling band.");
var joined = new[] {
    visibleRegion,
    visibleRegion with { PassageId = "joined", PassageCount = 2 },
    underChromeRegion with { PassageId = "joined", PassageCount = 2, PassageOrder = 1 }
};
if (!ScrollAlignment.TryMatchRegionsAfterShift(beforeWheel, afterWheel, joined, chromeShift,
        out _, out var joinedIndices) || !joinedIndices.SequenceEqual(new[] { 0 }))
    throw new InvalidOperationException("A partially clipped passage restored only one of its captions/covers.");
joined[2] = leavingRegion with { PassageId = "joined", PassageCount = 2, PassageOrder = 1 };
if (!ScrollAlignment.TryMatchRegionsAfterShift(beforeWheel, afterWheel, joined, chromeShift,
        out _, out var departedIndices) || !departedIndices.SequenceEqual(new[] { 0, 1 }))
    throw new InvalidOperationException("A fully departed lobe discarded the safe visible continuation of a verified passage.");
var sharedCover = new Rectangle(180, 580, 160, 100);
var coverGroup = new[] { visibleRegion,
    visibleRegion with { SourceEvidenceBounds = sharedCover },
    visibleRegion with { SourceEvidenceBounds = sharedCover, TextCompleteness = SourceCompleteness.Incomplete }
};
if (!ScrollAlignment.TryMatchRegionsAfterShift(beforeWheel, afterWheel, coverGroup, chromeShift,
        out _, out var coverIndices) || !coverIndices.SequenceEqual(new[] { 0 }))
    throw new InvalidOperationException("A shared source cover restored while one of its captions was incomplete.");
using var replacedPage = ChromeFrame(otherPage, wheelShift);
if (ScrollAlignment.TryEstimateVerticalShift(beforeWheel, replacedPage, out int replacedShift))
    throw new InvalidOperationException($"A replaced page under fixed chrome was accepted as a scroll (shift {replacedShift}).");

Bitmap ChromeFrame(Bitmap content, int scrollY)
{
    var frame = new Bitmap(frameWidth, frameHeight, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(frame);
    graphics.DrawImageUnscaled(chromeTop, 0, 0);
    using var visible = content.Clone(new Rectangle(0, scrollY, frameWidth, frameHeight - headerRows - footerRows), PixelFormat.Format32bppArgb);
    graphics.DrawImageUnscaled(visible, 0, headerRows);
    graphics.DrawImageUnscaled(chromeBottom, 0, frameHeight - footerRows);
    return frame;
}

static Bitmap NoiseBitmap(int width, int height, int seed)
{
    var bytes = new byte[width * height * 4];
    new Random(seed).NextBytes(bytes);
    for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
    var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
    var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
    try { Marshal.Copy(bytes, 0, data.Scan0, bytes.Length); }
    finally { bitmap.UnlockBits(data); }
    return bitmap;
}

Console.WriteLine("PASS: vertical shift aligns unchanged text, carries exact padded OCR proof, and rejects changed dialogue or padding pixels.");

static Bitmap NegativeStrideCopy(Bitmap source, out IntPtr memory)
{
    int stride = checked(source.Width * 4);
    memory = Marshal.AllocHGlobal(checked(stride * source.Height));
    Bitmap? result = null;
    try
    {
        result = new Bitmap(source.Width, source.Height, -stride, PixelFormat.Format32bppArgb,
            IntPtr.Add(memory, checked(stride * (source.Height - 1))));
        var sourceData = source.LockBits(new Rectangle(0, 0, source.Width, source.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData? destinationData = null;
        var row = new byte[stride];
        try
        {
            destinationData = result.LockBits(new Rectangle(0, 0, result.Width, result.Height),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            if (destinationData.Stride >= 0)
                throw new InvalidOperationException("Negative-stride fixture did not retain a signed stride.");
            for (int y = 0; y < source.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(sourceData.Scan0, checked(y * sourceData.Stride)), row, 0, stride);
                Marshal.Copy(row, 0, IntPtr.Add(destinationData.Scan0, checked(y * destinationData.Stride)), stride);
            }
        }
        finally
        {
            if (destinationData is not null) result.UnlockBits(destinationData);
            source.UnlockBits(sourceData);
        }
        return result;
    }
    catch
    {
        result?.Dispose();
        Marshal.FreeHGlobal(memory);
        memory = IntPtr.Zero;
        throw;
    }
}
