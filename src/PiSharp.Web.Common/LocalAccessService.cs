// Security review 2026-12-17 (M1, L3): what an app with LocalAccess does once Kestrel listens. It checks every address the server bound
// (IServerAddressesFeature): one beyond loopback, from Kestrel:Endpoints or anything else, makes the app say why on standard error and stop,
// with LocalAccess.BindingRefused set for the entry point's exit code 2. Otherwise it writes the access file, prints the address, a one-time
// launch link and where scripts find the token (always, whatever the log level), and with --open opens the link in the default browser.
// At stop it removes the access file. It needs no server to be constructed (a test may build the services without one): it looks the server
// and the host's lifetime up only once started.
using System.ComponentModel;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PiSharp.Web.Common;

/// <summary>Checks the bound addresses, then publishes and prints the app's access (registered by
/// <see cref="WebCommonExtensions.AddLocalAccess"/>).</summary>
public sealed class LocalAccessService(LocalAccess access, IServiceProvider services) : IHostedLifecycleService
{
    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var addresses = services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [];
        if (addresses.Count == 0) return Task.CompletedTask;
        Announce(addresses);
        return Task.CompletedTask;
    }

    /// <summary>Checks <paramref name="addresses"/> and publishes and prints the access, or stops the app (see the file's header).</summary>
    public void Announce(IReadOnlyList<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var options = access.Options;
        if (options.LoopbackOnly && LoopbackBinding.NotLoopback(addresses) is { Count: > 0 } outside)
        {
            access.BindingRefused = true;
            options.PrintError($"{options.AppName}: it listens on {string.Join(", ", outside)}, which is not this computer, so it stops. " +
                $"Remove the Kestrel:Endpoints setting (or whatever else binds it there): {LoopbackBinding.Rule}");
            services.GetService<IHostApplicationLifetime>()?.StopApplication();
            return;
        }
        access.Publish(addresses);
        var (code, _) = access.IssueLaunchCode();
        var link = access.LaunchUrl(code);
        var minutes = options.LaunchLifetime.TotalMinutes == 1 ? "1 minute" : $"{options.LaunchLifetime.TotalMinutes:0.#} minutes";
        options.Print($"{options.AppName} is listening on {access.Address}.");
        options.Print($"Open it with this one-time link (it works once, for {minutes}):");
        options.Print("  " + link);
        options.Print($"Scripts send \"Authorization: Bearer <token>\", with the token from {Path.GetFullPath(options.AccessFile)}.");
        if (!options.OpenBrowser) return;
        try { options.Browse(link); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or FileNotFoundException or ArgumentException)
        {
            options.PrintError($"{options.AppName}: could not open a browser ({error.Message}); open the link above.");
        }
    }

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        access.Unpublish();
        return Task.CompletedTask;
    }
}
