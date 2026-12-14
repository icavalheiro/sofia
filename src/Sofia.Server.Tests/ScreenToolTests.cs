using Sofia.Server.Context;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

public class ScreenToolTests
{
    private static NativeWindowInfo Window(string id = "42", string title = "Notepad", int pid = 4242) =>
        new(id, title, pid, "notepad", @"C:\Windows\System32\notepad.exe", 10, 20, 800, 600, false);

    private static ToolContext Context() => new()
    {
        Session = null!, Workspace = null!, Cwd = "", Message = null!, Call = null!,
        Config = null!, Changes = null!, Host = null!,
    };

    private static Attachment Save(byte[] bytes, string mime, string name) =>
        new() { Id = "att", Name = name, Mime = mime, Kind = mime.Split('/')[0], Bytes = bytes.Length, Size = $"{bytes.Length} B" };

    private sealed class FakeCapture : IWindowCapture
    {
        public bool IsSupported { get; set; } = true;
        public List<NativeWindowInfo> Windows { get; } = [Window()];
        public int Captures;
        public IReadOnlyList<NativeWindowInfo> List() => Windows;
        public byte[] Capture(NativeWindowInfo window)
        {
            Captures++;
            return PngEncoder.EncodeBgra(2, 2, new byte[2 * 2 * 4]);
        }
    }

    [Fact]
    public async Task ListsWindowsWithTheirIdentity()
    {
        var tool = new ScreenTool(new FakeCapture(), Save);
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"action":"list"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("id=42", result.Output);
        Assert.Contains("pid=4242", result.Output);
        Assert.Contains("Notepad", result.Output);
        Assert.Null(result.Images);
    }

    [Fact]
    public async Task CaptureReturnsAPngAttachment()
    {
        var capture = new FakeCapture();
        var tool = new ScreenTool(capture, Save);
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"action":"capture","id":"42","pid":4242,"title":"Notepad"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(1, capture.Captures);
        var image = Assert.Single(result.Images!);
        Assert.Equal("image/png", image.Mime);
        Assert.Equal("image", image.Kind);
        Assert.Contains("Notepad", result.Output);
    }

    [Fact]
    public async Task AnIdWithoutAnActionMeansCapture()
    {
        var capture = new FakeCapture();
        var tool = new ScreenTool(capture, Save);
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"id":"42"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(1, capture.Captures);
    }

    [Fact]
    public async Task RejectsUnknownAndReusedWindowIds()
    {
        var tool = new ScreenTool(new FakeCapture(), Save);
        var missing = await tool.ExecuteAsync(Context(), Args.Parse("""{"action":"capture","id":"99"}"""), CancellationToken.None);
        var reused = await tool.ExecuteAsync(Context(), Args.Parse("""{"action":"capture","id":"42","pid":7}"""), CancellationToken.None);

        Assert.True(missing.IsError);
        Assert.Contains("not visible", missing.Output);
        Assert.True(reused.IsError);
        Assert.Contains("belongs to pid", reused.Output);
    }

    [Fact]
    public async Task CaptureRequiresAnIdAndAnImageSaver()
    {
        var capture = new FakeCapture();
        Assert.True((await new ScreenTool(capture, Save).ExecuteAsync(Context(), Args.Parse("""{"action":"capture"}"""), CancellationToken.None)).IsError);
        var result = await new ScreenTool(capture).ExecuteAsync(Context(), Args.Parse("""{"action":"capture","id":"42"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("not available", result.Output);
        Assert.Equal(0, capture.Captures);
    }

    [Fact]
    public async Task UnsupportedPlatformExplainsTheLimitation()
    {
        var tool = new ScreenTool(new FakeCapture { IsSupported = false }, Save);
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"action":"capture","id":"42"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("only implemented on Windows", result.Output);
    }

    [Fact]
    public void PermissionKeysAreScopedToTheWindowAndItsProcess()
    {
        Assert.Null(ScreenTool.WindowKey(Args.Parse("""{"action":"list"}""")));
        Assert.Null(ScreenTool.WindowKey(Args.Parse("""{"action":"capture"}""")));
        Assert.Equal("win:42:4242", ScreenTool.WindowKey(Args.Parse("""{"action":"capture","id":"42","pid":4242}""")));
        Assert.Equal("win:42", ScreenTool.WindowKey(Args.Parse("""{"id":"42"}""")));
        Assert.DoesNotContain(":", ScreenTool.WindowKey(Args.Parse("""{"action":"capture","id":"notepad-window","pid":7}"""))![4..].Split(':')[0]);
    }

    [Fact]
    public void ToolContractIsAdvertisedToTheModel()
    {
        var tool = new ScreenTool(new FakeCapture(), Save);
        Assert.Equal("screen", tool.Name);
        Assert.Equal(ToolKind.Screen, tool.Kind);
        Assert.Contains("list", tool.Parameters["properties"]!["action"]!["enum"]!.ToString());
        Assert.Contains("Windows", tool.Description);
    }
}
