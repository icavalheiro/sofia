using System.Security.Cryptography;
using System.Text;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Per-session read-before-edit state: which files the session has read (or written) and how they looked on disk
/// at that moment. Persisted in SQLite (`file_reads`) so a server restart does not force re-reads, and scoped per
/// session id, so subagents track their own reads independently of the parent.
/// </summary>
public sealed class ReadTracker(SofiaDb db)
{
    /// <summary>OS-aware normalised key: full path, compared case-insensitively on Windows/macOS.</summary>
    public static string Key(string absolutePath) => PathUtil.Normalize(absolutePath);

    private static bool SameKey(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Records (or refreshes) that the session read this file; partial reads count. Pass the file's raw bytes when
    /// available: the stored fingerprint then describes exactly what is on disk (a UTF-8 BOM included), so a later
    /// touch-only rewrite is still recognised as unchanged.
    /// </summary>
    public void RecordRead(string sessionId, string absolutePath, byte[]? fileBytes = null)
    {
        if (fileBytes is not null)
        {
            var mtime = LastWriteUtcOrMin(absolutePath);
            Upsert(sessionId, absolutePath, fileBytes.Length, mtime, Sha256(fileBytes));
            return;
        }
        try
        {
            if (!File.Exists(absolutePath)) return;
            var info = new FileInfo(absolutePath);
            Upsert(sessionId, absolutePath, info.Length, info.LastWriteTimeUtc, null);
        }
        catch (IOException)
        {
            // The file vanished between the read and this call; nothing to track.
        }
    }

    /// <summary>
    /// Records that the session itself wrote the file, so a following edit does not demand a re-read. Pass the text
    /// the tool wrote (UTF-8 without BOM, exactly what <c>File.WriteAllTextAsync</c> put on disk): the length and
    /// hash come from those bytes <b>without re-opening the file</b>, so a transient lock (antivirus scan, indexer)
    /// cannot leave the previous record behind and make the next edit report a false change. Without content the file
    /// is re-read as a fallback.
    /// </summary>
    public void RecordWrite(string sessionId, string absolutePath, string? content = null)
    {
        if (content is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            Upsert(sessionId, absolutePath, bytes.Length, LastWriteUtcOrMin(absolutePath), Sha256(bytes));
            return;
        }
        try
        {
            if (!File.Exists(absolutePath)) return;
            var bytes = File.ReadAllBytes(absolutePath);
            Upsert(sessionId, absolutePath, bytes.Length, LastWriteUtcOrMin(absolutePath), Sha256(bytes));
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Drops the record (the file was deleted by a tool).</summary>
    public void RecordDelete(string sessionId, string absolutePath)
    {
        var record = Get(sessionId, absolutePath);
        if (record is not null) db.FileReads.Delete(record.Id);
    }

    /// <summary>Moves the record from one path to another (file move/rename by a tool).</summary>
    public void RecordMove(string sessionId, string fromPath, string toPath, string? content = null)
    {
        var record = Get(sessionId, fromPath);
        if (record is null)
        {
            RecordWrite(sessionId, toPath, content);
            return;
        }
        if (content is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            UpsertRaw(record, Key(toPath), bytes.Length, LastWriteUtcOrMin(toPath), Sha256(bytes));
            return;
        }
        try
        {
            var info = File.Exists(toPath) ? new FileInfo(toPath) : null;
            UpsertRaw(record, Key(toPath), info?.Length ?? 0, info?.LastWriteTimeUtc ?? record.LastWriteUtc, null);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// The read-before-edit check: null when the file may be edited, otherwise a message telling the model exactly
    /// what to do. Passes for files that never existed (new files are exempt) and for every call when the policy is off.
    /// </summary>
    public string? Check(string sessionId, string absolutePath, bool enabled, string? cwd = null)
    {
        if (!enabled) return null;
        var rel = PathUtil.Relative(cwd ?? Environment.CurrentDirectory, absolutePath);
        if (!File.Exists(absolutePath)) return null;   // new file: nothing to have read

        var record = Get(sessionId, absolutePath);
        if (record is null)
            return $"You must `read` {rel} in this conversation before editing it.";

        if (!TryStat(absolutePath, out var length, out var mtime))
            return $"`{rel}` could not be read to verify it has not changed since you last read it. Try again, or read it again before editing.";
        if (length == record.Length && mtime == record.LastWriteUtc) return null;

        // Length or mtime moved: compare hashes to tell a real change from a touch-only rewrite. A momentary lock is
        // retried; if the file stays unreadable, say that instead of claiming it changed.
        var (bytes, error) = ReadBytesWithRetries(absolutePath);
        if (bytes is null)
            return $"`{rel}` could not be read to verify it has not changed since you last read it ({Text.FirstLine(error?.Message ?? "I/O error", 160)}). Try again, or read it again before editing.";

        if (record.Sha256 is not null && Sha256(bytes) == record.Sha256)
        {
            // Touch-only rewrite: refresh the fingerprint and allow the edit.
            UpsertRaw(record, record.Path, length, mtime, record.Sha256);
            return null;
        }

        return $"{rel} changed on disk since you last read it (modified {mtime:yyyy-MM-dd HH:mm:ss} UTC). Read it again before editing.";
    }

    private static bool TryStat(string absolutePath, out long length, out DateTime lastWriteUtc)
    {
        try
        {
            var info = new FileInfo(absolutePath);
            length = info.Length;
            lastWriteUtc = info.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            length = 0;
            lastWriteUtc = DateTime.MinValue;
            return false;
        }
    }

    private static DateTime LastWriteUtcOrMin(string absolutePath) =>
        TryStat(absolutePath, out _, out var mtime) ? mtime : DateTime.MinValue;

    private static (byte[]? Bytes, IOException? Error) ReadBytesWithRetries(string absolutePath)
    {
        IOException? error = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var fs = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var buffer = new MemoryStream();
                fs.CopyTo(buffer);
                return (buffer.ToArray(), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex as IOException ?? new IOException(ex.Message, ex);
                if (attempt < 2) Thread.Sleep(30 * (attempt + 1));
            }
        }
        return (null, error);
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private void Upsert(string sessionId, string absolutePath, long length, DateTime lastWriteUtc, string? sha256) =>
        UpsertRaw(Get(sessionId, absolutePath) ?? new FileReadRecord { SessionId = sessionId }, Key(absolutePath), length, lastWriteUtc, sha256);

    private void UpsertRaw(FileReadRecord record, string key, long length, DateTime lastWriteUtc, string? sha256)
    {
        // The id is "{sessionId}|{path}": without it every record would share the empty default id and upserts collide.
        record.Id = record.SessionId + "|" + key;
        record.Path = key;
        record.Length = length;
        record.LastWriteUtc = lastWriteUtc;
        record.Sha256 = sha256;
        record.UpdatedAt = DateTime.UtcNow;
        db.FileReads.Upsert(record);
    }

    private FileReadRecord? Get(string sessionId, string absolutePath)
    {
        var key = Key(absolutePath);
        return db.FileReads.Find(r => r.SessionId == sessionId).FirstOrDefault(r => SameKey(r.Path, key));
    }
}
