// Decision 0019 (docs/desktop-host-api.md, section 1): PiSharp Desktop's per-user host. One host per data folder: it takes the folder's
// webagent.lock (the Workbench's WebAgentDataLock, so a Web Agent can't share the folder either) and a second start exits with code 2 and
// "Another PiSharp Desktop host is running on <dir>.". It registers the Workbench services the way the Web Agent's area modules do
// (credentials, routing, custom providers, settings, chat bindings, the approval broker; --faux keeps the faux models and catalog and an
// offline credentials area with no environment accounts, so no provider code path is reachable), opens the durable device (Desk), serves
// the device's /v1 API and /v1/desk on http://127.0.0.1:<port> with one bearer token, then writes host.json. A clean stop (POST
// /v1/desk/stop, Ctrl+C, the parent of --exit-when-parent-exits exiting) deletes host.json and closes the device.
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.Durable.Hosting.Testing;
using PiSharp.Durable.Server;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;
using PiSharp.WebAgent.Credentials;
using PiSharp.WebAgent.CustomProviders;
using PiSharp.WebAgent.Data;
using PiSharp.WebAgent.Faux;
using PiSharp.WebAgent.Hosting;
using PiSharp.WebAgent.Routing;

namespace PiSharp.Desktop.Host;

internal static class HostProgram
{
    /// <summary>The exit code of a start on a folder another host holds.</summary>
    public const int LockedExitCode = 2;

    /// <summary>The Data Protection application name of the host's key ring.</summary>
    public const string DataProtectionApplicationName = "PiSharpDesktop";

    private static async Task<int> Main(string[] args)
    {
        HostArguments arguments;
        try { arguments = HostArguments.Parse(args); }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine("PiSharp Desktop host: " + error.Message);
            return 1;
        }
        WebAgentDataLock? dataLock;
        try { dataLock = WebAgentDataLock.TryAcquire(arguments.DataDirectory); }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine("PiSharp Desktop host: " + error.Message);
            return 1;
        }
        if (dataLock is null)
        {
            Console.Error.WriteLine($"Another PiSharp Desktop host is running on {arguments.DataDirectory}.");
            return LockedExitCode;
        }
        using (dataLock)
        {
            try { return await RunAsync(arguments).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or DurableHostException)
            {
                Console.Error.WriteLine("PiSharp Desktop host: " + error.Message);
                return 1;
            }
        }
    }

    private static async Task<int> RunAsync(HostArguments arguments)
    {
        var folder = new DataFolder(arguments.DataDirectory);
        var options = new WebAgentOptions { DataDirectory = folder.Root, Faux = arguments.Faux };
        options.EnsureDirectories();
        folder.EnsureDirectories();
        var fileLog = new FileLogProvider(folder.Logs);
        var token = folder.EnsureToken();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, Args = [] });
        builder.WebHost.UseUrls($"http://127.0.0.1:{arguments.Port}");
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
        });
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(fileLog);
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
        AddServices(builder.Services, arguments, folder, options);

        await using var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PiSharp.Desktop.Host");
        log.LogInformation("Starting PiSharp Desktop host {Version} on {Data} (faux: {Faux}).", DataFolder.Version, folder.Root, arguments.Faux);

        // The data folder, as the Web Agent prepares it: webagent.db's migrations, the Data Protection key ring (so a broken key ring or DPAPI
        // fails the start, not the first credential save), the vault's environment accounts and the custom providers' models.json.
        app.Services.GetRequiredService<WebAgentDb>().Migrate();
        app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("PiSharp.Desktop.KeyRing.v1").Protect([1]);
        _ = app.Services.GetRequiredService<CredentialVault>().List();
        _ = app.Services.GetRequiredService<CustomProviderStore>().Refresh();

        var desk = app.Services.GetRequiredService<Desk>();
        await desk.OpenAsync(app.Services.GetRequiredService<IDurableModels>(), CancellationToken.None).ConfigureAwait(false);
        try
        {
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            app.MapDurableDeviceApi(desk.Host, new DurableDeviceServerOptions
            {
                Token = token,
                OnError = error => log.LogWarning(error, "A device stream update failed."),
            });
            app.MapDeskApi(desk, token, lifetime);

            if (!arguments.NoAutostart && !arguments.Faux)
            {
                try { app.Services.GetRequiredService<Autostart>().Set(true); }
                catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    log.LogWarning(error, "The autostart entry could not be written.");
                }
            }

            await app.StartAsync().ConfigureAwait(false);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
                ?? throw new InvalidOperationException("The server has no address.");
            var url = new Uri(address).GetLeftPart(UriPartial.Authority).Replace("localhost", "127.0.0.1", StringComparison.Ordinal);
            folder.WriteDiscovery(new HostDiscovery(url, Environment.ProcessId, DataFolder.Version, desk.StartedAt, folder.Root));
            log.LogInformation("Listening on {Url}.", url);
            Console.Out.WriteLine($"PiSharp Desktop host listening on {url}");

            if (arguments.ParentProcessId is { } parent) _ = WatchParentAsync(parent, lifetime, log);
            await app.WaitForShutdownAsync().ConfigureAwait(false);
        }
        finally
        {
            folder.DeleteDiscovery();
            await desk.DisposeAsync().ConfigureAwait(false);
            log.LogInformation("Stopped.");
        }
        return 0;
    }

    /// <summary>The services, registered as the Web Agent's area modules register them (each one there is a TryAdd; here they are the only
    /// registrations).</summary>
    private static void AddServices(IServiceCollection services, HostArguments arguments, DataFolder folder, WebAgentOptions options)
    {
        services.AddSingleton(arguments);
        services.AddSingleton(folder);
        services.AddSingleton(options);

        // Core: Data Protection (keys\, DPAPI on Windows), webagent.db and the settings store.
        var protection = services.AddDataProtection().SetApplicationName(DataProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(options.KeysDirectory));
        if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
        services.AddSingleton(provider => new WebAgentDb(provider.GetRequiredService<WebAgentOptions>(), provider.GetServices<IWebAgentMigration>(),
            provider.GetService<ILogger<WebAgentDb>>()));
        foreach (var migration in CoreMigrations.All) services.AddWebAgentMigration(migration);
        services.AddWebAgentMigration(SettingsStore.Migration);
        services.AddSingleton<ISettingsStore, SettingsStore>();

        // Credentials (the Web Agent's CredentialsModule). With --faux the area is offline and reads no environment, so no key of this machine
        // shows up as an account.
        services.AddWebAgentMigration(CredentialVault.Migration);
        services.AddSingleton(_ => arguments.Faux ? new CredentialsOptions { Offline = true, Environment = _ => null } : new CredentialsOptions());
        services.AddSingleton<CredentialVault>();
        services.AddSingleton<IAccountStore>(provider => provider.GetRequiredService<CredentialVault>());
        services.AddSingleton<ICredentialVault>(provider => provider.GetRequiredService<CredentialVault>());
        services.AddSingleton(provider => new SignInFlows(provider.GetRequiredService<CredentialVault>(), provider.GetRequiredService<CredentialsOptions>(),
            provider, provider.GetService<ILogger<SignInFlows>>()));
        services.AddSingleton<ISignInFlows>(provider => provider.GetRequiredService<SignInFlows>());

        // Custom providers (CustomProvidersModule): the models.json store, which the router and catalog read.
        services.AddSingleton(provider => new CustomProviderStore(provider.GetRequiredService<WebAgentOptions>(), provider.GetService<ILogger<CustomProviderStore>>()));
        services.AddSingleton<ICustomProviderSource>(provider => provider.GetRequiredService<CustomProviderStore>());

        // Routing (RoutingModule), or the faux models and catalog (the core's fallbacks with --faux).
        if (arguments.Faux)
        {
            services.AddSingleton(_ => FauxModelCatalog.CreateModels());
            services.AddSingleton<IDurableModels>(provider => arguments.FauxMetered
                ? new MeteredFauxDurableModels(provider.GetRequiredService<FauxDurableModels>()) : provider.GetRequiredService<FauxDurableModels>());
            services.AddSingleton<IModelCatalog, FauxModelCatalog>();
        }
        else
        {
            services.AddSingleton(_ => new RoutingOptions());
            services.AddSingleton(provider => new RuntimeModelCatalog(provider.GetRequiredService<ICustomProviderSource>(), provider.GetService<IAccountStore>()));
            services.AddSingleton(provider => new AccountRouter(provider.GetRequiredService<RuntimeModelCatalog>(), provider.GetRequiredService<IAccountStore>(),
                provider.GetRequiredService<ICredentialVault>(), provider.GetRequiredService<CredentialsOptions>(), provider.GetRequiredService<RoutingOptions>(),
                provider.GetService<ILogger<AccountRouter>>(), provider.GetService<ICustomProviderSource>()));
            services.AddSingleton(provider => new WebDurableModels(provider.GetRequiredService<RuntimeModelCatalog>(), provider.GetRequiredService<AccountRouter>()));
            services.AddSingleton<IModelCatalog>(provider => provider.GetRequiredService<RuntimeModelCatalog>());
            services.AddSingleton<IDurableModels>(provider => provider.GetRequiredService<WebDurableModels>());
        }

        // Chat (ChatModule): the bindings (a thread's account) and the one approval broker of web-approval.
        services.AddWebAgentMigration(ChatBindings.Migration);
        services.AddSingleton(provider => new ChatBindings(provider.GetRequiredService<WebAgentDb>()));
        services.AddSingleton(_ => new ApprovalBroker());

        // The desk.
        services.AddSingleton(_ => new DeskStore(folder.DeskFile));
        services.AddSingleton(_ => new Worktrees(folder.Worktrees));
        services.AddSingleton(_ => new Autostart(folder.Root));
        services.AddSingleton<DeskEvents>();
        services.AddSingleton<Desk>();
    }

    private static async Task WatchParentAsync(int processId, IHostApplicationLifetime lifetime, ILogger log)
    {
        try
        {
            using var parent = Process.GetProcessById(processId);
            await parent.WaitForExitAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (ArgumentException) { /* Already gone. */ }
        catch (OperationCanceledException) { return; }
        log.LogInformation("The parent process {Pid} exited; stopping.", processId);
        lifetime.StopApplication();
    }
}
