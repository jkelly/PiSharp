// Security review 2026-12-17 (M1): what LocalAccess needs from each app (see LocalAccess.cs). The hub and the Web Agent each name their
// access file in their own data folder and their own cookie prefix, so the two apps (and two copies of one on different ports, since a browser
// shares cookies across ports) never overwrite each other's sign-in.
namespace PiSharp.Web.Common;

/// <summary>How <see cref="LocalAccess"/> signs requests in. Set with <see cref="WebCommonExtensions.AddLocalAccess"/>.</summary>
public sealed class LocalAccessOptions
{
    /// <summary>The app's name in what it prints and answers, such as <c>PiSharp Web Agent</c>.</summary>
    public string AppName { get; set; } = "PiSharp";

    /// <summary>The file this start's token and address are written to, readable by the current user only: <c>access.json</c> in the app's
    /// data folder. Required.</summary>
    public string AccessFile { get; set; } = "";

    /// <summary>The sign-in cookie's name before its port: the cookie is <c>{CookiePrefix}-{port}</c>.</summary>
    public string CookiePrefix { get; set; } = "pisharp-access";

    /// <summary>How long a launch link works; it works once. Default 5 minutes.</summary>
    public TimeSpan LaunchLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether the app opens its launch link in the default browser once it listens (<c>--open</c>).</summary>
    public bool OpenBrowser { get; set; }

    /// <summary>Whether every address the server bound must be loopback, checked once it listens (default true): otherwise the app says why
    /// and stops, and <see cref="LocalAccess.BindingRefused"/> is set.</summary>
    public bool LoopbackOnly { get; set; } = true;

    /// <summary>Writes the lines the app prints once it listens (its address and launch link); default standard output, whatever the log
    /// level, so the link is always shown.</summary>
    public Action<string> Print { get; set; } = line => Console.Out.WriteLine(line);

    /// <summary>Writes why the app stops or could not open a browser; default standard error.</summary>
    public Action<string> PrintError { get; set; } = line => Console.Error.WriteLine(line);

    /// <summary>Opens a URL in the default browser; default <see cref="LocalAccess.OpenInBrowser"/>.</summary>
    public Action<string> Browse { get; set; } = LocalAccess.OpenInBrowser;

    /// <summary>Takes <c>--open</c> (or <c>--open=true</c> / <c>--open=false</c>) out of <paramref name="args"/>, which then go to ASP.NET
    /// Core (whose command-line provider would read <c>--open --urls x</c> as <c>open=--urls</c>).</summary>
    /// <exception cref="ArgumentException"><c>--open=</c> is not true or false.</exception>
    public static (bool Open, string[] Others) TakeOpenSwitch(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var open = false;
        var rest = new List<string>();
        foreach (var arg in args)
        {
            if (arg == "--open") open = true;
            else if (arg.StartsWith("--open=", StringComparison.Ordinal))
                open = bool.TryParse(arg["--open=".Length..], out var value) ? value : throw new ArgumentException("--open= takes true or false.");
            else rest.Add(arg);
        }
        return (open, [.. rest]);
    }
}
