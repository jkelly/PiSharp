using System.Text.Json.Nodes;

// Decision 0020 (docs/desktop-host-api.md, section 5.3, "Sign-in"): OAuth sign-in for HTTP MCP servers against OAuthFake. The browser is
// played by a GET of the authorization URL (the fake approves at once and redirects to the host's loopback callback) and a GET of that
// redirect; the pasted-URL path posts the redirect to the host instead.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> OAuthCases()
    {
        yield return Case("mcp.oauth-sign-in-refresh-and-sign-out", async () =>
        {
            await using var fake = await OAuthFake.StartAsync();
            await using var app = await HostApp.StartAsync("mcp-oauth");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "web", ["scope"] = "user", ["config"] = new JsonObject { ["url"] = fake.McpUrl },
            });
            // A server connects when a session uses it or on a restart.
            Equal("needs-auth", (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/restart"))["state"]!, "the server needs a sign-in");
            var before = await ServerAsync(app, "web");
            Equal("oauth", (string?)before["auth"], "auth");
            Equal(false, (bool?)before["signedIn"], "not signed in");
            Check(((string?)before["error"] ?? "").Contains("Sign in", StringComparison.Ordinal), "the error says to sign in: " + before["error"]);

            // The browser sign-in: the host listens on its loopback callback.
            var started = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/sign-in")).AsObject();
            Equal("pending", (string)started["state"]!, "pending");
            var url = (string)started["url"]!;
            Check(url.StartsWith(fake.Base + "/authorize?", StringComparison.Ordinal), "the authorization URL: " + url);
            var callback = await AuthorizeAsync(url);
            Check(callback.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "a loopback redirect: " + callback);
            using (var browser = new HttpClient())
                Equal(true, (await browser.GetAsync(callback)).IsSuccessStatusCode, "the callback page");
            await WaitSignInAsync(app, (string)started["id"]!, "done");
            await WaitConnectedAsync(app, "web");
            var after = await ServerAsync(app, "web");
            Equal(true, (bool?)after["signedIn"], "signed in");
            Check(after["tools"]!.AsArray().Any(tool => (string)tool!["name"]! == "whoami"), "the server's tools are listed");
            Equal(1, fake.Registrations, "one dynamic client registration");
            var stored = Path.Join(app.Data, "mcp-auth.dat");
            Check(File.Exists(stored), "tokens are stored");
            Check(!File.ReadAllText(stored).Contains("access-", StringComparison.Ordinal), "the stored tokens are protected");

            // An access token the server no longer takes is refreshed with the stored refresh token, without the browser.
            fake.ExpireAccessTokens();
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/restart");
            await WaitConnectedAsync(app, "web");
            Equal(1, fake.RefreshGrants, "one refresh");

            // Sign out: the tokens go and the server needs a sign-in again.
            var signedOut = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/sign-out")).AsObject();
            Equal(false, (bool?)signedOut["signedIn"], "signed out");
            await WaitUntilAsync(async () => (string)(await ServerAsync(app, "web"))["state"]! == "needs-auth", "needs a sign-in after signing out");

            // The pasted redirect URL, for a browser that can't reach the loopback.
            var again = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/sign-in")).AsObject();
            var redirect = await AuthorizeAsync((string)again["url"]!);
            Equal(400, (await app.SendAsync(HttpMethod.Post, $"/v1/desk/mcp/sign-ins/{again["id"]}/redirect", new JsonObject())).Status, "url is required");
            var pasted = (await app.Expect(200, HttpMethod.Post, $"/v1/desk/mcp/sign-ins/{again["id"]}/redirect", new JsonObject { ["url"] = redirect })).AsObject();
            Equal("done", (string)pasted["state"]!, "the pasted redirect signs in");
            await WaitConnectedAsync(app, "web");

            // Removing the server forgets its tokens: added again, it needs a sign-in.
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/mcp/servers/web")).Status, "remove");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "web", ["scope"] = "user", ["config"] = new JsonObject { ["url"] = fake.McpUrl },
            });
            Equal(false, (bool?)(await ServerAsync(app, "web"))["signedIn"], "a re-added server is not signed in");
            Equal("needs-auth", (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/restart"))["state"]!, "a re-added server signs in again");
        });

        yield return Case("mcp.oauth-cancel-and-not-oauth", async () =>
        {
            await using var fake = await OAuthFake.StartAsync();
            await using var app = await HostApp.StartAsync("mcp-oauth-cancel");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "web", ["scope"] = "user", ["config"] = new JsonObject { ["url"] = fake.McpUrl },
            });
            var first = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/sign-in")).AsObject();
            // Starting again cancels the first sign-in.
            var second = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/web/sign-in")).AsObject();
            await WaitSignInAsync(app, (string)first["id"]!, "cancelled");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, $"/v1/desk/mcp/sign-ins/{second["id"]}")).Status, "cancel");
            Equal("cancelled", (string)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/mcp/sign-ins/{second["id"]}"))["state"]!, "cancelled");
            Equal(409, (await app.SendAsync(HttpMethod.Post, $"/v1/desk/mcp/sign-ins/{second["id"]}/redirect", new JsonObject { ["url"] = "http://127.0.0.1:1/callback" })).Status,
                "an ended sign-in takes no redirect");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/mcp/sign-ins/si_missing")).Status, "an unknown sign-in");
            Equal(false, (bool?)(await ServerAsync(app, "web"))["signedIn"], "still not signed in");

            // A server with its own Authorization header, and a stdio server, don't sign in with OAuth.
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "keyed", ["scope"] = "user",
                ["config"] = new JsonObject { ["url"] = fake.McpUrl, ["headers"] = new JsonObject { ["Authorization"] = "Bearer x" } },
            });
            Equal(null, (string?)(await ServerAsync(app, "keyed"))["auth"], "no OAuth with an Authorization header");
            Equal("•••", (string)(await ServerAsync(app, "keyed"))["config"]!["headers"]!["Authorization"]!, "the header is masked");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers/keyed/sign-in")).Status, "no sign-in with an Authorization header");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject { ["name"] = "local", ["scope"] = "user", ["config"] = FixtureConfig() });
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers/local/sign-in")).Status, "no sign-in for a stdio server");
            Equal(404, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers/missing/sign-in")).Status, "an unknown server");

            // A configured client secret is masked, and a masked value keeps the stored one.
            var withSecret = new JsonObject { ["url"] = fake.McpUrl, ["oauth"] = new JsonObject { ["clientId"] = "fixed", ["clientSecret"] = "hidden-value" } };
            var put = (await app.Expect(200, HttpMethod.Put, "/v1/desk/mcp/servers/web", new JsonObject { ["config"] = withSecret })).AsObject();
            Equal("•••", (string)put["config"]!["oauth"]!["clientSecret"]!, "the client secret is masked");
            Equal("fixed", (string)put["config"]!["oauth"]!["clientId"]!, "the client id is shown");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/mcp/servers/web", new JsonObject { ["config"] = put["config"]!.DeepClone() });
            Check(File.ReadAllText(Path.Join(app.Data, "mcp.json")).Contains("hidden-value", StringComparison.Ordinal), "the masked secret kept its value");
        });
    }

    /// <summary>The browser's visit to the authorization URL: the fake approves and redirects; returns where it redirects to.</summary>
    private static async Task<string> AuthorizeAsync(string url)
    {
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await browser.GetAsync(url);
        Equal(302, (int)response.StatusCode, "the authorization server redirects");
        return response.Headers.Location!.ToString();
    }

    private static Task WaitSignInAsync(HostApp app, string id, string state) =>
        WaitUntilAsync(async () => (string)(await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/sign-ins/" + id))["state"]! == state,
            $"the sign-in is {state}", TimeSpan.FromSeconds(60));
}
