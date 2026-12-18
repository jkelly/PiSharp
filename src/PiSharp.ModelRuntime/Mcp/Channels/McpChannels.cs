// Decision 0020: the channel builders of src/PiSharp.Cli/Mcp/McpSessionHost.cs (StdioChannel, the header half of HttpChannel, ExpandHome)
// and McpCommand.ResolveConfigValue, moved here so the CLI and PiSharp Desktop's host turn a config entry into a channel with the same code.
// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/extensions/mcp/runtime.ts (createDefaultTransport,
// expandHome), packages/mcp/src/transports/stdio.ts (the inherited environment) and resolve-config-value.ts (resolveConfigValueOrThrow).
// Authentication (OAuth, auth.provider) stays with each host: the HTTP builder takes it from the caller.
using System.Collections.Immutable;
using System.Text.Json;
using PiSharp.Cli.Mcp.Transport;
using PiSharp.Extensions.Mcp.Authentication;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Runtime;
using PiSharp.Extensions.Mcp.Transport;
using PiSharp.Extensions.Runtime.Mcp.Transport;

namespace PiSharp.Cli.Mcp;

/// <summary>Resolves one configured value (an <c>env</c> or <c>headers</c> value) for <paramref name="description"/>, or throws.</summary>
public delegate string McpConfigValueResolver(string value, string description);

/// <summary>Builds the stdio and streamable-HTTP channels of MCP server entries.</summary>
public static class McpChannels
{
    /// <summary>`~` and `~/…` (also `~\…` on Windows) name the home directory.</summary>
    public static string ExpandHome(string value, string home)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value == "~" ? home :
            value.StartsWith("~/", StringComparison.Ordinal) || OperatingSystem.IsWindows() && value.StartsWith("~\\", StringComparison.Ordinal)
                ? Path.Combine(home, value[2..]) : value;
    }

    /// <summary>resolve-config-value.ts resolveConfigValueOrThrow: `$NAME` and `${NAME}` from <paramref name="environment"/>, `$$` and `$!`
    /// escapes, and `!command` run through the shell (owner decision 0004), with the upstream error texts.</summary>
    public static string ResolveConfigValue(string config, string description, Func<string, string?> environment) =>
        new PiSharp.Cli.Models.ConfigValueResolver(environment).ResolveOrThrow(config, description);

    /// <summary>The process environment as a child inherits it: case-insensitive names on Windows.</summary>
    public static Dictionary<string, string> Environment(IEnumerable<KeyValuePair<string, string>> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var values = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (key, value) in variables) values[key] = value;
        return values;
    }

    /// <summary>The current process's environment (<see cref="Environment(IEnumerable{KeyValuePair{string, string}})"/>).</summary>
    public static Dictionary<string, string> ProcessEnvironment() =>
        Environment(System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(pair => pair.Value is string).Select(pair => KeyValuePair.Create((string)pair.Key, (string)pair.Value!)));

    /// <summary>
    /// A stdio server's channel: the inherited environment plus the entry's <c>env</c> (each value through <paramref name="resolve"/>), its
    /// <c>command</c> and <c>args</c> with <c>~</c> expanded, run in its <c>cwd</c> (relative to <paramref name="cwd"/>) and resolved as
    /// cross-spawn does on Windows, except that a bare command is looked up on PATH only (<see cref="WindowsCommand.Which"/>). Each
    /// acquisition resolves the command and starts a new process; <paramref name="leased"/> sees each lease (its stderr capture).
    /// </summary>
    public static McpAdmittedChannelFactory Stdio(McpServerEntry entry, string cwd, string home, Dictionary<string, string> inherited,
        McpConfigValueResolver resolve, McpNotificationHandler? notification = null, Action<McpNativeDuplexLease>? leased = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(resolve);
        var raw = entry.Config.Raw.Value;
        var environment = new Dictionary<string, string>(inherited, inherited.Comparer);
        if (raw.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
            foreach (var pair in env.EnumerateObject())
                environment[pair.Name] = resolve(pair.Value.GetString() ?? "", $"MCP server \"{entry.Name}\" env \"{pair.Name}\"");
        var command = ExpandHome(raw.GetProperty("command").GetString()!, home);
        var arguments = raw.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array
            ? args.EnumerateArray().Select(arg => ExpandHome(arg.GetString() ?? "", home)).ToImmutableArray() : [];
        var directory = Path.GetFullPath(ExpandHome(raw.TryGetProperty("cwd", out var configured) ? configured.GetString() ?? "." : ".", home), cwd);
        return (actual, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!McpConfigurationReader.SameConnection(actual, entry)) throw new InvalidOperationException("MCP admission belongs to the exact configured server entry.");
            // Resolved on PATH only, never in the session folder (security review 2026-12-17, H2); a missing command fails this
            // connection attempt with "spawn <command> ENOENT".
            var admission = WindowsCommand.Resolve(command, arguments, directory, environment);
            var lease = new McpNativeDuplexLease(admission);
            leased?.Invoke(lease);
            return ValueTask.FromResult<IMcpAdmittedRequestChannel>(new McpJsonRpcRequestChannel(new McpStdioTransport(lease), notification: notification));
        };
    }

    /// <summary>An HTTP server's binding: its <c>url</c> and <c>headers</c> (each value through <paramref name="resolve"/>), with the GET
    /// stream, session delete on close and up to 5 reconnects.</summary>
    public static McpHttpBinding HttpBinding(McpServerEntry entry, McpConfigValueResolver resolve)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(resolve);
        var raw = entry.Config.Raw.Value;
        var url = new Uri(raw.GetProperty("url").GetString()!);
        var headers = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw.TryGetProperty("headers", out var configured) && configured.ValueKind == JsonValueKind.Object)
            foreach (var header in configured.EnumerateObject())
                headers[header.Name] = resolve(header.Value.GetString() ?? "", $"MCP server \"{entry.Name}\" header \"{header.Name}\"");
        return new McpHttpBinding(url, headers.ToImmutable(), new(OpenGetStream: true, DeleteSessionOnClose: true, MaximumReconnects: 5));
    }

    /// <summary>An HTTP server's channel over <paramref name="client"/> (borrowed): <see cref="HttpBinding"/>, with the caller's
    /// <paramref name="authentication"/> for the server's URL (null: none).</summary>
    public static McpAdmittedChannelFactory Http(McpServerEntry entry, McpRuntimeOptions options, HttpClient client, McpConfigValueResolver resolve,
        McpNotificationHandler? notification = null, Func<Uri, McpAdmittedHttpAuthentication?>? authentication = null)
    {
        var binding = HttpBinding(entry, resolve);
        return AdmittedMcpHttpChannelFactory.Create(entry, binding, client, options, notification: notification,
            authentication: authentication?.Invoke(binding.Endpoint));
    }
}
