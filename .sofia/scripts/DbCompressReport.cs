// Third pass: how well do the heavy columns compress? Drives whether storing them Brotli-compressed (or on disk)
// is worth the format change.
// Run with: dotnet run .sofia/scripts/DbCompressReport.cs
#:package Microsoft.Data.Sqlite@10.0.11

using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sofia");
var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(home, "sofia.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
using var conn = new SqliteConnection(cs);
conn.Open();

static string Mb(long b) => (b / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB";
static string Pct(long part, long whole) => whole == 0 ? "-" : (part * 100d / whole).ToString("N0", CultureInfo.InvariantCulture) + "%";

void Measure(string label, string sql)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    using var r = cmd.ExecuteReader();
    if (!r.Read()) return;
    long chars = 0, bytes = 0, gz = 0, br = 0;
    using var gzStream = new MemoryStream();
    using var brStream = new MemoryStream();
    while (!r.IsDBNull(0))
    {
        var text = r.GetString(0);
        var raw = Encoding.UTF8.GetBytes(text);
        chars += text.Length;
        bytes += raw.Length;
        gzStream.SetLength(0);
        using (var w = new GZipStream(gzStream, CompressionLevel.Fastest, leaveOpen: true)) w.Write(raw);
        gz += gzStream.Length;
        brStream.SetLength(0);
        using (var w = new BrotliStream(brStream, CompressionLevel.Fastest, leaveOpen: true)) w.Write(raw);
        br += brStream.Length;
        if (!r.Read()) break;
    }
    Console.WriteLine($"{label,-24} utf8={Mb(bytes),9}  gzip={Mb(gz),9} ({Pct(gz, bytes)})  brotli={Mb(br),9} ({Pct(br, bytes)})  saves {Mb(bytes - br)}");
}

Console.WriteLine("Compression of the heavy columns (fastest level):");
Measure("messages.ToolCalls", """select "ToolCalls" from messages where "ToolCalls" is not null""");
Measure("messages.Reasoning", """select "Reasoning" from messages where "Reasoning" is not null""");
Measure("messages.Text", """select "Text" from messages where "Text" is not null""");