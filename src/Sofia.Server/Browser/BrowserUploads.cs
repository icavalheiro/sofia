using System.Text.Json.Nodes;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Browser;

/// <summary>One file the agent attached through the <c>upload</c> action, resolved and validated.</summary>
public sealed record BrowserUploadFile(string Path, string Name, long Size, string Mime);

/// <summary>
/// Rules for the <c>upload</c> action: which paths are acceptable, and the in-page fallback used when the page has
/// no <c>&lt;input type=file&gt;</c> at all (drag-and-drop uploaders). Kept pure so both are testable without a browser.
/// </summary>
public static class BrowserUploads
{
    public const int MaxFiles = 10;

    /// <summary>
    /// Bytes rebuilt inside the page for the drag-and-drop fallback on engines without a native file drag
    /// (Firefox): they travel over the debugging connection, so they are kept small. Chromium hands the browser
    /// the file paths instead and has no such limit.
    /// </summary>
    public const long EmbeddedDropBytes = 8 * 1024 * 1024;

    /// <summary>The <c>files</c> argument as written by the model (array of strings, or a single string).</summary>
    public static IReadOnlyList<string> Paths(JsonObject args, string name = "files")
    {
        var found = new List<string>();
        switch (args[name])
        {
            case JsonArray array:
                foreach (var node in array)
                {
                    if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        found.Add(text.Trim());
                }
                break;
            case JsonValue single when single.TryGetValue<string>(out var one) && !string.IsNullOrWhiteSpace(one):
                found.Add(one.Trim());
                break;
        }
        return found;
    }

    /// <summary>
    /// Turns the raw paths into absolute, existing files within the limits. Throws <see cref="ArgumentException"/>
    /// with a message the agent can act on (missing file, directory, too many files). There is no size limit: every
    /// path-based route hands the browser a path, so a 2 GB master file is as cheap as a text note.
    /// </summary>
    public static IReadOnlyList<BrowserUploadFile> Validate(
        IEnumerable<string> paths, string cwd, int maxFiles = MaxFiles)
    {
        var raw = paths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        if (raw.Count == 0)
            throw new ArgumentException("upload needs 'files': one absolute path per line, up to " + maxFiles + " files (relative paths are resolved against the workspace).");
        if (raw.Count > maxFiles)
            throw new ArgumentException($"{raw.Count} files were given; upload accepts at most {maxFiles} per call. Split the selection into several calls.");

        var resolved = new List<BrowserUploadFile>();
        foreach (var path in raw)
        {
            string full;
            try
            {
                full = PathUtil.Resolve(cwd, path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException($"'{path}' is not a usable path: {Text.FirstLine(ex.Message, 120)}");
            }
            if (Directory.Exists(full)) throw new ArgumentException($"'{path}' is a directory; upload needs files.");
            if (!File.Exists(full)) throw new ArgumentException($"'{path}' does not exist (resolved to {full}).");
            long size;
            try
            {
                size = new FileInfo(full).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException($"'{path}' could not be read: {Text.FirstLine(ex.Message, 120)}");
            }
            resolved.Add(new BrowserUploadFile(full, Path.GetFileName(full), size, MimeOf(full)));
        }
        return resolved;
    }

    /// <summary>The content type the page will see (a browser never validates <c>accept</c> for a programmatic set).</summary>
    public static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".txt" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".md" => "text/markdown",
        ".html" or ".htm" => "text/html",
        ".xml" => "application/xml",
        ".zip" => "application/zip",
        ".mp4" => "video/mp4",
        ".mp3" => "audio/mpeg",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// Last-resort upload for pages without a file input (react-dropzone, Dropzone.js and friends): the files are
    /// rebuilt in the page and dispatched as a real drag-and-drop sequence, and a hidden file input inside the
    /// dropzone is filled too, because most wrappers do exactly that themselves.
    /// </summary>
    public const string DropScript = """
async (el, payload) => {
  const bytesOf = (base64) => {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    return bytes;
  };
  const dt = new DataTransfer();
  for (const file of payload.files) {
    dt.items.add(new File([bytesOf(file.base64)], file.name, { type: file.type || 'application/octet-stream' }));
  }
  const target = el.closest('label') || el;
  const make = (type) => {
    try { return new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: dt }); }
    catch {
      const event = new Event(type, { bubbles: true, cancelable: true });
      Object.defineProperty(event, 'dataTransfer', { value: dt });
      return event;
    }
  };
  for (const type of ['dragenter', 'dragover', 'drop']) target.dispatchEvent(make(type));
  const input = target.querySelector('input[type=file]') || el.querySelector('input[type=file]');
  if (input) {
    try { input.files = dt.files; } catch { /* the drop handlers already received the files */ }
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
  }
  return dt.files.length;
}
""";
}
