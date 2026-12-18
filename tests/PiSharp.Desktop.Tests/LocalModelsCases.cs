using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.LocalModels;

// Desktop app tests for Settings › Local models (GGUF):
// - 64k / 128k / 256k / 512k / 1M context presets with automatic disabling above the GGUF model's max allowed context
// - GGUF file picker + inspect + live VRAM preview + Save & Load
// - LocalModelsPageViewModel GPU cards, Load/Unload/Pin/Remove, and MainViewModel `local-llama` SSE live refresh
// - STA WPF XAML layout check asserting ZERO binding errors on LocalModelsView, LocalModelEditorDialog, LocalModelLogsDialog, and SettingsView
internal static partial class Program
{
    private const string InitialLocalModelsJson = """
        {
          "settings": {
            "serverBinaryPath": "C:\\tools\\llama-server.exe",
            "evictionPolicy": "auto-evict-idle",
            "vramReserveMiB": 1024,
            "idleUnloadMinutes": 15,
            "startupTimeoutSeconds": 120
          },
          "binary": {
            "found": true,
            "path": "C:\\tools\\llama-server.exe",
            "version": "b5210"
          },
          "gpu": {
            "source": "nvml",
            "available": true,
            "devices": [
              { "index": 0, "name": "NVIDIA GeForce RTX 4090", "vendor": "nvidia", "totalMiB": 24564, "usedMiB": 14336, "freeMiB": 10228, "temperatureC": 52, "utilizationPct": 14 }
            ],
            "processes": [
              { "pid": 4242, "gpuIndex": 0, "usedMiB": 10240, "processName": "llama-server" }
            ],
            "totalRamMiB": 65536,
            "availableRamMiB": 40960
          },
          "models": [
            {
              "config": {
                "id": "qwen3-32b-q4",
                "name": "Qwen3 32B (Q4_K_M)",
                "modelPath": "C:\\Models\\Qwen3-32B-Q4_K_M.gguf",
                "mmprojPath": "C:\\Models\\mmproj-qwen3-f16.gguf",
                "gguf": {
                  "modelPath": "C:\\Models\\Qwen3-32B-Q4_K_M.gguf",
                  "name": "Qwen3 32B",
                  "architecture": "qwen3",
                  "quantization": "Q4_K_M",
                  "shardCount": 1,
                  "totalFileBytes": 19327352832,
                  "blockCount": 64,
                  "contextLength": 131072,
                  "detectedReasoning": true
                },
                "contextSize": 65536,
                "gpuLayers": -1,
                "flashAttention": "on",
                "kvCacheTypeK": "q8_0",
                "kvCacheTypeV": "q8_0",
                "parallelSlots": 1,
                "reasoning": true,
                "pinned": false
              },
              "runtime": {
                "state": "loaded",
                "pid": 4242,
                "port": 51234,
                "actualVramMiB": 10240,
                "activeRequests": 0
              },
              "estimate": {
                "weightsMiB": 9200,
                "mmprojMiB": 400,
                "kvCacheMiB": 1024,
                "computeOverheadMiB": 512,
                "totalMiB": 11136,
                "source": "measured",
                "cpuOnly": false
              },
              "fit": {
                "status": "loaded",
                "neededMiB": 10240,
                "freeMiB": 10228,
                "reserveMiB": 1024,
                "effectiveFreeMiB": 9204,
                "totalGpuMiB": 24564,
                "wouldEvict": [],
                "reason": "Already loaded."
              }
            }
          ]
        }
        """;

    private static IEnumerable<(string, Func<Task>)> LocalModelsCases() =>
    [
        Case("local-models.context-presets-64k-to-1m-disabled-above-model-max", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var inspectMaxCtx = 131072;
            JsonNode? savedPayload = null;
            var loadedId = "";
            host.Respond = req =>
            {
                if (req.Method == "GET" && req.Path == "/v1/desk/local-models") return (200, InitialLocalModelsJson);
                if (req.Method == "POST" && req.Path == "/v1/desk/local-models/inspect")
                {
                    var defaultCtx = inspectMaxCtx < 65536 ? inspectMaxCtx : 65536;
                    return (200, $$"""
                        {
                          "gguf": {
                            "modelPath": "C:\\Models\\Test.gguf",
                            "name": "Test GGUF",
                            "architecture": "qwen3",
                            "quantization": "Q4_K_M",
                            "shardCount": 1,
                            "totalFileBytes": 8589934592,
                            "blockCount": 48,
                            "contextLength": {{inspectMaxCtx}},
                            "detectedReasoning": true,
                            "suggestedMmprojPath": "C:\\Models\\mmproj.gguf"
                          },
                          "suggestedId": "test-gguf",
                          "suggestedName": "Test GGUF",
                          "defaultContextSize": {{defaultCtx}},
                          "estimate": { "weightsMiB": 8192, "mmprojMiB": 384, "kvCacheMiB": 2048, "computeOverheadMiB": 512, "totalMiB": 11136, "source": "estimated", "cpuOnly": false },
                          "fit": { "status": "fits", "neededMiB": 11136, "freeMiB": 18400, "reserveMiB": 1024, "effectiveFreeMiB": 17376, "totalGpuMiB": 24564, "wouldEvict": [], "reason": "Fits in available GPU memory." },
                          "gpu": { "source": "nvml", "available": true, "devices": [{ "index": 0, "name": "RTX 4090", "vendor": "nvidia", "totalMiB": 24564, "usedMiB": 6164, "freeMiB": 18400 }] }
                        }
                        """);
                }
                if (req.Method == "POST" && req.Path == "/v1/desk/local-models")
                {
                    savedPayload = req.Body;
                    return (200, """{"config":{"id":"test-gguf","name":"Test GGUF","modelPath":"C:\\Models\\Test.gguf","contextSize":131072},"runtime":{"state":"unloaded"},"estimate":{"totalMiB":11136},"fit":{"status":"fits"}}""");
                }
                if (req.Method == "POST" && req.Path == "/v1/desk/local-models/test-gguf/load")
                {
                    loadedId = "test-gguf";
                    return (200, """{"model":{"config":{"id":"test-gguf","name":"Test GGUF"},"runtime":{"state":"loaded"}},"evictedModels":[],"gpu":{"available":true,"devices":[]}}""");
                }
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var shell = new NullShell { PickedFile = @"C:\Models\Test.gguf" };
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = shell };
            var savedCallbackFired = false;
            var editor = new LocalModelEditorViewModel(services, null, [], () => { savedCallbackFired = true; return Task.CompletedTask; });

            // Verify exact 5 context size presets: 64k, 128k, 256k, 512k, 1M.
            Equal(5, editor.ContextPresets.Count, "5 context presets");
            Equal("64k,128k,256k,512k,1M", string.Join(",", editor.ContextPresets.Select(p => p.Label)), "preset labels");
            Equal("65536,131072,262144,524288,1048576", string.Join(",", editor.ContextPresets.Select(p => p.Tokens)), "preset token counts");

            // Pick and inspect a model with max allowed context = 131072 (128k).
            await editor.BrowseModelCommand.ExecuteAsync(null);
            Equal("test-gguf", editor.ModelId, "suggested ID populated");
            Equal(131072, editor.ModelMaxContext, "max context read from GGUF");
            Equal(true, editor.Reasoning, "detected reasoning enabled");
            Equal(@"C:\Models\mmproj.gguf", editor.MmprojPath, "suggested mmproj populated");

            // 64k and 128k are enabled; 256k, 512k, and 1M MUST be disabled!
            Equal(true, editor.ContextPresets[0].IsEnabled, "64k enabled for 128k model");
            Equal(true, editor.ContextPresets[1].IsEnabled, "128k enabled for 128k model");
            Equal(false, editor.ContextPresets[2].IsEnabled, "256k disabled for 128k model");
            Equal(false, editor.ContextPresets[3].IsEnabled, "512k disabled for 128k model");
            Equal(false, editor.ContextPresets[4].IsEnabled, "1M disabled for 128k model");
            Check(editor.ContextPresets[2].Tooltip.Contains("exceeds", StringComparison.OrdinalIgnoreCase), "disabled tooltip explains max context");

            // Clicking disabled 512k preset must be ignored; clicking enabled 128k updates ContextSizeText.
            editor.SelectContextPresetCommand.Execute(editor.ContextPresets[3]);
            Equal("65536", editor.ContextSizeText, "disabled 512k preset does not change context size");
            editor.SelectContextPresetCommand.Execute(editor.ContextPresets[1]);
            Equal("131072", editor.ContextSizeText, "enabled 128k preset updates context size");
            Equal(true, editor.ContextPresets[1].IsSelected, "128k preset marked selected");

            // Save & Load saves with 131072 context and calls /load.
            await editor.SaveAndLoadCommand.ExecuteAsync(null);
            Check(savedPayload is not null, "saved config posted");
            Equal(131072, savedPayload!["config"]!["contextSize"]!.GetValue<int>(), "saved 128k context");
            Equal("test-gguf", loadedId, "Save & Load triggered load endpoint");
            Equal(true, savedCallbackFired, "onSaved callback invoked");

            // Inspecting a 32k-max model disables ALL presets >= 64k and clamps default context to 32768.
            inspectMaxCtx = 32768;
            await editor.InspectFileAsync(populateDefaults: true);
            Equal("32768", editor.ContextSizeText, "clamped default context to 32768");
            Check(editor.ContextPresets.All(p => !p.IsEnabled), "all 64k..1M presets disabled when model max is 32k");
        }),

        Case("local-models.page-and-sse-live-refresh", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var loads = 0;
            host.Respond = req =>
            {
                if (req.Method == "GET" && req.Path == "/v1/desk/local-models")
                {
                    loads++;
                    return (200, InitialLocalModelsJson);
                }
                if (req.Method == "PUT" && req.Path == "/v1/desk/local-models/qwen3-32b-q4/pin")
                    return (200, """{"id":"qwen3-32b-q4","pinned":true}""");
                if (req.Method == "GET" && req.Path == "/v1/desk/models")
                    return (200, """{"providers":[]}""");
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = new NullShell() };
            var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { });
            Check(settings.Sections.Contains(SettingsViewModel.LocalModels), "Settings includes Local models section");

            await settings.LocalModelsPage.LoadAsync();
            Equal(1, settings.LocalModelsPage.GpuCards.Count, "1 GPU card loaded");
            Equal("NVIDIA GeForce RTX 4090", settings.LocalModelsPage.GpuCards[0].Name, "GPU name");
            Equal(10240L, settings.LocalModelsPage.GpuCards[0].PiSharpMiB, "PiSharp VRAM attributed from PID");
            Equal(4096L, settings.LocalModelsPage.GpuCards[0].OtherMiB, "Other apps VRAM computed");
            Equal(1, settings.LocalModelsPage.Models.Count, "1 local model loaded");
            Equal(true, settings.LocalModelsPage.Models[0].IsLoaded, "model marked loaded");

            // MainViewModel handles local-llama SSE event and reloads LocalModelsPage.
            using var main = new MainViewModel(services) { CurrentPage = settings };
            var loadsBefore = loads;
            main.Handle(new DeskEvent("local-llama", new JsonObject()));
            await WaitUntilAsync(() => Task.FromResult(loads > loadsBefore), "local-llama SSE event triggers refresh", TimeSpan.FromSeconds(5));
        }),

        // Security review 2026-12-17 (follow-up): the host never runs a llama-server it only found; the page offers it, and "Use it" saves it.
        Case("local-models.found-llama-server-is-offered-and-saved-when-chosen", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            const string detected = "C:\\Users\\me\\llama.cpp\\llama-server.exe";
            var snapshot = JsonNode.Parse(InitialLocalModelsJson)!.AsObject();
            snapshot["settings"]!["serverBinaryPath"] = "";
            snapshot["binary"] = new JsonObject
            {
                ["found"] = false, ["detected"] = detected,
                ["error"] = $"Found llama-server at {detected}. Choose it to use it: PiSharp only runs a llama-server you picked.",
            };
            host.Respond = req =>
            {
                if (req.Method == "GET" && req.Path == "/v1/desk/local-models") return (200, snapshot.ToJsonString());
                if (req.Method == "GET" && req.Path == "/v1/desk/models") return (200, """{"providers":[]}""");
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = new NullShell() };
            var page = new SettingsViewModel(services, new DeskModelCatalog(), _ => { }).LocalModelsPage;
            await page.LoadAsync();
            Check(!page.BinaryFound && page.HasDetectedBinary, "found but not chosen");
            Equal(detected, page.DetectedBinaryPath, "the found path is offered");
            Equal("Not chosen", page.BinaryBadge, "the badge");
            Check(page.BinarySummary.Contains(detected, StringComparison.Ordinal), "the status line names the path: " + page.BinarySummary);
            Equal(0, host.Calls.Count(call => call.Method == "PUT"), "nothing is saved until it is chosen");

            await page.UseDetectedBinaryCommand.ExecuteAsync(null);
            var put = host.Calls.Single(call => call.Method == "PUT" && call.Path == "/v1/desk/local-models/settings");
            Equal(detected, (string?)put.Body!["serverBinaryPath"], "Use it saves the found path");
            Equal("auto-evict-idle", (string?)put.Body!["evictionPolicy"], "the other settings are kept");
        }),

        Case("local-models.xaml-views-load-with-zero-binding-errors", () => OnSta(() =>
        {
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = Temp("lm-xaml") }), Ui = new InlineDispatcher(), Shell = new NullShell() };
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
                var snap = JsonSerializer.Deserialize<LocalLlamaSnapshotDto>(InitialLocalModelsJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var page = new LocalModelsPageViewModel(services);
                page.Apply(snap);
                page.ShowGlobalSettings = true;
                var pageView = new PiSharp.Desktop.Views.LocalModels.LocalModelsView { DataContext = page };
                Layout(pageView);

                var editor = new LocalModelEditorViewModel(services, snap.Models[0].Config, snap.Gpu.Devices, () => Task.CompletedTask);
                editor.ShowAdvanced = true;
                var editorView = new PiSharp.Desktop.Views.LocalModels.LocalModelEditorDialog { DataContext = editor };
                Layout(editorView);

                var logs = new LocalModelLogsViewModel(services, "qwen3-32b-q4", "Qwen3 32B") { Text = "[llama-server] ready on port 51234" };
                var logsView = new PiSharp.Desktop.Views.LocalModels.LocalModelLogsDialog { DataContext = logs };
                Layout(logsView);

                var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { }) { Section = SettingsViewModel.LocalModels };
                settings.LocalModelsPage.Apply(snap);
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
