using System.Net.Http.Headers;
using System.Text.Json.Nodes;

// /v1/desk/custom-providers routes, built-in Azure account settings, and live `models` SSE events on PiSharp.Desktop.Host.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> CustomProviderCases() =>
    [
        Case("custom-providers.crud-preview-duplicate-export-import-overrides-and-sse", async () =>
        {
            var cliDir = Temp("pi-cli-agent");
            var cliKey = "sk-cli-secret-0123456789";
            await File.WriteAllTextAsync(Path.Join(cliDir, "models.json"), $$"""
                {
                  "providers": {
                    "cli-llama": {
                      "name": "CLI llama.cpp",
                      "baseUrl": "http://127.0.0.1:8080/v1",
                      "api": "openai-completions",
                      "apiKey": "{{cliKey}}",
                      "models": [{ "id": "qwen3-coder", "reasoning": true, "contextWindow": 131072 }]
                    }
                  }
                }
                """);

            await using var host = await HostApp.StartAsync("cp-crud", environment: new Dictionary<string, string> { ["PI_CODING_AGENT_DIR"] = cliDir });

            // Unauthorized request rejected.
            var (unauth, _, _) = await host.SendAsync(HttpMethod.Get, "/v1/desk/custom-providers", auth: false);
            Equal(401, unauth, "GET /v1/desk/custom-providers requires auth");

            // Initial list reports CLI models.json presence and all supported APIs including azure-openai-responses.
            var initial = (await host.Expect(200, HttpMethod.Get, "/v1/desk/custom-providers")).AsObject();
            Equal(true, initial["hasCliModels"]!.GetValue<bool>(), "detects CLI models.json");
            var apis = initial["apis"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Check(apis.Contains("openai-completions") && apis.Contains("openai-responses") && apis.Contains("azure-openai-responses"),
                "lists OpenAI completions, OpenAI responses, and Azure OpenAI responses APIs");

            // Open SSE stream to verify `models` events fire on mutations.
            using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var sseReq = new HttpRequestMessage(HttpMethod.Get, new Uri(host.Base, "/v1/desk/events"));
            sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token);
            using var sseClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var sseResp = await sseClient.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
            Equal(200, (int)sseResp.StatusCode, "SSE connected");
            using var sseReader = new StreamReader(await sseResp.Content.ReadAsStreamAsync(sseCts.Token));
            var sawModelsEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readLoop = Task.Run(async () =>
            {
                try
                {
                    while (!sseCts.IsCancellationRequested)
                    {
                        var line = await sseReader.ReadLineAsync(sseCts.Token);
                        if (line is null) break;
                        if (line == "event: models") sawModelsEvent.TrySetResult(true);
                    }
                }
                catch (OperationCanceledException) { }
            });

            // Preview and Save a custom Azure Responses provider with DPAPI-encrypted key.
            var secretKey = "az-secret-key-9876543210";
            var draft = new JsonObject
            {
                ["id"] = "azure-east",
                ["name"] = "Azure East",
                ["baseUrl"] = "https://myres.openai.azure.com/openai/v1",
                ["api"] = "azure-openai-responses",
                ["key"] = new JsonObject { ["source"] = "stored", ["apiKey"] = secretKey },
                ["compat"] = new JsonObject { ["azureApiVersion"] = "2025-04-01-preview", ["supportsMaxOutputTokens"] = false },
                ["models"] = new JsonArray(new JsonObject { ["id"] = "gpt-5-dep", ["name"] = "GPT-5 Deployment", ["omitMaxTokens"] = true, ["contextWindow"] = 200000 }),
            };
            var preview = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers/preview", draft)).AsObject();
            Equal(true, preview["valid"]!.GetValue<bool>(), "preview is valid: " + preview["error"]);
            Check(!preview.ToJsonString().Contains(secretKey, StringComparison.Ordinal), "preview never echoes API key");

            var saved = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers", draft)).AsObject();
            Equal("azure-east", saved["provider"]!["id"]!.GetValue<string>(), "saved id");
            Equal("stored", saved["keySource"]!.GetValue<string>(), "saved keySource");
            Check(!saved.ToJsonString().Contains(secretKey, StringComparison.Ordinal), "save response never echoes API key");
            Check(await sawModelsEvent.Task.WaitAsync(TimeSpan.FromSeconds(5)), "saving custom provider emits `models` SSE event");

            // Plaintext secret is never written to models.json.
            var modelsFile = await File.ReadAllTextAsync(Path.Join(host.Data, "models.json"));
            Check(!modelsFile.Contains(secretKey, StringComparison.Ordinal), "models.json holds no plaintext key");

            // Draft round-trips OmitMaxTokens and hides key.
            var fetched = (await host.Expect(200, HttpMethod.Get, "/v1/desk/custom-providers/azure-east")).AsObject();
            Equal("stored", fetched["key"]!["source"]!.GetValue<string>(), "draft key source");
            Check(fetched["key"]!["apiKey"] is null, "draft never returns apiKey");
            Equal(true, fetched["models"]![0]!["omitMaxTokens"]!.GetValue<bool>(), "draft preserves omitMaxTokens");

            // Duplicate, export, variable check, test (offline under --faux), import from CLI, and delete.
            var dup = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers/azure-east/duplicate")).AsObject();
            Equal("azure-east-2", dup["provider"]!["id"]!.GetValue<string>(), "duplicated id");

            var exported = (await host.Expect(200, HttpMethod.Get, "/v1/desk/custom-providers/export")).AsObject();
            Equal("models.json", exported["fileName"]!.GetValue<string>(), "export fileName");
            Check(!exported["json"]!.GetValue<string>().Contains(secretKey, StringComparison.Ordinal), "export never contains key");

            var varState = (await host.Expect(200, HttpMethod.Get, "/v1/desk/custom-providers/variable/NOT_SET_XYZ")).AsObject();
            Equal(false, varState["set"]!.GetValue<bool>(), "unset env var reports false");

            var tested = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers/azure-east/test")).AsObject();
            Equal(false, tested["supported"]!.GetValue<bool>(), "test is offline under --faux");

            var cliImported = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers/import", new JsonObject { ["fromCli"] = true })).AsObject();
            Equal(1, cliImported["providers"]!.GetValue<int>(), "imported 1 provider from CLI");
            Equal(1, cliImported["keys"]!.GetValue<int>(), "vaulted 1 literal key from CLI models.json");
            var afterCliFile = await File.ReadAllTextAsync(Path.Join(host.Data, "models.json"));
            Check(!afterCliFile.Contains(cliKey, StringComparison.Ordinal), "CLI literal key was stripped from Desktop models.json");

            // Built-in model override save & remove.
            var ov = (await host.Expect(200, HttpMethod.Post, "/v1/desk/custom-providers/overrides", new JsonObject
            {
                ["provider"] = "openai", ["model"] = "gpt-4o", ["field"] = "maxTokens", ["value"] = "8192",
            })).AsObject();
            Equal(true, ov["exists"]!.GetValue<bool>(), "override saved");
            _ = await host.Expect(204, HttpMethod.Post, "/v1/desk/custom-providers/overrides/remove", new JsonObject
            {
                ["provider"] = "openai", ["model"] = "gpt-4o",
            });

            // Built-in Azure account settings on POST /v1/desk/accounts/api-key.
            var azAccount = (await host.Expect(200, HttpMethod.Post, "/v1/desk/accounts/api-key", new JsonObject
            {
                ["provider"] = "azure",
                ["key"] = "azure-builtin-secret-1234",
                ["label"] = "My Azure",
                ["settings"] = new JsonObject
                {
                    ["AZURE_OPENAI_BASE_URL"] = "https://builtin.openai.azure.com/openai/v1",
                    ["AZURE_OPENAI_API_VERSION"] = "v1",
                },
            })).AsObject();
            Equal("azure", azAccount["provider"]!.GetValue<string>(), "built-in azure account added with settings");
            Check(!azAccount.ToJsonString().Contains("azure-builtin-secret-1234", StringComparison.Ordinal), "account response never echoes key");

            _ = await host.Expect(204, HttpMethod.Delete, "/v1/desk/custom-providers/azure-east-2");
            _ = await host.Expect(204, HttpMethod.Delete, "/v1/desk/custom-providers/azure-east");

            await sseCts.CancelAsync();
            await readLoop;
            try { Directory.Delete(cliDir, recursive: true); } catch (IOException) { }
        }),

        Case("custom-providers.real-catalog-exposes-saved-llamacpp-provider-live", async () =>
        {
            var root = Temp("cp-real-catalog");
            var data = Path.Join(root, "data");
            var info = HostApp.StartInfo(data, []);
            // Remove --faux so RuntimeModelCatalog serves real built-in + models.json providers.
            var args = info.ArgumentList.Where(a => a != "--faux").ToList();
            info.ArgumentList.Clear();
            foreach (var a in args) info.ArgumentList.Add(a);
            // Security review 2026-12-17: saving a provider needs the app session key, handed over as the app does.
            var appKey = "test-app-key-" + Guid.NewGuid().ToString("N");
            info.ArgumentList.Add("--app-key-stdin");
            info.RedirectStandardInput = true;

            var process = System.Diagnostics.Process.Start(info)!;
            process.StandardInput.WriteLine(appKey);
            process.StandardInput.Close();
            var log = new System.Text.StringBuilder();
            process.OutputDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                Uri? baseUrl = null;
                var hostFile = Path.Join(data, "host.json");
                await WaitUntilAsync(async () =>
                {
                    if (process.HasExited) throw new InvalidOperationException($"Host exited ({process.ExitCode}): {log}");
                    if (!File.Exists(hostFile)) return false;
                    try
                    {
                        var doc = JsonNode.Parse(await File.ReadAllTextAsync(hostFile))!.AsObject();
                        baseUrl = new Uri((string)doc["url"]! + "/");
                        return (await http.GetAsync(new Uri(baseUrl, "/healthz"))).IsSuccessStatusCode;
                    }
                    catch { return false; }
                }, "non-faux host starts", TimeSpan.FromSeconds(60));
                var token = (await File.ReadAllTextAsync(Path.Join(data, "token"))).Trim();
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-PiSharp-App-Key", appKey);

                var saveBody = new JsonObject
                {
                    ["id"] = "llamacpp",
                    ["name"] = "Local llama.cpp",
                    ["baseUrl"] = "http://127.0.0.1:8080/v1",
                    ["api"] = "openai-completions",
                    ["key"] = new JsonObject { ["source"] = "none" },
                    ["models"] = new JsonArray(new JsonObject { ["id"] = "qwen3-coder", ["name"] = "Qwen3 Coder", ["omitMaxTokens"] = true, ["contextWindow"] = 131072 }),
                };
                using var saveResp = await http.PostAsync(new Uri(baseUrl!, "/v1/desk/custom-providers"),
                    new StringContent(saveBody.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
                Equal(200, (int)saveResp.StatusCode, "saved llama.cpp provider: " + await saveResp.Content.ReadAsStringAsync());

                var modelsJson = JsonNode.Parse(await http.GetStringAsync(new Uri(baseUrl!, "/v1/desk/models")))!.AsObject();
                var llama = modelsJson["providers"]!.AsArray().OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<string>() == "llamacpp");
                Check(llama is not null, "GET /v1/desk/models includes newly added llama.cpp provider immediately");
                Equal(true, llama!["connected"]!.GetValue<bool>(), "llama.cpp provider is connected without needing a key");
                Equal("qwen3-coder", llama["models"]![0]!["id"]!.GetValue<string>(), "llama.cpp model appears in catalog");

                _ = await http.PostAsync(new Uri(baseUrl!, "/v1/desk/stop"), new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                if (!process.HasExited) try { process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }),
    ];
}
