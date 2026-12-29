// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/env/src/paths.ts.
namespace PiSharp.Env;

/// <summary>The family folder of Pi's tools for each kind of file, in the platform's own spelling (upstream <c>PiFolders</c>).</summary>
public sealed record PiFolders(string Config, string Data, string State, string Cache);

/// <summary><c>pi-env</c>'s folders, and the other folders found through it, in the platform's own spelling (upstream <c>EnvPaths</c>).</summary>
public sealed record EnvPaths(string Data, string State, string Tools, string Uploads);

/// <summary>Platform folder resolution matching <c>packages/env/src/paths.ts</c> and <c>docs/platform-paths.json</c>.</summary>
public static class PiEnvPaths
{
    public static PiFolders PiFoldersOn(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(home);
        if (platform == "darwin")
        {
            var library = JoinPosix(home, "Library");
            return new(
                JoinPosix(home, ".config", "pi"),
                JoinPosix(library, "Application Support", "Pi"),
                JoinPosix(library, "Logs", "Pi"),
                JoinPosix(library, "Caches", "Pi"));
        }
        if (platform is "win32" or "windows")
        {
            var local = JoinWin32(AbsoluteWin32Or(Get(env, "LOCALAPPDATA"), JoinWin32(home, "AppData", "Local")), "Pi");
            return new(JoinWin32(home, ".config", "pi"), local, JoinWin32(local, "logs"), JoinWin32(local, "cache"));
        }
        string Base(string variable, params string[] fallback) =>
            JoinPosix(AbsolutePosixOr(Get(env, variable), JoinPosix([home, .. fallback])), "pi");
        return new(
            Base("XDG_CONFIG_HOME", ".config"),
            Base("XDG_DATA_HOME", ".local", "share"),
            Base("XDG_STATE_HOME", ".local", "state"),
            Base("XDG_CACHE_HOME", ".cache"));
    }

    public static EnvPaths EnvPathsOn(string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var isWin = platform is "win32" or "windows";
        var folders = PiFoldersOn(platform, isWin ? env : new Dictionary<string, string?>(), home);
        return new(
            isWin ? JoinWin32(folders.Data, "env") : JoinPosix(folders.Data, "env"),
            isWin ? JoinWin32(folders.State, "env") : JoinPosix(folders.State, "env"),
            isWin ? JoinWin32(folders.Data, "tools") : JoinPosix(folders.Data, "tools"),
            isWin ? JoinWin32(folders.Data, "uploads") : JoinPosix(folders.Data, "uploads"));
    }

    public static string RemoteToolsDir(RemotePlatform remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        var env = remote.DataHome is { Length: > 0 } dataHome
            ? new Dictionary<string, string?>(StringComparer.Ordinal) { ["LOCALAPPDATA"] = dataHome }
            : new Dictionary<string, string?>(StringComparer.Ordinal);
        return EnvPathsOn(remote.Platform == "windows" ? "win32" : remote.Platform, env, remote.Home).Tools;
    }

    public static string RemoteUploadsDir(RemoteInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var platform = info.Os switch { "macos" => "darwin", "windows" => "win32", _ => "linux" };
        var env = info.DataHome is { Length: > 0 } dataHome
            ? new Dictionary<string, string?>(StringComparer.Ordinal) { ["LOCALAPPDATA"] = dataHome }
            : new Dictionary<string, string?>(StringComparer.Ordinal);
        return EnvPathsOn(platform, env, info.Home).Uploads;
    }

    internal static bool IsWin32Absolute(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path[0] is '\\' or '/') return true;
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
    }

    internal static bool IsPosixAbsolute(string? path) => !string.IsNullOrEmpty(path) && path[0] == '/';

    private static string? Get(IReadOnlyDictionary<string, string?> env, string key) => env.TryGetValue(key, out var v) ? v : null;
    private static string AbsoluteWin32Or(string? value, string fallback) => IsWin32Absolute(value) ? value! : fallback;
    private static string AbsolutePosixOr(string? value, string fallback) => IsPosixAbsolute(value) ? value! : fallback;

    private static string JoinPosix(params string[] parts)
    {
        var list = new List<string>();
        foreach (var raw in parts)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var leading = list.Count == 0 && raw.StartsWith('/');
            foreach (var seg in raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
                list.Add(seg);
            if (leading && list.Count == 0) return "/";
        }
        var prefix = parts.Length > 0 && parts[0].StartsWith('/') ? "/" : "";
        return prefix + string.Join('/', list);
    }

    private static string JoinWin32(params string[] parts)
    {
        if (parts.Length == 0) return "";
        var first = parts[0].Replace('/', '\\').TrimEnd('\\');
        if (parts.Length > 0 && parts[0].Length >= 2 && parts[0][1] == ':' && first.Length == 2) first += "\\";
        var rest = new List<string>();
        for (var i = 1; i < parts.Length; i++)
        {
            if (string.IsNullOrEmpty(parts[i])) continue;
            foreach (var seg in parts[i].Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
                rest.Add(seg);
        }
        if (rest.Count == 0) return first;
        return first.EndsWith('\\') ? first + string.Join('\\', rest) : first + "\\" + string.Join('\\', rest);
    }
}
