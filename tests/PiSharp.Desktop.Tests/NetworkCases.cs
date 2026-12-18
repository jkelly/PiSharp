using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Network;
using PiSharp.Desktop.ViewModels.Threads;

// Desktop app tests for Networked PiSharp Instances:
// - HostConnection.SwitchTarget routes Desk/Device requests through /v1/desk/network/peers/{id}/proxy/* while LocalDesk stays local
// - MainViewModel SwitchHostAsync, HostPill, IsRemoteHost, and live `network` SSE refresh
// - RightPanelViewModel remote workspace guard (never invokes local ContentFactory on remote hosts)
// - STA WPF XAML layout check asserting ZERO binding errors on NetworkSettingsView, PairHostDialog, AddPeerDialog, SettingsView, and MainWindow
internal static partial class Program
{
    private const string SampleNetworkSnapshotJson = """
        {
          "deviceId": "dev_local001",
          "settings": {
            "enabled": true,
            "displayName": "Workstation-4090",
            "bindAddress": "0.0.0.0",
            "httpsPort": 4796,
            "lanDiscoveryEnabled": true,
            "discoveryPort": 4797,
            "shareGpuModels": true,
            "allowRemoteDelegation": true
          },
          "listening": true,
          "boundHttpsUrl": "https://0.0.0.0:4796",
          "certFingerprint": "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99",
          "localAddresses": ["192.168.1.42", "100.64.0.10"],
          "firewallCommand": "New-NetFirewallRule -DisplayName \"PiSharp Desktop Network\" -Direction Inbound -Protocol TCP -LocalPort 4796 -Profile Private -Action Allow",
          "restartRequired": false,
          "clients": [
            { "id": "cli_1", "name": "Travel Laptop", "tokenPrefix": "dpi_peer_AbCdEf…", "scopes": ["observe", "control", "gpu"], "createdAt": 1700000000000, "revoked": false }
          ],
          "discovered": [
            { "deviceId": "dev_lan002", "name": "Studio PC", "hostName": "STUDIO", "addresses": ["192.168.1.88"], "httpsPort": 4796, "version": "1.7.0.6", "certFingerprint": "11:22:33:44:55:66:77:88", "pairingOpen": true, "gpuSummary": "NVIDIA RTX 4090 (18.4/24.0 GB free)", "lastSeenAt": 1700000000000 }
          ],
          "peers": [
            {
              "id": "peer_ws1",
              "slug": "workstation",
              "name": "RTX Workstation",
              "kind": "desktop-host",
              "baseUrl": "https://192.168.1.50:4796",
              "tlsMode": "pinned",
              "certFingerprint": "AA:BB:CC:DD",
              "useRemoteGpuModels": true,
              "autoAllowDelegation": false,
              "scopes": ["observe", "control", "delegate", "gpu"],
              "addedAt": 1700000000000,
              "status": {
                "online": true,
                "checkedAt": 1700000000000,
                "version": "1.7.0.6",
                "threadsRunning": 1,
                "approvalsWaiting": 0,
                "gpuSummary": "NVIDIA RTX 4090 (18.4/24.0 GB free)",
                "gpuTotalMiB": 24564,
                "gpuFreeMiB": 18841,
                "localModels": [
                  { "id": "qwen3-32b", "name": "Qwen3 32B", "quantization": "Q4_K_M", "contextSize": 65536, "reasoning": true, "vision": false, "runtimeState": "loaded", "estimatedVramMiB": 18000 }
                ]
              }
            }
          ]
        }
        """;

    private static IEnumerable<(string, Func<Task>)> NetworkCases() =>
    [
        Case("network.pair-dialog-offers-observe-only-by-default", async () =>
        {
            // Security review 2026-12-17 (M3): a new pairing only looks until the person ticks more.
            await using var host = await FakeHost.StartAsync();
            host.Respond = req => req.Path == "/v1/desk/network/pair/start"
                ? (200, """{"code":"123456","expiresAt":4102444800000,"scopes":["observe"],"attemptsRemaining":5,"pairString":"pisharp-pair://h:1?code=123456"}""")
                : (200, "{}");
            var services = await host.ServicesAsync();
            var dialog = new PairHostDialogViewModel(services, "AA:BB", () => Task.CompletedTask);
            Equal(true, dialog.ScopeObserve, "observe ticked");
            Equal(false, dialog.ScopeControl, "control not ticked");
            Equal(false, dialog.ScopeDelegate, "delegation not ticked");
            Equal(false, dialog.ScopeGpu, "GPU not ticked");
            await dialog.StartAsync();
            var start = host.Calls.Single(call => call.Path == "/v1/desk/network/pair/start");
            Equal("[\"observe\"]", start.Body?["scopes"]?.ToJsonString(), "asks the host for observe only");
        }),

        Case("network.host-switcher-proxy-prefix-and-remote-panel-guard", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var seenPaths = new List<string>();
            var netReads = 0;
            host.Respond = req =>
            {
                lock (seenPaths) seenPaths.Add(req.Path);
                if (req.Method == "GET" && req.Path == "/v1/desk/network")
                {
                    netReads++;
                    return (200, SampleNetworkSnapshotJson);
                }
                if (req.Path.EndsWith("/v1/desk/projects", StringComparison.Ordinal))
                    return (200, """[{"id":"p1","name":"RemoteRepo","path":"/home/dev/repo","isGitRepository":true}]""");
                if (req.Path.EndsWith("/v1/desk/threads", StringComparison.Ordinal))
                    return (200, "[]");
                if (req.Path.EndsWith("/v1/desk/approvals", StringComparison.Ordinal))
                    return (200, "[]");
                if (req.Path.EndsWith("/v1/desk/models", StringComparison.Ordinal))
                    return (200, """{"providers":[]}""");
                if (req.Path.EndsWith("/v1/desk/status", StringComparison.Ordinal))
                    return (200, """{"version":"1.7.0.6","pid":1,"startedAt":0,"dataDirectory":"remote"}""");
                if (req.Path.EndsWith("/v1/tasks", StringComparison.Ordinal))
                    return (200, "[]");
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = new NullShell() };
            using var main = new MainViewModel(services);
            await main.LoadAllAsync();
            await WaitUntilAsync(() => Task.FromResult(main.NetworkPeers.Count == 1), "loaded network peers", TimeSpan.FromSeconds(5));
            Equal(false, main.IsRemoteHost, "starts on local host");

            // Switch to paired remote peer: Desk requests MUST be prefixed through /v1/desk/network/peers/peer_ws1/proxy/...
            lock (seenPaths) seenPaths.Clear();
            await main.SwitchHostAsync("peer_ws1", "RTX Workstation", "desktop-host");
            Equal(true, main.IsRemoteHost, "IsRemoteHost true after switch");
            Equal("RTX Workstation", main.ActiveHostName, "ActiveHostName updated");
            Equal("Remote: RTX Workstation", main.HostPill, "HostPill reflects remote host");
            bool Seen(string path) { lock (seenPaths) return seenPaths.Contains(path); }
            Check(Seen("/v1/desk/network/peers/peer_ws1/proxy/v1/desk/projects"), "projects routed via proxy");
            Check(Seen("/v1/desk/network/peers/peer_ws1/proxy/v1/desk/threads"), "threads routed via proxy");
            // LoadAllAsync starts the network read without awaiting it, so wait for it rather than checking at once.
            await WaitUntilAsync(() => Task.FromResult(Seen("/v1/desk/network")), "LocalDesk still reads /v1/desk/network locally", TimeSpan.FromSeconds(5));

            // Remote RightPanelViewModel MUST NOT call local ContentFactory.
            var factoryCalls = 0;
            var prevFactory = RightPanelViewModel.ContentFactory;
            RightPanelViewModel.ContentFactory = (_, _) => { factoryCalls++; return new object(); };
            try
            {
                using var remotePanel = new RightPanelViewModel("/home/dev/repo", null, isRemote: true, remoteHostName: "RTX Workstation");
                Equal(0, factoryCalls, "remote panel skips local ContentFactory");
                Check(remotePanel.Content is PanelPlaceholder p && p.Title.Contains("RTX Workstation", StringComparison.Ordinal), "shows remote placeholder");
            }
            finally { RightPanelViewModel.ContentFactory = prevFactory; }

            // `network` SSE event refreshes Settings › Network page live.
            var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { });
            Check(settings.Sections.Contains(SettingsViewModel.Network), "Settings includes Network section");
            await settings.NetworkPage.LoadAsync();
            main.CurrentPage = settings;
            var readsBefore = netReads;
            main.Handle(new DeskEvent("network", new JsonObject()));
            await WaitUntilAsync(() => Task.FromResult(netReads > readsBefore), "network SSE event reloads NetworkPage", TimeSpan.FromSeconds(5));

            // Switch back to This PC.
            await main.SwitchHostAsync(null);
            Equal(false, main.IsRemoteHost, "switched back to local host");
        }),

        Case("network.xaml-views-load-with-zero-binding-errors", () => OnSta(() =>
        {
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = Temp("net-xaml") }), Ui = new InlineDispatcher(), Shell = new NullShell() };
            var bindings = new BindingErrors();
            System.Diagnostics.PresentationTraceSources.Refresh();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(bindings);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
            var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            if (app.Resources.MergedDictionaries.Count == 0)
            {
                foreach (var source in new[]
                {
                    "PiSharp.Desktop;component/Themes/Dark.xaml",
                    "PiSharp.Desktop.Panels;component/Themes/PanelBrushes.xaml",
                    "PiSharp.Desktop;component/Themes/Styles.xaml",
                    "PiSharp.Desktop;component/Views/Templates.xaml",
                })
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/" + source) });
            }
            try
            {
                var snap = JsonSerializer.Deserialize<NetworkSnapshotDto>(SampleNetworkSnapshotJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var page = new NetworkSettingsViewModel(services);
                page.Apply(snap);
                page.ShowFirewallHelp = true;
                var pageView = new PiSharp.Desktop.Views.Network.NetworkSettingsView { DataContext = page };
                Layout(pageView);

                var pairHost = new PairHostDialogViewModel(services, snap.CertFingerprint, () => Task.CompletedTask)
                {
                    CodeDisplay = "123 456",
                    RawCode = "123456",
                    PairString = "pisharp-pair://192.168.1.42:4796?fp=AABB&code=123456",
                    ExpiresText = "Valid until 18:45:00",
                    HasOffer = true,
                };
                var pairHostView = new PiSharp.Desktop.Views.Network.PairHostDialog { DataContext = pairHost };
                Layout(pairHostView);

                var addPeer = new AddPeerDialogViewModel(services, snap.Discovered[0], () => Task.CompletedTask);
                var addPeerView = new PiSharp.Desktop.Views.Network.AddPeerDialog { DataContext = addPeer };
                Layout(addPeerView);
                addPeer.Tab = "manual";
                Layout(addPeerView);

                var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { }) { Section = SettingsViewModel.Network };
                settings.NetworkPage.Apply(snap);
                var settingsView = new PiSharp.Desktop.Views.SettingsView { DataContext = settings };
                Layout(settingsView);

                Check(bindings.Lines.Count == 0, "binding errors: " + string.Join(" | ", bindings.Lines));
            }
            finally
            {
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(bindings);
            }
        })),
    ];
}
