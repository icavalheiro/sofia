// Which attachment rows are reachable only through a tool call (browser screenshots, generated media) instead of a
// message's own Attachments list? Those are the ones `SofiaDb.DeleteSession` does not clean up today.
// Single pass over the message payloads + id extraction, because a correlated instr() subquery over 60k messages is
// minutes of scanning.
// Run with: dotnet run .sofia/scripts/ToolImageLeak.cs
#:package Microsoft.Data.Sqlite@10.0.11

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sofia");
var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(home, "sofia.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
using var conn = new SqliteConnection(cs);
conn.Open();

static string Mb(long b) => (b / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB";
var idPattern = new Regex(@"att_[A-Za-z0-9]+", RegexOptions.Compiled);

var viaMessage = new HashSet<string>(StringComparer.Ordinal);
var anywhere = new HashSet<string>(StringComparer.Ordinal);
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """select "Attachments", "ToolCalls", "Text" from messages""";
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        for (var i = 0; i < 3; i++)
        {
            if (r.IsDBNull(i)) continue;
            foreach (Match m in idPattern.Matches(r.GetString(i)))
            {
                anywhere.Add(m.Value);
                if (i == 0) viaMessage.Add(m.Value);
            }
        }
    }
}

long total = 0, viaMessageRows = 0, toolOnlyRows = 0, unreferencedRows = 0;
long viaMessageBytes = 0, toolOnlyBytes = 0, unreferencedBytes = 0;
var missing = new List<string>();
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """select "Id", "Bytes", "StoragePath" from attachments""";
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var id = r.GetString(0);
        var bytes = r.IsDBNull(1) ? 0L : r.GetInt64(1);
        total++;
        if (viaMessage.Contains(id)) { viaMessageRows++; viaMessageBytes += bytes; }
        else if (anywhere.Contains(id)) { toolOnlyRows++; toolOnlyBytes += bytes; }
        else { unreferencedRows++; unreferencedBytes += bytes; if (!File.Exists(r.GetString(2))) missing.Add(id); }
    }
}

Console.WriteLine($"attachments: {total:N0} rows");
Console.WriteLine($"  referenced by a message Attachments list: {viaMessageRows:N0} ({Mb(viaMessageBytes)})");
Console.WriteLine($"  referenced only from a tool call  -> leaks on session delete: {toolOnlyRows:N0} ({Mb(toolOnlyBytes)})");
Console.WriteLine($"  referenced nowhere at all         -> already garbage: {unreferencedRows:N0} ({Mb(unreferencedBytes)}), {missing.Count} with no file left");
