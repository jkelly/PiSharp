// Decision 0019 (docs/desktop-host-api.md, section 1): PiSharp Desktop's per-user host. One host per data folder: it takes the folder's
// webagent.lock (the Workbench's WebAgentDataLock, so a Web Agent can't share the folder either) and a second start exits with code 2 and
// "Another PiSharp Desktop host is running on <dir>.". It registers the Workbench services the way the Web Agent's area modules do
// (credentials, routing, custom providers, settings, chat bindings, the approval broker; --faux keeps the faux models and catalog and an
// offline credentials area with no environment accounts, so no provider code path is reachable), opens the durable device (Desk), serves
// the device's /v1 API and /v1/desk on http://127.0.0.1:<port> with one bearer token, then writes host.json. A clean stop (POST
// /v1/desk/stop, Ctrl+C, the parent of --exit-when-parent-exits exiting) deletes host.json and closes the device.
using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Desktop.Host.Network;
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
        // Security review 2026-12-17 (M2): the app that starts the host hands it the app session key on standard input, never in a file.
        var appSession = new AppSession();
        if (arguments.AppKeyFromStdin && AppSession.ReadLaunchKey(Console.In, TimeSpan.FromSeconds(10)) is { } launchKey) appSession.Set(launchKey);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, Args = [] });
        var bootNetEnabled = false;
        var bootBindAddress = "0.0.0.0";
        var bootHttpsPort = NetworkSettings.DefaultHttpsPort;
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
            kestrel.Listen(IPAddress.Loopback, arguments.Port);

            var netStore = kestrel.ApplicationServices.GetRequiredService<NetworkStore>();
            var netSettings = netStore.Current.Settings;
            bootNetEnabled = arguments.NetworkEnabled ?? netSettings.Enabled;
            bootBindAddress = !string.IsNullOrWhiteSpace(arguments.BindAddress) ? arguments.BindAddress! : netSettings.BindAddress;
            bootHttpsPort = arguments.HttpsPort ?? netSettings.HttpsPort;
            if (bootNetEnabled)
            {
                var cert = kestrel.ApplicationServices.GetRequiredService<NetworkCertStore>().EnsureCertificate();
                var ip = bootBindAddress is "*" or "+" or "0.0.0.0" or ""
                    ? IPAddress.Any
                    : IPAddress.TryParse(bootBindAddress, out var parsed) ? parsed : IPAddress.Any;
                kestrel.Listen(ip, bootHttpsPort, listen => listen.UseHttps(cert));
            }
        });
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(fileLog);
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
        AddServices(builder.Services, arguments, folder, options);
        builder.Services.AddSingleton(appSession);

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
            // Security review 2026-12-17 (M2, M3): before every endpoint, the root token is refused on the network listener and the routes
            // that widen what an agent may do need the app session key (HostSecurity.cs).
            app.UseHostGate(token, appSession, desk);
            app.MapDurableDeviceApi(desk.Host, new DurableDeviceServerOptions
            {
                Token = token,
                OnError = error => log.LogWarning(error, "A device stream update failed."),
                AuthorizeToken = desk.Network.AuthorizeDurableApi,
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
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            var httpAddress = addresses.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                ?? addresses.FirstOrDefault()
                ?? throw new InvalidOperationException("The server has no address.");
            var url = new Uri(httpAddress).GetLeftPart(UriPartial.Authority).Replace("localhost", "127.0.0.1", StringComparison.Ordinal);
            var httpsAddress = addresses.FirstOrDefault(a => a.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            if (httpsAddress is not null)
            {
                var httpsUri = new Uri(httpsAddress.Replace("[::]", "0.0.0.0", StringComparison.Ordinal));
                desk.Network.SetListenerState(true, httpsAddress, httpsUri.Port, bootNetEnabled, bootBindAddress, bootHttpsPort);
                log.LogInformation("Network HTTPS listener active on {HttpsUrl} (cert {Fingerprint}).", httpsAddress, desk.Network.CertFingerprint);
            }
            else
            {
                desk.Network.SetListenerState(false, null, 0, bootNetEnabled, bootBindAddress, bootHttpsPort);
            }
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

        // Custom providers (CustomProvidersModule): the models.json store, service and tester.
        services.AddSingleton(provider => new CustomProviderStore(provider.GetRequiredService<WebAgentOptions>(), provider.GetService<ILogger<CustomProviderStore>>()));
        services.AddSingleton<ICustomProviderSource>(provider => provider.GetRequiredService<CustomProviderStore>());
        services.AddSingleton(provider => new CustomProviderService(provider.GetRequiredService<CustomProviderStore>(), provider.GetRequiredService<IAccountStore>(),
            provider.GetRequiredService<ICredentialVault>(), provider.GetRequiredService<CredentialsOptions>(), provider.GetService<ILogger<CustomProviderService>>()));
        services.AddSingleton(provider => new CustomProviderTester(provider.GetRequiredService<CustomProviderService>(), provider.GetRequiredService<ICredentialVault>(),
            provider.GetRequiredService<CredentialsOptions>()));

        // Local GGUF models + GPU memory manager (local-models.json).
        services.AddSingleton(_ => new LocalLlamaStore(folder.Root));
        var fakeLlamaPath = Environment.GetEnvironmentVariable("PISHARP_DESKTOP_LLAMA_FAKE");
        if (!string.IsNullOrWhiteSpace(fakeLlamaPath) && File.Exists(fakeLlamaPath))
        {
            var fakeGpu = new FakeGpuMonitor(fakeLlamaPath);
            services.AddSingleton<IGpuMonitor>(fakeGpu);
            services.AddSingleton<ILlamaServerRunner>(_ => new FakeLlamaServerRunner(fakeGpu));
        }
        else
        {
            services.AddSingleton<IGpuMonitor, CompositeGpuMonitor>();
            services.AddSingleton<ILlamaServerRunner, LlamaServerProcessRunner>();
        }
        services.AddSingleton<LocalLlamaManager>();

        // Networked PiSharp peers, pinned TLS certs, pairing, and LAN discovery (network.json).
        services.AddSingleton(provider => new NetworkCertStore(folder.Root, provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton(provider => new NetworkStore(folder.Root, provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<PairingService>();
        var fakeNetPath = Environment.GetEnvironmentVariable("PISHARP_DESKTOP_NETWORK_FAKE");
        if (!string.IsNullOrWhiteSpace(fakeNetPath))
            services.AddSingleton<ILanDiscovery>(_ => new FakeLanDiscoveryService(fakeNetPath));
        else
            services.AddSingleton<ILanDiscovery, UdpLanDiscoveryService>();
        services.AddSingleton<NetworkManager>();

        // Routing (RoutingModule), or the faux models and catalog (the core's fallbacks with --faux).
        if (arguments.Faux)
        {
            services.AddSingleton(_ => FauxModelCatalog.CreateModels());
            services.AddSingleton<IDurableModels>(provider => arguments.FauxMetered
                ? new MeteredFauxDurableModels(provider.GetRequiredService<FauxDurableModels>()) : provider.GetRequiredService<FauxDurableModels>());
            services.AddSingleton<FauxModelCatalog>();
            services.AddSingleton<IModelCatalog>(provider => new PeerModelCatalog(
                new LocalLlamaCatalog(provider.GetRequiredService<FauxModelCatalog>(), provider.GetRequiredService<LocalLlamaManager>()),
                provider.GetRequiredService<NetworkManager>()));
        }
        else
        {
            services.AddSingleton(_ => new RoutingOptions());
            services.AddSingleton(provider => new RuntimeModelCatalog(provider.GetRequiredService<ICustomProviderSource>(), provider.GetService<IAccountStore>()));
            services.AddSingleton(provider => new AccountRouter(provider.GetRequiredService<RuntimeModelCatalog>(), provider.GetRequiredService<IAccountStore>(),
                provider.GetRequiredService<ICredentialVault>(), provider.GetRequiredService<CredentialsOptions>(), provider.GetRequiredService<RoutingOptions>(),
                provider.GetService<ILogger<AccountRouter>>(), provider.GetService<ICustomProviderSource>()));
            services.AddSingleton(provider => new WebDurableModels(provider.GetRequiredService<RuntimeModelCatalog>(), provider.GetRequiredService<AccountRouter>()));
            services.AddSingleton<IModelCatalog>(provider => new PeerModelCatalog(
                new LocalLlamaCatalog(provider.GetRequiredService<RuntimeModelCatalog>(), provider.GetRequiredService<LocalLlamaManager>()),
                provider.GetRequiredService<NetworkManager>()));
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
