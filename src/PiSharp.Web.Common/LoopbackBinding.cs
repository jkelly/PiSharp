// Security review 2026-12-17 (L3): the hub and the Web Agent listen on this computer only, and --urls was the only setting checked. Kestrel
// also binds from Kestrel:Endpoints (on the command line, in the environment as Kestrel__Endpoints__..., or in appsettings.json), which
// overrides --urls, so those are checked before start, where a refused address never listens at all. LocalAccessService then checks every
// address Kestrel actually bound (IServerAddressesFeature) after start, which also catches anything set in code, and stops the app.
using System.Net;
using Microsoft.Extensions.Configuration;

namespace PiSharp.Web.Common;

/// <summary>Loopback checks for the addresses a local app listens on.</summary>
public static class LoopbackBinding
{
    /// <summary>What the refusals say about where the apps listen.</summary>
    public const string Rule = "the app listens only on http://127.0.0.1, http://localhost or http://[::1].";

    /// <summary>Whether <paramref name="url"/> is http or https on 127.0.0.1, localhost or [::1] (not <c>*</c>, <c>+</c>, <c>0.0.0.0</c>,
    /// <c>[::]</c> or another address).</summary>
    public static bool IsLoopbackUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" &&
        (string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var address) &&
            (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback))));

    /// <summary>Refuses any address in <paramref name="urls"/> (separated by <c>;</c>) that is not loopback.</summary>
    /// <param name="urls">One address or several.</param>
    /// <param name="setting">How the refusal names the setting, such as <c>--urls</c>.</param>
    /// <exception cref="InvalidOperationException">An address is not loopback.</exception>
    public static void CheckUrls(string urls, string setting = "--urls")
    {
        ArgumentNullException.ThrowIfNull(urls);
        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!IsLoopbackUrl(url)) throw new InvalidOperationException($"{setting} \"{url}\" is not this computer: {Rule}");
    }

    /// <summary>Refuses a configuration that would bind beyond loopback: its <c>urls</c>, and the <c>Url</c> of every
    /// <c>Kestrel:Endpoints</c> entry (which Kestrel uses instead of <c>urls</c>).</summary>
    /// <exception cref="InvalidOperationException">An address is not loopback.</exception>
    public static void CheckConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration["urls"] is { } urls && !string.IsNullOrWhiteSpace(urls)) CheckUrls(urls);
        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
            CheckUrls(endpoint["Url"] ?? "", $"Kestrel:Endpoints:{endpoint.Key}:Url");
    }

    /// <summary>The addresses among <paramref name="addresses"/> (as a server reports what it bound) that are not loopback.</summary>
    public static IReadOnlyList<string> NotLoopback(IEnumerable<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        return [.. addresses.Where(address => !IsLoopbackUrl(address))];
    }
}
