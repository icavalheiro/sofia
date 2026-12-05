using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Ide;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

/// <summary>The in-memory store behind the editor bridge: filtering, previews, commands and expiry.</summary>
public class IdeStateStoreTests
{
    private static IdeStateStore Store(SofiaDb? db = null) => new(new EventBus(), db ?? new SofiaDb(":memory:"));

    private static IdeStateReport Report(string folder, string editorId = "ed-1") => new()
    {
        EditorId = editorId,
        EditorName = "VS Code",
        Kind = "vscode",
        WorkspaceFolders = [folder],
        Files =
        [
            new IdeFileState
            {
                Path = Path.Combine(folder, "src", "app.ts"),
                LanguageId = "typescript",
                Active = true,
                Dirty = true,
                Lines = 120,
                Selections = [new IdeSelection { StartLine = 12, EndLine = 40, Text = "const x = 1;\nconst y = 2;", Chars = 26 }],
            },
            new IdeFileState { Path = Path.Combine(folder, "README.md"), LanguageId = "markdown", Selections = [] },
        ],
    };

    [Fact]
    public void ReportsFilesOfTheFolderAndHidesTheOthers()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sofia-ide-a");
        var other = Path.Combine(Path.GetTempPath(), "sofia-ide-b");
        var store = Store();
        store.Report(Report(folder));
        store.Report(new IdeStateReport
        {
            EditorId = "ed-2",
            WorkspaceFolders = [other],
            Files = [new IdeFileState { Path = Path.Combine(other, "other.py"), LanguageId = "python" }],
        });

        var state = store.State(folder);
        var editor = Assert.Single(state.Editors);
        Assert.Equal("ed-1", editor.EditorId);
        Assert.Equal(2, editor.Files.Count);
        Assert.Equal("src/app.ts", editor.Files[0].RelPath?.Replace('\\', '/'));
        Assert.True(editor.Files[0].Active);
        Assert.True(editor.Files[0].Dirty);
        Assert.Equal(1, editor.Files[0].Selections.Count);

        // Asking for a folder only one editor works in keeps the other editor out of the answer.
        Assert.Equal("ed-2", Assert.Single(store.State(other).Editors).EditorId);
        Assert.Equal(2, store.State(null).Editors.Count);
    }

    [Fact]
    public void DropsFilesOutsideTheReportedFolders()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sofia-ide-inside");
        var store = Store();
        var report = Report(folder);
        report.Files.Add(new IdeFileState { Path = Path.Combine(Path.GetTempPath(), "elsewhere", "secret.txt") });
        store.Report(report);

        var files = store.FilesFor(folder);
        Assert.Equal(2, files.Count);
        Assert.DoesNotContain(files, f => f.Path.Contains("secret.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void KeepsTheFullSelectionForPromptsAndCapsThePreview()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sofia-ide-preview");
        var store = Store();
        var longText = new string('a', IdeStateStore.PreviewChars + 500);
        store.Report(new IdeStateReport
        {
            EditorId = "ed-p",
            WorkspaceFolders = [folder],
            Files = [new IdeFileState { Path = Path.Combine(folder, "big.ts"), Selections = [new IdeSelection { StartLine = 1, EndLine = 2, Text = longText }] }],
        });

        var view = store.State(folder).Editors[0].Files[0].Selections[0];
        Assert.Equal(IdeStateStore.PreviewChars, view.Text!.Length);
        Assert.True(view.Truncated);
        Assert.Equal(longText.Length, view.Chars);

        // The prompt path resolves the same selection, uncut.
        var live = store.Find(Path.Combine(folder, "big.ts"));
        Assert.Equal(longText, live!.Selections[0].Text);
    }

    [Fact]
    public async Task DeliversAnOpenCommandToTheEditorPoll()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sofia-ide-cmd");
        var store = Store();
        store.Report(Report(folder));
        var file = Path.Combine(folder, "src", "app.ts");

        var poll = store.WaitForCommandAsync("ed-1", CancellationToken.None);
        Assert.Equal(1, store.Open(file, 12, null, folder));
        var command = await poll;
        Assert.NotNull(command);
        Assert.Equal("open", command!.Kind);
        Assert.Equal(12, command.Line);
        Assert.True(PathUtil.Same(file, command.Path));

        // An editor that is not connected receives nothing.
        Assert.Equal(0, store.Open(Path.Combine(folder, "README.md"), null, "ed-unknown", folder));
    }

    [Fact]
    public void ForgetsAnEditorWhenItLeaves()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sofia-ide-forget");
        var store = Store();
        store.Report(Report(folder));
        Assert.Single(store.State(null).Editors);
        store.Forget("ed-1");
        Assert.Empty(store.State(null).Editors);
        Assert.Empty(store.FilesFor(folder));
    }
}

/// <summary>The bridge routes: reporting, scoping, the master switch and the editor selections a prompt carries.</summary>
public class IdeEndpointTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-ide-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly WebApplicationFactory<Program> _factory;

    public IdeEndpointTests()
    {
        _project = Path.Combine(_home, "project");
        Directory.CreateDirectory(_project);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new FakeLlmHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new FakeLlmHandler());
            }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* best effort */ }
    }

    private static async Task<JsonElement> Post(HttpClient http, string url, object body)
    {
        var response = await http.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url} → {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> WaitFor(HttpClient http, string sessionId, Func<JsonElement, bool> predicate, int tries = 150)
    {
        JsonElement last = default;
        for (var i = 0; i < tries; i++)
        {
            last = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
            if (predicate(last)) return last;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Session never reached the expected state: {last}");
    }

    private async Task<(HttpClient Http, string SessionId, string ModelId)> Boot(string permissionMode = "full")
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Fake", type = "openai", baseUrl = "http://fake.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project, modelId });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await http.PostAsJsonAsync($"/api/sessions/{sessionId}", new { permissionMode });
        return (http, sessionId, modelId);
    }

    private object Report(string text = "const answer = 42;") => new
    {
        editorId = "ed-test",
        editorName = "VS Code",
        kind = "vscode",
        workspaceFolders = new[] { _project },
        files = new object[]
        {
            new
            {
                path = Path.Combine(_project, "src", "app.ts"),
                languageId = "typescript",
                active = true,
                dirty = true,
                lines = 40,
                selections = new object[] { new { startLine = 3, endLine = 5, text } },
            },
            new { path = Path.Combine(_project, "README.md"), languageId = "markdown" },
        },
    };

    [Fact]
    public async Task ReportedStateIsReadablePerFolder()
    {
        var (http, _, _) = await Boot();
        var post = await http.PostAsJsonAsync("/api/ide/state", Report());
        Assert.Equal(HttpStatusCode.NoContent, post.StatusCode);

        var state = await http.GetFromJsonAsync<JsonElement>($"/api/ide/state?path={Uri.EscapeDataString(_project)}");
        var editor = state.GetProperty("editors")[0];
        Assert.Equal("VS Code", editor.GetProperty("editorName").GetString());
        Assert.Equal(2, editor.GetProperty("files").GetArrayLength());
        var active = editor.GetProperty("files")[0];
        Assert.True(active.GetProperty("active").GetBoolean());
        Assert.True(active.GetProperty("dirty").GetBoolean());
        Assert.Equal("src/app.ts", active.GetProperty("relPath").GetString()!.Replace('\\', '/'));
        Assert.Equal(3, active.GetProperty("selections")[0].GetProperty("startLine").GetInt32());

        // Deleting the editor removes it.
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("/api/ide/state/ed-test")).StatusCode);
        var empty = await http.GetFromJsonAsync<JsonElement>($"/api/ide/state?path={Uri.EscapeDataString(_project)}");
        Assert.Empty(empty.GetProperty("editors").EnumerateArray());

        // A path that is not a workspace is a 404, so a typo never looks like "no editor connected".
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/ide/state?path={Uri.EscapeDataString(Path.GetTempPath())}")).StatusCode);
    }

    [Fact]
    public async Task PromptCarriesTheSelectionAsAnEditorContextBlock()
    {
        var (http, sessionId, modelId) = await Boot();
        await http.PostAsJsonAsync("/api/ide/state", Report("const answer = FIXTHEMARKER;"));

        await Post(http, $"/api/sessions/{sessionId}/prompt", new
        {
            text = "FIXTHEMARKER please use the selection",
            modelId,
            permissionMode = "full",
            editorContext = new object[]
            {
                // No text: the server fills it from the live editor state (which also proves unsaved buffers travel).
                new { path = Path.Combine(_project, "src", "app.ts"), startLine = 3, endLine = 5, editorId = "ed-test" },
            },
        });

        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
        var user = session.GetProperty("messages").EnumerateArray().First(m => m.GetProperty("role").GetString() == "user");
        Assert.Equal("FIXTHEMARKER please use the selection", user.GetProperty("text").GetString());
        var context = user.GetProperty("editorContext")[0];
        Assert.Equal("src/app.ts", context.GetProperty("relPath").GetString()!.Replace('\\', '/'));
        Assert.Equal(3, context.GetProperty("startLine").GetInt32());
        Assert.Equal("const answer = FIXTHEMARKER;", context.GetProperty("text").GetString());
        Assert.True(context.GetProperty("dirty").GetBoolean());

        // The model sees the block with the exact path and lines, while the transcript keeps the typed text. Provider
        // clients escape '<' as \u003C, so the captured bodies are unescaped before matching.
        Assert.Contains(FakeLlmHandler.Bodies, b =>
        {
            var decoded = System.Text.RegularExpressions.Regex.Unescape(b);
            return decoded.Contains("FIXTHEMARKER", StringComparison.Ordinal)
                && decoded.Contains("<editor_context>", StringComparison.Ordinal)
                && decoded.Contains("### src/app.ts (lines 3-5", StringComparison.Ordinal)
                && decoded.Contains("const answer = FIXTHEMARKER;", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task RejectsEditorContextOutsideTheWorkspace()
    {
        var (http, sessionId, modelId) = await Boot("ask");
        var outside = Path.Combine(_home, "elsewhere", "secret.ts");
        var response = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/prompt", new
        {
            text = "look at this",
            modelId,
            editorContext = new object[] { new { path = outside, startLine = 1, endLine = 2, text = "secret" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("outside the workspace", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DisabledBridgeRefusesReportsAndHidesTheState()
    {
        var (http, _, _) = await Boot();
        var patch = await http.PatchAsJsonAsync("/api/config", new { ide = new { enabled = false } });
        patch.EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("/api/ide/state", Report())).StatusCode);
        var state = await http.GetFromJsonAsync<JsonElement>($"/api/ide/state?path={Uri.EscapeDataString(_project)}");
        Assert.Empty(state.GetProperty("editors").EnumerateArray());

        await http.PatchAsJsonAsync("/api/config", new { ide = new { enabled = true } });
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync("/api/ide/state", Report())).StatusCode);
    }

    [Fact]
    public async Task OpensAWorkspaceFileThroughTheBridge()
    {
        var (http, _, _) = await Boot();
        await http.PostAsJsonAsync("/api/ide/state", Report());
        var file = Path.Combine(_project, "src", "app.ts");

        var delivered = await Post(http, "/api/ide/open", new { path = file, line = 7, editorId = "ed-test", workspacePath = _project });
        Assert.Equal(1, delivered.GetProperty("delivered").GetInt32());
        Assert.Equal("src/app.ts", delivered.GetProperty("path").GetString()!.Replace('\\', '/'));

        // Files outside every folder workspace are refused: the bridge is not a general file opener.
        var outside = await http.PostAsJsonAsync("/api/ide/open", new { path = Path.Combine(_home, "secret.txt") });
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
    }
}

/// <summary>The two tools the bridge exposes to the model.</summary>
public class IdeToolTests
{
    private static ToolContext Context(string cwd) => new()
    {
        Session = new Session { Id = "s", WorkspaceId = "ws", Agent = "build" },
        Workspace = new Workspace { Id = "ws", Kind = "folder", Path = cwd },
        Cwd = cwd,
        Message = null!,
        Call = null!,
        Config = null!,
        Changes = null!,
        Host = null!,
    };

    private static IdeStateStore StoreWith() => new(new EventBus(), new SofiaDb(":memory:"));

    private static void Report(IdeStateStore store, string folder)
    {
        store.Report(new IdeStateReport
        {
            EditorId = "ed-1",
            EditorName = "VS Code",
            WorkspaceFolders = [folder],
            Files =
            [
                new IdeFileState
                {
                    Path = Path.Combine(folder, "src", "app.ts"),
                    LanguageId = "typescript",
                    Active = true,
                    Dirty = true,
                    Lines = 40,
                    Selections = [new IdeSelection { StartLine = 3, EndLine = 4, Text = "const a = 1;\nconst b = 2;" }],
                },
            ],
        });
    }

    [Fact]
    public async Task StateToolDescribesTheOpenSelection()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = StoreWith();
            Report(store, folder);
            var result = await new IdeStateTool(store).ExecuteAsync(Context(folder), Args.Parse("{}"), CancellationToken.None);

            Assert.False(result.IsError);
            Assert.Contains("src/app.ts", result.Output.Replace('\\', '/'));
            Assert.Contains("lines 3-4", result.Output);
            Assert.Contains("const a = 1;", result.Output);
            Assert.Contains("dirty", result.Output);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task StateToolExplainsWhenNoEditorIsConnected()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = StoreWith();
            var result = await new IdeStateTool(store).ExecuteAsync(Context(folder), Args.Parse("{}"), CancellationToken.None);
            Assert.False(result.IsError);
            Assert.Contains("No editor is reporting", result.Output);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task OpenToolFailsWithoutAnEditorAndRefusesPathsOutsideTheWorkspace()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = StoreWith();
            var tool = new IdeOpenTool(store);
            var missing = await tool.ExecuteAsync(Context(folder), Args.Parse("""{"path":"src/app.ts"}"""), CancellationToken.None);
            Assert.True(missing.IsError);
            Assert.Contains("No editor is connected", missing.Output);

            Report(store, folder);
            var poll = store.WaitForCommandAsync("ed-1", CancellationToken.None);
            var opened = await tool.ExecuteAsync(Context(folder), Args.Parse("""{"path":"src/app.ts","line":9}"""), CancellationToken.None);
            Assert.False(opened.IsError, opened.Output);
            Assert.Equal(9, (await poll)!.Line);

            var outside = await tool.ExecuteAsync(Context(folder), Args.Parse("""{"path":"../secret.txt"}"""), CancellationToken.None);
            Assert.True(outside.IsError);
            Assert.Contains("outside the workspace", outside.Output);
        }
        finally { Directory.Delete(folder, true); }
    }
}

/// <summary>A store created by an older release gains the columns the current model added.</summary>
public class StoreSchemaTests
{
    [Fact]
    public void AddsColumnsIntroducedAfterTheStoreWasCreated()
    {
        var root = Path.Combine(Path.GetTempPath(), "sofia-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "sofia.sqlite");
        try
        {
            using (var db = new SofiaDb(path))
            {
                db.Sessions.Insert(new Session { Id = "s1", WorkspaceId = "w1" });
                db.Messages.Insert(new Message { Id = "m1", SessionId = "s1", Text = "hello" });
            }

            // Simulate a store written before the editor bridge existed.
            SqliteConnection.ClearAllPools();
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var drop = connection.CreateCommand();
                drop.CommandText = "ALTER TABLE messages DROP COLUMN EditorContext";
                drop.ExecuteNonQuery();
            }

            using (var db = new SofiaDb(path))
            {
                var message = db.Messages.FindById("m1");
                Assert.NotNull(message);
                Assert.Null(message!.EditorContext);

                message.EditorContext = [new EditorContextRef { Path = Path.Combine(root, "a.cs"), RelPath = "a.cs", StartLine = 1, EndLine = 2, Text = "code" }];
                Assert.True(db.Messages.Update(message));

                var reloaded = db.Messages.FindById("m1");
                var context = Assert.Single(reloaded!.EditorContext!);
                Assert.Equal("a.cs", context.RelPath);
                Assert.Equal("code", context.Text);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }
}
