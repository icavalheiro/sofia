using Microsoft.Data.Sqlite;
using Sofia.Server.Data;
using Sofia.Server.Domain;

namespace Sofia.Server.Tests;

/// <summary>
/// <c>EnsureCreated</c> never touches an existing store, so a release that adds a property has to patch the schema
/// itself. These are the cases that broke a field upgrade: a required scalar and a required JSON column added after
/// the row was written.
/// </summary>
public class SchemaUpgradeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sofia-schema-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "sofia.sqlite");

    public SchemaUpgradeTests() => Directory.CreateDirectory(_dir);

    private void WriteStoreOfAnOlderRelease()
    {
        using var db = new SofiaDb(DbPath);
        db.SaveConfig(new ServerConfig { DefaultModel = "keep/me", MaxToolOutput = 12_345 });
    }

    private static void DropColumn(string path, string column, string table = "server_config")
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"ALTER TABLE {table} DROP COLUMN \"{column}\"";
        command.ExecuteNonQuery();
    }

    private static (bool NotNull, string? Default) ColumnInfo(string path, string column, string table = "server_config")
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT \"notnull\", dflt_value FROM pragma_table_info('{table}') WHERE name = @name";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = column;
        command.Parameters.Add(parameter);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read(), $"{column} must exist");
        return (reader.GetInt64(0) == 1, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    [Fact]
    public void AddsRequiredColumnsWithTheInitializerDefaults()
    {
        WriteStoreOfAnOlderRelease();
        DropColumn(DbPath, "LoopGuard");
        DropColumn(DbPath, "LoopToolRepeats");
        DropColumn(DbPath, "LoopReasoningRepeats");
        DropColumn(DbPath, "DisabledModels");

        using (var db = new SofiaDb(DbPath))
        {
            var config = db.GetConfig();
            Assert.True(config.LoopGuard);
            Assert.Equal(3, config.LoopToolRepeats);
            Assert.Equal(8, config.LoopReasoningRepeats);
            Assert.Empty(config.DisabledModels);
            // The upgrade must not reset what the user had already configured.
            Assert.Equal("keep/me", config.DefaultModel);
            Assert.Equal(12_345, config.MaxToolOutput);
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM server_config";
        Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));

        var (notNull, defaultValue) = ColumnInfo(DbPath, "LoopGuard");
        Assert.True(notNull);
        Assert.Equal("1", defaultValue);
        Assert.Equal("'[]'", ColumnInfo(DbPath, "DisabledModels").Default);
    }

    [Fact]
    public void AddsAllowedWindowsToSessionsWrittenByAnOlderRelease()
    {
        using (var db = new SofiaDb(DbPath))
            db.Sessions.Insert(new Session { Id = "s1", WorkspaceId = "ws1" });
        DropColumn(DbPath, "AllowedWindows", "sessions");

        using (var db = new SofiaDb(DbPath))
        {
            var session = db.Sessions.FindById("s1");
            Assert.NotNull(session);
            Assert.Empty(session.AllowedWindows);
        }
        Assert.Equal("'[]'", ColumnInfo(DbPath, "AllowedWindows", "sessions").Default);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
