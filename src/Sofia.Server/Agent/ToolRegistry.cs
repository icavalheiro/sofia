using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Sofia.Server.Browser;
using Sofia.Server.Context;
using Sofia.Server.Search;
using Sofia.Server.Events;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Ide;
using Sofia.Server.Infrastructure;
using Sofia.Server.Mcp;
using Sofia.Server.Tools;

namespace Sofia.Server.Agent;

/// <summary>Builds the tool set for an agent in a workspace.</summary>
public sealed class ToolRegistry(
    SofiaDb db, SofiaOptions options, McpManager mcp, SkillService skills, CommandService commands, AgentCatalog agents,
    IHttpClientFactory httpFactory, IServer server, BrowserService browser, IWindowCapture windows, KnowledgeService knowledge, ProcessManager processes, IEventBus bus, ISessionSearch search,
    IdeStateStore ide, Godot.GodotEngine godot, Godot.GodotBridge godotBridge, Godot.GodotBridgeInstaller godotInstaller,
    ShowStore showStore)
{
    private readonly ISessionSearch _search = search;
    private readonly IEventBus _bus = bus;
    private readonly IdeStateStore _ide = ide;
    // Tools rooted in a workspace folder: LSP servers, the editor bridge and Godot project tools have nothing to attach
    // to in a chat. File, shell, grep/find/ls and subagent tools work in chats too, with the user's home folder (the
    // workspace root) as their working directory.
    private static readonly HashSet<string> FolderOnly = ["lsp", "lsp_rename", "ide_state", "ide_open", "godot", "godot_editor"];

    public List<ITool> For(AgentDefinition agent, Workspace workspace, string? sessionId = null)
    {
        var config = db.GetConfig();
        var shell = ProcessRunner.ResolveShell(config.Shell);
        var dir = workspace.IsFolder ? workspace.Path : null;
        var tools = new List<ITool>();
        foreach (var name in agent.Tools)
        {
            if (!workspace.IsFolder && FolderOnly.Contains(name)) continue;
            ITool? tool = name switch
            {
                "read" => new ReadTool(SaveImage),
                "write" => new WriteTool(config.ReadBeforeEdit),
                "edit" => new EditTool(config.ReadBeforeEdit),
                "apply_patch" => new ApplyPatchTool(config.ReadBeforeEdit),
                Agents.ShellToolToken => new ShellTool(shell),
                "grep" => new GrepTool(),
                "find" => new FindTool(),
                "ls" => new LsTool(),
                "web_fetch" => new WebFetchTool(httpFactory),
                "web_search" => new WebSearchTool(httpFactory),
                "browser" => new BrowserTool(browser, SaveImage),
                "screen" => new ScreenTool(windows, SaveImage),
                "processes" => new ProcessesTool(processes, shell),
                "godot" => new GodotTool(godot),
                "godot_editor" => new GodotEditorTool(godot, godotBridge, godotInstaller),
                "question" => new QuestionTool(),
                "show_user" => new ShowUserTool(showStore),
                "task" => TaskFor(agents.Delegable(dir)),
                "task:explore" => TaskFor(agents.Delegable(dir, readOnlyOnly: true)),
                "skill" => new SkillTool(skills),
                "notes" => new NotesTool(knowledge),
                "memory" => new MemoryTool(db),
                "lsp" => new LspTool(),
                "lsp_rename" => new LspRenameTool(),
                "ide_state" => new IdeStateTool(_ide),
                "ide_open" => new IdeOpenTool(_ide),
                "session_search" => new SessionSearchTool(_search, db),
                "session_read" => new SessionReadTool(db),
                "current_time" => new CurrentTimeTool(),
                "wait" => new WaitTool(),
                "time" => new TimeTool(),
                "now" => new NowTool(),
                "get_current_time" => new GetCurrentTimeTool(),
                "date_time" => new DateTimeTool(),
                "tasks" => new TaskListTool(db, _bus, "tasks"),
                "task_list" => new TaskListTool(db, _bus, "task_list"),
                "todo" => new TaskListTool(db, _bus, "todo"),
                "sofia_info" => new SofiaInfoTool(options, db, mcp, skills, commands, agents, BaseUrl),
                _ => null,
            };
            if (tool is not null && tools.All(t => t.Name != tool.Name)) tools.Add(tool);
        }
        if (tools.Any(t => t.Name == "task") && tools.All(t => t.Name != "agents"))
            tools.Add(new AgentsTool());
        if (agent.IncludeMcp) tools.AddRange(mcp.Tools(sessionId));
        return tools;
    }

    private static TaskTool? TaskFor(List<AgentDefinition> targets) => targets.Count > 0 ? new TaskTool(targets) : null;

    /// <summary>Stores tool-made media (image, audio or video) like an uploaded attachment, so it is served from /api/attachments/{id}.</summary>
    private Attachment SaveImage(byte[] bytes, string mime, string name)
    {
        var id = Ids.New("att");
        var path = Path.Combine(options.AttachmentsDir, id + Path.GetExtension(name));
        File.WriteAllBytes(path, bytes);
        var attachment = new Attachment
        {
            Id = id,
            Name = name,
            Mime = mime,
            Kind = mime.StartsWith("audio/") ? "audio" : mime.StartsWith("video/") ? "video" : "image",
            Bytes = bytes.Length,
            Size = Text.HumanSize(bytes.Length),
            Url = $"/api/attachments/{id}",
            StoragePath = path,
        };
        db.Attachments.Insert(attachment);
        return attachment;
    }

    /// <summary>Where this server listens, as reachable from the same machine.</summary>
    private string BaseUrl()
    {
        var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(address)) return "http://127.0.0.1:5199";
        return address.Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1").Replace("//+", "//127.0.0.1").Replace("//*", "//127.0.0.1").TrimEnd('/');
    }
}
