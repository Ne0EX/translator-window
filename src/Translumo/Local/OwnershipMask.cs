using System;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace Translumo.Local;

internal sealed class OwnershipMask : IEquatable<OwnershipMask>
{
    internal const int MaxRegionPixels = 262_144;
    internal const int MaxFramePixels = 1_048_576;
    private sealed class Plane(byte[] labels) { internal byte[]? Labels = labels; }
    private readonly Plane plane;
    internal Rectangle Bounds { get; }
    internal int Scale { get; }
    internal string Kind { get; }
    internal int LabelWidth => (Bounds.Width - 1) / Scale + 1;
    internal bool? Vertical { get; }
    internal double? RotationDeg { get; }
    internal string Hash { get; }
    internal bool HasLabels => Volatile.Read(ref plane.Labels) is not null;
    internal byte[]? ReadLabels() => Volatile.Read(ref plane.Labels);
    internal byte[]? TakeLabels() => Interlocked.Exchange(ref plane.Labels, null);
    internal byte LabelAt(byte[] labels, int x, int y) => labels[y / Scale * LabelWidth + x / Scale];

    public bool Equals(OwnershipMask? other) => other is not null && Hash == other.Hash && Bounds == other.Bounds
        && Kind == other.Kind && Scale == other.Scale && Vertical == other.Vertical && RotationDeg == other.RotationDeg;
    public override bool Equals(object? obj) => obj is OwnershipMask other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Hash, Bounds, Scale, Vertical, RotationDeg, Kind);

    internal OwnershipMask(Rectangle bounds, byte[] labels, bool? vertical = null, double? rotationDeg = null, int scale = 1, string kind = "glyph")
        : this(bounds, new Plane(labels), Convert.ToHexString(SHA256.HashData(labels)), vertical, rotationDeg, scale, kind) { }

    private OwnershipMask(Rectangle bounds, Plane plane, string hash, bool? vertical, double? rotationDeg, int scale, string kind)
    {
        Bounds = bounds; this.plane = plane; Vertical = vertical; RotationDeg = rotationDeg; Scale = scale; Kind = kind;
        Hash = hash;
    }

    internal OwnershipMask Shift(int dx, int dy) => new(new Rectangle(Bounds.X + dx, Bounds.Y + dy, Bounds.Width, Bounds.Height),
        plane, Hash, Vertical, RotationDeg, Scale, Kind);

    internal static OwnershipMask? Parse(JsonElement region, Size image, ref int remaining, bool retainLabels = true,
        Rectangle? expectedBounds = null, Rectangle? sourceBounds = null, Rectangle? sourceEvidenceBounds = null,
        string property = "ownership")
    {
        if (!region.TryGetProperty(property, out var payload) || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("png", out var png) || png.ValueKind != JsonValueKind.String
            || !region.TryGetProperty("letteringBounds", out var box) || box.ValueKind != JsonValueKind.Array
            || box.GetArrayLength() != 4 || box.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt32(out _))) return null;
        string kind = "glyph";
        if (payload.TryGetProperty("kind", out var kindValue))
        {
            if (kindValue.ValueKind != JsonValueKind.String || kindValue.GetString() is not ("glyph" or "ink")) return null;
            kind = kindValue.GetString()!;
        }
        int[] values = box.EnumerateArray().Select(value => value.GetInt32()).ToArray();
        var bounds = new Rectangle(values[0], values[1], values[2], values[3]);
        if (expectedBounds is { } expected && bounds != expected) return null;
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
            || (long)bounds.X + bounds.Width > image.Width || (long)bounds.Y + bounds.Height > image.Height) return null;
        int scale = 1;
        if (payload.TryGetProperty("scale", out var sampling)
            && (sampling.ValueKind != JsonValueKind.Number || !sampling.TryGetInt32(out scale) || scale < 1)) return null;
        int labelWidth = (bounds.Width - 1) / scale + 1, labelHeight = (bounds.Height - 1) / scale + 1;
        long area = (long)labelWidth * labelHeight;
        // The worker samples both the lettering and its inflated source crop on the same aligned grid.
        Rectangle? source = sourceEvidenceBounds ?? sourceBounds;
        if (source is { } proof && (proof.X < 0 || proof.Y < 0 || proof.Width <= 0 || proof.Height <= 0
            || (long)proof.X + proof.Width > image.Width || (long)proof.Y + proof.Height > image.Height
            || sourceEvidenceBounds is not null && (long)proof.Width * proof.Height > 2_000_000
            || sourceBounds is { } core && (core.X < 0 || core.Y < 0 || core.Width <= 0 || core.Height <= 0
                || (long)core.X + core.Width > image.Width || (long)core.Y + core.Height > image.Height
                || !proof.Contains(core)))) return null;
        bool Fits(int stride)
        {
            long pixels = (long)((bounds.Width - 1) / stride + 1) * ((bounds.Height - 1) / stride + 1);
            if (source is not { } evidence) return pixels <= MaxRegionPixels;
            int pad = Math.Max(6, (int)Math.Ceiling(evidence.Height * .15));
            long left = Math.Max(0L, Math.Min((long)evidence.X - pad, bounds.X));
            long top = Math.Max(0L, Math.Min((long)evidence.Y - pad, bounds.Y));
            long right = Math.Min(image.Width, Math.Max((long)evidence.X + evidence.Width + pad, (long)bounds.X + bounds.Width));
            long bottom = Math.Min(image.Height, Math.Max((long)evidence.Y + evidence.Height + pad, (long)bounds.Y + bounds.Height));
            left -= ((left - bounds.X) % stride + stride) % stride;
            top -= ((top - bounds.Y) % stride + stride) % stride;
            long cropPixels = (long)((right - left - 1) / stride + 1) * ((bottom - top - 1) / stride + 1);
            return pixels <= MaxRegionPixels && cropPixels <= MaxRegionPixels;
        }
        // Reject arbitrary loss of precision and excessive planes before decoding.
        if (area > remaining || !Fits(scale) || scale > 1 && Fits(scale - 1)) return null;
        string encoded = png.GetString()!;
        if (encoded.Length > (area + labelHeight + 1024) * 2) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            // Read IHDR before the image decoder can allocate the untrusted dimensions.
            if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)) != 13
                || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) != labelWidth
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) != labelHeight
                || bytes[24] != 8 || bytes[25] != 0 || bytes[26] != 0 || bytes[27] != 0 || bytes[28] != 0) return null;
            remaining -= (int)area;
            using var stream = new MemoryStream(bytes);
            using var bitmap = new Bitmap(stream);
            if (bitmap.Width != labelWidth || bitmap.Height != labelHeight) return null;
            var labels = new byte[(int)area];
            var data = bitmap.LockBits(new Rectangle(0, 0, labelWidth, labelHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[labelWidth * 4];
                for (int y = 0; y < labelHeight; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < labelWidth; x++)
                    {
                        int at = x * 4;
                        if (row[at] > 5 || (kind == "ink" || property == "styleSupport") && row[at] is not (0 or 1 or 5) || row[at] != row[at + 1] || row[at] != row[at + 2] || row[at + 3] != 255) return null;
                        labels[y * labelWidth + x] = row[at];
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            bool? vertical = region.TryGetProperty("vertical", out var direction)
                && direction.ValueKind is JsonValueKind.True or JsonValueKind.False ? direction.GetBoolean() : null;
            double? rotation = region.TryGetProperty("rotationDeg", out var angle) && angle.ValueKind == JsonValueKind.Number
                && angle.TryGetDouble(out double degrees) && double.IsFinite(degrees) && Math.Abs(degrees) <= 180 ? degrees : null;
            var mask = new OwnershipMask(bounds, labels, vertical, rotation, scale, kind);
            if (!retainLabels) mask.TakeLabels();
            return mask;
        }
        catch (Exception error) when (error is FormatException or ArgumentException or ExternalException or OutOfMemoryException)
        {
            return null;
        }
    }
}
