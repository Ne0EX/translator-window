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
    internal bool? Vertical { get; }
    internal double? RotationDeg { get; }
    internal string Hash { get; }
    internal bool HasLabels => Volatile.Read(ref plane.Labels) is not null;
    internal byte[]? TakeLabels() => Interlocked.Exchange(ref plane.Labels, null);

    public bool Equals(OwnershipMask? other) => other is not null && Hash == other.Hash && Bounds == other.Bounds
        && Vertical == other.Vertical && RotationDeg == other.RotationDeg;
    public override bool Equals(object? obj) => obj is OwnershipMask other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Hash, Bounds, Vertical, RotationDeg);

    internal OwnershipMask(Rectangle bounds, byte[] labels, bool? vertical = null, double? rotationDeg = null)
        : this(bounds, new Plane(labels), Convert.ToHexString(SHA256.HashData(labels)), vertical, rotationDeg) { }

    private OwnershipMask(Rectangle bounds, Plane plane, string hash, bool? vertical, double? rotationDeg)
    {
        Bounds = bounds; this.plane = plane; Vertical = vertical; RotationDeg = rotationDeg;
        Hash = hash;
    }

    internal OwnershipMask Shift(int dx, int dy) => new(new Rectangle(Bounds.X + dx, Bounds.Y + dy, Bounds.Width, Bounds.Height),
        plane, Hash, Vertical, RotationDeg);

    internal static OwnershipMask? Parse(JsonElement region, Size image, ref int remaining, bool retainLabels = true,
        Rectangle? expectedBounds = null)
    {
        if (!region.TryGetProperty("ownership", out var payload) || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("png", out var png) || png.ValueKind != JsonValueKind.String
            || !region.TryGetProperty("letteringBounds", out var box) || box.ValueKind != JsonValueKind.Array
            || box.GetArrayLength() != 4 || box.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt32(out _))) return null;
        int[] values = box.EnumerateArray().Select(value => value.GetInt32()).ToArray();
        var bounds = new Rectangle(values[0], values[1], values[2], values[3]);
        if (expectedBounds is { } expected && bounds != expected) return null;
        long area = (long)bounds.Width * bounds.Height;
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
            || (long)bounds.X + bounds.Width > image.Width || (long)bounds.Y + bounds.Height > image.Height
            || area > MaxRegionPixels || area > remaining) return null;
        string encoded = png.GetString()!;
        if (encoded.Length > (area + bounds.Height + 1024) * 2) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            // Read IHDR before the image decoder can allocate the untrusted dimensions.
            if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)) != 13
                || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) != bounds.Width
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) != bounds.Height
                || bytes[24] != 8 || bytes[25] != 0 || bytes[26] != 0 || bytes[27] != 0 || bytes[28] != 0) return null;
            remaining -= (int)area;
            using var stream = new MemoryStream(bytes);
            using var bitmap = new Bitmap(stream);
            if (bitmap.Width != bounds.Width || bitmap.Height != bounds.Height) return null;
            var labels = new byte[(int)area];
            var data = bitmap.LockBits(new Rectangle(Point.Empty, bounds.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[bounds.Width * 4];
                for (int y = 0; y < bounds.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < bounds.Width; x++)
                    {
                        int at = x * 4;
                        if (row[at] > 5 || row[at] != row[at + 1] || row[at] != row[at + 2] || row[at + 3] != 255) return null;
                        labels[y * bounds.Width + x] = row[at];
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            bool? vertical = region.TryGetProperty("vertical", out var direction)
                && direction.ValueKind is JsonValueKind.True or JsonValueKind.False ? direction.GetBoolean() : null;
            double? rotation = region.TryGetProperty("rotationDeg", out var angle) && angle.ValueKind == JsonValueKind.Number
                && angle.TryGetDouble(out double degrees) && double.IsFinite(degrees) && Math.Abs(degrees) <= 180 ? degrees : null;
            var mask = new OwnershipMask(bounds, labels, vertical, rotation);
            if (!retainLabels) mask.TakeLabels();
            return mask;
        }
        catch (Exception error) when (error is FormatException or ArgumentException or ExternalException or OutOfMemoryException)
        {
            return null;
        }
    }
}
