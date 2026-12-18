using System.Text;
using System.Text.Json.Nodes;

// Desktop Host integration tests for Local GGUF Models & GPU Memory Manager (docs/desktop-host-api.md, section 8):
// - Pure-C# GGUF v3 header parsing (architecture, quantization, layers, max context, reasoning detection, companion mmproj)
// - Context size validation against model max context length
// - Multi-model GPU co-residency when free VRAM suffices
// - Automatic LRU idle eviction when a larger model is requested
// - Pin protection (409 Conflict without evicting pinned models) & oversized refusal (409 Conflict)
// - On-demand auto-load and end-to-end chat streaming via local-llama/<id>
// - Agent tools (desk_gpu_status, desk_llama_list_models, desk_llama_load_model, desk_llama_unload_model) without approval prompt
// - Live SSE events (local-llama and models)
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> LocalModelsCases()
    {
        yield return Case("local-models.inspect-save-coresidency-eviction-pin-and-stream", async () =>
        {
            var dir = Temp("llama-e2e");
            var fakeGpuPath = WriteFakeGpuConfig(dir, totalMiB: 24576, usedMiB: 2048);
            var modelDir = Path.Join(dir, "models");
            Directory.CreateDirectory(modelDir);

            // Synthetic GGUF v3 files: 64 layers, 8 KV heads, 128 head dim => 0.25 MiB KV cache per f16 token.
            // 32k ctx => ~8.7 GiB; 64k ctx => ~16.9 GiB; 128k ctx => ~33.3 GiB.
            var modelAPath = Path.Join(modelDir, "Qwen3-Alpha-Q4_K_M.gguf");
            WriteSyntheticGguf(modelAPath, "Qwen3 Alpha", "qwen3", fileType: 15, blockCount: 64, contextLength: 262144,
                headCount: 32, headCountKv: 8, keyLength: 128, valueLength: 128, chatTemplate: "{% if reasoning %}<think>{% endif %}");
            var mmprojPath = Path.Join(modelDir, "mmproj-model-f16.gguf");
            File.WriteAllBytes(mmprojPath, new byte[1024]);

            var modelSmallCtxPath = Path.Join(modelDir, "SmallCtx-Q4_K_M.gguf");
            WriteSyntheticGguf(modelSmallCtxPath, "Small Context", "llama", fileType: 15, blockCount: 32, contextLength: 32768,
                headCount: 32, headCountKv: 8, keyLength: 128, valueLength: 128, chatTemplate: "{{ messages }}");

            var env = new Dictionary<string, string> { ["PISHARP_DESKTOP_LLAMA_FAKE"] = fakeGpuPath };
            await using var app = await HostApp.StartAsync("local-models-e2e", environment: env);

            // 1. Inspect GGUF header + companion mmproj + reasoning detection + VRAM estimate.
            var inspected = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/inspect", new JsonObject
            {
                ["modelPath"] = modelAPath,
            })).AsObject();
            var gguf = inspected["gguf"]!.AsObject();
            Equal("qwen3", (string)gguf["architecture"]!, "gguf architecture");
            Equal("Q4_K_M", (string)gguf["quantization"]!, "gguf quantization");
            Equal(64, (int)gguf["blockCount"]!, "gguf block count");
            Equal(262144, (int)gguf["contextLength"]!, "gguf max context");
            Equal(true, (bool)gguf["detectedReasoning"]!, "gguf reasoning detected from <think> template");
            Equal(mmprojPath, (string?)gguf["suggestedMmprojPath"], "companion mmproj detected");
            Equal(65536, (int)inspected["defaultContextSize"]!, "default context picks 64k when model supports >= 64k");
            Equal("fits", (string)inspected["fit"]!["status"]!, "64k model fits in 22 GiB free GPU");

            // 2. Inspect model whose max context is 32768 -> default clamps to 32768, saving 65536 is refused (400).
            var smallInspected = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/inspect", new JsonObject
            {
                ["modelPath"] = modelSmallCtxPath,
            })).AsObject();
            Equal(32768, (int)smallInspected["defaultContextSize"]!, "default context clamps to model max when < 64k");
            var badCtx = await app.SendAsync(HttpMethod.Post, "/v1/desk/local-models", new JsonObject
            {
                ["config"] = new JsonObject
                {
                    ["id"] = "too-wide",
                    ["name"] = "Too Wide",
                    ["modelPath"] = modelSmallCtxPath,
                    ["contextSize"] = 65536,
                },
            });
            Equal(400, badCtx.Status, "saving context above model max context fails with 400");

            // 3. Save Model A (~8.7 GiB), Model B (~8.7 GiB), Model C (~16.9 GiB), Model Huge (~33.3 GiB).
            await SaveModelAsync(app, "model-a", "Model A", modelAPath, contextSize: 32768, reasoning: true, mmprojPath: mmprojPath);
            await SaveModelAsync(app, "model-b", "Model B", modelAPath, contextSize: 32768, reasoning: false);
            await SaveModelAsync(app, "model-c", "Model C", modelAPath, contextSize: 65536, reasoning: true);
            await SaveModelAsync(app, "model-huge", "Model Huge", modelAPath, contextSize: 131072, reasoning: false);

            // Catalog /v1/desk/models now exposes local-llama with all 4 models.
            var modelsCatalog = (await app.Expect(200, HttpMethod.Get, "/v1/desk/models")).AsObject();
            var localProvider = modelsCatalog["providers"]!.AsArray().OfType<JsonObject>()
                .FirstOrDefault(p => (string?)p["id"] == "local-llama");
            Check(localProvider is not null, "local-llama appears in /v1/desk/models");
            Equal(true, (bool)localProvider!["connected"]!, "local-llama is connected without API key");
            Equal(4, localProvider["models"]!.AsArray().Count, "all 4 configured GGUF models listed");
            var modelACat = localProvider["models"]!.AsArray().OfType<JsonObject>().Single(m => (string)m["id"]! == "model-a");
            var modelBCat = localProvider["models"]!.AsArray().OfType<JsonObject>().Single(m => (string)m["id"]! == "model-b");
            Equal("off,minimal,low,medium,high,xhigh", string.Join(",", modelACat["thinkingLevels"]!.AsArray().Select(n => n!.GetValue<string>())), "reasoning local model thinkingLevels");
            Equal("off", string.Join(",", modelBCat["thinkingLevels"]!.AsArray().Select(n => n!.GetValue<string>())), "non-reasoning local model thinkingLevels");

            // 4. Load Model A -> succeeds, GPU free VRAM drops.
            var loadA = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/model-a/load", new JsonObject())).AsObject();
            Equal("loaded", (string)loadA["model"]!["runtime"]!["state"]!, "model-a loaded");
            Equal(0, loadA["evictedModels"]!.AsArray().Count, "nothing evicted for model-a");
            var freeAfterA = (long)loadA["gpu"]!["devices"]![0]!["freeMiB"]!;
            Check(freeAfterA < 16000 && freeAfterA > 10000, $"GPU free VRAM dropped after loading model-a (got {freeAfterA} MiB)");

            // 5. Load Model B while Model A is loaded -> BOTH stay loaded (multi-model co-residency!).
            var loadB = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/model-b/load", new JsonObject())).AsObject();
            Equal("loaded", (string)loadB["model"]!["runtime"]!["state"]!, "model-b loaded");
            Equal(0, loadB["evictedModels"]!.AsArray().Count, "model-a not evicted; both fit simultaneously");

            var snapBoth = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("loaded", ModelState(snapBoth, "model-a"), "model-a still loaded alongside model-b");
            Equal("loaded", ModelState(snapBoth, "model-b"), "model-b loaded alongside model-a");

            // 6. Load Model C (~16.9 GiB) -> free VRAM is only ~4 GiB, so auto-evict-idle evicts idle model-a & model-b!
            var loadC = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/model-c/load", new JsonObject())).AsObject();
            Equal("loaded", (string)loadC["model"]!["runtime"]!["state"]!, "model-c loaded");
            var evicted = loadC["evictedModels"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Check(evicted.Contains("model-a") && evicted.Contains("model-b"), "evicted both idle models to fit model-c: " + string.Join(", ", evicted));

            var snapC = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("unloaded", ModelState(snapC, "model-a"), "model-a unloaded after eviction");
            Equal("unloaded", ModelState(snapC, "model-b"), "model-b unloaded after eviction");
            Equal("loaded", ModelState(snapC, "model-c"), "model-c loaded");

            // 7. Pin Model C -> requesting Model A returns 409 Conflict without evicting pinned Model C!
            await app.Expect(200, HttpMethod.Put, "/v1/desk/local-models/model-c/pin", new JsonObject { ["pinned"] = true });
            var blockedByPin = await app.SendAsync(HttpMethod.Post, "/v1/desk/local-models/model-a/load", new JsonObject());
            Equal(409, blockedByPin.Status, "pinned model-c blocks conflicting load with 409 Conflict");
            var snapStillC = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("loaded", ModelState(snapStillC, "model-c"), "pinned model-c remained loaded");

            // 8. Model Huge (~33 GiB > 24 GiB GPU) returns 409 Conflict even after unpinning.
            await app.Expect(200, HttpMethod.Put, "/v1/desk/local-models/model-c/pin", new JsonObject { ["pinned"] = false });
            var tooBig = await app.SendAsync(HttpMethod.Post, "/v1/desk/local-models/model-huge/load", new JsonObject());
            Equal(409, tooBig.Status, "oversized model-huge refused with 409 Conflict");

            // 9. End-to-end thread chat turn on unloaded local-llama/model-a: auto-evicts idle model-c, auto-loads model-a, streams real reply!
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!,
                ["model"] = new JsonObject { ["provider"] = "local-llama", ["modelId"] = "model-a" },
                ["thinkingLevel"] = "xhigh",
                ["name"] = "Local GGUF Thread",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "Say hello from local llama",
                ["requestId"] = "llama-turn-1",
                ["waitMs"] = 20000,
            });
            var transcript = (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text;
            Check(transcript.Contains("Hello from fake model-a", StringComparison.Ordinal), "streamed real reply from fake llama-server: " + transcript);

            // Verify model-a is now loaded with 0 active requests (lease released!) and logs are available.
            var snapAfterTurn = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("loaded", ModelState(snapAfterTurn, "model-a"), "model-a auto-loaded by turn");
            Equal(0, ModelActiveRequests(snapAfterTurn, "model-a"), "lease released after turn completed");
            var logs = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models/model-a/logs")).AsObject();
            Check(logs["lines"]!.AsArray().Count > 0, "llama-server logs returned");

            // 10. Unload idle reclaims model-a.
            var unloadIdle = (await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models/unload-idle", new JsonObject())).AsObject();
            Check(unloadIdle["unloaded"]!.AsArray().Select(n => n!.GetValue<string>()).Contains("model-a"), "unload-idle unloaded model-a");
        });

        // Security review 2026-12-17 (follow-up): a llama-server found on PATH is offered, never run; the host runs only the full path the
        // app saved. The planted file is not a program: had the host run it (for --version), the snapshot would report it found, with an error.
        yield return Case("local-models.llama-server-found-on-path-is-offered-not-run", async () =>
        {
            var dir = Temp("llama-path");
            var plantedDir = Path.Join(dir, "on-path");
            Directory.CreateDirectory(plantedDir);
            var planted = Path.Join(plantedDir, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
            File.WriteAllText(planted, "not a program");
            var env = new Dictionary<string, string> { ["PATH"] = plantedDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };
            await using var app = await HostApp.StartAsync("local-models-path", environment: env);

            var binary = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models"))["binary"]!;
            Equal(false, (bool)binary["found"]!, "a llama-server on PATH is not used: " + binary.ToJsonString());
            Equal(null, (string?)binary["path"], "no llama-server in use");
            Equal(planted, (string?)binary["detected"], "it is offered");
            Check(((string?)binary["error"] ?? "").Contains("Choose it", StringComparison.Ordinal), "the status says to choose it: " + binary.ToJsonString());

            static JsonObject Settings(string path) => new()
            {
                ["serverBinaryPath"] = path, ["evictionPolicy"] = "auto-evict-idle", ["vramReserveMiB"] = 1024, ["idleUnloadMinutes"] = 0, ["startupTimeoutSeconds"] = 120,
            };
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/local-models/settings", Settings("llama-server.exe"))).Status, "a relative path is refused");

            // Picked by the app: from then on it is the one the host runs.
            await app.Expect(200, HttpMethod.Put, "/v1/desk/local-models/settings", Settings(planted));
            var picked = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models"))["binary"]!;
            Equal(true, (bool)picked["found"]!, "the picked path is used: " + picked.ToJsonString());
            Equal(planted, (string?)picked["path"], "the picked path");
            Equal(null, (string?)picked["detected"], "nothing else is offered");
        });

        yield return Case("local-models.agent-tools-auto-allowed-and-mcp", async () =>
        {
            var dir = Temp("llama-tools");
            var fakeGpuPath = WriteFakeGpuConfig(dir, totalMiB: 24576, usedMiB: 2048);
            var modelPath = Path.Join(dir, "Qwen3-ToolTest-Q4_K_M.gguf");
            WriteSyntheticGguf(modelPath, "Tool Test", "qwen3", fileType: 15, blockCount: 64, contextLength: 131072,
                headCount: 32, headCountKv: 8, keyLength: 128, valueLength: 128, chatTemplate: "{{ messages }}");

            var env = new Dictionary<string, string> { ["PISHARP_DESKTOP_LLAMA_FAKE"] = fakeGpuPath };
            await using var app = await HostApp.StartAsync("local-models-tools", environment: env);
            await SaveModelAsync(app, "tool-model", "Tool Model", modelPath, contextSize: 32768, reasoning: false);

            // 1. Verify desk_gpu_status, desk_llama_list_models, desk_llama_load_model, desk_llama_unload_model via MCP endpoint (without needing allowChanges!).
            var gpuStatus = (await CallToolAsync(app, "desk_gpu_status", [])).AsObject();
            Equal("fake", (string)gpuStatus["gpu"]!["source"]!, "desk_gpu_status reports fake GPU");
            Equal(24576L, (long)gpuStatus["gpu"]!["devices"]![0]!["totalMiB"]!, "desk_gpu_status totalMiB");

            var listed = (await CallToolAsync(app, "desk_llama_list_models", [])).AsObject();
            Equal(1, listed["models"]!.AsArray().Count, "desk_llama_list_models lists configured model");
            Equal("fits", (string)listed["models"]![0]!["fit"]!["status"]!, "fit status is fits");

            var loaded = (await CallToolAsync(app, "desk_llama_load_model", new JsonObject { ["id"] = "tool-model" })).AsObject();
            Equal("loaded", (string)loaded["model"]!["runtime"]!["state"]!, "desk_llama_load_model loaded tool-model");

            var unloaded = (await CallToolAsync(app, "desk_llama_unload_model", new JsonObject { ["id"] = "tool-model" })).AsObject();
            Equal(true, (bool)unloaded["unloaded"]!, "desk_llama_unload_model unloaded tool-model");

            // 2. Verify inside an "ask" mode thread that calling desk_llama_load_model runs automatically with ZERO approval prompts!
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!,
                ["model"] = Echo.DeepClone(),
                ["accessMode"] = "ask",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: desk_llama_load_model {\"id\":\"tool-model\"}",
                ["requestId"] = "agent-load-1",
                ["waitMs"] = 20000,
            });
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "desk_llama_load_model ran automatically without approval");
            var snap = (await app.Expect(200, HttpMethod.Get, "/v1/desk/local-models")).AsObject();
            Equal("loaded", ModelState(snap, "tool-model"), "agent tool loaded tool-model");

            // Also verify desk-context includes GPUs and local GGUF models summary!
            var section = await SectionAsync(app, sessionId, 1);
            Check(section.Contains("Local GGUF models (provider local-llama): tool-model", StringComparison.Ordinal), "desk-context lists local GGUF model: " + section);
            Check(section.Contains("desk_gpu_status", StringComparison.Ordinal), "desk-context mentions desk_gpu_status: " + section);
        });
    }

    private static async Task SaveModelAsync(HostApp app, string id, string name, string modelPath, int contextSize, bool reasoning, string? mmprojPath = null)
    {
        var cfg = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["modelPath"] = modelPath,
            ["contextSize"] = contextSize,
            ["gpuLayers"] = -1,
            ["kvCacheTypeK"] = "f16",
            ["kvCacheTypeV"] = "f16",
            ["reasoning"] = reasoning,
        };
        if (mmprojPath is not null) cfg["mmprojPath"] = mmprojPath;
        await app.Expect(200, HttpMethod.Post, "/v1/desk/local-models", new JsonObject { ["config"] = cfg });
    }

    private static string ModelState(JsonObject snapshot, string id) =>
        (string)snapshot["models"]!.AsArray().OfType<JsonObject>()
            .First(m => (string?)m["config"]!["id"] == id)["runtime"]!["state"]!;

    private static int ModelActiveRequests(JsonObject snapshot, string id) =>
        (int)snapshot["models"]!.AsArray().OfType<JsonObject>()
            .First(m => (string?)m["config"]!["id"] == id)["runtime"]!["activeRequests"]!;

    private static string WriteFakeGpuConfig(string dir, long totalMiB, long usedMiB)
    {
        var path = Path.Join(dir, "fake-gpu.json");
        var json = new JsonObject
        {
            ["gpus"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["name"] = "NVIDIA GeForce RTX 4090 (Fake)",
                ["vendor"] = "nvidia",
                ["totalMiB"] = totalMiB,
                ["usedMiB"] = usedMiB,
            }),
            ["totalRamMiB"] = 65536,
            ["availableRamMiB"] = 32768,
        };
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    /// <summary>Writes a valid minimal GGUF v3 binary file with metadata KV pairs for GgufInspector.</summary>
    private static void WriteSyntheticGguf(string path, string name, string arch, uint fileType, uint blockCount, uint contextLength,
        uint headCount, uint headCountKv, uint keyLength, uint valueLength, string chatTemplate)
    {
        var entries = new List<(string Key, uint Type, object Value)>
        {
            ("general.name", 8u, name),
            ("general.architecture", 8u, arch),
            ("general.file_type", 4u, fileType),
            ($"{arch}.block_count", 4u, blockCount),
            ($"{arch}.context_length", 4u, contextLength),
            ($"{arch}.embedding_length", 4u, headCount * keyLength),
            ($"{arch}.attention.head_count", 4u, headCount),
            ($"{arch}.attention.head_count_kv", 4u, headCountKv),
            ($"{arch}.attention.key_length", 4u, keyLength),
            ($"{arch}.attention.value_length", 4u, valueLength),
            ("tokenizer.chat_template", 8u, chatTemplate),
        };

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new BinaryWriter(stream, Encoding.UTF8);
        w.Write(Encoding.ASCII.GetBytes("GGUF"));
        w.Write(3u); // version 3
        w.Write(0UL); // tensor_count
        w.Write((ulong)entries.Count); // metadata_kv_count
        foreach (var (key, type, val) in entries)
        {
            WriteGgufString(w, key);
            w.Write(type);
            if (type == 8u) WriteGgufString(w, (string)val);
            else if (type == 4u) w.Write((uint)val);
        }
    }

    private static void WriteGgufString(BinaryWriter w, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        w.Write((ulong)bytes.Length);
        w.Write(bytes);
    }
}
