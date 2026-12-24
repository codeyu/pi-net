using System.Buffers.Binary;
using System.IO.Compression;

namespace PiNet.Cli;

/// <summary>
/// BitmapPng turns the bitmap of the Windows clipboard into a PNG. Models take no
/// bitmaps, and a library for this one format would be large.
/// </summary>
internal static class BitmapPng
{
    private const int HeaderSize = 40;
    private const int Plain = 0;
    private const int WithMasks = 3;

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var bit = 0; bit < 8; bit++)
        {
            c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c;
    })];

    /// <summary>Convert returns null for the kinds nobody uses any more, such as 256 colours.</summary>
    public static byte[]? Convert(ReadOnlySpan<byte> bitmap)
    {
        if (bitmap.Length < HeaderSize)
        {
            return null;
        }
        var header = BinaryPrimitives.ReadInt32LittleEndian(bitmap);
        var width = BinaryPrimitives.ReadInt32LittleEndian(bitmap[4..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(bitmap[8..]);
        int bits = BinaryPrimitives.ReadInt16LittleEndian(bitmap[14..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(bitmap[16..]);
        var topDown = height < 0;
        if (header < HeaderSize || width <= 0 || height is 0 or int.MinValue || bits is not (24 or 32) || compression is not (Plain or WithMasks))
        {
            return null;
        }
        height = Math.Abs(height);
        var pixels = (long)header;
        if (compression == WithMasks)
        {
            // They stand after a short header and inside a long one, at the same place.
            if (bitmap.Length < HeaderSize + 12 || bits != 32
                || BinaryPrimitives.ReadUInt32LittleEndian(bitmap[40..]) != 0xFF0000 || BinaryPrimitives.ReadUInt32LittleEndian(bitmap[44..]) != 0xFF00
                || BinaryPrimitives.ReadUInt32LittleEndian(bitmap[48..]) != 0xFF)
            {
                return null;
            }
            pixels += header == HeaderSize ? 12 : 0;
        }
        var stride = ((long)width * bits + 31) / 32 * 4; // rows end on four bytes
        if (pixels + stride * height > bitmap.Length)
        {
            return null;
        }

        var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            var above = new byte[width * 3];
            row[0] = 2; // each byte is the difference to the one above, mostly zero on a screen
            for (var y = 0; y < height; y++)
            {
                var source = bitmap.Slice((int)(pixels + stride * (topDown ? y : height - 1 - y)), (int)stride);
                for (var x = 0; x < width; x++)
                {
                    // Blue, green, red, and with 32 bits a byte that is seldom the transparency.
                    var pixel = source.Slice(x * bits / 8, 3);
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var value = pixel[2 - channel];
                        row[1 + x * 3 + channel] = (byte)(value - above[x * 3 + channel]);
                        above[x * 3 + channel] = value;
                    }
                }
                zip.Write(row);
            }
        }

        var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var size = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(size, width);
        BinaryPrimitives.WriteInt32BigEndian(size.AsSpan(4), height);
        (size[8], size[9]) = (8, 2); // 8 bits each of red, green and blue
        Chunk(png, "IHDR"u8, size);
        Chunk(png, "IDAT"u8, packed.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(MemoryStream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        png.Write(type);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, type), data));
        png.Write(number);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }
}
