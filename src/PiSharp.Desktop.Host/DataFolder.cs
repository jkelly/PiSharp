// Decision 0019 (docs/desktop-host-api.md, section 1): the data folder's layout and the discovery files. device\ is the DurableDeviceHost's
// data; keys\, webagent.db and credentials.json are the Workbench's (WebAgentOptions { DataDirectory = <data> }); desk.json keeps the
// projects and what a thread adds to its session (DeskStore); worktrees\ holds the threads' git worktrees; logs\host-YYYYMMDD.log the log.
// The app finds the host through host.json (written after the server listens, deleted on a clean stop) and token (the bearer token, one line,
// readable by the current user only). A token that `pisharp durable serve` left in device\token is reused when the folder has none.
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using PiSharp.Durable.Server;

namespace PiSharp.Desktop.Host;

/// <summary>The contents of <c>host.json</c>.</summary>
internal sealed record HostDiscovery(string Url, int Pid, string Version, long StartedAt, string DataDirectory);

/// <summary>The data folder's paths and discovery files.</summary>
internal sealed class DataFolder(string root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The folder, an absolute path.</summary>
    public string Root { get; } = Path.GetFullPath(root);

    /// <summary><c>device\</c>.</summary>
    public string Device => Path.Join(Root, "device");

    /// <summary><c>logs\</c>.</summary>
    public string Logs => Path.Join(Root, "logs");

    /// <summary><c>worktrees\</c>.</summary>
    public string Worktrees => Path.Join(Root, "worktrees");

    /// <summary><c>host.json</c>.</summary>
    public string HostFile => Path.Join(Root, "host.json");

    /// <summary><c>token</c>.</summary>
    public string TokenFile => DeviceConfig.TokenPath(Root);

    /// <summary><c>desk.json</c>.</summary>
    public string DeskFile => Path.Join(Root, "desk.json");

    /// <summary><c>harnesses\</c> (decision 0022: external harness thread transcripts).</summary>
    public string Harnesses => Path.Join(Root, "harnesses");

    /// <summary><c>harnesses.json</c> (decision 0022: per-harness overrides).</summary>
    public string HarnessesSettingsFile => Path.Join(Root, "harnesses.json");

    /// <summary>The host's version: the informational version without its build metadata.</summary>
    public static string Version { get; } = (typeof(DataFolder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(DataFolder).Assembly.GetName().Version?.ToString() ?? "0.0.0").Split('+')[0];

    /// <summary>Creates the folders the host writes to.</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Device);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Worktrees);
        Directory.CreateDirectory(Harnesses);
    }

    /// <summary>The bearer token: <c>token</c>, else the durable server's <c>device\token</c> copied here, else a new one. The file is made
    /// readable by the current user only.</summary>
    public string EnsureToken()
    {
        var legacy = DeviceConfig.TokenPath(Device);
        if (!File.Exists(TokenFile) && File.Exists(legacy) && DeviceTokens.IsStrong(File.ReadAllText(legacy).Trim()))
            File.Copy(legacy, TokenFile);
        var token = DeviceConfig.EnsureToken(Root);
        RestrictToUser(TokenFile);
        return token;
    }

    /// <summary>Writes <c>host.json</c> (atomically).</summary>
    public void WriteDiscovery(HostDiscovery discovery)
    {
        var temporary = HostFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(discovery, Json));
        File.Move(temporary, HostFile, overwrite: true);
    }

    /// <summary>Deletes <c>host.json</c> when it is this process's.</summary>
    public void DeleteDiscovery()
    {
        try
        {
            if (!File.Exists(HostFile)) return;
            var current = JsonSerializer.Deserialize<HostDiscovery>(File.ReadAllText(HostFile), Json);
            if (current is null || current.Pid == Environment.ProcessId) File.Delete(HostFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Best effort: a stale host.json is found stale by its /healthz.
        }
    }

    /// <summary>Makes <paramref name="path"/> readable and writable by the current user only (Windows ACL; Unix mode 600).</summary>
    public static void RestrictToUser(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null) return;
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
