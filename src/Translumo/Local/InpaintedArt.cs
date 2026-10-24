using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Translumo.Local;

/// <summary>Art the OCR worker rebuilt under lettering (an inpainting model), keyed by the source pixels it replaces:
/// the overlay finds a patch only while it draws over the same page content the worker saw, wherever it has scrolled.</summary>
internal static class InpaintedArt
{
    private const int Capacity = 512;
    private const long MaximumPixels = 4_000_000;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (Point Offset, Size Size, byte[] Bgra)> Patches = new();

    /// <summary>Stores the worker's "inpaint" patch ({x, y, png} in image pixels) for the lettering bounds of image, keyed by
    /// those source pixels. A patch that fails validation, or does not cover the lettering, is that region's missing art:
    /// Missing(Rejected), never an exception.</summary>
    internal static PatchState Accept(Bitmap image, Rectangle lettering, JsonElement patch)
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
        string key = Key(Read(image, lettering), lettering.Width);
        lock (Gate)
        {
            if (Patches.Count >= Capacity) Patches.Clear();
            Patches[key] = (new Point(bounds.X - lettering.X, bounds.Y - lettering.Y), bounds.Size, pixels);
        }
        return new PatchState.Delivered(key);
    }

    /// <summary>The art delivered under key, placed for lettering (capture-local), while the pixels there still hash to key;
    /// null once the session cleared it or the page changed.</summary>
    internal static (Rectangle Bounds, byte[] Bgra)? Find(string key, byte[] pixels, int width, int height, Rectangle lettering)
    {
        if (lettering.Width <= 0 || lettering.Height <= 0 || !new Rectangle(0, 0, width, height).Contains(lettering)) return null;
        var area = new byte[lettering.Width * lettering.Height * 4];
        for (int row = 0; row < lettering.Height; row++)
            Buffer.BlockCopy(pixels, ((lettering.Y + row) * width + lettering.X) * 4, area, row * lettering.Width * 4, lettering.Width * 4);
        if (Key(area, lettering.Width) != key) return null;
        (Point Offset, Size Size, byte[] Bgra) found;
        lock (Gate)
            if (!Patches.TryGetValue(key, out found)) return null;
        var bounds = new Rectangle(lettering.X + found.Offset.X, lettering.Y + found.Offset.Y, found.Size.Width, found.Size.Height);
        return new Rectangle(0, 0, width, height).Contains(bounds) ? (bounds, found.Bgra) : null;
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
