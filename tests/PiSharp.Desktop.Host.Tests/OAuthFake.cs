using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// Decision 0020 (docs/desktop-host-api.md, section 5.3, "Sign-in"): a streamable-HTTP MCP server protected by its own OAuth authorization
// server, on 127.0.0.1 in the test process. It answers 401 with a resource_metadata challenge without a token, serves RFC 9728 and
// RFC 8414 metadata, registers clients dynamically (RFC 7591), approves every authorization request at once (the "browser" step is a GET
// of the authorization URL, which redirects to the host's loopback callback), checks PKCE, and issues access and refresh tokens.
internal sealed class OAuthFake : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, (string Challenge, string RedirectUri)> codes = new();
    private readonly ConcurrentDictionary<string, bool> accessTokens = new();
    private readonly ConcurrentDictionary<string, bool> refreshTokens = new();
    private int issued;

    private OAuthFake(WebApplication app) => this.app = app;

    public string Base { get; private set; } = "";
    public string McpUrl => Base + "/mcp";
    public int Registrations;
    public int RefreshGrants;
    public int ToolCalls;

    /// <summary>Withdraws every access token, so the next request must refresh.</summary>
    public void ExpireAccessTokens() => accessTokens.Clear();

    public static async Task<OAuthFake> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var fake = new OAuthFake(app);
        fake.Map();
        await app.StartAsync();
        fake.Base = app.Urls.Single().TrimEnd('/');
        return fake;
    }

    private void Map()
    {
        app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Json(new JsonObject
        {
            ["resource"] = McpUrl, ["authorization_servers"] = new JsonArray(Base),
        }));
        app.MapGet("/.well-known/oauth-protected-resource", () => Json(new JsonObject
        {
            ["resource"] = McpUrl, ["authorization_servers"] = new JsonArray(Base),
        }));
        app.MapGet("/.well-known/oauth-authorization-server", () => Json(new JsonObject
        {
            ["issuer"] = Base,
            ["authorization_endpoint"] = Base + "/authorize",
            ["token_endpoint"] = Base + "/token",
            ["registration_endpoint"] = Base + "/register",
            ["response_types_supported"] = new JsonArray("code"),
            ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
        }));
        app.MapPost("/register", async (HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            Interlocked.Increment(ref Registrations);
            body["client_id"] = "client-" + Registrations;
            body["token_endpoint_auth_method"] = "none";
            return Results.Text(body.ToJsonString(), "application/json", statusCode: 201);
        });
        app.MapGet("/authorize", (HttpContext http) =>
        {
            var query = http.Request.Query;
            var code = "code-" + Interlocked.Increment(ref issued);
            codes[code] = (query["code_challenge"].ToString(), query["redirect_uri"].ToString());
            var target = query["redirect_uri"] + "?code=" + Uri.EscapeDataString(code) + "&state=" + Uri.EscapeDataString(query["state"].ToString());
            return Results.Redirect(target);
        });
        app.MapPost("/token", async (HttpContext http) =>
        {
            var form = await http.Request.ReadFormAsync();
            var grant = form["grant_type"].ToString();
            if (grant == "authorization_code")
            {
                if (!codes.TryRemove(form["code"].ToString(), out var stored)) return Error("invalid_grant");
                var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                if (challenge != stored.Challenge || form["redirect_uri"].ToString() != stored.RedirectUri) return Error("invalid_grant");
            }
            else if (grant == "refresh_token")
            {
                if (!refreshTokens.TryRemove(form["refresh_token"].ToString(), out _)) return Error("invalid_grant");
                Interlocked.Increment(ref RefreshGrants);
            }
            else return Error("unsupported_grant_type");
            var n = Interlocked.Increment(ref issued);
            var access = "access-" + n;
            var refresh = "refresh-" + n;
            accessTokens[access] = true;
            refreshTokens[refresh] = true;
            return Json(new JsonObject { ["access_token"] = access, ["token_type"] = "Bearer", ["expires_in"] = 3600, ["refresh_token"] = refresh });
        });
        app.MapMethods("/mcp", ["GET", "DELETE"], () => Results.StatusCode(405));
        app.MapPost("/mcp", async (HttpContext http) =>
        {
            var authorization = http.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) || !accessTokens.ContainsKey(authorization["Bearer ".Length..]))
            {
                http.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Base}/.well-known/oauth-protected-resource/mcp\"";
                return Results.StatusCode(401);
            }
            var message = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            var method = (string?)message["method"];
            if (message["id"] is not { } id) return Results.StatusCode(202);
            JsonNode result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = message["params"]?["protocolVersion"]?.DeepClone() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "oauth-fake", ["version"] = "1.0.0" },
                },
                "tools/list" => new JsonObject
                {
                    ["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "whoami", ["description"] = "Says who signed in.",
                        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    }),
                },
                "tools/call" => Call(),
                _ => new JsonObject(),
            };
            return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
        });
    }

    private JsonObject Call()
    {
        Interlocked.Increment(ref ToolCalls);
        return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "signed in through OAuth" }) };
    }

    private static IResult Json(JsonObject value) => Results.Text(value.ToJsonString(), "application/json");

    private static IResult Error(string code) => Results.Text(new JsonObject { ["error"] = code }.ToJsonString(), "application/json", statusCode: 400);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
