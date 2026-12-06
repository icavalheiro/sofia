using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sofia.Server.Data;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Godot;

public sealed record GodotInstallResult(
    string Project, string AddonDir, string PluginPath, int Port, bool ProjectFileChanged, bool EditorOpen,
    bool RestartRequired, List<string> Files);

/// <summary>
/// Installs the editor bridge addon into a Godot project: writes `addons/sofia_bridge/*` from the embedded resources,
/// a `bridge.json` with the listener port and the project token, and adds the plugin to `project.godot`'s
/// `[editor_plugins] enabled=…` list without touching any other setting.
/// </summary>
public sealed partial class GodotBridgeInstaller(
    GodotBridge bridge, GodotEngine engine, ILogger<GodotBridgeInstaller> log)
{
    public const string AddonName = "sofia_bridge";
    public const string PluginResPath = "res://addons/sofia_bridge/plugin.cfg";

    public string AddonDir(string project) => Path.Combine(project, "addons", AddonName);

    public bool IsInstalled(string project) =>
        File.Exists(Path.Combine(AddonDir(project), "plugin.cfg")) && IsEnabled(project);

    public bool IsEnabled(string project)
    {
        var projectFile = Path.Combine(project, "project.godot");
        if (!File.Exists(projectFile)) return false;
        return ReadEnabledPlugins(File.ReadAllLines(projectFile)).Contains(PluginResPath);
    }

    public GodotInstallResult Install(string project)
    {
        var addon = AddonDir(project);
        Directory.CreateDirectory(addon);
        var files = new List<string>();
        foreach (var (resource, name) in new[]
                 {
                     ("Sofia.Server.Godot.Bridge.plugin.cfg", "plugin.cfg"),
                     ("Sofia.Server.Godot.Bridge.plugin.gd", "plugin.gd"),
                     ("Sofia.Server.Godot.Bridge.commands.gd", "commands.gd"),
                 })
        {
            var destination = Path.Combine(addon, name);
            File.WriteAllText(destination, ReadResource(resource));
            files.Add(destination);
        }

        var token = bridge.EnsureToken(project);
        var port = bridge.ActualPort > 0 ? bridge.ActualPort : engine.BridgePort;
        var config = new JsonObject
        {
            ["protocol"] = 1,
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["token"] = token,
        };
        var configPath = Path.Combine(addon, "bridge.json");
        File.WriteAllText(configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        files.Add(configPath);

        var projectFile = Path.Combine(project, "project.godot");
        var lines = File.ReadAllLines(projectFile);
        var alreadyEnabled = ReadEnabledPlugins(lines).Contains(PluginResPath);
        var changed = false;
        if (!alreadyEnabled)
        {
            lines = SetPluginEnabled(lines, PluginResPath, true);
            WriteProjectFile(projectFile, lines);
            changed = true;
        }

        var editorOpen = bridge.Session(project) is not null || engine.EditorStatus(project).Running;
        return new GodotInstallResult(project, addon, PluginResPath, port, changed, editorOpen, changed || editorOpen, files);
    }

    public (bool Removed, bool ProjectFileChanged, bool EditorOpen) Uninstall(string project)
    {
        var addon = AddonDir(project);
        var removed = false;
        if (Directory.Exists(addon))
        {
            try
            {
                Directory.Delete(addon, recursive: true);
                removed = true;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not delete {Dir}", addon);
            }
        }

        var projectFile = Path.Combine(project, "project.godot");
        var changed = false;
        if (File.Exists(projectFile))
        {
            var lines = File.ReadAllLines(projectFile);
            if (ReadEnabledPlugins(lines).Contains(PluginResPath))
            {
                lines = SetPluginEnabled(lines, PluginResPath, false);
                WriteProjectFile(projectFile, lines);
                changed = true;
            }
        }
        bridge.ForgetToken(project);
        var editorOpen = bridge.Session(project) is not null || engine.EditorStatus(project).Running;
        return (removed || changed, changed, editorOpen);
    }

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ------------------------------------------------------------------ project.godot

    private static readonly Regex PluginPattern = new("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);

    public static List<string> ReadEnabledPlugins(IEnumerable<string> lines)
    {
        var inSection = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inSection = trimmed == "[editor_plugins]";
                continue;
            }
            if (!inSection) continue;
            if (trimmed.StartsWith("enabled=", StringComparison.Ordinal) || trimmed.StartsWith("enabled =", StringComparison.Ordinal))
            {
                var value = trimmed[(trimmed.IndexOf('=') + 1)..];
                return PluginPattern.Matches(value).Select(m => m.Groups[1].Value).ToList();
            }
        }
        return [];
    }

    /// <summary>Adds or removes one entry of `[editor_plugins] enabled=…`, leaving every other line untouched.</summary>
    public static string[] SetPluginEnabled(string[] lines, string plugin, bool enabled)
    {
        var list = new List<string>(lines);
        var sectionIndex = -1;
        for (var i = 0; i < list.Count; i++)
        {
            var trimmed = list[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed == "[editor_plugins]")
            {
                sectionIndex = i;
                break;
            }
        }

        var plugins = new List<string>();
        var enabledIndex = -1;
        if (sectionIndex >= 0)
        {
            for (var i = sectionIndex + 1; i < list.Count; i++)
            {
                var trimmed = list[i].Trim();
                if (trimmed.StartsWith('[') && trimmed.EndsWith(']')) break;
                if (trimmed.StartsWith("enabled=", StringComparison.Ordinal) || trimmed.StartsWith("enabled =", StringComparison.Ordinal))
                {
                    enabledIndex = i;
                    plugins = ReadEnabledPlugins([" [editor_plugins]", list[i]]);
                    break;
                }
            }
        }

        if (enabled)
        {
            if (plugins.Contains(plugin)) return list.ToArray();
            plugins.Add(plugin);
        }
        else
        {
            if (!plugins.Remove(plugin)) return list.ToArray();
        }

        var value = "enabled=PackedStringArray(" + string.Join(", ", plugins.Select(p => "\"" + p + "\"")) + ")";
        if (enabledIndex >= 0)
        {
            list[enabledIndex] = value;
            return list.ToArray();
        }
        if (sectionIndex >= 0)
        {
            list.Insert(sectionIndex + 1, value);
            return list.ToArray();
        }

        if (list.Count > 0 && list[^1].Trim().Length > 0) list.Add("");
        list.Add("[editor_plugins]");
        list.Add("");
        list.Add(value);
        return list.ToArray();
    }

    private static void WriteProjectFile(string path, string[] lines)
    {
        var newline = "\n";
        try
        {
            var original = File.ReadAllText(path);
            if (original.Contains("\r\n")) newline = "\r\n";
            File.Copy(path, path + ".sofia.bak", overwrite: true);
        }
        catch (Exception)
        {
            // A backup failure must not block the install.
        }
        var text = string.Join(newline, lines);
        if (!text.EndsWith(newline)) text += newline;
        var temp = path + ".sofia.tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}
