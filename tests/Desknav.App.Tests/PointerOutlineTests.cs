using System.IO;

namespace Desknav.App.Tests;

public sealed class PointerOutlineTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 24)]
    public void OnlyExteriorPixelsAnimateAndTheHotspotStaysAligned(bool animate, int expectedFrames)
    {
        const int size = 16;
        var bitmap = new PointerBitmap(size, size, 1, 2, new byte[size * size * 4]);
        // Include a pixel that would round down again after naive unpremultiplication.
        bitmap.Bgra[1] = 67;
        bitmap.Bgra[2] = 73;
        bitmap.Bgra[3] = 113;
        bitmap.Bgra[4 * (size + 1) + 2] = 255;
        bitmap.Bgra[4 * (size + 1) + 3] = 255;
        var encoded = PointerOutline.Encode(bitmap, animate);
        var frames = ReadFrames(encoded, animate, expectedFrames).ToArray();
        Assert.Equal(expectedFrames, frames.Length);

        HashSet<(int X, int Y)>? expectedOutline = null;
        var colors = new HashSet<uint>();
        foreach (var frame in frames)
        {
            using var reader = new BinaryReader(new MemoryStream(frame));
            if (animate)
            {
                Assert.Equal(0, reader.ReadUInt16());
                Assert.Equal(2, reader.ReadUInt16());
                Assert.Equal(1, reader.ReadUInt16());
                Assert.Equal(size, reader.ReadByte());
                Assert.Equal(size, reader.ReadByte());
                reader.BaseStream.Position = 10;
            }
            var hotspotX = reader.ReadUInt16();
            var hotspotY = reader.ReadUInt16();
            var dib = 4;
            if (animate)
            {
                reader.BaseStream.Position = 18;
                dib = reader.ReadInt32();
            }
            reader.BaseStream.Position = dib;
            var bitmapHeaderSize = reader.ReadInt32();
            Assert.Equal(size, reader.ReadInt32());
            Assert.Equal(2 * size, reader.ReadInt32());
            reader.BaseStream.Position = dib + bitmapHeaderSize;

            var visible = new HashSet<(int X, int Y)>();
            for (var y = size - 1; y >= 0; y--)
            for (var x = 0; x < size; x++)
            {
                var pixel = reader.ReadUInt32();
                var sourceX = x - hotspotX + bitmap.HotspotX;
                var sourceY = y - hotspotY + bitmap.HotspotY;
                if ((sourceX, sourceY) is (0, 0) or (1, 1))
                {
                    var offset = (sourceY * size + sourceX) * 4;
                    var alpha = pixel >> 24;
                    Assert.Equal(bitmap.Bgra[offset + 3], alpha);
                    for (var channel = 0; channel < 3; channel++)
                        Assert.Equal(bitmap.Bgra[offset + channel], ((pixel >> (8 * channel)) & 255) * alpha / 255);
                }
                else if (pixel >> 24 != 0)
                {
                    var fromFirst = sourceX * sourceX + sourceY * sourceY;
                    var fromSecond = (sourceX - 1) * (sourceX - 1) + (sourceY - 1) * (sourceY - 1);
                    Assert.InRange(Math.Min(fromFirst, fromSecond), 1, 8);
                    visible.Add((sourceX, sourceY));
                    if ((sourceX, sourceY) == (-1, 0))
                        colors.Add(pixel);
                }
            }
            Assert.Contains((-1, 0), visible);
            expectedOutline ??= visible;
            Assert.True(visible.SetEquals(expectedOutline));
        }
        Assert.Equal(expectedFrames, colors.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsACursorWithNoRoomForAnOutline(bool animate)
    {
        var filled = new PointerBitmap(8, 8, 0, 0, Enumerable.Repeat((byte)255, 8 * 8 * 4).ToArray());
        Assert.Throws<NotSupportedException>(() => PointerOutline.Encode(filled, animate));
    }

    private static IEnumerable<byte[]> ReadFrames(byte[] encoded, bool animate, int expectedFrames)
    {
        if (!animate)
        {
            yield return encoded;
            yield break;
        }

        using var reader = new BinaryReader(new MemoryStream(encoded));
        Assert.Equal("RIFF"u8.ToArray(), reader.ReadBytes(4));
        Assert.Equal(encoded.Length - 8, reader.ReadInt32());
        Assert.Equal("ACONanih"u8.ToArray(), reader.ReadBytes(8));
        var headerSize = reader.ReadInt32();
        var listStart = reader.BaseStream.Position + headerSize;
        Assert.Equal(headerSize, reader.ReadInt32());
        Assert.Equal(expectedFrames, reader.ReadInt32());
        Assert.Equal(expectedFrames, reader.ReadInt32());
        reader.BaseStream.Position = listStart;
        Assert.Equal("LIST"u8.ToArray(), reader.ReadBytes(4));
        var length = reader.ReadInt32();
        Assert.Equal(reader.BaseStream.Length - reader.BaseStream.Position, length);
        Assert.Equal("fram"u8.ToArray(), reader.ReadBytes(4));
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            Assert.Equal("icon"u8.ToArray(), reader.ReadBytes(4));
            var size = reader.ReadInt32();
            Assert.InRange(size, 1, encoded.Length);
            yield return reader.ReadBytes(size);
            reader.BaseStream.Position += size & 1;
        }
    }
}
