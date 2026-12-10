using System.IO;
using System.Text;

namespace Desknav.App;

internal sealed record PointerBitmap(int Width, int Height, int HotspotX, int HotspotY, byte[] Bgra)
{
    internal bool SameImage(PointerBitmap other) =>
        Width == other.Width && Height == other.Height &&
        HotspotX == other.HotspotX && HotspotY == other.HotspotY &&
        Bgra.AsSpan().SequenceEqual(other.Bgra);
}

internal static class PointerOutline
{
    private const int Frames = 24;
    private const int Border = 3;
    private const int Jiffies = 4;

    internal static byte[] Encode(PointerBitmap bitmap, bool animate)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var body = new List<(int X, int Y, uint Bgra)>();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            var a = bitmap.Bgra[offset + 3];
            if (a == 0)
            {
                if (bitmap.Bgra[offset] != 0 || bitmap.Bgra[offset + 1] != 0 || bitmap.Bgra[offset + 2] != 0)
                    throw new NotSupportedException("The normal cursor contains pixels without alpha.");
                continue;
            }

            uint color = 0;
            for (var c = 0; c < 3; c++)
            {
                var premultiplied = bitmap.Bgra[offset + c];
                if (premultiplied > a)
                    throw new NotSupportedException("The normal cursor does not contain supported premultiplied pixels.");
                // Windows truncates when premultiplying the CUR channels.
                color |= (uint)((premultiplied * 255 + a - 1) / a) << (c * 8);
            }
            body.Add((x, y, color | ((uint)a << 24)));
        }
        if (body.Count == 0)
            throw new NotSupportedException("The normal cursor did not render a color bitmap.");

        // Use the transparent space in the cursor's native canvas. A larger
        // image can be resampled by Windows when installed as the system role.
        var dx = Math.Max(0, Border - body.Min(p => p.X));
        var dy = Math.Max(0, Border - body.Min(p => p.Y));
        if (body.Max(p => p.X) + dx + Border >= width || body.Max(p => p.Y) + dy + Border >= height ||
            bitmap.HotspotX + dx >= width || bitmap.HotspotY + dy >= height)
        {
            throw new NotSupportedException("The normal cursor has no room for an outline at its current size.");
        }

        var image = new uint[width * height];
        var distances = new int[image.Length];
        Array.Fill(distances, Border * Border);
        foreach (var (bodyX, bodyY, bgra) in body)
        {
            var x = bodyX + dx;
            var y = bodyY + dy;
            image[y * width + x] = bgra;
            for (var oy = -Border; oy <= Border; oy++)
            for (var ox = -Border; ox <= Border; ox++)
            {
                var i = (y + oy) * width + x + ox;
                distances[i] = Math.Min(distances[i], ox * ox + oy * oy);
            }
        }

        var centerX = body.Average(p => p.X) + dx;
        var centerY = body.Average(p => p.Y) + dy;
        var outline = new List<(int Index, double Hue, byte Alpha)>();
        for (var i = 0; i < distances.Length; i++)
        {
            if (image[i] != 0 || distances[i] == Border * Border)
                continue;
            var hue = Math.Atan2(i / width - centerY, i % width - centerX) / Math.Tau;
            var alpha = (byte)Math.Round(250 * Math.Min(1, (Border - Math.Sqrt(distances[i])) / 0.9));
            outline.Add((i, hue, alpha));
        }

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true);
        var hotspotX = (ushort)(bitmap.HotspotX + dx);
        var hotspotY = (ushort)(bitmap.HotspotY + dy);
        if (!animate)
        {
            PaintOutline(0);
            // A static RT_CURSOR resource starts with two hotspot words, not a CUR directory.
            writer.Write(hotspotX);
            writer.Write(hotspotY);
            WriteBitmap(writer, image, width, height);
            return buffer.ToArray();
        }

        Chunk("RIFF", () =>
        {
            Tag("ACON");
            Chunk("anih", () =>
            {
                foreach (var field in new[] { 36, Frames, Frames, 0, 0, 0, 0, Jiffies, 1 })
                    writer.Write(field);
            });
            Chunk("LIST", () =>
            {
                Tag("fram");
                for (var phase = 0; phase < Frames; phase++)
                {
                    PaintOutline(phase);
                    Chunk("icon", () => WriteFrame(writer, image, width, height, hotspotX, hotspotY));
                }
            });
        });
        return buffer.ToArray();

        void PaintOutline(int phase)
        {
            foreach (var (index, hue, alpha) in outline)
                image[index] = Rainbow(hue - (double)phase / Frames) | ((uint)alpha << 24);
        }

        void Tag(string name) => writer.Write(Encoding.ASCII.GetBytes(name));
        void Chunk(string name, Action payload)
        {
            Tag(name);
            var lengthPosition = buffer.Position;
            writer.Write(0);
            payload();
            var length = checked((int)(buffer.Position - lengthPosition - sizeof(int)));
            buffer.Position = lengthPosition;
            writer.Write(length);
            buffer.Position = lengthPosition + sizeof(int) + length;
            if ((length & 1) != 0)
                writer.Write((byte)0);
        }
    }

    private static void WriteFrame(BinaryWriter writer, uint[] image, int width, int height, ushort hotspotX, ushort hotspotY)
    {
        var maskStride = (width + 31) / 32 * 4;
        var xorBytes = height * width * 4;

        writer.Write((ushort)0);
        writer.Write((ushort)2); // CUR directory
        writer.Write((ushort)1);
        writer.Write((byte)width);
        writer.Write((byte)height);
        writer.Write((ushort)0);
        writer.Write(hotspotX);
        writer.Write(hotspotY);
        writer.Write(40 + xorBytes + height * maskStride);
        writer.Write(22);
        WriteBitmap(writer, image, width, height);
    }

    private static void WriteBitmap(BinaryWriter writer, uint[] image, int width, int height)
    {
        var maskStride = (width + 31) / 32 * 4;
        var xorBytes = height * width * 4;
        writer.Write(40);
        writer.Write(width);
        writer.Write(height * 2);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(0);
        writer.Write(xorBytes);
        for (var i = 0; i < 4; i++)
            writer.Write(0);

        for (var y = height - 1; y >= 0; y--)
        for (var x = 0; x < width; x++)
            writer.Write(image[y * width + x]);

        var mask = new byte[maskStride];
        for (var y = height - 1; y >= 0; y--)
        {
            Array.Clear(mask);
            for (var x = 0; x < width; x++)
                if (image[y * width + x] >> 24 == 0)
                    mask[x / 8] |= (byte)(0x80 >> (x % 8));
            writer.Write(mask);
        }
    }

    private static uint Rainbow(double hue)
    {
        var sector = (hue - Math.Floor(hue)) * 6;
        var step = (int)sector;
        const uint low = 38, high = 255;
        var up = (uint)Math.Round(low + (high - low) * (sector - step));
        var down = low + high - up;
        var (r, g, b) = step switch
        {
            0 => (high, up, low),
            1 => (down, high, low),
            2 => (low, high, up),
            3 => (low, down, high),
            4 => (up, low, high),
            _ => (high, low, down),
        };
        return (r << 16) | (g << 8) | b;
    }
}
