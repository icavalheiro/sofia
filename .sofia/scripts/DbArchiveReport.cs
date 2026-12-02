// Final pass: how much of the store belongs to archived sessions (i.e. history that is not part of day-to-day
// context), plus the total footprint of the data dir.
// Run with: dotnet run .sofia/scripts/DbArchiveReport.cs
#:package Microsoft.Data.Sqlite@10.0.11

using System.Globalization;
using Microsoft.Data.Sqlite;

var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sofia");
var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(home, "sofia.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
using var conn = new SqliteConnection(cs);
conn.Open();

static string Mb(long b) => (b / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB";

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select case when s."Archived" = 1 then 'archived' else 'active' end as state,
           count(distinct s."Id") as sessions,
           coalesce(sum(length(coalesce(m."Text",'')) + length(coalesce(m."Reasoning",'')) + length(coalesce(m."ToolCalls",''))),0) as message_bytes
    from sessions s left join messages m on m."SessionId" = s."Id"
    group by 1
    """;
    using var r = cmd.ExecuteReader();
    Console.WriteLine("message payload by session state:");
    while (r.Read()) Console.WriteLine($"  {r.GetString(0),-10} {r.GetInt64(1),5:N0} sessions  {Mb(r.GetInt64(2)),10}");
}

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select coalesce(sum(length(coalesce(m."Text",'')) + length(coalesce(m."Reasoning",'')) + length(coalesce(m."ToolCalls",''))),0)
    from messages m join sessions s on s."Id" = m."SessionId" where s."ParentId" is not null
    """;
    Console.WriteLine($"payload in subagent sessions: {Mb(Convert.ToInt64(cmd.ExecuteScalar() ?? 0L))}");
}

long Total(string dir)
{
    if (!Directory.Exists(dir)) return 0;
    long sum = 0;
    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
    {
        try { sum += new FileInfo(f).Length; } catch (IOException) { }
    }
    return sum;
}

Console.WriteLine("\ndata dir breakdown:");
var homeBytes = Directory.EnumerateFiles(home).Sum(f => new FileInfo(f).Length);
Console.WriteLine($"  {Mb(homeBytes),10}  files in ~/.sofia");
Console.WriteLine($"  {Mb(Total(Path.Combine(home, "browsers"))),10}  browsers/");
Console.WriteLine($"  {Mb(Total(Path.Combine(home, "attachments"))),10}  attachments/");
