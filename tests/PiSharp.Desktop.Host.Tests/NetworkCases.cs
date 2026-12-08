using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// Desktop Host integration tests for Networked PiSharp Instances (docs/desktop-host-api.md, section 9):
// - Real two-host pinned-TLS HTTPS pairing handshake (bad code rejected, wrong cert fingerprint rejected, valid pair succeeds)
// - Scoped inbound authorization (root-only routes like /v1/desk/stop reject peer tokens with 401)
// - Multi-host HTTP proxy (/v1/desk/network/peers/{id}/proxy/*)
// - Shared remote GPU pool: Host A lists peer-<slug>/<modelId> in /v1/desk/models and streams a real turn over pinned HTTPS
//   triggering on-demand auto-load on Host B's LocalLlamaManager
// - Agent-to-agent peer_* tools (peer_list auto-allowed, peer_start_thread asks by default, runs automatically once autoAllowDelegation=true)
// - Client revocation immediately blocks further peer requests
// - Headless `pisharp durable serve` (DurableDeviceServer without /v1/desk) manual attach + Desk API adapter
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> NetworkCases()
    {
        yield return Case("network.two-hosts-pair-proxy-remote-gpu-and-delegation", async () =>
        {
            var dir = Temp("net-two-hosts");
            var fakeGpuPath = WriteFakeGpuConfig(dir, totalMiB: 24576, usedMiB: 2048);
            var modelPath = Path.Join(dir, "Workstation-Qwen3-Q4_K_M.gguf");
            WriteSyntheticGguf(modelPath, "Workstation Qwen3", "qwen3", fileType: 15, blockCount: 64, contextLength: 131072,
                headCount: 32, headCountKv: 8, keyLength: 128, valueLength: 128, chatTemplate: "{{ messages }}");

            // Host B: GPU workstation listening on ephemeral loopback HTTPS (--network-enabled --bind 127.0.0.1 --https-port 0).
            var envB = new Dictionary<string, string> { ["PISHARP_DESKTOP_LLAMA_FAKE"] = fakeGpuPath };
            await using var hostB = await HostApp.StartAsync("net-host-b",
                extra: ["--network-enabled", "--bind", "127.0.0.1", "--https-port", "0"], environment: envB);

            // Configure a local GGUF model + a project on Host B.
            await SaveModelAsync(hostB, "ws-qwen3", "Workstation Qwen3", modelPath, contextSize: 32768, reasoning: false);
            var projectB = await hostB.ProjectAsync();

            // Verify Host B is listening on HTTPS with a SHA-256 fingerprint.
            var netB = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network")).AsObject();
            Equal(true, (bool)netB["listening"]!, "Host B HTTPS listener is active");
            var httpsUrlB = (string)netB["boundHttpsUrl"]!;
            var fpB = (string)netB["certFingerprint"]!;
            Check(httpsUrlB.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && fpB.Length > 40, $"Host B HTTPS={httpsUrlB}, FP={fpB}");

            // Start Host A (laptop without local GPU models).
            await using var hostA = await HostApp.StartAsync("net-host-a");
            var projectA = await hostA.ProjectAsync();

            // 1. Open pairing offer on Host B.
            var offer = (await hostB.Expect(200, HttpMethod.Post, "/v1/desk/network/pair/start", new JsonObject
            {
                ["scopes"] = new JsonArray("observe", "control", "delegate", "gpu"),
            })).AsObject();
            var code = (string)offer["code"]!;
            var pairString = (string)offer["pairString"]!;
            Equal(6, code.Length, "6-digit pairing code");
            Check(pairString.StartsWith("pisharp-pair://", StringComparison.Ordinal), "pairString format: " + pairString);

            // 2. Mismatched TLS fingerprint MUST be rejected!
            var badFp = await hostA.SendAsync(HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject
            {
                ["url"] = httpsUrlB,
                ["code"] = code,
                ["certFingerprint"] = "00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00",
            });
            Check(badFp.Status is >= 400 and < 600, "mismatched pinned TLS fingerprint rejected");

            // 3. Wrong 6-digit pairing code MUST fail with 401!
            var wrongCode = code == "000000" ? "111111" : "000000";
            var badCode = await hostA.SendAsync(HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject
            {
                ["url"] = httpsUrlB,
                ["code"] = wrongCode,
                ["certFingerprint"] = fpB,
            });
            Equal(401, badCode.Status, "wrong pairing code returns 401");

            // 4. Valid pairing using Host B's pairString succeeds over pinned TLS!
            var paired = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject
            {
                ["pairString"] = pairString,
                ["name"] = "Workstation",
                ["useRemoteGpuModels"] = true,
                ["autoAllowDelegation"] = false,
            })).AsObject();
            var peerId = (string)paired["id"]!;
            var peerSlug = (string)paired["slug"]!;
            Equal("desktop-host", (string)paired["kind"]!, "detected desktop-host peer");
            Equal(true, (bool)paired["status"]!["online"]!, "peer online right after pairing");
            Equal(1, paired["status"]!["localModels"]!.AsArray().Count, "discovered Host B local GGUF model");

            // 5. Host A's /v1/desk/models now exposes peer-<slug>/ws-qwen3 (Remote GPU · Workstation)!
            var modelsA = (await hostA.Expect(200, HttpMethod.Get, "/v1/desk/models")).AsObject();
            var remoteProviderId = "peer-" + peerSlug;
            var remoteProv = modelsA["providers"]!.AsArray().OfType<JsonObject>()
                .FirstOrDefault(p => (string?)p["id"] == remoteProviderId);
            Check(remoteProv is not null, "Host A exposes Remote GPU provider " + remoteProviderId);
            Equal(true, (bool)remoteProv!["connected"]!, "remote GPU provider is connected");
            Equal("ws-qwen3", (string)remoteProv["models"]![0]!["id"]!, "remote GGUF model listed");

            // 6. End-to-end Remote GPU inference: thread on Host A streams from Host B's LocalLlamaManager over pinned HTTPS!
            var gpuThread = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)projectA["id"]!,
                ["model"] = new JsonObject { ["provider"] = remoteProviderId, ["modelId"] = "ws-qwen3" },
                ["name"] = "Remote GPU Chat",
            })).AsObject();
            var gpuSessionId = (string)gpuThread["sessionId"]!;
            await hostA.Expect(200, HttpMethod.Post, $"/v1/sessions/{gpuSessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "Run on Workstation GPU",
                ["requestId"] = "remote-gpu-1",
                ["waitMs"] = 20000,
            });
            var gpuTranscript = (await hostA.Get($"/v1/sessions/{gpuSessionId}/agents/1/transcript")).Text;
            Check(gpuTranscript.Contains("Hello from fake ws-qwen3", StringComparison.Ordinal), "streamed real reply from Host B GPU: " + gpuTranscript);
            var snapB = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("loaded", ModelState(snapB, "ws-qwen3"), "Host B auto-loaded ws-qwen3 on demand for Host A");

            // 7. Multi-host proxy: Host A reads Host B's projects through proxy AND cannot call Host B's root-only /v1/desk/stop!
            var proxiedProjects = (await hostA.Expect(200, HttpMethod.Get, $"/v1/desk/network/peers/{peerId}/proxy/v1/desk/projects")).AsArray();
            Check(proxiedProjects.OfType<JsonObject>().Any(p => (string?)p["id"] == (string)projectB["id"]!), "proxy returned Host B's project");
            var stopRefused = await hostA.SendAsync(HttpMethod.Post, $"/v1/desk/network/peers/{peerId}/proxy/v1/desk/stop", new JsonObject());
            Equal(401, stopRefused.Status, "peer token cannot call root-only /v1/desk/stop on Host B");

            // 8. Agent-to-agent peer_* tools: peer_list auto-allowed; peer_start_thread asks by default; auto-runs when autoAllowDelegation=true!
            var agentThread = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)projectA["id"]!,
                ["model"] = Echo.DeepClone(),
                ["accessMode"] = "ask",
            })).AsObject();
            var agentSessionId = (string)agentThread["sessionId"]!;

            // Read tool peer_list runs without asking.
            await hostA.Expect(200, HttpMethod.Post, $"/v1/sessions/{agentSessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: peer_list {}",
                ["requestId"] = "peer-list-1",
                ["waitMs"] = 20000,
            });
            Equal(0, (await hostA.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "peer_list needs no approval");
            var listTranscript = (await hostA.Get($"/v1/sessions/{agentSessionId}/agents/1/transcript")).Text;
            Check(listTranscript.Contains("Workstation", StringComparison.Ordinal), "peer_list returned Workstation");

            // Enable autoAllowDelegation on the peer -> peer_start_thread runs automatically and creates a thread on Host B!
            await hostA.Expect(200, HttpMethod.Patch, $"/v1/desk/network/peers/{peerId}", new JsonObject { ["autoAllowDelegation"] = true });
            await hostA.Expect(200, HttpMethod.Post, $"/v1/sessions/{agentSessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: peer_start_thread {\"peer\":\"Workstation\",\"name\":\"Delegated Job\",\"firstMessage\":\"Ping from Laptop\",\"waitMs\":15000}",
                ["requestId"] = "peer-delegate-1",
                ["waitMs"] = 25000,
            });
            var threadsOnB = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray();
            Check(threadsOnB.OfType<JsonObject>().Any(t => (string?)t["name"] == "Delegated Job"), "delegated thread created on Host B");

            // 9. Client revocation on Host B immediately disconnects Host A!
            var netBAfter = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network")).AsObject();
            var clientId = (string)netBAfter["clients"]![0]!["id"]!;
            Equal(204, (await hostB.SendAsync(HttpMethod.Post, $"/v1/desk/network/clients/{clientId}/revoke", new JsonObject())).Status, "revoked client");
            var testedAfterRevoke = (await hostA.Expect(200, HttpMethod.Post, $"/v1/desk/network/peers/{peerId}/test", new JsonObject())).AsObject();
            Equal(false, (bool)testedAfterRevoke["status"]!["online"]!, "revoked peer immediately reports offline (401)");
        });

        yield return Case("network.headless-durable-device-adapter", async () =>
        {
            // Spin up a headless durable device HTTP server (identical wire contract to `pisharp durable serve` on Linux/macOS — NO /v1/desk routes).
            var cliToken = "dpi_headless_test_token_1234567890abcdef";
            var workDir = "/home/dev/build-repo";
            var sessions = new List<JsonObject>();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var cliServer = builder.Build();
            cliServer.MapGet("/healthz", () => Results.Ok(new { ok = true, apiVersion = 1 }));
            var v1 = cliServer.MapGroup("/v1");
            v1.AddEndpointFilter(async (ctx, next) =>
            {
                if (ctx.HttpContext.Request.Headers.Authorization.ToString() != "Bearer " + cliToken)
                    return Results.Json(new { error = new { code = "unauthorized", message = "Token required." } }, statusCode: 401);
                return await next(ctx);
            });
            v1.MapGet("/device", () => Results.Text(new JsonObject
            {
                ["name"] = "Linux Build Server",
                ["version"] = "1.7.0.6",
                ["apiVersion"] = "1",
                ["startDirs"] = new JsonArray(workDir),
            }.ToJsonString(), "application/json"));
            v1.MapGet("/tree", () => Results.Text(new JsonObject
            {
                ["sessions"] = new JsonArray([.. sessions.Select(s => s.DeepClone())]),
            }.ToJsonString(), "application/json"));
            v1.MapPost("/sessions", async (HttpContext http) =>
            {
                var body = JsonNode.Parse(await new StreamReader(http.Request.Body).ReadToEndAsync()) as JsonObject ?? [];
                var created = new JsonObject
                {
                    ["id"] = "sess_" + (sessions.Count + 1),
                    ["name"] = (string?)body["name"] ?? "Session",
                    ["cwd"] = (string?)body["cwd"] ?? workDir,
                    ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["agents"] = new JsonArray(new JsonObject { ["id"] = 1, ["busy"] = false }),
                };
                sessions.Add(created);
                return Results.Text(created.ToJsonString(), "application/json", statusCode: 201);
            });
            await cliServer.StartAsync();
            var cliUrl = cliServer.Urls.First();

            // Attach Host A to the headless durable server manually.
            await using var hostA = await HostApp.StartAsync("net-host-cli-client");
            var added = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/network/peers/manual", new JsonObject
            {
                ["url"] = cliUrl,
                ["token"] = cliToken,
                ["tlsMode"] = "plain-http",
            })).AsObject();
            var peerId = (string)added["id"]!;
            Equal("durable-device", (string)added["kind"]!, "auto-detected headless durable-device");
            Equal("Linux Build Server", (string)added["name"]!, "read device name from /v1/device");
            Equal(true, (bool)added["status"]!["online"]!, "headless durable device is online");

            // Proxy Desk API adapter maps /v1/desk/projects, /v1/desk/threads, and POST /v1/desk/threads onto /v1/sessions!
            var projects = (await hostA.Expect(200, HttpMethod.Get, $"/v1/desk/network/peers/{peerId}/proxy/v1/desk/projects")).AsArray();
            Equal(1, projects.Count, "adapted 1 startDir into a DeskProject");
            var projId = (string)projects[0]!["id"]!;

            var createdThread = (await hostA.Expect(200, HttpMethod.Post, $"/v1/desk/network/peers/{peerId}/proxy/v1/desk/threads", new JsonObject
            {
                ["projectId"] = projId,
                ["name"] = "Remote Build",
                ["model"] = Echo.DeepClone(),
            })).AsObject();
            Equal("Remote Build", (string)createdThread["name"]!, "created thread via durable-device adapter");

            var threads = (await hostA.Expect(200, HttpMethod.Get, $"/v1/desk/network/peers/{peerId}/proxy/v1/desk/threads")).AsArray();
            Equal(1, threads.Count, "adapted thread listed via /v1/desk/threads");
        });
    }
}
