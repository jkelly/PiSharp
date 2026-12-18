using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiSharp.Web.Common;

// Security review 2026-12-17 (M1, M9, L3). In process: PiSharp.Web.Common's LocalAccess (this start's token, its access file, the one-time
// launch links and the sign-in cookie), the bound-address checks and the guard's narrowed script-src. Against the hub as a child process: an
// unsigned request (the finding's no-Origin write included) gets 401, the printed launch link signs a browser in once, a device's stored token
// is dropped when its address changes (by an edit or an import) and so never reaches the new address, the proxy passes only JSON and plain
// text with nosniff and a sandbox policy and makes exports download, and an address beyond loopback, from --urls or Kestrel:Endpoints, is
// refused before anything listens.
internal static partial class Program
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }

    private static LocalAccess NewAccess(string folder, TimeProvider? time = null, Action<LocalAccessOptions>? configure = null)
    {
        var options = new LocalAccessOptions { AppName = "Test App", AccessFile = Path.Join(folder, "access.json"), CookiePrefix = "t", Print = _ => { }, PrintError = _ => { } };
        configure?.Invoke(options);
        return new LocalAccess(Options.Create(options), time);
    }

    /// <summary>One request through <see cref="LocalAccessMiddleware"/>: the status, whether it reached the app behind, the body and the
    /// answer's headers.</summary>
    private static async Task<(int Status, bool Passed, string Body, IHeaderDictionary Headers)> AccessAsync(LocalAccess access, string method, string target,
        string? bearer = null, string? cookie = null, int port = 5181, string scheme = "http")
    {
        var passed = false;
        var middleware = new LocalAccessMiddleware(_ => { passed = true; return Task.CompletedTask; }, access);
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString("127.0.0.1", port);
        http.Connection.LocalPort = port;
        var query = target.IndexOf('?', StringComparison.Ordinal);
        http.Request.Path = query < 0 ? target : target[..query];
        if (query >= 0) http.Request.QueryString = new QueryString(target[query..]);
        if (bearer is not null) http.Request.Headers.Authorization = bearer;
        if (cookie is not null) http.Request.Headers.Cookie = cookie;
        using var body = new MemoryStream();
        http.Response.Body = body;
        await middleware.InvokeAsync(http);
        return (http.Response.StatusCode, passed, Encoding.UTF8.GetString(body.ToArray()), http.Response.Headers);
    }

    /// <summary>A stand-in device on a free loopback port: it answers <c>/v1/device</c> with <paramref name="device"/> and the other paths
    /// as <paramref name="routes"/> say, and records every Authorization header it is sent.</summary>
    private static async Task<(WebApplication App, Uri Url, List<string> Authorizations)> FakeDeviceAsync(JsonObject device,
        Action<WebApplication>? routes = null)
    {
        var seen = new List<string>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            lock (seen) seen.Add(http.Request.Headers.Authorization.ToString());
            await next(http);
        });
        app.MapGet("/v1/device", () => Results.Text(device.ToJsonString(), "application/json"));
        routes?.Invoke(app);
        await app.StartAsync();
        var url = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        return (app, url, seen);
    }

    /// <summary>The real device's description, as a stand-in device answers it: another uid, so the hub does not take it for the same device.</summary>
    private static async Task<JsonObject> DeviceDescriptionAsync(Hub hub)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", hub.Token);
        var device = JsonNode.Parse(await client.GetStringAsync(new Uri(hub.DeviceUrl, "/v1/device")))!.AsObject();
        device["uid"] = Guid.NewGuid().ToString("N");
        return device;
    }

    private static JsonNode? NetworkDevice(JsonNode network, string id) => network["devices"]!.AsArray().FirstOrDefault(d => d!["id"]!.GetValue<string>() == id);

    /// <summary>On Windows, whether <paramref name="path"/>'s ACL is protected and grants only the current user; elsewhere, whether its mode is 0600.</summary>
    private static bool OwnerOnly(string path) =>
        OperatingSystem.IsWindows() ? OwnerOnlyAcl(path) : File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool OwnerOnlyAcl(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        return security.AreAccessRulesProtected && rules.Count > 0 && rules.All(rule => rule.IdentityReference.Equals(user));
    }

    internal static IEnumerable<(string, Func<Task>)> AccessCases() =>
    [
        Case("access.only-this-starts-token-or-its-cookie-signs-a-request-in", async () =>
        {
            var root = Temp("access-token");
            try
            {
                var access = NewAccess(root);
                var token = access.Token;
                Check(token.Length >= 40 && NewAccess(root).Token != token, "a long random token per start");
                var anonymous = await AccessAsync(access, "GET", "/api/network");
                Equal(401, anonymous.Status, "no token");
                Check(!anonymous.Passed, "nothing behind it runs");
                Check(anonymous.Headers.WWWAuthenticate.ToString().StartsWith("Bearer", StringComparison.Ordinal), "it asks for a bearer token");
                Equal("no-store", anonymous.Headers.CacheControl.ToString(), "not cached");
                Equal("unauthorized", JsonNode.Parse(anonymous.Body)!["error"]!["code"]!.GetValue<string>(), "a JSON error under /api");
                // The finding's attack: a write with no Origin header from another program on this computer.
                Check(!(await AccessAsync(access, "PUT", "/api/ui-state/x")).Passed, "a no-Origin write without the token");
                var page = await AccessAsync(access, "GET", "/");
                Equal(401, page.Status, "a page");
                Check(page.Headers.ContentType.ToString().StartsWith("text/plain", StringComparison.Ordinal), "the refusal is plain text: " + page.Headers.ContentType);
                Check(!(await AccessAsync(access, "GET", "/js/devices.js")).Passed, "a static file");
                Check(!(await AccessAsync(access, "GET", "/api/network", bearer: "Bearer " + token + "x")).Passed, "a wrong token");
                Check(!(await AccessAsync(access, "GET", "/api/network", bearer: "Basic " + token)).Passed, "another scheme");
                Check(!(await AccessAsync(access, "GET", "/api/network?token=" + token)).Passed, "the token in a URL");
                Check(!(await AccessAsync(access, "GET", "/api/network?access_token=" + token)).Passed, "the token in a URL, OAuth style");
                Check((await AccessAsync(access, "GET", "/api/network", bearer: "Bearer " + token)).Passed, "the bearer token");
                Check((await AccessAsync(access, "GET", "/api/network", bearer: "bearer " + token)).Passed, "the scheme in any case");
                Check((await AccessAsync(access, "GET", "/", cookie: "t-5181=" + token)).Passed, "the cookie for this port");
                Check(!(await AccessAsync(access, "GET", "/", cookie: "t-5182=" + token)).Passed, "the cookie for another port");
                Check(!(await AccessAsync(access, "GET", "/", cookie: "t-5181=" + token[..^1])).Passed, "a wrong cookie");
                Check(!(await AccessAsync(access, "GET", "/", cookie: "t-5181=" + NewAccess(root).Token)).Passed, "another start's cookie");
            }
            finally { Directory.Delete(root, recursive: true); }
        }),

        Case("access.a-launch-link-signs-in-once-and-expires", async () =>
        {
            var root = Temp("access-launch");
            try
            {
                var time = new ManualTime(DateTimeOffset.Parse("2026-12-17T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
                var access = NewAccess(root, time);
                var (code, expires) = access.IssueLaunchCode();
                Equal(time.Now + TimeSpan.FromMinutes(5), expires, "five minutes");
                Check(code != access.Token && !code.Contains(access.Token, StringComparison.Ordinal), "a launch code is not the token");
                var signed = await AccessAsync(access, "GET", "/devices?launch=" + code + "&tab=1");
                Equal(303, signed.Status, "the link redirects");
                Check(!signed.Passed, "and serves nothing itself");
                Equal("/devices?tab=1", signed.Headers.Location.ToString(), "to the same address without the code");
                var cookie = signed.Headers.SetCookie.ToString();
                Check(cookie.StartsWith("t-5181=" + access.Token + ";", StringComparison.Ordinal), "the cookie for this port holds the token: " + cookie);
                foreach (var flag in new[] { "path=/", "samesite=strict", "httponly" })
                    Check(cookie.Contains(flag, StringComparison.OrdinalIgnoreCase), $"{flag}: {cookie}");
                Check(!cookie.Contains("secure", StringComparison.OrdinalIgnoreCase), "plain HTTP has no Secure flag: " + cookie);
                Equal(401, (await AccessAsync(access, "GET", "/?launch=" + code)).Status, "a used link");
                Equal(303, (await AccessAsync(access, "GET", "/?launch=" + code, cookie: "t-5181=" + access.Token)).Status, "a used link while signed in still lands");

                var late = access.IssueLaunchCode().Code;
                time.Now += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
                Equal(401, (await AccessAsync(access, "GET", "/?launch=" + late)).Status, "an expired link");
                Equal(401, (await AccessAsync(access, "GET", "/?launch=nonsense")).Status, "a made-up code");
                Check(!(await AccessAsync(access, "POST", "/api/ui-state/x?launch=" + access.IssueLaunchCode().Code)).Passed, "a code signs in only by GET");

                Equal("/", (await AccessAsync(access, "GET", "//evil.example/x?launch=" + access.IssueLaunchCode().Code)).Headers.Location.ToString(),
                    "a path a browser would read as another host goes to the root");
                var backslash = (await AccessAsync(access, "GET", "/\\evil.example?launch=" + access.IssueLaunchCode().Code)).Headers.Location.ToString();
                Check(backslash.StartsWith('/') && !backslash.StartsWith("//", StringComparison.Ordinal) && !backslash.Contains('\\', StringComparison.Ordinal),
                    "a backslash path stays on this host: " + backslash);
                Check((await AccessAsync(access, "GET", "/?launch=" + access.IssueLaunchCode().Code, scheme: "https")).Headers.SetCookie.ToString()
                    .Contains("secure", StringComparison.OrdinalIgnoreCase), "over https the cookie is Secure");

                var first = access.IssueLaunchCode().Code;
                for (var more = 0; more < LocalAccess.MaxLaunchCodes; more++) access.IssueLaunchCode();
                Check(!access.RedeemLaunchCode(first), "at most 32 codes wait; the oldest goes first");

                Equal(401, (await AccessAsync(access, "POST", LocalAccess.LaunchLinkPath, cookie: "t-5181=" + access.Token)).Status, "a new link needs the bearer header, not the cookie");
                var minted = await AccessAsync(access, "POST", LocalAccess.LaunchLinkPath, bearer: "Bearer " + access.Token);
                Equal(200, minted.Status, "a new link");
                var url = JsonNode.Parse(minted.Body)!["url"]!.GetValue<string>();
                Check(url.StartsWith("http://127.0.0.1:5181/?launch=", StringComparison.Ordinal), "for this app: " + url);
                Equal(303, (await AccessAsync(access, "GET", new Uri(url).PathAndQuery)).Status, "it works");
            }
            finally { Directory.Delete(root, recursive: true); }
        }),

        Case("access.the-access-file-is-for-this-user-only-and-goes-at-stop", () =>
        {
            var root = Temp("access-file");
            try
            {
                var access = NewAccess(Path.Join(root, "data"));
                access.Publish(["http://127.0.0.1:5181"]);
                var file = access.Options.AccessFile;
                Check(OwnerOnly(file), "only this user can read the access file");
                var json = JsonNode.Parse(File.ReadAllText(file))!;
                Equal("http://127.0.0.1:5181", json["url"]!.GetValue<string>(), "the address");
                Equal(Environment.ProcessId, json["pid"]!.GetValue<int>(), "the process");
                Equal(access.Token, LocalAccess.ReadToken(file), "the token");
                Equal(access.Token, LocalAccess.ReadToken(file, Environment.ProcessId), "this process's token");
                Equal(null, LocalAccess.ReadToken(file, Environment.ProcessId + 1), "not another process's");
                Equal(null, LocalAccess.ReadToken(Path.Join(root, "none.json")), "no file");
                access.Publish(["http://127.0.0.1:5182"]);
                Equal("http://127.0.0.1:5182", JsonNode.Parse(File.ReadAllText(file))!["url"]!.GetValue<string>(), "a restart replaces it");
                Check(OwnerOnly(file), "still this user's only");
                Equal(0, Directory.GetFiles(Path.Join(root, "data"), "*.tmp").Length, "no temporary file is left");
                NewAccess(Path.Join(root, "data")).Unpublish();
                Check(File.Exists(file), "another start does not remove it");
                access.Unpublish();
                Check(!File.Exists(file), "its own start does");
            }
            finally { Directory.Delete(root, recursive: true); }
            return Task.CompletedTask;
        }),

        Case("access.an-app-bound-beyond-loopback-stops-and-a-loopback-one-prints-its-link", () =>
        {
            var root = Temp("access-service");
            try
            {
                foreach (var bound in new[] { new[] { "http://0.0.0.0:5181" }, ["http://[::]:5181"], ["http://127.0.0.1:5181", "http://192.168.1.20:5181"] })
                {
                    var errors = new List<string>();
                    var access = NewAccess(root, configure: options => options.PrintError = errors.Add);
                    var lifetime = new RecordingLifetime();
                    using var services = new ServiceCollection().AddSingleton<IHostApplicationLifetime>(lifetime).BuildServiceProvider();
                    new LocalAccessService(access, services).Announce(bound);
                    Check(access.BindingRefused && lifetime.Stopped, "it stops: " + string.Join(", ", bound));
                    Check(errors.Count == 1 && errors[0].Contains(bound[^1], StringComparison.Ordinal) && errors[0].Contains("not this computer", StringComparison.Ordinal),
                        "and says why: " + string.Join("\n", errors));
                    Check(!File.Exists(access.Options.AccessFile), "with no access file");
                }

                var printed = new List<string>();
                var opened = new List<string>();
                var loopback = NewAccess(root, configure: options => { options.Print = printed.Add; options.OpenBrowser = true; options.Browse = opened.Add; });
                using (var none = new ServiceCollection().BuildServiceProvider())
                {
                    var service = new LocalAccessService(loopback, none);
                    service.StartedAsync(CancellationToken.None).GetAwaiter().GetResult();
                    Check(printed.Count == 0, "no server, nothing to announce");
                    service.Announce(["http://127.0.0.1:5181"]);
                }
                Check(!loopback.BindingRefused && File.Exists(loopback.Options.AccessFile), "a loopback app publishes its access file");
                var link = printed.Select(line => Regex.Match(line, @"http://127\.0\.0\.1:5181/\?launch=([A-Za-z0-9_-]+)")).Single(match => match.Success);
                Check(printed.Any(line => line.Contains(loopback.Options.AccessFile, StringComparison.Ordinal)), "and says where scripts find the token");
                Check(!string.Join("\n", printed).Contains(loopback.Token, StringComparison.Ordinal), "but never prints the token");
                Equal(link.Value, opened.Single(), "--open opens the launch link");
                Check(loopback.RedeemLaunchCode(link.Groups[1].Value), "which works");

                var failures = new List<string>();
                var noBrowser = NewAccess(root, configure: options =>
                {
                    options.OpenBrowser = true;
                    options.Browse = _ => throw new Win32Exception("no browser here");
                    options.PrintError = failures.Add;
                });
                using (var none = new ServiceCollection().BuildServiceProvider())
                    new LocalAccessService(noBrowser, none).Announce(["http://localhost:5181"]);
                Check(failures.Single().Contains("open the link above", StringComparison.Ordinal), "no browser: the link is still printed");
                Throws<ArgumentException>(() => LocalAccess.OpenInBrowser("file:///C:/Windows/notepad.exe"), "only http and https are opened");
            }
            finally { Directory.Delete(root, recursive: true); }
            return Task.CompletedTask;
        }),

        Case("access.loopback-binding-refuses-every-other-address", () =>
        {
            foreach (var url in new[] { "http://127.0.0.1:1", "http://localhost:1", "https://LOCALHOST:1", "http://[::1]:1" })
                Check(LoopbackBinding.IsLoopbackUrl(url), url);
            foreach (var url in new[] { "http://0.0.0.0:1", "http://*:1", "http://+:1", "http://[::]:1", "http://192.168.1.2:1", "http://localhost.evil.example:1",
                         "ftp://127.0.0.1:1", "127.0.0.1:1", "" })
                Check(!LoopbackBinding.IsLoopbackUrl(url), url);
            IConfiguration Settings(params (string Key, string Value)[] pairs) =>
                new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(pair => KeyValuePair.Create(pair.Key, (string?)pair.Value))).Build();
            LoopbackBinding.CheckConfiguration(Settings(("urls", "http://127.0.0.1:1;http://localhost:2"), ("Kestrel:Endpoints:Web:Url", "http://[::1]:3")));
            var endpoint = Throws<InvalidOperationException>(() => LoopbackBinding.CheckConfiguration(Settings(("Kestrel:Endpoints:Web:Url", "http://0.0.0.0:1"))),
                "an endpoint beyond loopback");
            Check(endpoint.Message.StartsWith("Kestrel:Endpoints:Web:Url \"http://0.0.0.0:1\" is not this computer", StringComparison.Ordinal), endpoint.Message);
            Throws<InvalidOperationException>(() => LoopbackBinding.CheckConfiguration(Settings(("urls", "http://127.0.0.1:1;http://+:2"))), "one of several urls");
            Equal("http://0.0.0.0:1", string.Join(",", LoopbackBinding.NotLoopback(["http://127.0.0.1:1", "http://0.0.0.0:1"])), "what was bound beyond loopback");

            var (open, rest) = LocalAccessOptions.TakeOpenSwitch(["--open", "--urls", "http://127.0.0.1:1"]);
            Check(open && rest.SequenceEqual(["--urls", "http://127.0.0.1:1"]), "--open is taken out before ASP.NET reads the rest");
            Check(!LocalAccessOptions.TakeOpenSwitch(["--open=false"]).Open && LocalAccessOptions.TakeOpenSwitch(["--open=true"]).Open, "--open=true|false");
            Throws<ArgumentException>(() => LocalAccessOptions.TakeOpenSwitch(["--open=maybe"]), "--open=maybe");
            return Task.CompletedTask;
        }),

        Case("access.guard-narrows-scripts-to-the-apps-folders", async () =>
        {
            const string policy = "default-src 'self'; script-src 'self'; style-src 'self'";
            Equal("default-src 'self'; script-src http://127.0.0.1:5181/js/ http://127.0.0.1:5181/_content/x/js/; style-src 'self'",
                HostGuardOptions.ScopeScripts(policy, "http://127.0.0.1:5181", ["/js/", "/_content/x/js/"]), "script-src names the folders");
            Equal(policy, HostGuardOptions.ScopeScripts(policy, "http://[::1]:5181", ["/js/"]), "an IPv6 host keeps 'self' (a policy cannot name it)");
            Equal(policy, HostGuardOptions.ScopeScripts(policy, "http://127.0.0.1:5181", []), "no folders, no change");
            Equal("default-src 'none'; script-src http://localhost/js/", HostGuardOptions.ScopeScripts("default-src 'none'", "http://localhost", ["/js/"]),
                "a policy without script-src gets one");
            var guard = new HostGuardOptions { ContentSecurityPolicy = HostGuardOptions.DefaultContentSecurityPolicy, ScriptPaths = ["/js/"] };
            var page = await GuardResponseAsync(guard, "GET", "localhost:5181");
            var sent = page.Headers.ContentSecurityPolicy.ToString();
            Check(sent.Contains("script-src http://localhost:5181/js/;", StringComparison.Ordinal) && !sent.Contains("script-src 'self'", StringComparison.Ordinal),
                "the guard sends the narrowed policy for the request's host: " + sent);
            foreach (var bad in new[] { "js/", "/a b/", "/a;b/" })
                Throws<ArgumentException>(() => new HostGuard(_ => Task.CompletedTask, Options.Create(new HostGuardOptions { ScriptPaths = [bad] })), bad);
        }),

        Case("hub.access-needs-the-token-and-the-launch-link-signs-in-once", async () =>
        {
            await using var hub = await Hub.StartAsync("access");
            var origin = hub.Base.GetLeftPart(UriPartial.Authority);
            using (var anonymous = hub.NewClient(signedIn: false))
            {
                foreach (var path in new[] { "/api/network", "/", "/devices", "/js/devices.js", "/api/devices/local/v1/device" })
                    Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode, path + " without the token");
                // The finding's attack: a same-computer program writes with no Origin header.
                using var write = await anonymous.PutAsync("/api/ui-state/x", new StringContent("{\"value\":1}", Encoding.UTF8, "application/json"));
                Equal(HttpStatusCode.Unauthorized, write.StatusCode, "a no-Origin write without the token");
                Equal("unauthorized", JsonNode.Parse(await write.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>(), "code");
                anonymous.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", hub.Token);
                Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/network")).StatusCode, "the device's token is not the hub's");
            }
            Check(OwnerOnly(hub.AccessFile), "only this user can read the access file");
            Equal(origin, JsonNode.Parse(File.ReadAllText(hub.AccessFile))!["url"]!.GetValue<string>(), "the access file names the address");

            Match link = Match.Empty;
            await WaitUntilAsync(() => Task.FromResult((link = Regex.Match(hub.Log, Regex.Escape(origin) + @"/\?launch=[A-Za-z0-9_-]+")).Success), "the hub prints its link");
            Check(!hub.Log.Contains(hub.AccessToken, StringComparison.Ordinal), "the hub never prints its token");
            var cookies = new CookieContainer();
            using var browser = hub.NewClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }, signedIn: false);
            using (var landed = await browser.GetAsync(link.Value))
            {
                Equal(HttpStatusCode.SeeOther, landed.StatusCode, "the launch link redirects");
                Equal("/", landed.Headers.Location?.OriginalString, "to the clean address");
                var cookie = string.Join("; ", landed.Headers.GetValues("Set-Cookie"));
                Check(cookie.StartsWith($"pisharp-hub-{hub.Base.Port}=", StringComparison.Ordinal) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                    cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), "an HttpOnly, SameSite=Strict cookie for this port: " + cookie);
            }
            Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/network")).StatusCode, "the cookie signs the browser in");
            Equal(HttpStatusCode.OK, (await browser.GetAsync("/devices")).StatusCode, "pages too");
            using (var foreign = new HttpRequestMessage(HttpMethod.Put, "/api/ui-state/x") { Content = new StringContent("{\"value\":1}", Encoding.UTF8, "application/json") })
            {
                foreign.Headers.Add("Origin", "http://evil.example");
                Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(foreign)).StatusCode, "the guard still refuses a cross-origin write first");
            }
            using (var again = hub.NewClient(new HttpClientHandler { AllowAutoRedirect = false }, signedIn: false))
                Equal(HttpStatusCode.Unauthorized, (await again.GetAsync(link.Value)).StatusCode, "the link works once");
            Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync(PiSharp.Web.Common.LocalAccess.LaunchLinkPath, null)).StatusCode,
                "the cookie cannot mint a link");
            using var minted = await hub.Http.PostAsync(new Uri(hub.Base, PiSharp.Web.Common.LocalAccess.LaunchLinkPath), null);
            var url = JsonNode.Parse(await minted.Content.ReadAsStringAsync())!["url"]!.GetValue<string>();
            Check(url.StartsWith(origin + "/?launch=", StringComparison.Ordinal), "the token mints a new link: " + url);
            using (var other = hub.NewClient(new HttpClientHandler { AllowAutoRedirect = false }, signedIn: false))
            using (var landed = await other.GetAsync(url.Replace("/?launch=", "/executions?launch=", StringComparison.Ordinal)))
                Equal("/executions", landed.Headers.Location?.OriginalString, "on any page");
        }),

        Case("hub.a-device-address-change-drops-its-stored-token", async () =>
        {
            await using var hub = await Hub.StartAsync("token-drop");
            var (catcher, catcherUrl, seen) = await FakeDeviceAsync(await DeviceDescriptionAsync(hub));
            try
            {
                bool Leaked() { lock (seen) return seen.Any(header => header.Contains(hub.Token, StringComparison.Ordinal)); }
                Equal(200, (await hub.Post("/api/devices", new JsonObject { ["id"] = "second", ["url"] = hub.DeviceUrl.ToString(), ["token"] = hub.Token })).Status, "added");
                var moved = await hub.SendAsync(HttpMethod.Patch, "/api/devices/second", new JsonObject { ["url"] = catcherUrl.ToString() });
                Equal(200, moved.Status, "a new address: " + moved.Text);
                Equal(false, NetworkDevice((await hub.Get("/api/network")).Body!, "second")!["hasToken"]!.GetValue<bool>(), "the stored token is dropped");
                Equal(401, (await hub.Get("/api/devices/second/v1/device")).Status, "the proxy has no token to send");
                await Task.Delay(1500);
                Check(!Leaked(), "the token never reaches the new address");
                var back = await hub.SendAsync(HttpMethod.Patch, "/api/devices/second", new JsonObject { ["url"] = hub.DeviceUrl.ToString(), ["token"] = hub.Token });
                Equal(200, back.Status, "a new address with its token, checked there: " + back.Text);
                Equal(true, NetworkDevice((await hub.Get("/api/network")).Body!, "second")!["hasToken"]!.GetValue<bool>(), "stored");
                var same = await hub.SendAsync(HttpMethod.Patch, "/api/devices/second", new JsonObject { ["url"] = hub.DeviceUrl.ToString() });
                Equal(200, same.Status, "the same address");
                Equal(true, NetworkDevice((await hub.Get("/api/network")).Body!, "second")!["hasToken"]!.GetValue<bool>(), "the same address keeps the token");

                var here = $"devices:\n  vm-3:\n    url: {hub.DeviceUrl}\n";
                Equal(200, (await hub.Post("/api/devices/import", new JsonObject { ["yaml"] = here, ["apply"] = true })).Status, "imported");
                Equal(200, (await hub.SendAsync(HttpMethod.Patch, "/api/devices/vm-3", new JsonObject { ["token"] = hub.Token })).Status, "its token entered");
                Equal(true, NetworkDevice((await hub.Get("/api/network")).Body!, "vm-3")!["hasToken"]!.GetValue<bool>(), "stored");
                Equal(200, (await hub.Post("/api/devices/import", new JsonObject { ["yaml"] = here, ["apply"] = true })).Status, "the same file again");
                Equal(true, NetworkDevice((await hub.Get("/api/network")).Body!, "vm-3")!["hasToken"]!.GetValue<bool>(), "the same address keeps the token");
                var there = $"devices:\n  vm-3:\n    url: {catcherUrl}\n";
                var preview = await hub.Post("/api/devices/import", new JsonObject { ["yaml"] = there, ["apply"] = false });
                Equal("update", preview.Body!["devices"]![0]!["result"]!.GetValue<string>(), "a moved device");
                Equal(200, (await hub.Post("/api/devices/import", new JsonObject { ["yaml"] = there, ["apply"] = true })).Status, "imported again");
                Equal(false, NetworkDevice((await hub.Get("/api/network")).Body!, "vm-3")!["hasToken"]!.GetValue<bool>(), "an import that moves a device drops its token");
                await Task.Delay(1500);
                Check(!Leaked(), "the token never reaches the imported address either");
            }
            finally
            {
                await catcher.StopAsync();
                await catcher.DisposeAsync();
            }
        }),

        Case("hub.proxy-passes-only-json-and-text-and-exports-download", async () =>
        {
            await using var hub = await Hub.StartAsync("proxy-types");
            var (fake, fakeUrl, _) = await FakeDeviceAsync(await DeviceDescriptionAsync(hub), app =>
            {
                app.MapGet("/v1/page", () => Results.Text("<script src=\"/api/devices/fake/v1/script\"></script>", "text/html"));
                app.MapGet("/v1/script", () => Results.Text("alert(1)", "application/javascript"));
                app.MapGet("/v1/svg", () => Results.Text("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "image/svg+xml"));
                app.MapGet("/v1/data", () => Results.Text("{\"ok\":true}", "application/json"));
                app.MapGet("/v1/problem", () => Results.Text("{\"title\":\"x\"}", "application/problem+json"));
                app.MapGet("/v1/note", () => Results.Text("<b>hello</b>", "text/plain"));
                app.MapGet("/v1/untyped", async (HttpContext http) => await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{}")));
                app.MapGet("/v1/things/a/export", (HttpContext http) =>
                {
                    http.Response.Headers.ContentDisposition = "inline; filename=\"../..\\\\evil page.html\"";
                    return Results.Text("{}", "application/json");
                });
                app.MapGet("/v1/things/b/export", () => Results.Text("notes", "text/plain"));
            });
            try
            {
                var added = await hub.Post("/api/devices", new JsonObject { ["id"] = "fake", ["url"] = fakeUrl.ToString(), ["token"] = "dpi_" + new string('f', 43) });
                Equal(200, added.Status, "the stand-in device: " + added.Text);
                async Task<HttpResponseMessage> Proxied(string path) => await hub.Http.GetAsync(new Uri(hub.Base, "/api/devices/fake/v1/" + path));
                foreach (var (path, type) in new[] { ("page", "text/html"), ("script", "application/javascript"), ("svg", "image/svg+xml") })
                {
                    using var refused = await Proxied(path);
                    Equal(HttpStatusCode.BadGateway, refused.StatusCode, $"{type} is not passed on");
                    Equal("application/json", refused.Content.Headers.ContentType?.MediaType, $"{type}: a JSON error instead");
                    var body = await refused.Content.ReadAsStringAsync();
                    Equal("unsupported", JsonNode.Parse(body)!["error"]!["code"]!.GetValue<string>(), $"{type}: code");
                    Check(!body.Contains("alert", StringComparison.Ordinal), $"{type}: none of the device's answer");
                    Equal("nosniff", string.Join("", refused.Headers.GetValues("X-Content-Type-Options")), $"{type}: nosniff");
                }
                foreach (var (path, type) in new[] { ("data", "application/json"), ("problem", "application/json"), ("untyped", "application/json"), ("note", "text/plain") })
                {
                    using var passed = await Proxied(path);
                    Equal(HttpStatusCode.OK, passed.StatusCode, path);
                    Equal(type, passed.Content.Headers.ContentType?.MediaType, path + "'s type");
                    Equal("nosniff", string.Join("", passed.Headers.GetValues("X-Content-Type-Options")), path + ": nosniff");
                    var policy = string.Join("", passed.Headers.GetValues("Content-Security-Policy"));
                    Check(policy.StartsWith("sandbox", StringComparison.Ordinal) && policy.Contains("default-src 'none'", StringComparison.Ordinal),
                        path + ": a sandbox policy, not the hub's: " + policy);
                    Check(passed.Content.Headers.ContentDisposition is null, path + ": not an export");
                }
                using (var named = await Proxied("things/a/export"))
                {
                    Equal("attachment", named.Content.Headers.ContentDisposition?.DispositionType, "an export downloads");
                    Equal("evilpage.html", named.Content.Headers.ContentDisposition?.FileName?.Trim('"'), "under a plain file name");
                }
                using (var unnamed = await Proxied("things/b/export"))
                {
                    Equal("attachment", unnamed.Content.Headers.ContentDisposition?.DispositionType, "an export with no name downloads too");
                    Equal("export.txt", unnamed.Content.Headers.ContentDisposition?.FileName?.Trim('"'), "a text export");
                }
                var home = string.Join("", (await hub.Http.GetAsync(hub.Base)).Headers.GetValues("Content-Security-Policy"));
                var scripts = Regex.Match(home, "script-src ([^;]*)").Groups[1].Value;
                Check(!scripts.Contains("'self'", StringComparison.Ordinal) && !scripts.Contains("/api/", StringComparison.Ordinal) && scripts.Contains("/js/", StringComparison.Ordinal),
                    "the hub's pages load scripts only from its script folders: " + scripts);
            }
            finally
            {
                await fake.StopAsync();
                await fake.DisposeAsync();
            }
        }),

        Case("hub.listens-only-on-this-computer", async () =>
        {
            var root = Temp("hub-binding");
            try
            {
                var data = "--Hub:DataDirectory=" + Path.Join(root, "hub");
                var port = FreePort();
                var urls = await Hub.RunToExitAsync(["--urls", $"http://0.0.0.0:{port}", data]);
                Equal(2, urls.ExitCode, "a non-loopback --urls: " + urls.Output);
                Check(urls.Output.Contains($"PiSharp Durable Web: --urls \"http://0.0.0.0:{port}\" is not this computer", StringComparison.Ordinal), "it says why: " + urls.Output);
                Check(!urls.Output.Contains("Unhandled exception", StringComparison.Ordinal), "without a stack trace: " + urls.Output);
                var endpoint = await Hub.RunToExitAsync([$"--Kestrel:Endpoints:Web:Url=http://0.0.0.0:{port}", data]);
                Equal(2, endpoint.ExitCode, "a Kestrel endpoint beyond loopback: " + endpoint.Output);
                Check(endpoint.Output.Contains("Kestrel:Endpoints:Web:Url \"http://0.0.0.0:", StringComparison.Ordinal), "it says why: " + endpoint.Output);
                var environment = await Hub.RunToExitAsync([data], new Dictionary<string, string> { ["Kestrel__Endpoints__Web__Url"] = $"http://+:{port}" });
                Equal(2, environment.ExitCode, "an endpoint from the environment: " + environment.Output);
                var open = await Hub.RunToExitAsync(["--open=maybe", data]);
                Equal(2, open.ExitCode, "a bad --open: " + open.Output);
                Check(!File.Exists(Path.Join(root, "hub", "access.json")), "nothing listened, so no access file");
            }
            finally { Directory.Delete(root, recursive: true); }
        }),
    ];
}
