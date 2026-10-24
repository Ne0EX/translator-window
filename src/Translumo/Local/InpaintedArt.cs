using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Color = System.Windows.Media.Color;

namespace Translumo.Local;

/// <summary>Art the OCR worker rebuilt under lettering (an inpainting model), keyed by the source pixels it replaces:
/// the overlay finds a patch only while it draws over the same page content the worker saw, wherever it has scrolled.</summary>
internal static class InpaintedArt
{
    private const int Capacity = 512;
    private const long MaximumPixels = 4_000_000;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (Point Offset, Size Size, byte[] Bgra)> Patches = new();

    /// <summary>Stores the worker's "inpaint" patch ({x, y, png} in image pixels) for the detected region of image, keyed by
    /// the region's source pixels. A patch that fails validation, or does not cover the lettering, is that region's
    /// missing art: Missing(Rejected), never an exception.</summary>
    internal static PatchState Accept(Bitmap image, Rectangle region, Rectangle lettering, JsonElement patch)
    {
        static PatchState Rejected(string detail) => new PatchState.Missing(PatchFailure.Rejected, detail);
        if (patch.ValueKind != JsonValueKind.Object
            || !patch.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out int left)
            || !patch.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number || !y.TryGetInt32(out int top)
            || !patch.TryGetProperty("png", out var png) || png.ValueKind != JsonValueKind.String)
            return Rejected("fields");
        byte[] encoded;
        try { encoded = Convert.FromBase64String(png.GetString()!); }
        catch (FormatException) { return Rejected("base64"); }
        Rectangle bounds;
        byte[] pixels;
        try
        {
            using var decoded = new Bitmap(new MemoryStream(encoded));
            if ((long)decoded.Width * decoded.Height > MaximumPixels) return Rejected("size");
            bounds = new Rectangle(left, top, decoded.Width, decoded.Height);
            if (!bounds.Contains(lettering) || !new Rectangle(Point.Empty, image.Size).Contains(bounds)) return Rejected("bounds");
            pixels = Read(decoded, new Rectangle(Point.Empty, decoded.Size));
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException)
        {
            return Rejected("decode");
        }
        string key = Key(Read(image, region), region.Width);
        lock (Gate)
        {
            if (Patches.Count >= Capacity) Patches.Clear();
            Patches[key] = (new Point(bounds.X - region.X, bounds.Y - region.Y), bounds.Size, pixels);
        }
        return new PatchState.Delivered(key);
    }

    /// <summary>The rebuilt art for local (capture-local lettering bounds) when pixels there are what the worker saw.</summary>
    internal static ErasedLettering? Find(byte[] pixels, int width, int height, Rectangle local, ErasedLettering? colors)
    {
        if (local.Width <= 0 || local.Height <= 0 || !new Rectangle(0, 0, width, height).Contains(local)) return null;
        var area = new byte[local.Width * local.Height * 4];
        for (int row = 0; row < local.Height; row++)
            Buffer.BlockCopy(pixels, ((local.Y + row) * width + local.X) * 4, area, row * local.Width * 4, local.Width * 4);
        (Point Offset, Size Size, byte[] Bgra) found;
        lock (Gate)
            if (!Patches.TryGetValue(Key(area, local.Width), out found)) return null;
        var bounds = new Rectangle(local.X + found.Offset.X, local.Y + found.Offset.Y, found.Size.Width, found.Size.Height);
        if (!new Rectangle(0, 0, width, height).Contains(bounds)) return null;
        long b = 0, g = 0, r = 0;
        for (int at = 0; at < found.Bgra.Length; at += 4) { b += found.Bgra[at]; g += found.Bgra[at + 1]; r += found.Bgra[at + 2]; }
        long count = Math.Max(1, found.Bgra.Length / 4);
        var ground = Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
        // The lettering's own colours still come from the eraser's reading of the source; only the art is the model's.
        // Without that reading, the reader's default: black on a white outline, white on black only over near-black art.
        if (colors is not null) return new ErasedLettering(bounds, found.Bgra, colors.Fill, colors.Outline, ground, FlatBackground: false);
        bool night = 0.299 * ground.R + 0.587 * ground.G + 0.114 * ground.B < 60;
        return new ErasedLettering(bounds, found.Bgra, night ? Color.FromRgb(255, 255, 255) : Color.FromRgb(20, 20, 20),
            night ? Color.FromRgb(0, 0, 0) : Color.FromRgb(255, 255, 255), ground, FlatBackground: false);
    }

    internal static void Clear() { lock (Gate) Patches.Clear(); }

    // Colour only: the capture's alpha is not part of the page.
    private static string Key(byte[] bgra, int width)
    {
        var colour = new byte[bgra.Length / 4 * 3];
        for (int i = 0, o = 0; i < bgra.Length; i += 4) { colour[o++] = bgra[i]; colour[o++] = bgra[i + 1]; colour[o++] = bgra[i + 2]; }
        return width + ":" + Convert.ToHexString(SHA256.HashData(colour));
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
        var region = new Rectangle(10, 8, 10, 8);
        if (Accept(page, region, new Rectangle(9, 7, 12, 10), broken.RootElement) is not PatchState.Missing { Reason: PatchFailure.Rejected }
            || Patches.Count != 0)
            throw new InvalidOperationException("An undecodable patch must be rejected for its region without storing art.");
        if (Accept(page, region, new Rectangle(7, 7, 12, 10), reply.RootElement) is not PatchState.Missing { Reason: PatchFailure.Rejected }
            || Patches.Count != 0)
            throw new InvalidOperationException("A patch that does not cover the lettering must be rejected.");
        if (Accept(page, region, new Rectangle(9, 7, 12, 10), reply.RootElement) is not PatchState.Delivered)
            throw new InvalidOperationException("A valid patch covering the lettering must be delivered.");
        var pixels = Read(page, new Rectangle(0, 0, 40, 30));
        var found = Find(pixels, 40, 30, new Rectangle(10, 8, 10, 8), null);
        if (found is not { Bounds: { X: 8, Y: 6, Width: 14, Height: 12 } } || found.Patch[1] != 200)
            throw new InvalidOperationException("Inpainted art must be found for the pixels it was rebuilt from.");
        pixels[(9 * 40 + 12) * 4] ^= 0xFF;
        if (Find(pixels, 40, 30, new Rectangle(10, 8, 10, 8), null) is not null)
            throw new InvalidOperationException("Changed page pixels must not reuse inpainted art.");
        pixels[(9 * 40 + 12) * 4] ^= 0xFF;
        Clear();
        if (Find(pixels, 40, 30, new Rectangle(10, 8, 10, 8), null) is not null)
            throw new InvalidOperationException("A cleared session must not reuse inpainted art.");
    }
}
