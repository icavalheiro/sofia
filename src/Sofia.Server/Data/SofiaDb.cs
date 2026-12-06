using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Data;

/// <summary>
/// SQLite store (EF Core). One shared instance; every call takes a pooled <see cref="SofiaDbContext"/>, reads push
/// down to SQL and writes are serialized behind a single gate (SQLite has one writer).
/// </summary>
public sealed class SofiaDb : IDisposable
{
    private const string TemporaryPath = ":memory:";

    private readonly DbContextOptions<SofiaDbContext> _options;
    private readonly PooledDbContextFactory<SofiaDbContext> _contexts;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ILogger<SofiaDb>? _log;
    private readonly SqliteConnection? _keeper;
    private readonly bool _pooling;
    private readonly object _seqGate = new();
    private readonly object _compactGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private long _seq;
    private DateTime _lastCompactUtc = DateTime.MinValue;
    private Task _vacuum = Task.CompletedTask;

    /// <summary>Deletes arrive in bursts; one VACUUM per window is enough.</summary>
    private static readonly TimeSpan CompactDebounce = TimeSpan.FromSeconds(10);

    /// <summary>A VACUUM rewrites the whole file, so it only pays off once enough pages are free.</summary>
    private const long MinFreePages = 100;

    private const long MinFreePercent = 5;

    /// <summary>How long <see cref="Dispose"/> waits for a running VACUUM to abandon its work.</summary>
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(10);

    public SofiaDb(SofiaOptions options, ILogger<SofiaDb>? log = null) : this(options.DbPath, log) { }

    /// <param name="path">SQLite file path; <c>:memory:</c> gives a private in-memory database (tests).</param>
    public SofiaDb(string path, ILogger<SofiaDb>? log = null)
    {
        _log = log;
        string connectionString;
        if (string.IsNullOrWhiteSpace(path) || path == TemporaryPath || path == ":temp:")
        {
            // A shared-cache memory database: the keeper connection owns it, every pooled context sees the same
            // schema and rows, and disposing the keeper erases it (no files in %TEMP%).
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = $"file:sofia-{Guid.NewGuid():N}?mode=memory&cache=shared",
                Pooling = false,
            }.ToString();
            _keeper = new SqliteConnection(connectionString);
            _keeper.Open();
        }
        else
        {
            _pooling = true;
            // First start after the LiteDB era: convert the old store before anything opens the new one.
            LiteDbMigration.RunIfNeeded(path, log);
            connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        }

        _options = new DbContextOptionsBuilder<SofiaDbContext>().UseSqlite(connectionString).Options;
        _contexts = new PooledDbContextFactory<SofiaDbContext>(_options);

        using (var ctx = _contexts.CreateDbContext())
        {
            ctx.Database.EnsureCreated();
            // WAL lets readers run while a turn is writing; it is a property of the file, so once is enough.
            if (_pooling) ctx.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
            EnsureColumns(ctx);
        }

        Workspaces = Set(ctx => ctx.Workspaces, w => w.Id);
        Sessions = Set(ctx => ctx.Sessions, s => s.Id);
        Messages = Set(ctx => ctx.Messages, m => m.Id);
        Providers = Set(ctx => ctx.Providers, p => p.Id);
        McpServers = Set(ctx => ctx.McpServers, m => m.Id);
        Snapshots = Set(ctx => ctx.Snapshots, s => s.Id);
        FileReads = Set(ctx => ctx.FileReads, r => r.Id);
        Attachments = Set(ctx => ctx.Attachments, a => a.Id);
        Tokens = Set(ctx => ctx.Tokens, t => t.Id);
        Config = Set(ctx => ctx.Config, c => c.Id);
        Knowledge = Set(ctx => ctx.Knowledge, k => k.Id);
        Catalog = Set(ctx => ctx.Catalog, c => c.Id);
        Memory = Set(ctx => ctx.Memory, m => m.Id);
        Tasks = Set(ctx => ctx.Tasks, t => t.Id);

        _seq = Messages.Count() == 0 ? 0 : Messages.Max(x => x.Seq);
    }

    private EntitySet<T> Set<T>(Func<SofiaDbContext, DbSet<T>> set, Func<T, string> id) where T : class =>
        new(_contexts, _writeGate, set, id, _log);

    public EntitySet<Workspace> Workspaces { get; }
    public EntitySet<Session> Sessions { get; }
    public EntitySet<Message> Messages { get; }
    public EntitySet<ProviderConfig> Providers { get; }
    public EntitySet<McpServerConfig> McpServers { get; }
    public EntitySet<FileSnapshot> Snapshots { get; }
    public EntitySet<FileReadRecord> FileReads { get; }
    public EntitySet<Attachment> Attachments { get; }
    public EntitySet<AccessToken> Tokens { get; }
    public EntitySet<ServerConfig> Config { get; }
    public EntitySet<KnowledgeNote> Knowledge { get; }
    public EntitySet<CatalogCache> Catalog { get; }
    public EntitySet<MemoryEntry> Memory { get; }
    public EntitySet<TaskItem> Tasks { get; }

    /// <summary>Global monotonic message sequence (order inside a session follows it).</summary>
    public long NextSeq()
    {
        lock (_seqGate) return ++_seq;
    }

    public ServerConfig GetConfig()
    {
        var config = Config.FindById("config") ?? new ServerConfig();
        // JSON columns that did not exist when the row was written come back as null, not as their initializer.
        config.Lsp ??= new LspConfig();
        config.Ide ??= new Ide.IdeConfig();
        return config;
    }

    /// <summary>
    /// Adds the columns the current model has but an existing store does not. <c>EnsureCreated</c> only builds a
    /// schema from scratch, so a release that introduces a property would otherwise break every query that selects it
    /// ("no such column"). A required column gets a <c>NOT NULL DEFAULT</c> taken from the property initializer of a
    /// fresh entity, so rows written before the property existed read back the same value a new row would get; when
    /// no such value can be produced the column is logged and left alone. Never throws: a store that cannot be
    /// altered still works for everything else.
    /// </summary>
    private void EnsureColumns(SofiaDbContext ctx)
    {
        try
        {
            var connection = ctx.Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open) connection.Open();
            foreach (var entity in ctx.Model.GetEntityTypes())
            {
                var table = entity.GetTableName();
                if (string.IsNullOrEmpty(table)) continue;
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}')";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) existing.Add(reader.GetString(0));
                }
                // An absent table means a brand-new store: EnsureCreated has just built it correctly.
                if (existing.Count == 0) continue;
                // Created at most once per table: only a required column needs the initializer values.
                object? defaults = null;
                foreach (var property in entity.GetProperties())
                {
                    if (property.IsShadowProperty()) continue;
                    var column = property.GetColumnName();
                    if (column is null || existing.Contains(column)) continue;
                    var type = property.GetColumnType();
                    if (string.IsNullOrEmpty(type)) type = property.ClrType == typeof(bool) || property.ClrType == typeof(int) || property.ClrType == typeof(long) ? "INTEGER"
                        : property.ClrType == typeof(double) || property.ClrType == typeof(float) ? "REAL" : "TEXT";
                    // Table and column names come from the EF model, never from a request; the quotes are stripped anyway.
                    var sql = "ALTER TABLE \"" + table.Replace("\"", "") + "\" ADD COLUMN \"" + column.Replace("\"", "") + "\" " + type;
                    if (!property.IsNullable)
                    {
                        defaults ??= NewEntity(entity.ClrType);
                        if (DefaultLiteral(property, defaults) is not { } literal)
                        {
                            _log?.LogWarning("Column {Table}.{Column} is missing and required; it cannot be added automatically", table, column);
                            continue;
                        }
                        sql += " NOT NULL DEFAULT " + literal;
                    }
                    ctx.Database.ExecuteSqlRaw(sql);
                    _log?.LogInformation("Added missing column {Table}.{Column}", table, column);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not add missing columns to the store; the app continues with the existing schema");
        }
    }

    /// <summary>A fresh entity, the source of the initializers a required column is backfilled with.</summary>
    private static object? NewEntity(Type entityType)
    {
        try { return Activator.CreateInstance(entityType); }
        catch (Exception) { return null; }
    }

    /// <summary>The property's value on <paramref name="instance"/> as a SQL literal, or null when it is unknown.</summary>
    private static string? DefaultLiteral(IProperty property, object? instance)
    {
        if (instance is null || property.PropertyInfo is not { } info) return null;
        var value = info.GetValue(instance);
        if (property.GetValueConverter() is { } converter) value = converter.ConvertToProvider(value);
        return SqlLiteral(value);
    }

    /// <summary>SQLite literal for the value types the model stores; null when the value cannot be expressed.</summary>
    private static string? SqlLiteral(object? value) => value switch
    {
        null => null,
        bool flag => flag ? "1" : "0",
        string text => "'" + text.Replace("'", "''") + "'",
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        DateTime time => "'" + time.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "'",
        DateTimeOffset time => "'" + time.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture) + "'",
        Guid id => "'" + id.ToString() + "'",
        Enum number => Convert.ToInt64(number, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };

    public void SaveConfig(ServerConfig config) => Config.Upsert(config);

    public List<Message> SessionMessages(string sessionId) =>
        Messages.Find(m => m.SessionId == sessionId).OrderBy(m => m.Seq).ToList();

    /// <summary>Removes every `memory` entry of a workspace; call it when the workspace is deleted.</summary>
    public int DeleteWorkspaceMemory(string workspaceId) => Memory.DeleteMany(m => m.WorkspaceId == workspaceId);

    /// <summary>Removes every `task` entry of a workspace; call it when the workspace is deleted.</summary>
    public int DeleteWorkspaceTasks(string workspaceId) => Tasks.DeleteMany(t => t.WorkspaceId == workspaceId);

    public void DeleteSession(string sessionId)
    {
        foreach (var child in Sessions.Find(s => s.ParentId == sessionId).ToList())
            DeleteSession(child.Id);
        var attachmentIds = Messages.Find(m => m.SessionId == sessionId)
            .SelectMany(m => m.Attachments ?? [])
            .Select(a => a.Id)
            .Distinct()
            .ToList();
        Messages.DeleteMany(m => m.SessionId == sessionId);
        foreach (var id in attachmentIds)
        {
            try
            {
                // Keep the attachment if another session's message still references it. The reference lives inside a
                // JSON column, so find candidates with a substring match and confirm them by deserializing only those.
                if (MessagesReferenced(id)) continue;
                var attachment = Attachments.FindById(id);
                if (attachment is null) continue;
                try { if (File.Exists(attachment.StoragePath)) File.Delete(attachment.StoragePath); } catch (IOException) { }
                Attachments.Delete(id);
            }
            catch (Exception ex)
            {
                // A leaked attachment file is harmless; a session left behind with its messages already gone is not.
                _log?.LogWarning(ex, "Could not clean up attachment {AttachmentId}", id);
            }
        }
        Snapshots.DeleteMany(s => s.SessionId == sessionId);
        FileReads.DeleteMany(r => r.SessionId == sessionId);
        Knowledge.DeleteMany(k => k.Scope == KnowledgeScope.Chat && k.SessionId == sessionId);
        Tasks.DeleteMany(t => t.SessionId == sessionId);
        Sessions.Delete(sessionId);
    }

    /// <summary>True when any message still embeds the attachment (the id only appears in the JSON column of a reference).</summary>
    private bool MessagesReferenced(string attachmentId)
    {
        using var ctx = _contexts.CreateDbContext();
        var connection = ctx.Database.GetDbConnection();
        ctx.Database.OpenConnection();
        try
        {
            var candidateIds = new List<string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT Id FROM messages WHERE instr(Attachments, @id) > 0";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = attachmentId;
                command.Parameters.Add(parameter);
                using var reader = command.ExecuteReader();
                while (reader.Read()) candidateIds.Add(reader.GetString(0));
            }
            if (candidateIds.Count == 0) return false;
            return Messages.Find(m => candidateIds.Contains(m.Id))
                .Any(m => m.Attachments?.Any(a => a.Id == attachmentId) == true);
        }
        finally
        {
            ctx.Database.CloseConnection();
        }
    }

    /// <summary>
    /// Reclaims free pages. Unlike LiteDB, SQLite only needs <c>VACUUM</c>: there is no rebuild, no marker file and no
    /// `-temp`/`-backup` copies to clean up.
    /// <para>
    /// This only <em>requests</em> the shrink: a VACUUM rewrites the whole file (seconds on a gigabyte database), so it
    /// never runs inside the request that deleted the rows — that used to stall the caller and every other writer.
    /// </para>
    /// </summary>
    public void Compact()
    {
        // An in-memory database has no file to shrink.
        if (!_pooling) return;
        lock (_compactGate)
        {
            if (DateTime.UtcNow - _lastCompactUtc < CompactDebounce) return;
            _lastCompactUtc = DateTime.UtcNow;
            if (!_vacuum.IsCompleted) return;
            if (!WorthVacuuming()) return;
            _vacuum = Task.Run(VacuumAsync);
        }
    }

    /// <summary>True when the file holds enough free pages to pay for a rewrite (see the <c>MinFree*</c> constants).</summary>
    internal static bool NeedsVacuum(long freePages, long pageCount) =>
        freePages >= MinFreePages && freePages * 100 >= pageCount * MinFreePercent;

    /// <summary>The requested (or finished) background shrink; tests await it instead of sleeping.</summary>
    internal Task PendingShrink()
    {
        lock (_compactGate) return _vacuum;
    }

    /// <summary>Free and total page counts, read without the write gate (both pragmas are metadata only).</summary>
    private (long Free, long Total)? PageCounts()
    {
        try
        {
            using var ctx = _contexts.CreateDbContext();
            var connection = ctx.Database.GetDbConnection();
            ctx.Database.OpenConnection();
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT (SELECT freelist_count FROM pragma_freelist_count), (SELECT page_count FROM pragma_page_count)";
                using var reader = command.ExecuteReader();
                return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
            }
            finally
            {
                ctx.Database.CloseConnection();
            }
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Could not read the page counts; skipping the database shrink");
            return null;
        }
    }

    private bool WorthVacuuming()
    {
        if (PageCounts() is not { } counts) return false;
        if (NeedsVacuum(counts.Free, counts.Total)) return true;
        _log?.LogDebug("Database shrink skipped: {Free} of {Total} pages are free", counts.Free, counts.Total);
        return false;
    }

    /// <summary>The shrink itself: background, best effort, cancelled on shutdown.</summary>
    private async Task VacuumAsync()
    {
        var token = _shutdown.Token;
        try
        {
            await _writeGate.WaitAsync(token);
            try
            {
                await using var ctx = await _contexts.CreateDbContextAsync(token);
                await ctx.Database.ExecuteSqlRawAsync("VACUUM;", token);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            /* shutting down */
        }
        catch (Exception ex)
        {
            // A failed shrink must never fail the delete that requested it.
            _log?.LogDebug(ex, "VACUUM failed; the database keeps its size");
        }
    }

    public void Dispose()
    {
        // Stop a pending VACUUM before the gate and the context factory go away.
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        try { _vacuum.Wait(DisposeWait); } catch { /* best effort on shutdown */ }
        _shutdown.Dispose();
        _writeGate.Dispose();
        // Dropping the keeper closes the last connection of an in-memory database, which erases it.
        _keeper?.Dispose();
    }
}
