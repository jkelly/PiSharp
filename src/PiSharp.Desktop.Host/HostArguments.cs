// Decision 0019 (docs/desktop-host-api.md, section 1): the host's command line. --data <dir> (default PISHARP_DESKTOP_DATA, else
// %LOCALAPPDATA%\PiSharpDesktop), --port <n> (default 4795; 0 picks a free port), --faux (faux models only, no provider code),
// --faux-metered (--faux whose answers report usage at the Workbench FauxPricing list price, for task budgets in tests), --no-autostart
// (don't write the HKCU Run entry), --exit-when-parent-exits <pid> (tests) and --app-key-stdin (the app's session key comes as the first line
// of standard input; security review 2026-12-17, M2, HostSecurity.cs). Anything else is refused, so a typo never starts a host on the wrong
// folder or port.
using System.Globalization;

namespace PiSharp.Desktop.Host;

/// <summary>The host's arguments.</summary>
internal sealed record HostArguments
{
    /// <summary>The environment variable that moves the data folder.</summary>
    public const string DataEnvironmentVariable = "PISHARP_DESKTOP_DATA";

    /// <summary>The folder name under %LOCALAPPDATA% when nothing moves it.</summary>
    public const string DefaultFolderName = "PiSharpDesktop";

    /// <summary>The default port.</summary>
    public const int DefaultPort = 4795;

    /// <summary>The data folder, an absolute path.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>The port; 0 picks a free one.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>Faux models only.</summary>
    public bool Faux { get; init; }

    /// <summary>Faux models whose answers report usage at a list price (implies <see cref="Faux"/>).</summary>
    public bool FauxMetered { get; init; }

    /// <summary>Don't write the HKCU Run entry at start.</summary>
    public bool NoAutostart { get; init; }

    /// <summary>Stop when this process exits.</summary>
    public int? ParentProcessId { get; init; }

    /// <summary>Optional override forcing the network HTTPS listener on or off (tests / headless).</summary>
    public bool? NetworkEnabled { get; init; }

    /// <summary>Optional override for the network HTTPS bind address (e.g. 127.0.0.1 or 0.0.0.0).</summary>
    public string? BindAddress { get; init; }

    /// <summary>Optional override for the network HTTPS port (0 picks an ephemeral port).</summary>
    public int? HttpsPort { get; init; }

    /// <summary>Read the app session key from the first line of standard input (M2).</summary>
    public bool AppKeyFromStdin { get; init; }

    /// <summary>The usage line.</summary>
    public const string Usage = "Usage: PiSharp.Desktop.Host [--data <dir>] [--port <n>] [--https-port <n>] [--bind <addr>] [--network-enabled] [--faux] [--faux-metered] [--no-autostart] [--exit-when-parent-exits <pid>] [--app-key-stdin]";

    /// <summary>Reads <paramref name="args"/>.</summary>
    /// <exception cref="ArgumentException">An unknown argument or a missing or bad value.</exception>
    public static HostArguments Parse(IReadOnlyList<string> args, Func<string, string?>? environment = null, string? localApplicationData = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? data = null;
        var port = DefaultPort;
        var faux = false;
        var metered = false;
        var noAutostart = false;
        int? parent = null;
        bool? networkEnabled = null;
        string? bindAddress = null;
        int? httpsPort = null;
        var appKeyFromStdin = false;
        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            string Value() => index + 1 < args.Count && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++index] : throw new ArgumentException($"{arg} needs a value. {Usage}");
            switch (arg)
            {
                case "--data": data = Value(); break;
                case "--port":
                    var text = Value();
                    port = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= 65535
                        ? number : throw new ArgumentException($"--port takes 0 to 65535, not {text}.");
                    break;
                case "--faux": faux = true; break;
                case "--faux-metered": faux = true; metered = true; break;
                case "--no-autostart": noAutostart = true; break;
                case "--exit-when-parent-exits":
                    var pid = Value();
                    parent = int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                        ? id : throw new ArgumentException($"--exit-when-parent-exits takes a process id, not {pid}.");
                    break;
                case "--network-enabled": networkEnabled = true; break;
                case "--bind": bindAddress = Value(); break;
                case "--https-port":
                    var httpsText = Value();
                    httpsPort = int.TryParse(httpsText, NumberStyles.None, CultureInfo.InvariantCulture, out var hport) && hport is >= 0 and <= 65535
                        ? hport : throw new ArgumentException($"--https-port takes 0 to 65535, not {httpsText}.");
                    break;
                case AppSession.LaunchArgument: appKeyFromStdin = true; break;
                default: throw new ArgumentException($"Unknown argument {arg}. {Usage}");
            }
        }
        environment ??= Environment.GetEnvironmentVariable;
        var chosen = !string.IsNullOrWhiteSpace(data) ? data.Trim()
            : environment(DataEnvironmentVariable) is { Length: > 0 } fromEnvironment && !string.IsNullOrWhiteSpace(fromEnvironment) ? fromEnvironment.Trim()
            : Path.Join(localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DefaultFolderName);
        return new HostArguments
        {
            DataDirectory = Path.GetFullPath(chosen),
            Port = port,
            Faux = faux,
            FauxMetered = metered,
            NoAutostart = noAutostart,
            ParentProcessId = parent,
            NetworkEnabled = networkEnabled,
            BindAddress = bindAddress,
            HttpsPort = httpsPort,
            AppKeyFromStdin = appKeyFromStdin,
        };
    }
}
