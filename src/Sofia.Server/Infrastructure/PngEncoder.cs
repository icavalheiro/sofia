using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Sofia.Server.Infrastructure;

/// <summary>
/// Minimal PNG writer for the GDI screen capture path: 8-bit RGB, no filter, no interlacing. Keeps the window tool
/// free of a GDI+/ImageSharp dependency (System.Drawing.Common is Windows-only and pulls in native libraries).
/// </summary>
public static class PngEncoder
{
    /// <summary>Encodes a bottom-up 32-bit BGRA DIB as a top-down RGB PNG.</summary>
    public static byte[] EncodeBgra(int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("The image has no pixels.", nameof(width));
        if (bgra.Length < width * height * 4) throw new ArgumentException("The DIB buffer is too small.", nameof(bgra));

        var stride = width * 3;
        var raw = new byte[(stride + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var src = (height - 1 - y) * width * 4;
            var dst = y * (stride + 1);
            raw[dst] = 0; // PNG filter: none
            for (var x = 0; x < width; x++)
            {
                var s = src + x * 4;
                var d = dst + 1 + x * 3;
                raw[d] = bgra[s + 2];     // BGR -> RGB; the screen DC has no meaningful alpha
                raw[d + 1] = bgra[s + 1];
                raw[d + 2] = bgra[s];
            }
        }

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8;  // bit depth
        header[9] = 2;  // colour type: truecolour
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream target, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        target.Write(length);
        var body = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type, body);
        data.CopyTo(body, 4);
        target.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(length, Crc32(body));
        target.Write(length);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
