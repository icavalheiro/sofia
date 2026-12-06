using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Sofia.Server.Data;
using Sofia.Server.Domain;

namespace Sofia.Server.Tests;

/// <summary>
/// The database shrink requested after deletes: it must never run inside the request (a VACUUM rewrites the whole
/// file) and only once enough pages are free to be worth the rewrite.
/// </summary>
public class CompactTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sofia-compact-{Guid.NewGuid():N}.db");

    [Theory]
    // Nothing deleted, so there is nothing to reclaim.
    [InlineData(0, 1000, false)]
    // A few pages: a full rewrite would cost more than the space it returns.
    [InlineData(99, 1000, false)]
    // Enough pages, but under 5% of the file.
    [InlineData(100, 3000, false)]
    // Exactly at both limits.
    [InlineData(100, 2000, true)]
    [InlineData(400, 1000, true)]
    public void ShrinkingOnlyPaysOffAboveTheFreePageThreshold(long free, long total, bool expected) =>
        Assert.Equal(expected, SofiaDb.NeedsVacuum(free, total));

    [Fact]
    public async Task ARequestedShrinkRunsInTheBackgroundAndReclaimsTheSpace()
    {
        long freeBefore, totalBefore;
        using (var db = new SofiaDb(_path))
        {
            FreePages(db);
            (freeBefore, totalBefore) = Counts();
            Assert.True(SofiaDb.NeedsVacuum(freeBefore, totalBefore), $"the fixture must leave enough free pages ({freeBefore}/{totalBefore})");

            // The caller must not wait for the rewrite: the delete request used to pay for it.
            var watch = Stopwatch.StartNew();
            db.Compact();
            watch.Stop();
            Assert.True(watch.ElapsedMilliseconds < 1000, $"Compact blocked for {watch.ElapsedMilliseconds} ms");

            // Awaiting the background task surfaces a failed shrink and a clear timeout instead of blocking the thread.
            await db.PendingShrink().WaitAsync(TimeSpan.FromSeconds(30));
        }

        var (free, total) = Counts();
        Assert.True(free < freeBefore, $"the shrink left {free} free pages, was {freeBefore}");
        Assert.True(total < totalBefore, $"the file did not shrink: {total} pages, was {totalBefore}");
    }

    [Fact]
    public void AnInMemoryDatabaseHasNothingToShrink()
    {
        using var db = new SofiaDb(":memory:");
        db.Sessions.Insert(new Session { Id = "s", WorkspaceId = "ws" });
        db.Compact();
        Assert.True(db.PendingShrink().IsCompleted);
    }

    [Fact]
    public void DisposingRightAfterARequestedShrinkIsClean()
    {
        var db = new SofiaDb(_path);
        FreePages(db);
        db.Compact();
        db.Dispose();
    }

    /// <summary>Fills the file and empties it again, which is what leaves reclaimable pages behind.</summary>
    private static void FreePages(SofiaDb db)
    {
        db.Sessions.Insert(new Session { Id = "s", WorkspaceId = "ws" });
        var text = new string('x', 8 * 1024);
        db.Messages.InsertBulk(Enumerable.Range(0, 500)
            .Select(i => new Message { Id = "m" + i, SessionId = "s", Role = "user", Text = text }));
        db.Messages.DeleteMany(m => m.SessionId == "s");
    }

    private (long Free, long Total) Counts()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT freelist_count FROM pragma_freelist_count), (SELECT page_count FROM pragma_page_count)";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(file); } catch (IOException) { }
    }
}
