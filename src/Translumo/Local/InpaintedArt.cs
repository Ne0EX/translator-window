using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Translumo.Local;

/// <summary>Art the OCR worker rebuilt under lettering (an inpainting model), keyed by the source pixels it replaces:
/// the overlay finds a patch only while it draws over the same page content the worker saw, wherever it has scrolled.</summary>
internal static class InpaintedArt
{
    private const int Capacity = 512;
    private const long MaximumPixels = 4_000_000;
    private const int MaximumPngBytes = 16_065_536; // RGBA at the pixel cap plus bounded PNG/deflate overhead.
    internal const int MaximumPngCharacters = (MaximumPngBytes + 2) / 3 * 4;
    internal const long MaximumCacheBytes = 128L * 1024 * 1024;
    internal const long MaximumPreparationPixels = 16_000_000;
    private static long cachedBytes;
    internal static long CachedBytes { get { lock (Gate) return cachedBytes; } }
    private static readonly object Gate = new();
    private sealed record CachedPatch(System.Drawing.Point Offset, System.Drawing.Size Size, byte[] Bgra, BitmapSource Image,
        Rectangle Context, string ContextHash);
    private sealed class FrameProofs
    {
        internal readonly Dictionary<(string Key, Rectangle Lettering), bool> Checked = new();
        internal readonly Dictionary<Rectangle, string> Contexts = new();
    }
    private static readonly Dictionary<string, CachedPatch> Patches = new();
    private static readonly ConditionalWeakTable<BitmapSource, FrameProofs> Prepared = new();

    /// <summary>Stores the worker's "inpaint" patch ({x, y, png} in image pixels) for the lettering bounds of image, keyed by
    /// those source pixels. A patch that fails validation, or does not cover the lettering, is that region's missing art:
    /// Missing(Rejected), never an exception.</summary>
    internal static PatchState Accept(Bitmap image, Rectangle lettering, JsonElement patch,
        JsonElement? cleaning = null, string? maskRef = null)
    {
        static PatchState Rejected(string detail) => new PatchState.Missing(PatchFailure.Rejected, detail);
        if (patch.ValueKind != JsonValueKind.Object
            || !patch.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out int left)
            || !patch.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number || !y.TryGetInt32(out int top)
            || !patch.TryGetProperty("png", out var png) || png.ValueKind != JsonValueKind.String)
            return Rejected("fields");
        string pngText = png.GetString()!;
        if (pngText.Length > MaximumPngCharacters) return Rejected("encoded-size");
        byte[] encoded;
        try { encoded = Convert.FromBase64String(pngText); }
        catch (FormatException) { return Rejected("base64"); }
        if (encoded.Length > MaximumPngBytes) return Rejected("encoded-size");
        // Validate untrusted dimensions before GDI+ can allocate a decoded image.
        if (encoded.Length < 33 || !encoded.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(8, 4)) != 13
            || !encoded.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return Rejected("png-header");
        uint pngWidth = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(16, 4));
        uint pngHeight = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(20, 4));
        if (pngWidth == 0 || pngHeight == 0 || (ulong)pngWidth * pngHeight > (ulong)MaximumPixels)
            return Rejected("size");
        if (left < 0 || top < 0 || pngWidth > image.Width || pngHeight > image.Height
            || left > image.Width - (int)pngWidth || top > image.Height - (int)pngHeight
            || !new Rectangle(left, top, (int)pngWidth, (int)pngHeight).Contains(lettering)) return Rejected("bounds");
        Rectangle bounds;
        byte[] pixels;
        try
        {
            using var stream = new MemoryStream(encoded);
            using var decoded = new Bitmap(stream);
            if (decoded.Width != pngWidth || decoded.Height != pngHeight) return Rejected("size");
            bounds = new Rectangle(left, top, decoded.Width, decoded.Height);
            if (!bounds.Contains(lettering) || left < 0 || top < 0
                || left > image.Width - decoded.Width || top > image.Height - decoded.Height) return Rejected("bounds");
            pixels = Read(decoded, new Rectangle(System.Drawing.Point.Empty, decoded.Size));
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException)
        {
            return Rejected("decode");
        }
        Rectangle context = bounds;
        string version = "legacy-rect-v1", mask = "rect";
        if (cleaning is { } metadata)
        {
            if (ReadCleaningInfo(cleaning) is null
                || !metadata.TryGetProperty("contextBounds", out var area) || area.ValueKind != JsonValueKind.Array
                || area.GetArrayLength() != 4 || area[0].ValueKind != JsonValueKind.Number || area[1].ValueKind != JsonValueKind.Number
                || area[2].ValueKind != JsonValueKind.Number || area[3].ValueKind != JsonValueKind.Number
                || !area[0].TryGetInt32(out int cx) || !area[1].TryGetInt32(out int cy)
                || !area[2].TryGetInt32(out int cw) || !area[3].TryGetInt32(out int ch)
                || !metadata.TryGetProperty("version", out var model) || model.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(model.GetString()) || model.GetString()!.Length > 128
                || !metadata.TryGetProperty("maskSha256", out var maskValue) || maskValue.ValueKind != JsonValueKind.String
                || !IsSha256(maskValue.GetString())) return Rejected("cleaning-metadata");
            context = new Rectangle(cx, cy, cw, ch);
            if (cw <= 0 || ch <= 0 || (long)cw * ch > MaximumPixels || !context.Contains(bounds)
                || cx < 0 || cy < 0 || cx > image.Width - cw || cy > image.Height - ch) return Rejected("context-bounds");
            version = model.GetString()!; mask = maskValue.GetString()!;
        }
        var contextPixels = Read(image, context);
        string contextHash = Key(contextPixels, context.Width);
        var localLettering = lettering; localLettering.Offset(-context.X, -context.Y);
        var localPatch = bounds; localPatch.Offset(-context.X, -context.Y);
        // The repair presumes the ring's paper runs under the lettering. Where the reconstruction shows another ground
        // there (a colour plate smaller than the box), repairing towards the ring's paper would bleach it.
        if (LetteringEraser.Erase(contextPixels, context.Width, context.Height, localLettering, default)
            is { FlatBackground: true } paper
            && LetteringEraser.ShowsPaper(contextPixels, context.Width, localLettering, localPatch, pixels, paper))
            pixels = LetteringEraser.RepairResidue(contextPixels, context.Width, localLettering, localPatch,
                pixels, paper, preserveUnchanged: true, Array.Empty<Rectangle>(), default);
        var relative = context; relative.Offset(-lettering.X, -lettering.Y);
        string identity = $"{contextHash}|{relative.X},{relative.Y},{relative.Width},{relative.Height}|{bounds.X-lettering.X},{bounds.Y-lettering.Y},{bounds.Width},{bounds.Height}|{lettering.Width},{lettering.Height}|{mask}|{maskRef}|{version}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        // Accept runs on the reply worker. Keep the WPF copy frozen here so a dispatcher cache miss only creates a brush.
        BitmapSource frozenImage;
        try
        {
            frozenImage = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32, null, pixels, bounds.Width * 4);
            frozenImage.Freeze();
        }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException)
        { return Rejected("decode"); }
        long retained = pixels.LongLength * 2; // The managed BGRA and frozen WPF pixel store are both retained.
        lock (Gate)
        {
            long previous = Patches.TryGetValue(key, out var old) ? old.Bgra.LongLength * 2 : 0;
            if (Patches.Count >= Capacity || cachedBytes - previous + retained > MaximumCacheBytes)
            { ClearStored(); previous = 0; }
            Patches[key] = new(new System.Drawing.Point(bounds.X - lettering.X, bounds.Y - lettering.Y), bounds.Size,
                pixels, frozenImage, relative, contextHash);
            cachedBytes += retained - previous;
        }
        return new PatchState.Delivered(key);
    }

    /// <summary>The art delivered under key, placed for lettering (capture-local), while the pixels there still hash to key;
    /// null once the session cleared it or the page changed.</summary>
    internal static (Rectangle Bounds, byte[] Bgra, BitmapSource Image)? Find(string key, byte[] pixels, int width, int height,
        Rectangle lettering, BitmapSource? frame = null)
    {
        if (lettering.Width <= 0 || lettering.Height <= 0 || !new Rectangle(0, 0, width, height).Contains(lettering)) return null;
        CachedPatch found;
        lock (Gate)
        {
            if (!Patches.TryGetValue(key, out found!)) return null;
            if (frame is not null && (!frame.IsFrozen || !Prepared.TryGetValue(frame, out var proof)
                || !proof.Checked.GetValueOrDefault((key, lettering)))) return null;
        }
        var context = found.Context; context.Offset(lettering.Location);
        if (!new Rectangle(0, 0, width, height).Contains(context)) return null;
        // Offline callers can validate directly; UI callers pass a frozen frame prepared on the worker path.
        if (frame is null && Key(pixels, width, context) != found.ContextHash) return null;
        var bounds = new Rectangle(lettering.X + found.Offset.X, lettering.Y + found.Offset.Y, found.Size.Width, found.Size.Height);
        return new Rectangle(0, 0, width, height).Contains(bounds) ? (bounds, found.Bgra, found.Image) : null;
    }

    private static void ClearStored() { Patches.Clear(); Prepared.Clear(); cachedBytes = 0; }
    internal static void Clear() { lock (Gate) ClearStored(); }
    internal static int PreparedRevision(BitmapSource? frame)
    {
        if (frame is null) return 0;
        lock (Gate) return Prepared.TryGetValue(frame, out var proof) ? proof.Checked.Count : 0;
    }

    internal static (int Contexts, long Pixels, int ThreadId, int Unproved) Prepare(BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int contexts = 0, unproved = 0; long pixels = 0; int thread = Environment.CurrentManagedThreadId;
        if (!frame.IsFrozen) return (contexts, pixels, thread, unproved);
        BitmapSource source = frame.Format == PixelFormats.Bgra32 ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        foreach (var region in regions)
        foreach (var part in region.Cover.Parts)
        {
            token.ThrowIfCancellationRequested();
            if (part.Patch is not PatchState.Delivered delivered) continue;
            var lettering = part.Lettering; lettering.Offset(region.Bounds.Location);
            CachedPatch patch;
            lock (Gate)
            {
                if (!Patches.TryGetValue(delivered.ArtKey, out patch!)) continue;
                if (Prepared.TryGetValue(frame, out var known) && known.Checked.ContainsKey((delivered.ArtKey, lettering))) continue;
            }
            var context = patch.Context; context.Offset(lettering.Location);
            if (!new Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight).Contains(context)) continue;
            string? contextHash = null;
            lock (Gate)
                if (Prepared.TryGetValue(frame, out var known)) known.Contexts.TryGetValue(context, out contextHash);
            if (contextHash is null)
            {
                long count = (long)context.Width * context.Height;
                // Leave overflow pending so another preparation callback can resume on the same immutable frame.
                if (count > MaximumPreparationPixels - pixels) { unproved++; continue; }
                int length = checked((int)count * 4);
                byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    source.CopyPixels(new Int32Rect(context.X, context.Y, context.Width, context.Height), bytes, context.Width * 4, 0);
                    contextHash = Key(bytes, context.Width, new Rectangle(0, 0, context.Width, context.Height), token);
                    contexts++; pixels += count;
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
                lock (Gate) Prepared.GetValue(frame, static _ => new FrameProofs()).Contexts[context] = contextHash;
            }
            lock (Gate) Prepared.GetValue(frame, static _ => new FrameProofs()).Checked[(delivered.ArtKey, lettering)] = contextHash == patch.ContextHash;
        }
        return (contexts, pixels, thread, unproved);
    }

    internal static bool IsSha256(string? value)
    {
        if (value?.Length != 64) return false;
        foreach (char character in value)
            if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return false;
        return true;
    }

    internal static CleaningInfo? ReadCleaningInfo(JsonElement? cleaning)
    {
        if (cleaning is not { ValueKind: JsonValueKind.Object } info
            || !info.TryGetProperty("maskKind", out var kind) || kind.ValueKind != JsonValueKind.String
            || kind.GetString() is not ("seg" or "glyph" or "rect")
            || !info.TryGetProperty("tileCount", out var tiles) || tiles.ValueKind != JsonValueKind.Number
            || !tiles.TryGetInt32(out int count) || count is < 0 or > 4)
            return null;
        string? fallback = null;
        if (info.TryGetProperty("fallback", out var reason) && reason.ValueKind != JsonValueKind.Null)
        {
            if (reason.ValueKind != JsonValueKind.String || reason.GetString()!.Length > 128) return null;
            fallback = reason.GetString();
        }
        return new(kind.GetString()!, count, fallback);
    }

    // Colour only: the capture's alpha is not part of the page.
    private static string Key(byte[] bgra, int width)
    {
        return Key(bgra, width, new Rectangle(0, 0, width, bgra.Length / 4 / width));
    }

    private static string Key(byte[] bgra, int strideWidth, Rectangle area, CancellationToken token = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] row = ArrayPool<byte>.Shared.Rent(area.Width * 3);
        try
        {
            for (int y = area.Top; y < area.Bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                int offset = (y * strideWidth + area.Left) * 4;
                for (int x = 0, target = 0; x < area.Width; x++, offset += 4)
                { row[target++] = bgra[offset]; row[target++] = bgra[offset + 1]; row[target++] = bgra[offset + 2]; }
                hash.AppendData(row, 0, area.Width * 3);
            }
            return area.Width + ":" + Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(row); }
    }

    private static byte[] Read(Bitmap bitmap, Rectangle area)
    {
        var data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[area.Width * area.Height * 4];
            for (int row = 0; row < area.Height; row++)
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), bytes, row * area.Width * 4, area.Width * 4);
            for (int at = 3; at < bytes.Length; at += 4) bytes[at] = 255;
            return bytes;
        }
        finally { bitmap.UnlockBits(data); }
    }

    internal static void SelfCheck()
    {
        using var page = new Bitmap(40, 30, PixelFormat.Format32bppArgb);
        for (int y = 0; y < 30; y++) for (int x = 0; x < 40; x++) page.SetPixel(x, y, System.Drawing.Color.FromArgb(x * 6, y * 8, 90));
        using var art = new Bitmap(14, 12, PixelFormat.Format32bppArgb);
        using (var canvas = Graphics.FromImage(art)) canvas.Clear(System.Drawing.Color.FromArgb(10, 200, 30));
        using var png = new MemoryStream();
        art.Save(png, ImageFormat.Png);
        using var reply = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 8, y = 6, png = Convert.ToBase64String(png.ToArray()) }));
        using var broken = JsonDocument.Parse("""{"x":8,"y":6,"png":"!!"}""");
        Clear();
        var lettering = new Rectangle(9, 7, 12, 10);
        if (Accept(page, lettering, broken.RootElement) is not PatchState.Missing { Reason: PatchFailure.Rejected }
            || Patches.Count != 0)
            throw new InvalidOperationException("An undecodable patch must be rejected for its region without storing art.");
        if (Accept(page, new Rectangle(7, 7, 12, 10), reply.RootElement) is not PatchState.Missing { Reason: PatchFailure.Rejected }
            || Patches.Count != 0)
            throw new InvalidOperationException("A patch that does not cover the lettering must be rejected.");
        if (Accept(page, lettering, reply.RootElement) is not PatchState.Delivered { ArtKey: var key })
            throw new InvalidOperationException("A valid patch covering the lettering must be delivered.");
        var pixels = Read(page, new Rectangle(0, 0, 40, 30));
        var found = Find(key, pixels, 40, 30, lettering);
        if (found is not { Bounds: { X: 8, Y: 6, Width: 14, Height: 12 } } || found.Value.Bgra[1] != 200)
            throw new InvalidOperationException("Inpainted art must be found for the pixels it was rebuilt from.");
        pixels[(9 * 40 + 12) * 4] ^= 0xFF;
        if (Find(key, pixels, 40, 30, lettering) is not null)
            throw new InvalidOperationException("Changed page pixels must not reuse inpainted art.");
        pixels[(9 * 40 + 12) * 4] ^= 0xFF;
        Clear();
        if (Find(key, pixels, 40, 30, lettering) is not null)
            throw new InvalidOperationException("A cleared session must not reuse inpainted art.");
    }
}
