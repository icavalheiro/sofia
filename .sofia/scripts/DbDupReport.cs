// Second pass: measures redundancy inside the Sofia store (duplicated tool-call fields, snapshot compression
// headroom, frozen-prompt duplication, orphaned attachment files) to size up what an optimisation would save.
// Run with: dotnet run .sofia/scripts/DbDupReport.cs
#:package Microsoft.Data.Sqlite@10.0.11

using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sofia");
var dbPath = Path.Combine(home, "sofia.sqlite");

static string Mb(long b) => (b / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB";
static string Pct(long part, long whole) => whole == 0 ? "-" : (part * 100d / whole).ToString("N0", CultureInfo.InvariantCulture) + "%";

var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
using var conn = new SqliteConnection(cs);
conn.Open();

long Q(SqliteConnection c, string sql, Func<SqliteDataReader, long>? pick = null)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    using var r = cmd.ExecuteReader();
    return r.Read() ? (pick?.Invoke(r) ?? r.GetInt64(0)) : 0L;
}

Console.WriteLine("=== tool call redundancy (Output vs Result, Arguments vs Input) ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select count(*) as calls,
      coalesce(sum(length(coalesce(json_extract(value,'$.output'),''))),0) as output,
      coalesce(sum(length(coalesce(json_extract(value,'$.result'),''))),0) as result,
      coalesce(sum(case when json_extract(value,'$.output') is not null
                        and json_extract(value,'$.result') = json_extract(value,'$.output')
                   then length(json_extract(value,'$.output')) else 0 end),0) as exact_dupes,
      coalesce(sum(length(coalesce(json_extract(value,'$.arguments'),''))),0) as arguments,
      coalesce(sum(length(coalesce(json_extract(value,'$.input'),''))),0) as input
    from messages, json_each(messages."ToolCalls")
    where messages."ToolCalls" is not null and json_valid(messages."ToolCalls")
    """;
    using var r = cmd.ExecuteReader();
    if (r.Read())
    {
        var calls = r.GetInt64(0);
        var output = r.GetInt64(1);
        var result = r.GetInt64(2);
        var exact = r.GetInt64(3);
        var arguments = r.GetInt64(4);
        var input = r.GetInt64(5);
        Console.WriteLine($"  calls: {calls:N0}");
        Console.WriteLine($"  Output (UI, truncated to 20k):  {Mb(output),10}  fully identical to Result in {Mb(exact),9} ({Pct(exact, output)} of it)");
        Console.WriteLine($"  Result (model, truncated to MaxToolOutput): {Mb(result),10}");
        Console.WriteLine($"  Arguments (compact JSON):       {Mb(arguments),10}");
        Console.WriteLine($"  Input (pretty-printed copy):    {Mb(input),10}  -> derivable, {Pct(input, arguments + input)} of both fields");
    }
}

Console.WriteLine("\n=== reasoning volume ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select count(*), coalesce(sum(length(coalesce("Reasoning",''))),0),
      coalesce(sum(case when "Compacted" = 1 then length(coalesce("Reasoning",'')) else 0 end),0),
      coalesce(sum(case when "CreatedAt" < '2026-10-01' then length(coalesce("Reasoning",'')) else 0 end),0)
    from messages where "Reasoning" is not null
    """;
    using var r = cmd.ExecuteReader();
    if (r.Read())
        Console.WriteLine($"  {r.GetInt64(0):N0} messages carry reasoning, {Mb(r.GetInt64(1))} total; " +
                          $"{Mb(r.GetInt64(2))} in compacted messages, {Mb(r.GetInt64(3))} older than 2026-10-01");
}

Console.WriteLine("\n=== frozen system prompt duplication ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select count(*), count(distinct "FrozenPrompt"), coalesce(sum(length(coalesce("FrozenPrompt",''))),0),
      (select count(distinct "FrozenTools") from sessions)
    from sessions where "FrozenPrompt" is not null
    """;
    using var r = cmd.ExecuteReader();
    if (r.Read())
        Console.WriteLine($"  {r.GetInt64(0):N0} sessions hold a frozen prompt, only {r.GetInt64(1):N0} distinct -> " +
                          $"{Mb(r.GetInt64(2))} stored, {Mb(r.GetInt64(2) / Math.Max(1, r.GetInt64(0)))} per session, ~{Mb(r.GetInt64(2) - r.GetInt64(2) / Math.Max(1, r.GetInt64(0)) * r.GetInt64(1))} dedupeable");
}

Console.WriteLine("\n=== snapshot content compression headroom ===");
{
    long raw = 0, gz = 0, br = 0, rows = 0;
    var gzipBuffer = new MemoryStream();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = """select "Content" from snapshots where length("Content") > 0""";
        using var r = cmd.ExecuteReader();
        using var gzStream = new MemoryStream();
        var gzOuter = new MemoryStream();
        while (r.Read())
        {
            var bytes = Encoding.UTF8.GetBytes(r.GetString(0));
            raw += bytes.Length;
            rows++;
            gzStream.SetLength(0);
            using (var w = new GZipStream(gzStream, CompressionLevel.Fastest, leaveOpen: true)) w.Write(bytes);
            gz += gzStream.Length;
            gzOuter.SetLength(0);
            using (var w = new BrotliStream(gzOuter, CompressionLevel.Fastest, leaveOpen: true)) w.Write(bytes);
            br += gzOuter.Length;
        }
    }
    Console.WriteLine($"  {rows:N0} snapshots, {Mb(raw)} of UTF-8 text");
    Console.WriteLine($"  gzip (fastest):   {Mb(gz),10}  ({Pct(gz, raw)}, saves {Mb(raw - gz)})");
    Console.WriteLine($"  brotli (fastest): {Mb(br),10}  ({Pct(br, raw)}, saves {Mb(raw - br)})");
}

Console.WriteLine("\n=== snapshot content dedupe (identical file content stored twice) ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    with bylen as (select length("Content") as len, count(*) as n from snapshots where length("Content") > 0 group by 1)
    select (select count(*) from snapshots where length("Content") > 0),
           (select coalesce(sum(len),0) from bylen),
           (select count(*) from (select distinct "Content" from snapshots where length("Content") > 0)),
           (select coalesce(sum(len),0) from (select distinct "Content" as c, length("Content") as len from snapshots where length("Content") > 0))
    """;
    using var r = cmd.ExecuteReader();
    if (r.Read())
        Console.WriteLine($"  {r.GetInt64(0):N0} rows ({Mb(r.GetInt64(1))}) -> {r.GetInt64(2):N0} distinct contents ({Mb(r.GetInt64(3))}), dedupe saves {Mb(r.GetInt64(1) - r.GetInt64(3))}");
}

Console.WriteLine("\n=== snapshots by age ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select substr("CreatedAt",1,7) as month, count(*), coalesce(sum(length(coalesce("Content",''))),0)
    from snapshots group by month order by month
    """;
    using var r = cmd.ExecuteReader();
    while (r.Read()) Console.WriteLine($"  {r.GetString(0)}  {r.GetInt64(1),6:N0} rows  {Mb(r.GetInt64(2)),10}");
}

Console.WriteLine("\n=== snapshots belong to which sessions (archived?) ===");
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
    select case when s."Archived" = 1 then 'archived' else 'active' end, count(*), coalesce(sum(length(coalesce(sn."Content",''))),0)
    from snapshots sn left join sessions s on s."Id" = sn."SessionId"
    group by 1
    """;
    using var r = cmd.ExecuteReader();
    while (r.Read()) Console.WriteLine($"  {r.GetString(0),-10} {r.GetInt64(1),6:N0} rows  {Mb(r.GetInt64(2)),10}");
}

Console.WriteLine("\n=== attachment files on disk vs rows ===");
{
    var dir = Path.Combine(home, "attachments");
    var onDisk = Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    var diskBytes = onDisk.Sum(f => new FileInfo(f).Length);
    var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var paths = new List<string>();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = """select "StoragePath" from attachments""";
        using var r = cmd.ExecuteReader();
        while (r.Read()) { paths.Add(r.GetString(0)); known.Add(Path.GetFileName(r.GetString(0))); }
    }
    var orphans = onDisk.Where(f => !known.Contains(Path.GetFileName(f))).ToArray();
    Console.WriteLine($"  rows: {paths.Count:N0}   files: {onDisk.Length:N0} ({Mb(diskBytes)})");
    Console.WriteLine($"  unreferenced files: {orphans.Length:N0} ({Mb(orphans.Sum(f => new FileInfo(f).Length))})");
    Console.WriteLine($"  rows whose file is missing: {paths.Count(p => !File.Exists(p)):N0}");
    Console.WriteLine("  biggest attachment kinds:");
    using var cmd2 = conn.CreateCommand();
    cmd2.CommandText = """select "Kind", count(*), coalesce(sum("Bytes"),0) from attachments group by 1 order by 3 desc""";
    using var r2 = cmd2.ExecuteReader();
    while (r2.Read()) Console.WriteLine($"    {r2.GetString(0),-8} {r2.GetInt64(1),6:N0}  {Mb(r2.GetInt64(2)),10}");
}

Console.WriteLine("\n=== browser profiles (outside the DB, same data dir) ===");
{
    var dir = Path.Combine(home, "browsers");
    if (Directory.Exists(dir))
    {
        var dirs = Directory.GetDirectories(dir);
        var total = 0L;
        var count = 0;
        foreach (var d in dirs)
            foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            {
                total += new FileInfo(f).Length;
                count++;
            }
        Console.WriteLine($"  {dirs.Length:N0} profile dirs, {count:N0} files, {Mb(total)}");
        var top = dirs.Select(d => (Dir: d, Bytes: Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)))
            .OrderByDescending(x => x.Bytes).Take(8);
        foreach (var x in top) Console.WriteLine($"    {Mb(x.Bytes),10}  {Path.GetFileName(x.Dir)}");
    }
}

Console.WriteLine("\n=== biggest files in the data dir ===");
{
    foreach (var f in Directory.EnumerateFiles(home, "*", SearchOption.TopDirectoryOnly)
                 .Select(f => new FileInfo(f)).OrderByDescending(f => f.Length).Take(8))
        Console.WriteLine($"  {Mb(f.Length),12}  {f.Name}  (modified {f.LastWriteTime:yyyy-MM-dd})");
}
