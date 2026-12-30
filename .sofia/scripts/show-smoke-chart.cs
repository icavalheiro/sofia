#:property TargetFramework=net10.0

// Writes a 960x600 PNG bar-chart-like image for the show_user UI smoke test. Used only for manual UI verification.

using System.Buffers.Binary;
using System.IO.Compression;

var outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);
var outPath = Path.Combine(outDir, "chart.png");

const int width = 960;
const int height = 600;
var stride = 1 + width * 4;
var raw = new byte[height * stride];
var bars = new[] { 0.38, 0.55, 0.47, 0.78, 0.66, 0.92 };

for (var y = 0; y < height; y++)
{
    var row = y * stride;
    raw[row] = 0; // filter: none
    for (var x = 0; x < width; x++)
    {
        var i = row + 1 + x * 4;
        var t = y / (double)height;
        byte r = (byte)(18 + 22 * t), g = (byte)(21 + 20 * t), b = (byte)(28 + 24 * t), a = 255;

        // Soft radial glow behind the chart.
        var dx = (x - width * 0.5) / (width * 0.55);
        var dy = (y - height * 0.45) / (height * 0.6);
        var glow = Math.Max(0, 1 - Math.Sqrt(dx * dx + dy * dy));
        r = (byte)Math.Min(255, r + glow * 28);
        g = (byte)Math.Min(255, g + glow * 20);
        b = (byte)Math.Min(255, b + glow * 14);

        // Title bar and axes.
        if (y is >= 54 and < 72 && x is >= 70 and < 420) { r = 232; g = 184; b = 141; }
        if (y is >= 500 and < 506 && x is >= 70 and < 890) { r = 120; g = 120; b = 128; }
        if (x is >= 70 and < 76 && y is >= 110 and < 506) { r = 120; g = 120; b = 128; }

        // Bars with a warm brown-gold gradient.
        for (var bar = 0; bar < bars.Length; bar++)
        {
            var barWidth = 86;
            var gap = 42;
            var left = 118 + bar * (barWidth + gap);
            var barHeight = (int)((bars[bar] * 360));
            var top = 500 - barHeight;
            if (x >= left && x < left + barWidth && y >= top && y < 500)
            {
                var bt = (y - top) / (double)Math.Max(1, barHeight);
                r = (byte)(212 - 55 * bt);
                g = (byte)(154 - 55 * bt);
                b = (byte)(104 - 40 * bt);
                if (y - top < 3) { r = 255; g = 225; b = 196; }
            }
        }

        raw[i] = r;
        raw[i + 1] = g;
        raw[i + 2] = b;
        raw[i + 3] = a;
    }
}

using var compressed = new MemoryStream();
using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
File.WriteAllBytes(outPath, BuildPng(compressed.ToArray()));
Console.WriteLine(outPath);

static byte[] BuildPng(byte[] idat)
{
    using var png = new MemoryStream();
    png.Write([137, 80, 78, 71, 13, 10, 26, 10]);

    var ihdr = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 960);
    BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 600);
    ihdr[8] = 8;  // bit depth
    ihdr[9] = 6;  // RGBA
    ihdr[10] = 0;
    ihdr[11] = 0;
    ihdr[12] = 0;
    WriteChunk(png, "IHDR", ihdr);
    WriteChunk(png, "IDAT", idat);
    WriteChunk(png, "IEND", []);
    return png.ToArray();
}

static void WriteChunk(Stream output, string type, byte[] data)
{
    var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
    Span<byte> length = stackalloc byte[4];
    BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
    output.Write(length);
    output.Write(typeBytes);
    output.Write(data);

    var crc = 0xFFFFFFFFu;
    foreach (var b in typeBytes) crc = Crc(crc, b);
    foreach (var b in data) crc = Crc(crc, b);
    Span<byte> crcBytes = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFFu);
    output.Write(crcBytes);
}

static uint Crc(uint crc, byte b)
{
    crc ^= b;
    for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
    return crc;
}
