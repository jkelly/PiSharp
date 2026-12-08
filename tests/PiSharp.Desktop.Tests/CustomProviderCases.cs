using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Providers;
using PiSharp.Desktop.ViewModels.Threads;

// Desktop app tests for Settings › Custom providers: presets (llama.cpp, OpenAI Chat Completions, OpenAI Responses, Azure OpenAI Responses,
// Azure Chat), model discovery + embedding filter + bulk add, compat & thinkingLevelMap, built-in Azure account settings, live `models`
// SSE catalog refresh across pickers, and WPF XAML layout with zero binding errors.
internal static partial class Program
{
    private const string InitialCustomProvidersJson = """
        {
          "path": "C:\\data\\models.json",
          "exists": true,
          "valid": true,
          "size": 512,
          "offline": false,
          "cliModelsPath": "C:\\Users\\me\\.pi\\agent\\models.json",
          "hasCliModels": true,
          "apis": ["openai-completions","openai-responses","azure-openai-responses","anthropic-messages","google-generative-ai","mistral-conversations","pi-messages"],
          "editableCompat": {},
          "providers": [
            {
              "provider": {
                "id": "llamacpp",
                "name": "Local llama.cpp",
                "baseUrl": "http://localhost:8080/v1",
                "api": "openai-completions",
                "fileKey": "none",
                "models": [
                  { "id": "qwen3-coder", "name": "Qwen3 Coder", "reasoning": true, "images": false, "contextWindow": 131072, "hasExplicitMaxTokens": false }
                ],
                "loopback": true,
                "routed": true
              },
              "keySource": "none"
            }
          ],
          "overrides": [],
          "ignored": []
        }
        """;

    private static IEnumerable<(string, Func<Task>)> CustomProviderCases() =>
    [
        Case("custom-providers.editor-presets-discovery-bulk-add-and-draft", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            JsonNode? savedBody = null;
            host.Respond = req =>
            {
                if (req.Method == "GET" && req.Path == "/v1/desk/custom-providers") return (200, InitialCustomProvidersJson);
                if (req.Method == "POST" && req.Path == "/v1/desk/custom-providers/test")
                {
                    return (200, """
                        {
                          "ok": true,
                          "message": "Connected.",
                          "supported": true,
                          "statusCode": 200,
                          "latencyMs": 14,
                          "models": ["qwen2.5-vl-7b", "bge-embed"],
                          "discoveredModels": [
                            { "id": "qwen2.5-vl-7b", "name": "Qwen2.5 VL 7B", "contextWindow": 32768, "images": true, "reasoning": false, "embedding": false, "status": "loaded" },
                            { "id": "bge-embed", "contextWindow": 512, "embedding": true, "status": "unloaded" }
                          ],
                          "embeddings": ["bge-embed"]
                        }
                        """);
                }
                if (req.Method == "POST" && req.Path == "/v1/desk/custom-providers")
                {
                    savedBody = req.Body;
                    return (200, """{"provider":{"id":"llamacpp","name":"llama.cpp","baseUrl":"http://localhost:8080/v1","api":"openai-completions","models":[{"id":"qwen2.5-vl-7b","name":"Qwen2.5 VL 7B"}]},"keySource":"none"}""");
                }
                if (req.Method == "POST" && req.Path == "/v1/desk/custom-providers/preview")
                    return (200, """{"json":"{\"providers\":{}}","valid":true}""");
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = new NullShell() };
            var page = new CustomProvidersPageViewModel(services);
            await page.LoadAsync();
            Equal(1, page.Providers.Count, "loaded 1 provider");
            Equal(true, page.HasCliModels, "detects Pi CLI models.json");

            // Apply llama.cpp preset, discover models, verify embedding hidden and llama.cpp metadata populated.
            var llamaPreset = CustomProviderPreset.All.First(p => p.Key == "llamacpp");
            var editor = new CustomProviderEditorViewModel(services, page, page.Apis, offline: false, preset: llamaPreset);
            Equal("openai-completions", editor.Api, "llama.cpp uses openai-completions");
            Equal("http://localhost:8080/v1", editor.BaseUrl, "llama.cpp default URL");
            Equal("false", editor.CompatSupportsMaxOutputTokens, "llama.cpp sets supportsMaxOutputTokens = false");

            await editor.DiscoverModelsAsync();
            Check(editor.ShowDiscovered, "discovery panel opens on success");
            Equal(1, editor.FilteredDiscovered.Count, "embedding model hidden by default");
            Equal("qwen2.5-vl-7b", editor.FilteredDiscovered[0].Id, "chat model shown");

            editor.AddSelectedDiscovered();
            Equal(1, editor.Models.Count, "added discovered model (replacing empty starter row)");
            Equal("qwen2.5-vl-7b", editor.Models[0].Id, "discovered id");
            Equal("32768", editor.Models[0].ContextWindowText, "llama.cpp context window imported");
            Equal(true, editor.Models[0].Images, "llama.cpp vision flag imported");
            Equal(true, editor.Models[0].OmitMaxTokens, "llama.cpp preset enables OmitMaxTokens");

            // Bulk add models.
            editor.BulkModelIdsText = "model-a, model-b\nqwen2.5-vl-7b";
            editor.AddBulkModelsCommand.Execute(null);
            Equal(3, editor.Models.Count, "bulk add appends unique ids and deduplicates existing");

            // Verify Azure Responses preset sets api + azureApiVersion.
            var azRespPreset = CustomProviderPreset.All.First(p => p.Key == "azure-responses");
            editor.ApplyPreset(azRespPreset);
            Equal("azure-openai-responses", editor.Api, "Azure Responses API");
            Equal(true, editor.IsAzureResponses, "IsAzureResponses true");
            Equal("v1", editor.AzureApiVersion, "Azure default api-version");
            var azDraft = editor.BuildDraft();
            Equal("v1", azDraft.Compat!["azureApiVersion"]!.Value.GetString(), "draft carries azureApiVersion");

            // Verify Azure Chat preset sets apiKeyHeader = api-key.
            var azChatPreset = CustomProviderPreset.All.First(p => p.Key == "azure-chat");
            editor.ApplyPreset(azChatPreset);
            Equal("openai-completions", editor.Api, "Azure Chat API");
            Equal("api-key", editor.AuthStyle, "Azure Chat sets api-key auth style");
            var azChatDraft = editor.BuildDraft();
            Equal("api-key", azChatDraft.Compat!["apiKeyHeader"]!.Value.GetString(), "draft carries apiKeyHeader");

            // Save posts draft cleanly.
            editor.ApplyPreset(llamaPreset);
            editor.Models[0].Id = "qwen2.5-vl-7b";
            await editor.SaveAsync();
            Check(savedBody is not null, "SaveAsync posted draft to host");
            Equal(true, savedBody!["models"]![0]!["omitMaxTokens"]!.GetValue<bool>(), "saved draft carries omitMaxTokens");
        }),

        Case("custom-providers.settings-azure-account-and-live-models-sse-refresh", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            JsonNode? accountPost = null;
            var catalogRound = 0;
            host.Respond = req =>
            {
                if (req.Method == "POST" && req.Path == "/v1/desk/accounts/api-key")
                {
                    accountPost = req.Body;
                    return (200, """{"id":"a1","provider":"azure","label":"Corp Azure","kind":"apiKey","status":"connected","masked":"az•••99"}""");
                }
                if (req.Method == "GET" && req.Path == "/v1/desk/accounts") return (200, "[]");
                if (req.Method == "GET" && req.Path == "/v1/desk/settings/tools") return (200, "{}");
                if (req.Method == "GET" && req.Path == "/v1/desk/status") return (200, """{"version":"1.7.0","pid":1,"startedAt":0,"dataDirectory":"C:\\data"}""");
                if (req.Method == "GET" && req.Path == "/v1/desk/models")
                {
                    catalogRound++;
                    if (catalogRound == 1)
                        return (200, """{"providers":[{"id":"openai","name":"OpenAI","connected":true,"models":[{"id":"gpt-4o","name":"GPT-4o","contextWindow":128000}]}]}""");
                    return (200, """
                        {
                          "providers": [
                            {"id":"openai","name":"OpenAI","connected":true,"models":[{"id":"gpt-4o","name":"GPT-4o","contextWindow":128000}]},
                            {"id":"llamacpp","name":"Local llama.cpp","connected":true,"models":[{"id":"qwen3-coder","name":"Qwen3 Coder","contextWindow":131072,"inputPrice":0,"outputPrice":0}]}
                          ]
                        }
                        """);
                }
                return (200, "{}");
            };

            var connected = await host.ServicesAsync();
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = new NullShell() };

            // 1. Settings › Accounts sends Azure settings map with API key.
            var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { });
            Check(settings.Sections.Contains(SettingsViewModel.CustomProviders), "Settings includes Custom providers section");
            var azureChoice = settings.KeyProviders.FirstOrDefault(p => p.Id == "azure");
            Check(azureChoice is not null, "KeyProviders includes Azure OpenAI");
            settings.KeyProvider = azureChoice;
            Equal(true, settings.IsAzureKeyProvider, "IsAzureKeyProvider toggles Azure inputs");
            settings.KeyLabel = "Corp Azure";
            settings.AzureBaseUrl = "https://corp.openai.azure.com/openai/v1";
            settings.AzureApiVersion = "2025-04-01-preview";
            settings.AzureDeploymentMap = "gpt-4.1=corp-gpt41";
            await settings.AddKeyAsync("az-secret-key");
            Check(accountPost is not null, "posted azure api key");
            Equal("https://corp.openai.azure.com/openai/v1", accountPost!["settings"]!["AZURE_OPENAI_BASE_URL"]!.GetValue<string>(), "sent AZURE_OPENAI_BASE_URL");
            Equal("2025-04-01-preview", accountPost["settings"]!["AZURE_OPENAI_API_VERSION"]!.GetValue<string>(), "sent AZURE_OPENAI_API_VERSION");
            Equal("gpt-4.1=corp-gpt41", accountPost["settings"]!["AZURE_OPENAI_DEPLOYMENT_NAME_MAP"]!.GetValue<string>(), "sent AZURE_OPENAI_DEPLOYMENT_NAME_MAP");
            Equal("", settings.AzureBaseUrl, "cleared Azure fields after save");

            // 2. MainViewModel `models` SSE event updates Catalog, DefaultPicker, and active ThreadViewModel.Composer.Picker live.
            using var main = new MainViewModel(services);
            await main.RefreshCatalogAsync();
            Equal(1, main.Catalog.Providers.Count, "initial catalog has 1 provider");
            var thread = new ThreadViewModel(services, new DeskThread { SessionId = "s1", AgentId = 1, Model = new ModelRef("openai", "gpt-4o") },
                new DeskProject { Id = "p1", Name = "repo", Path = @"E:\repo" }, main.Catalog);
            main.CurrentThread = thread;
            main.CurrentPage = settings;

            main.Handle(new DeskEvent("models", new JsonObject()));
            await WaitUntilAsync(() => Task.FromResult(main.Catalog.Providers.Count == 2 && thread.Composer.Picker.Providers.Count == 2 && settings.DefaultPicker.Providers.Count == 2),
                "models event refreshes catalog and pickers", TimeSpan.FromSeconds(5));
            Equal(2, thread.Composer.Picker.Providers.Count, "open thread composer receives newly added custom provider live");
            Equal("openai", thread.Composer.Picker.Selected?.Provider, "open thread keeps its selected provider on reload");
            Equal(2, settings.DefaultPicker.Providers.Count, "Settings › Defaults picker updates live");
            Equal("", ModelPicker.Price(main.Catalog.Providers[1].Models[0]), "zero-cost local model hides $0 / $0 price label");
        }),

        Case("custom-providers.xaml-views-load-with-zero-binding-errors", () => OnSta(() =>
        {
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = Temp("cp-xaml") }), Ui = new InlineDispatcher(), Shell = new NullShell() };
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
                var page = new CustomProvidersPageViewModel(services);
                page.Apply(JsonSerializer.Deserialize<CustomProviderListInfo>(InitialCustomProvidersJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
                var pageView = new PiSharp.Desktop.Views.Providers.CustomProvidersView { DataContext = page };
                Layout(pageView);

                var editor = new CustomProviderEditorViewModel(services, page, page.Apis, offline: false, preset: CustomProviderPreset.All[0]);
                editor.PopulateDiscovered(new CustomProviderTestInfo
                {
                    Ok = true,
                    Message = "Connected.",
                    Models = ["qwen3-coder"],
                    DiscoveredModels = [new DiscoveredModelDto { Id = "qwen3-coder", ContextWindow = 131072, Images = true, Status = "loaded" }],
                });
                editor.ShowDiscovered = true;
                var editorView = new PiSharp.Desktop.Views.Providers.CustomProviderEditorDialog { DataContext = editor };
                foreach (var tabName in new[] { "general", "models", "advanced", "preview" })
                {
                    editor.Tab = tabName;
                    Layout(editorView);
                }

                var importDialog = new CustomProviderImportViewModel(services, page);
                var importView = new PiSharp.Desktop.Views.Providers.CustomProviderImportDialog { DataContext = importDialog };
                Layout(importView);

                var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { });
                settings.KeyProvider = settings.KeyProviders.First(p => p.Id == "azure");
                settings.IsAddingKey = true;
                var settingsView = new PiSharp.Desktop.Views.SettingsView { DataContext = settings };
                Layout(settingsView);
                settings.Section = SettingsViewModel.CustomProviders;
                Layout(settingsView);

                Check(bindings.Lines.Count == 0, "no WPF binding errors in Custom Providers or Settings views: " + string.Join(" | ", bindings.Lines));
            }
            finally
            {
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(bindings);
            }
        })),
    ];
}
