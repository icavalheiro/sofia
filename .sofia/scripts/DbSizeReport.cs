// Read-only size report for the Sofia SQLite store: where the bytes actually live (per-column text volume,
// worst individual rows, orphaned rows, WAL state) so growth can be attributed instead of guessed.
// Run with: dotnet run .sofia/scripts/DbSizeReport.cs [--db <path>] [--schema]
#:package Microsoft.Data.Sqlite@10.0.11

using System.Globalization;
using Microsoft.Data.Sqlite;

var dbPath = args.Length > 1 && args[0] == "--db"
    ? args[1]
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sofia", "sofia.sqlite");

if (!File.Exists(dbPath)) { Console.WriteLine($"not found: {dbPath}"); return; }

static string Mb(long bytes) => (bytes / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB";

Console.WriteLine($"DB: {dbPath}  ({Mb(new FileInfo(dbPath).Length)})");
var walPath = dbPath + "-wal";
if (File.Exists(walPath)) Console.WriteLine($"WAL: {Mb(new FileInfo(walPath).Length)}");

var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
using var conn = new SqliteConnection(cs);
conn.Open();
using var cmd = conn.CreateCommand();

object? Scalar(string sql)
{
    cmd.CommandText = sql;
    try { return cmd.ExecuteScalar(); } catch (Exception ex) { Console.WriteLine($"  ! {ex.Message}"); return null; }
}

long L(string sql) => Convert.ToInt64(Scalar(sql) ?? 0L);

void Report(string title, Action body)
{
    Console.WriteLine($"\n=== {title} ===");
    try { body(); } catch (Exception ex) { Console.WriteLine($"  ! {ex.Message}"); }
}

var pageSize = L("pragma page_size");
var pageCount = L("pragma page_count");
var freeList = L("pragma freelist_count");
Console.WriteLine($"page_size={pageSize} page_count={pageCount} ({Mb(pageCount * pageSize)} in DB) freelist={freeList} ({Mb(freeList * pageSize)})");
Console.WriteLine($"journal_mode={Scalar("pragma journal_mode")} auto_vacuum={Scalar("pragma auto_vacuum")} " +
                  $"wal_autocheckpoint={Scalar("pragma wal_autocheckpoint")} journal_size_limit={Scalar("pragma journal_size_limit")} " +
                  $"page_size={pageSize} encoding={Scalar("pragma encoding")}");

if (args.Contains("--schema"))
{
    Report("schema", () =>
    {
        cmd.CommandText = "select name, sql from sqlite_master where type='table' and name not like 'sqlite_%'";
        using var sr = cmd.ExecuteReader();
        while (sr.Read()) Console.WriteLine($"{sr.GetString(0)}:\n{sr.GetString(1)}\n");
    });
    return;
}

Report("row counts", () =>
{
    cmd.CommandText = "select name from sqlite_master where type='table' and name not like 'sqlite_%' order by name";
    var tables = new List<string>();
    using (var r = cmd.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
    foreach (var t in tables) Console.WriteLine($"{t,-16} {L($"select count(*) from \"{t}\""),10:N0} rows");
});

Report("table payload (sum of text column lengths, uncompressed JSON included)", () =>
{
    cmd.CommandText = """
    select name from sqlite_master where type='table' and name not like 'sqlite_%' order by name
    """;
    var tables = new List<string>();
    using (var r = cmd.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
    var results = new List<(string Table, long Bytes, long Rows)>();
    foreach (var t in tables)
    {
        cmd.CommandText = $"select name, type from pragma_table_info('{t}')";
        var textCols = new List<string>();
        long intCols = 0;
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (r.GetString(1).Contains("TEXT")) textCols.Add(r.GetString(0));
                else intCols++;
            }
        // Roughly: text payload + 8 bytes per numeric column + ~16 bytes row overhead + pk/index key.
        var sumExpr = textCols.Count == 0 ? "0" : string.Join("+", textCols.Select(c => $"length(coalesce(\"{c}\",''))"));
        var rows = L($"select count(*) from \"{t}\"");
        var bytes = L($"select coalesce(sum({sumExpr}),0) from \"{t}\"") + rows * (intCols * 9 + 24);
        results.Add((t, bytes, rows));
    }
    foreach (var x in results.OrderByDescending(x => x.Bytes))
        Console.WriteLine($"{x.Table,-16} {Mb(x.Bytes),12}  {x.Rows,10:N0} rows");
});

Report("messages: payload per column", () =>
{
    cmd.CommandText = """
    select count(*),
      sum(length(coalesce("Text",''))), sum(length(coalesce("Reasoning",''))),
      sum(length(coalesce("ToolCalls",''))), sum(length(coalesce("Attachments",''))),
      sum(length(coalesce("Expanded",''))), sum(length(coalesce("Error",''))),
      sum(length(coalesce("ReasoningSignature",''))), sum(length(coalesce("Usage",''))),
      sum(length(coalesce("ContextNotes",''))), sum(length(coalesce("Knowledge",'')))
    from messages
    """;
    using var r = cmd.ExecuteReader();
    if (!r.Read()) return;
    string[] names = ["Text", "Reasoning", "ToolCalls", "Attachments", "Expanded", "Error", "ReasoningSignature", "Usage", "ContextNotes", "Knowledge"];
    Console.WriteLine($"rows: {r.GetInt64(0):N0}");
    long total = 0;
    for (var i = 0; i < names.Length; i++)
    {
        var b = r.IsDBNull(i + 1) ? 0L : r.GetInt64(i + 1);
        total += b;
        Console.WriteLine($"  {names[i],-20} {Mb(b),12}");
    }
    Console.WriteLine($"  {"TOTAL",-20} {Mb(total),12}");
});

Report("tool_calls: volume per tool (output = display, result = what the model saw)", () =>
{
    cmd.CommandText = """
    select json_extract(value,'$.name') as tool, count(*) as calls,
           coalesce(sum(length(coalesce(json_extract(value,'$.output'),''))),0) as output,
           coalesce(sum(length(coalesce(json_extract(value,'$.result'),''))),0) as result,
           coalesce(sum(length(coalesce(json_extract(value,'$.input'),''))),0) as input,
           coalesce(sum(length(coalesce(json_extract(value,'$.arguments'),''))),0) as args,
           coalesce(sum(length(coalesce(json_extract(value,'$.images'),''))),0) as images
    from messages, json_each(messages."ToolCalls")
    where messages."ToolCalls" is not null and json_valid(messages."ToolCalls")
    group by tool order by output + result desc
    """;
    using var r = cmd.ExecuteReader();
    Console.WriteLine($"{"tool",-24} {"calls",7} {"output",11} {"result",11} {"input",10} {"args",10} {"images",10}");
    while (r.Read())
        Console.WriteLine($"{r.GetString(0),-24} {r.GetInt64(1),7:N0} {Mb(r.GetInt64(2)),11} {Mb(r.GetInt64(3)),11} {Mb(r.GetInt64(4)),10} {Mb(r.GetInt64(5)),10} {Mb(r.GetInt64(6)),10}");
});

Report("sessions: payload per column", () =>
{
    cmd.CommandText = """
    select count(*),
      sum(length(coalesce("Usage",''))), sum(length(coalesce("Context",''))), sum(length(coalesce("PromptFacts",''))),
      sum(length(coalesce("SubContextFiles",''))), sum(length(coalesce("ActiveSkills",''))), sum(length(coalesce("AllowedTools",''))),
      sum(length(coalesce("FrozenPrompt",''))), sum(length(coalesce("FrozenTools",''))), sum(length(coalesce("FrozenAgent",''))),
      sum(length(coalesce("Title",'')))
    from sessions
    """;
    using var r = cmd.ExecuteReader();
    if (!r.Read()) return;
    string[] names = ["Usage", "Context", "PromptFacts", "SubContextFiles", "ActiveSkills", "AllowedTools", "FrozenPrompt", "FrozenTools", "FrozenAgent", "Title"];
    Console.WriteLine($"rows: {r.GetInt64(0):N0}");
    long total = 0;
    for (var i = 0; i < names.Length; i++)
    {
        var b = r.IsDBNull(i + 1) ? 0L : r.GetInt64(i + 1);
        total += b;
        Console.WriteLine($"  {names[i],-18} {Mb(b),12}");
    }
    Console.WriteLine($"  {"TOTAL",-18} {Mb(total),12}");
});

Report("snapshots (file content before each edit)", () =>
{
    cmd.CommandText = "select count(*), sum(length(coalesce(\"Content\",''))), sum(\"Existed\") from snapshots";
    using var r = cmd.ExecuteReader();
    if (r.Read()) Console.WriteLine($"rows: {r.GetInt64(0):N0}  content: {Mb(r.IsDBNull(1) ? 0L : r.GetInt64(1))}  existed=true: {r.GetInt64(2):N0}");
    Console.WriteLine($"  avg content per row: {Mb(L("select coalesce(sum(length(\"Content\")),0) from snapshots") / Math.Max(1, L("select count(*) from snapshots")))}");
    Console.WriteLine("  top 10 snapshots by size:");
    cmd.CommandText = "select length(\"Content\"), \"Path\", \"SessionId\" from snapshots order by 1 desc limit 10";
    using var r2 = cmd.ExecuteReader();
    while (r2.Read()) Console.WriteLine($"    {Mb(r2.GetInt64(0)),10}  {r2.GetString(1)}");
    Console.WriteLine("  sessions holding snapshots:");
    cmd.CommandText = "select \"SessionId\", count(*), sum(length(\"Content\")) from snapshots group by 1 order by 3 desc limit 12";
    using var r3 = cmd.ExecuteReader();
    while (r3.Read()) Console.WriteLine($"    {Mb(r3.GetInt64(2)),10}  {r3.GetInt64(1),5:N0} rows  {r3.GetString(0)}");
});

Report("attachments", () =>
{
    cmd.CommandText = "select count(*), sum(length(coalesce(\"Url\",''))), sum(\"Bytes\"), sum(length(coalesce(\"Analysis\",''))) from attachments";
    using var r = cmd.ExecuteReader();
    if (r.Read()) Console.WriteLine($"rows: {r.GetInt64(0):N0}  url: {Mb(r.IsDBNull(1) ? 0L : r.GetInt64(1))}  file bytes on disk: {Mb(r.IsDBNull(2) ? 0L : r.GetInt64(2))}  analysis text: {Mb(r.IsDBNull(3) ? 0L : r.GetInt64(3))}");
    cmd.CommandText = "select \"Kind\", count(*), sum(\"Bytes\") from attachments group by 1 order by 3 desc";
    using var r2 = cmd.ExecuteReader();
    while (r2.Read()) Console.WriteLine($"  {r2.GetString(0),-8} {r2.GetInt64(1),6:N0} files  {Mb(r2.IsDBNull(2) ? 0L : r2.GetInt64(2)),12}");
});

Report("orphans (rows whose session was deleted)", () =>
{
    foreach (var t in new[] { "messages", "snapshots", "file_reads", "tasks", "knowledge" })
    {
        var n = L($"select count(*) from {t} where \"SessionId\" not in (select \"Id\" from sessions)");
        var b = t is "messages" or "snapshots" or "file_reads" or "tasks" or "knowledge"
            ? L($"select coalesce(sum(length(coalesce(\"Content\",'') || coalesce(\"Text\",''))),0) from {t} where \"SessionId\" not in (select \"Id\" from sessions)")
            : 0;
        Console.WriteLine($"  {t,-14} {n,7:N0} orphan rows  {Mb(b),10}");
    }
});

Report("top 15 sessions by message payload", () =>
{
    cmd.CommandText = """
    select s."Id", substr(coalesce(s."Title",''),1,40), s."UpdatedAt", count(m."Id"),
           sum(length(coalesce(m."Text",''))+length(coalesce(m."Reasoning",''))+length(coalesce(m."ToolCalls",''))+length(coalesce(m."Attachments",'')))
    from sessions s join messages m on m."SessionId" = s."Id"
    group by s."Id" order by 5 desc limit 15
    """;
    using var r = cmd.ExecuteReader();
    while (r.Read())
        Console.WriteLine($"  {Mb(r.GetInt64(4)),10}  {r.GetInt64(3),5:N0} msgs  {r.GetString(1),-42} {r.GetString(2)}");
});

Report("compacted / summary message volume", () =>
{
    var total = L("select count(*) from messages");
    var compacted = L("""select count(*) from messages where "Compacted" = 1""");
    var bytes = L("""
    select coalesce(sum(length(coalesce("Text",''))+length(coalesce("ToolCalls",''))),0) from messages where "Compacted" = 1
    """);
    Console.WriteLine($"  {compacted:N0} of {total:N0} messages are folded into a compaction summary, holding {Mb(bytes)}");
    var summaries = L("""select coalesce(sum(length(coalesce("Text",''))),0) from messages where "Summary" = 1""");
    Console.WriteLine($"  summary messages: {Mb(summaries)}");
});

Report("archived / idle sessions", () =>
{
    cmd.CommandText = """
    select (select count(*) from sessions where "Archived" = 1),
           (select count(*) from sessions where "Archived" = 0),
           (select count(*) from sessions where "ParentId" is not null),
           (select count(*) from sessions where "UpdatedAt" < '2026-09-01')
    """;
    using var r = cmd.ExecuteReader();
    if (r.Read()) Console.WriteLine($"  archived={r.GetInt64(0):N0} active={r.GetInt64(1):N0} subagent sessions={r.GetInt64(2):N0} older than 2026-09-01={r.GetInt64(3):N0}");
    Console.WriteLine("  sessions per workspace:");
    cmd.CommandText = """
    select w."Name", count(s."Id"), coalesce(sum((select sum(length(coalesce(m."Text",''))+length(coalesce(m."ToolCalls",''))) from messages m where m."SessionId"=s."Id")),0)
    from workspaces w left join sessions s on s."WorkspaceId" = w."Id"
    group by w."Id" order by 3 desc
    """;
    using var r2 = cmd.ExecuteReader();
    while (r2.Read()) Console.WriteLine($"    {r2.GetString(0),-30} {r2.GetInt64(1),5:N0} sessions  {Mb(r2.IsDBNull(2) ? 0L : r2.GetInt64(2)),12}");
});

Report("largest single message rows", () =>
{
    cmd.CommandText = """
    select "Role", "Seq", "SessionId",
      length(coalesce("Text",'')) + length(coalesce("Reasoning",'')) + length(coalesce("ToolCalls",'')) + length(coalesce("Attachments",'')) as bytes,
      substr(coalesce("Text",''),1,50)
    from messages order by bytes desc limit 15
    """;
    using var r = cmd.ExecuteReader();
    while (r.Read())
        Console.WriteLine($"  {Mb(r.GetInt64(3)),10}  {r.GetString(0),-9} seq={r.GetInt64(1),-5} {r.GetString(4).Replace('\n', ' ')}");
});
