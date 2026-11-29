// Decision 0019: the host starts at sign-in through the current user's Run key (HKCU\Software\Microsoft\Windows\CurrentVersion\Run), not a
// Windows service, so it runs as the user and sees the user's git, gh and credentials. The value "PiSharp Desktop Host" runs this executable
// with --data <folder>. It is written at start unless --no-autostart or --faux, and PUT /v1/desk/autostart turns it on or off. Other systems
// have no Run key: autostart is off there and turning it on is refused. PISHARP_DESKTOP_AUTOSTART_KEY moves the key (tests use their own
// key under HKCU, so they never touch the user's Run entry).
using System.Diagnostics;
using Microsoft.Win32;

namespace PiSharp.Desktop.Host;

/// <summary>The HKCU Run entry of the host.</summary>
internal sealed class Autostart(string dataDirectory)
{
    /// <summary>The Run key under HKCU.</summary>
    public const string DefaultKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>The variable that moves the key (tests).</summary>
    public const string KeyEnvironmentVariable = "PISHARP_DESKTOP_AUTOSTART_KEY";

    /// <summary>The value's name.</summary>
    public const string ValueName = "PiSharp Desktop Host";

    private static string Key => Environment.GetEnvironmentVariable(KeyEnvironmentVariable) is { Length: > 0 } key ? key : DefaultKey;

    /// <summary>The command line the entry runs: this executable with <c>--data</c>.</summary>
    public string Command
    {
        get
        {
            var path = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "PiSharp.Desktop.Host.exe";
            // Under `dotnet PiSharp.Desktop.Host.dll` the process is dotnet: name the app's own executable next to the dll instead.
            if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
                path = Path.Join(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "PiSharp.Desktop.Host.exe" : "PiSharp.Desktop.Host");
            return $"\"{path}\" --data \"{dataDirectory}\"";
        }
    }

    /// <summary>Whether the entry exists and runs this host on this data folder.</summary>
    public bool Enabled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return key?.GetValue(ValueName) is string value && string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Writes or removes the entry and returns whether it is on.</summary>
    /// <exception cref="InvalidOperationException">Turning it on outside Windows.</exception>
    public bool Set(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return enabled ? throw new InvalidOperationException("Autostart needs Windows (the HKCU Run key).") : false;
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            key.SetValue(ValueName, Command, RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        return Enabled;
    }
}
