using System.Buffers.Binary;
using System.IO.Compression;

namespace Worklapse.Core.Tray;

/// <summary>
/// Reads the PNGs the tray icons are made of: 8 bits a channel, RGB or RGBA, not interlaced (what the renderer writes).
/// Enough to hand their pixels to a Linux panel without an image library.
/// </summary>
public static class Png
{
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The picture's size and its pixels as RGBA, rows from the top, alpha not premultiplied.</summary>
    public static (int Width, int Height, byte[] Rgba) ReadRgba(ReadOnlySpan<byte> png)
    {
        if (!png.StartsWith(Signature))
            throw new InvalidDataException("Not a PNG.");
        int width = 0, height = 0, channels = 0;
        using var compressed = new MemoryStream();
        for (var at = Signature.Length; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[at..]);
            var type = png.Slice(at + 4, 4);
            var data = png.Slice(at + 8, length);
            at += 12 + length; // length, type, data, CRC
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                // Bit depth, colour type, compression, filter method, interlace.
                channels = (data[8], data[9], data[12]) switch
                {
                    (8, 6, 0) => 4,
                    (8, 2, 0) => 3,
                    _ => throw new InvalidDataException("Only 8-bit RGB or RGBA PNGs without interlacing are read."),
                };
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                compressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
        }
        if (channels == 0)
            throw new InvalidDataException("The PNG has no header.");

        // Each row: a filter type byte, then the row's bytes.
        var stride = width * channels;
        var filtered = new byte[(stride + 1) * height];
        compressed.Position = 0;
        using (var inflate = new ZLibStream(compressed, CompressionMode.Decompress))
            inflate.ReadExactly(filtered);

        var rgba = new byte[width * height * 4];
        var previous = new byte[stride];
        var row = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var line = filtered.AsSpan(y * (stride + 1), stride + 1);
            Unfilter(line[0], line[1..], row, previous, channels);
            for (int x = 0, i = y * width * 4; x < stride; x += channels, i += 4)
            {
                rgba[i] = row[x];
                rgba[i + 1] = row[x + 1];
                rgba[i + 2] = row[x + 2];
                rgba[i + 3] = channels == 4 ? row[x + 3] : (byte)255;
            }
            (previous, row) = (row, previous);
        }
        return (width, height, rgba);
    }

    private static void Unfilter(byte filter, ReadOnlySpan<byte> line, Span<byte> row, ReadOnlySpan<byte> above, int bytesPerPixel)
    {
        for (var i = 0; i < line.Length; i++)
        {
            int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
            int up = above[i];
            int upLeft = i >= bytesPerPixel ? above[i - bytesPerPixel] : 0;
            var predicted = filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => throw new InvalidDataException($"Unknown PNG filter {filter}."),
            };
            row[i] = (byte)(line[i] + predicted);
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        int toLeft = Math.Abs(estimate - left), toUp = Math.Abs(estimate - up), toUpLeft = Math.Abs(estimate - upLeft);
        return toLeft <= toUp && toLeft <= toUpLeft ? left : toUp <= toUpLeft ? up : upLeft;
    }
}
