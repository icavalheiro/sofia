#:project ../../src/Sofia.Server/Sofia.Server.csproj
using System.Globalization;
using Sofia.Server.Infrastructure;

var capture = WindowCapture.Create();
Console.WriteLine($"Supported: {capture.IsSupported}");
if (!capture.IsSupported) return;

var windows = capture.List();
Console.WriteLine($"Visible windows: {windows.Count}");
foreach (var w in windows.Take(8))
    Console.WriteLine($"  {w.Id} pid={w.Pid} {w.Width}x{w.Height} at ({w.X},{w.Y}) '{w.Title}'");

// Capture an empty Notepad window: no secrets, and it already exists on this desktop.
var target = windows.FirstOrDefault(w =>
        w.Title.Contains("Bloco de notas", StringComparison.OrdinalIgnoreCase)
        || w.Title.Contains("Notepad", StringComparison.OrdinalIgnoreCase))
    ?? throw new InvalidOperationException("No Notepad window is open for the smoke test.");
Console.WriteLine($"Target: id={target.Id} pid={target.Pid} title='{target.Title}' bounds={target.Width}x{target.Height}");

var png = capture.Capture(target);
var signature = Convert.ToHexString(png.AsSpan(0, 8));
var width = int.Parse(Convert.ToHexString(png.AsSpan(16, 4)), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
var height = int.Parse(Convert.ToHexString(png.AsSpan(20, 4)), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
var output = Path.GetFullPath("../../.specs/spec_assets/062-window-capture-smoke.png");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
await File.WriteAllBytesAsync(output, png);
Console.WriteLine($"PNG: {png.Length} bytes, signature={signature}, size={width}x{height}, path={output}");
if (signature != "89504E470D0A1A0A" || width != target.Width || height != target.Height)
    throw new InvalidOperationException("The captured PNG does not match the window bounds.");
Console.WriteLine("Smoke test passed.");
