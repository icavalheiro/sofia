using Sofia.Server.Context;
using Sofia.Server.Domain;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

public class WaitToolTests
{
    private static ToolContext Context(IToolHost? host = null) => new()
    {
        Session = null!, Workspace = null!, Cwd = "", Message = null!, Call = null!,
        Config = null!, Changes = null!, Host = host!,
    };

    /// <summary>Records what the tool asked the run to wait for and answers with a canned report.</summary>
    private sealed class FakeHost : IToolHost
    {
        public List<string>? Ids = [];
        public bool Called;
        public bool Any;
        public int Timeout;
        public string Response = "[bg_1] done: the subagent report";

        public Task<string> WaitSubagentsAsync(ToolContext ctx, List<string>? ids, bool any, int timeoutSeconds, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Called = true;
            Ids = ids;
            Any = any;
            Timeout = timeoutSeconds;
            return Task.FromResult(Response);
        }

        public Task<QuestionReply> AskAsync(ToolContext ctx, List<QuestionRequest> questions, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> RunSubagentAsync(ToolContext ctx, string agent, string description, string prompt, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> SpawnSubagentAsync(ToolContext ctx, SubagentRequest request, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<SubagentInfo> ListSubagents(ToolContext ctx) => [];
        public Task<string> SendToSubagentAsync(ToolContext ctx, string id, string text, bool steer, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> InterruptSubagentAsync(ToolContext ctx, string id, CancellationToken ct) => throw new NotSupportedException();
        public void ReportProgress(ToolCall call, string chunk) { }
    }

    [Fact]
    public async Task WaitsAndReports()
    {
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"seconds":0}"""), CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Contains("Nothing to wait", result.Output);
    }

    [Fact]
    public async Task RejectsNegative()
    {
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"seconds":-1}"""), CancellationToken.None);
        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Cancels()
    {
        var tool = new WaitTool();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"seconds":10}"""), cts.Token);
        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RequiresSecondsOrAgents()
    {
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{}"""), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("agents", result.Output);
    }

    [Fact]
    public async Task AwaitsTheGivenSubagents()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_1","bg_2"]}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(host.Called);
        Assert.Equal(new[] { "bg_1", "bg_2" }, host.Ids);
        Assert.False(host.Any);
        Assert.Equal(300, host.Timeout);
        Assert.Contains("done:", result.Output);
    }

    [Fact]
    public async Task AwaitsEverySubagentWhenTheListIsEmpty()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":[]}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Null(host.Ids);
    }

    [Fact]
    public async Task PassesAnyAndTimeoutThrough()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_1"],"any":true,"timeout":45}"""), CancellationToken.None);

        Assert.True(host.Any);
        Assert.Equal(45, host.Timeout);
    }

    [Fact]
    public async Task SecondsBecomeTheDefaultTimeoutInsteadOfASleep()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        var started = DateTime.UtcNow;
        await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_1"],"seconds":30}"""), CancellationToken.None);

        Assert.Equal(30, host.Timeout);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "seconds must not be slept before the wait");
    }

    [Fact]
    public async Task ClampsTheTimeoutToTheMaximum()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_1"],"timeout":99999}"""), CancellationToken.None);

        Assert.Equal(1800, host.Timeout);
    }

    [Fact]
    public async Task AcceptsACommaSeparatedStringOfIds()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":"bg_1, bg_2"}"""), CancellationToken.None);

        Assert.Equal(new[] { "bg_1", "bg_2" }, host.Ids);
    }

    [Fact]
    public async Task KeepsAnEmptySubagentListAsASuccess()
    {
        var host = new FakeHost { Response = "No subagents to wait for." };
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_9"]}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("No subagents", result.Output);
    }

    [Fact]
    public async Task FailsWithoutAHostInsteadOfThrowing()
    {
        var tool = new WaitTool();
        var result = await tool.ExecuteAsync(Context(), Args.Parse("""{"agents":["bg_1"]}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("not available", result.Output);
    }

    [Fact]
    public async Task ReportsCancellationWhileAwaitingSubagents()
    {
        var host = new FakeHost();
        var tool = new WaitTool();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await tool.ExecuteAsync(Context(host), Args.Parse("""{"agents":["bg_1"]}"""), cts.Token);

        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SummarizesBothModes()
    {
        var tool = new WaitTool();
        Assert.Equal("5s", tool.Summarize(Args.Parse("""{"seconds":5}""")));
        Assert.Equal("agents 2", tool.Summarize(Args.Parse("""{"agents":["bg_1","bg_2"]}""")));
        Assert.Equal("agents 1 any", tool.Summarize(Args.Parse("""{"agents":["bg_1"],"any":true}""")));
        Assert.Equal("agents all", tool.Summarize(Args.Parse("""{"agents":[]}""")));
    }
}
