using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;

// Finding the host (docs/desktop-host-api.md section 1): host.json and token parsing, the data folder, attaching, starting, and the desk
// event stream's parser.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HostCases() =>
    [
        Case("host.discovery-parses-host-json", () =>
        {
            var info = HostDiscovery.ParseHostJson("""{"url":"http://127.0.0.1:4795","pid":1234,"version":"1.7.0","startedAt":5,"dataDirectory":"D:\\data"}""");
            Check(info is not null, "a loopback host.json parses");
            Equal("http://127.0.0.1:4795/", info!.Url.ToString(), "the URL, normalised to its authority");
            Equal(1234, info.Pid, "the pid");
            Equal("1.7.0", info.Version, "the version");
            Equal(@"D:\data", info.DataDirectory, "the data folder");
            Equal("http://localhost:9000/", HostDiscovery.ParseHostJson("""{"url":"http://localhost:9000/some/path"}""")?.Url.ToString(), "localhost, path dropped");
            Check(HostDiscovery.ParseHostJson("""{"url":"http://10.0.0.5:4795"}""") is null, "a non-loopback address is refused");
            Check(HostDiscovery.ParseHostJson("""{"url":"https://127.0.0.1:4795"}""") is null, "only http");
            Check(HostDiscovery.ParseHostJson("""{"pid":1}""") is null, "no url");
            Check(HostDiscovery.ParseHostJson("not json") is null, "garbage");
            Check(HostDiscovery.ParseHostJson("[1,2]") is null, "not an object");
        }),

        Case("host.discovery-parses-token-and-data-folder", () =>
        {
            Equal("abc", HostDiscovery.ParseToken("  abc  \r\nsecond line"), "the first line, trimmed");
            Equal<string?>(null, HostDiscovery.ParseToken("   \n"), "an empty token");
            Equal(@"X:\override", HostDiscovery.DataDirectory(@"X:\override", _ => @"Y:\env"), "an explicit folder wins");
            Equal(@"Y:\env", HostDiscovery.DataDirectory(null, name => name == HostDiscovery.DataVariable ? @"Y:\env" : null), "PISHARP_DESKTOP_DATA");
            Check(HostDiscovery.DataDirectory(null, _ => null).EndsWith("PiSharpDesktop", StringComparison.OrdinalIgnoreCase), "%LOCALAPPDATA%\\PiSharpDesktop");

            var folder = Temp("discovery");
            Check(HostDiscovery.TryRead(folder) is null, "nothing in an empty folder");
            File.WriteAllText(Path.Combine(folder, "host.json"), """{"url":"http://127.0.0.1:1"}""");
            Check(HostDiscovery.TryRead(folder) is null, "host.json without a token");
            File.WriteAllText(Path.Combine(folder, "token"), "tok\n");
            Equal("tok", HostDiscovery.TryRead(folder)?.Token, "host.json and token");
        }),

        Case("host.connection-attaches-to-a-running-host", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var states = new List<HostState>();
            using var connection = new HostConnection(new HostConnectionOptions { DataDirectory = host.DataDirectory });
            connection.StateChanged += states.Add;
            Check(await connection.ConnectAsync(startIfMissing: false), "attached");
            Equal(HostState.Connected, connection.State, "connected");
            Equal(host.Url, connection.Info?.Url, "the discovered URL");
            Equal("Connecting,Connected", string.Join(",", states), "the states");
            // Security review 2026-12-17 (M5): the host proves itself before the token goes anywhere, and /healthz never gets it.
            var seen = host.Seen.ToList();
            var proof = seen.FindIndex(request => request.Method == "POST" && request.Path == "/v1/desk/host-proof");
            Check(proof >= 0, "asked the host for its proof");
            Equal("", seen[proof].Authorization ?? "", "without the token");
            Check(seen.FindIndex(request => request.Authorization is { Length: > 0 }) > proof, "the token only after the proof");
            Check(!seen.Any(request => request.Path == "/healthz" && request.Authorization is { Length: > 0 }), "no token to /healthz");
            // M2: the app claims a session with its in-memory key and sends that key with its requests.
            var claim = seen.Single(request => request.Method == "POST" && request.Path == "/v1/desk/app-session");
            var key = (string?)claim.Body?["key"] ?? "";
            Check(key.Length >= 32, "a strong app key");
            Equal("Bearer " + FakeHost.Token, claim.Authorization, "the claim carries the token");
            await connection.Desk.StatusAsync();
            Equal(key, host.Seen.Last(request => request.Path == "/v1/desk/status").AppKey, "requests carry the app key");
            Check(!File.ReadAllText(Path.Combine(host.DataDirectory, "host.json")).Contains(key, StringComparison.Ordinal), "the key is in no file");
            Check(await connection.CheckHealthAsync(), "a later health check");
            host.ProofSecret = "not-the-token";
            Check(!await connection.CheckHealthAsync(), "a host that can't prove itself fails the health check");
        }),

        Case("host.connection-never-sends-the-token-to-an-impostor", async () =>
        {
            // Security review 2026-12-17 (M5): something else listens at host.json's address (a stale port taken by another program).
            await using var host = await FakeHost.StartAsync();
            host.ProofSecret = "someone-else";
            using var connection = new HostConnection(new HostConnectionOptions { DataDirectory = host.DataDirectory });
            Check(!await connection.ConnectAsync(startIfMissing: false), "not attached");
            Check(host.Seen.Any(request => request.Path == "/v1/desk/host-proof"), "it was asked for a proof");
            Check(host.Seen.All(request => string.IsNullOrEmpty(request.Authorization)), "the token was never sent");
            Check(host.Seen.All(request => !request.Path.EndsWith("/healthz", StringComparison.Ordinal)), "nothing went to /healthz");
        }),

        Case("host.connection-reports-an-absent-or-refusing-host", async () =>
        {
            var empty = Temp("absent");
            using (var connection = new HostConnection(new HostConnectionOptions { DataDirectory = empty }))
            {
                Check(!await connection.ConnectAsync(startIfMissing: false), "no host");
                Equal(HostState.Unreachable, connection.State, "unreachable");
                Check(connection.Message.Contains(empty, StringComparison.Ordinal), "the message names the data folder");
            }
            using (var connection = new HostConnection(new HostConnectionOptions { DataDirectory = empty, HostExecutable = null }))
            {
                // No PiSharp.Desktop.Host.exe beside the test runner: starting fails cleanly.
                Check(!await connection.ConnectAsync(startIfMissing: true), "nothing to start");
                Equal(HostState.Unreachable, connection.State, "unreachable");
            }
            await using var host = await FakeHost.StartAsync();
            File.WriteAllText(Path.Combine(host.DataDirectory, "token"), "wrong\n");
            using var refused = new HostConnection(new HostConnectionOptions { DataDirectory = host.DataDirectory });
            Check(!await refused.ConnectAsync(startIfMissing: false), "a wrong token is not attached");
        }),

        Case("host.connection-starts-the-host-and-polls", async () =>
        {
            await using var host = await FakeHost.StartAsync(writeDiscovery: false);
            var launched = new List<(string Exe, string Data)>();
            var states = new List<HostState>();
            using var connection = new HostConnection(new HostConnectionOptions
            {
                DataDirectory = host.DataDirectory,
                HostExecutable = @"C:\fake\PiSharp.Desktop.Host.exe",
                PollInterval = TimeSpan.FromMilliseconds(50),
                StartTimeout = TimeSpan.FromSeconds(10),
                Launch = (exe, data) =>
                {
                    launched.Add((exe, data));
                    _ = Task.Delay(300).ContinueWith(_ => host.WriteDiscovery(), TaskScheduler.Default);
                },
            });
            connection.StateChanged += states.Add;
            Check(await connection.ConnectAsync(startIfMissing: true), "connected after the start");
            Equal(1, launched.Count, "launched once");
            Equal(host.DataDirectory, launched[0].Data, "with the data folder");
            Equal("Connecting,Starting,Connected", string.Join(",", states), "the states");

            await using var never = await FakeHost.StartAsync(writeDiscovery: false);
            using var timeout = new HostConnection(new HostConnectionOptions
            {
                DataDirectory = never.DataDirectory, HostExecutable = "x.exe", PollInterval = TimeSpan.FromMilliseconds(50),
                StartTimeout = TimeSpan.FromMilliseconds(400), Launch = (_, _) => { },
            });
            Check(!await timeout.ConnectAsync(), "a host that never answers");
            Check(timeout.Message.Contains("did not answer", StringComparison.Ordinal), "says it timed out: " + timeout.Message);
        }),

        Case("host.desk-events-parse-arrays-and-objects", async () =>
        {
            var text = string.Join("\n",
                ": keep-alive", "",
                "event: approvals", """data: [{"id":"s1.7","sessionId":"s1","tool":"bash"}]""", "",
                "event: status", "data: {\"threadsRunning\":2,", "data:  \"approvalsWaiting\":1}", "",
                """data: {"type":"threads","items":[]}""", "",
                "event: broken", "data: {not json", "", "");
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var events = new List<DeskEvent>();
            var activity = 0;
            await foreach (var item in DeskClient.ReadAsync(stream, () => activity++)) events.Add(item);
            Equal("approvals,status,threads,broken", string.Join(",", events.Select(item => item.Type)), "the event types");
            Equal("s1.7", (events[0].Data as JsonArray)?[0]?["id"]?.GetValue<string>(), "an array payload");
            Equal(2, events[1].Data?["threadsRunning"]?.GetValue<int>(), "multi-line data joins");
            Check(events[3].Data is null, "bad JSON yields no data, not an exception");
            Check(activity > 0, "activity is reported per line");
        }),

        Case("host.main-window-follows-a-host-that-restarted-elsewhere", async () =>
        {
            // The host restarts on another port (an update, a crash, a manual restart): host.json names the new one, and the app reattaches by
            // itself instead of staying "Host not reachable" until Retry.
            var folder = Temp("moved");
            var first = await FakeHost.StartAsync(writeDiscovery: false);
            await using var second = await FakeHost.StartAsync(writeDiscovery: false);
            static (int, string) Desk(SeenRequest request) =>
                request.Path is "/v1/desk/projects" or "/v1/desk/threads" or "/v1/desk/approvals" ? (200, "[]") : (200, "{}");
            first.Respond = Desk;
            second.Respond = Desk;
            first.WriteDiscovery(folder);
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = folder }), Ui = new InlineDispatcher() };
            var main = new MainViewModel(services);
            await main.StartAsync(startIfMissing: false);
            Check(main.IsConnected, "connected to the first host");
            Equal(first.Url, services.Host.Info?.Url, "the first host's URL");

            Check(!await services.Host.MovedAsync(), "not moved while host.json names the connected host");
            second.WriteDiscovery(folder);
            await first.DisposeAsync();
            await WaitUntilAsync(() => Task.FromResult(services.Host.Info?.Url == second.Url && main.IsConnected), "reattached to the second host",
                TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => Task.FromResult(second.Calls.Any(call => call.Path == "/v1/desk/events")), "follows the second host's events",
                TimeSpan.FromSeconds(30));
            Check(!main.IsOffline, "not offline");
        }),

        Case("host.main-window-shows-an-unreachable-host", async () =>
        {
            var empty = Temp("main-offline");
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = empty }), Ui = new InlineDispatcher() };
            var main = new MainViewModel(services);
            await main.StartAsync(startIfMissing: false);
            Check(main.IsOffline, "offline");
            Check(!main.IsConnected, "not connected");
            Equal("Host not reachable", main.HostPill, "the title bar pill");
            Check(main.HostMessage?.Contains(empty, StringComparison.Ordinal) == true, "the banner names the folder");
        }),
    ];
}
