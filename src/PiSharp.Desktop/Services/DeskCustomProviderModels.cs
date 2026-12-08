// Client-side DTOs for /v1/desk/custom-providers (docs/desktop-host-api.md, section 7) and quick-start presets
// for OpenAI Chat Completions, OpenAI Responses, Azure OpenAI / Foundry, llama.cpp, Ollama, LM Studio, vLLM, and Anthropic.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Services;

/// <summary>GET /v1/desk/custom-providers.</summary>
public sealed record CustomProviderListInfo
{
    public string Path { get; init; } = "";
    public bool Exists { get; init; }
    public bool Valid { get; init; } = true;
    public string? Error { get; init; }
    public DateTimeOffset? Saved { get; init; }
    public long Size { get; init; }
    public bool Offline { get; init; }
    public string? CliModelsPath { get; init; }
    public bool HasCliModels { get; init; }
    public IReadOnlyList<string> Apis { get; init; } = [];
    public Dictionary<string, IReadOnlyList<string>?> EditableCompat { get; init; } = [];
    public IReadOnlyList<CustomProviderRowData> Providers { get; init; } = [];
    public IReadOnlyList<CustomModelOverrideInfo> Overrides { get; init; } = [];
    public IReadOnlyList<CustomBuiltinIgnoredInfo> Ignored { get; init; } = [];
}

/// <summary>One custom provider entry as returned by the host.</summary>
public sealed record CustomProviderRowData
{
    public CustomProviderMeta Provider { get; init; } = new();
    public string KeySource { get; init; } = "none";
    public string? KeyHint { get; init; }
    public bool? VariableSet { get; init; }
    public CustomProviderTestInfo? LastTest { get; init; }
}

/// <summary>Metadata of a custom provider in models.json.</summary>
public sealed record CustomProviderMeta
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public string Api { get; init; } = "";
    public string FileKey { get; init; } = "none";
    public string? KeyVariable { get; init; }
    public string? Problem { get; init; }
    public bool AuthHeader { get; init; }
    public IReadOnlyList<string> HeaderNames { get; init; } = [];
    public IReadOnlyList<string> Variables { get; init; } = [];
    public IReadOnlyList<CustomModelMeta> Models { get; init; } = [];
    public bool Loopback { get; init; }
    public bool Routed { get; init; }
}

/// <summary>Metadata of a custom model.</summary>
public sealed record CustomModelMeta
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Api { get; init; }
    public string? BaseUrl { get; init; }
    public bool Reasoning { get; init; }
    public bool Images { get; init; }
    public double? ContextWindow { get; init; }
    public double? MaxTokens { get; init; }
    public bool HasExplicitMaxTokens { get; init; }
    public double CostInput { get; init; }
    public double CostOutput { get; init; }
    public bool Priced { get; init; }
}

/// <summary>A built-in model override.</summary>
public sealed record CustomModelOverrideInfo
{
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public JsonObject Fields { get; init; } = [];
}

/// <summary>Ignored non-override fields on a built-in provider entry.</summary>
public sealed record CustomBuiltinIgnoredInfo
{
    public string Provider { get; init; } = "";
    public IReadOnlyList<string> Fields { get; init; } = [];
}

/// <summary>Editable custom provider draft sent to POST /v1/desk/custom-providers, /preview, and /test.</summary>
public sealed record CustomProviderDraftDto
{
    public string? OriginalId { get; init; }
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? BaseUrl { get; init; }
    public string? Api { get; init; }
    public bool AuthHeader { get; init; }
    public CustomProviderKeyDraftDto? Key { get; init; }
    public IReadOnlyList<CustomHeaderDraftDto>? Headers { get; init; }
    public Dictionary<string, JsonElement?>? Compat { get; init; }
    public IReadOnlyList<CustomModelDraftDto>? Models { get; init; }
}

/// <summary>Key section of a custom provider draft.</summary>
public sealed record CustomProviderKeyDraftDto
{
    public string? Source { get; init; }
    public string? Variable { get; init; }
    public string? ApiKey { get; init; }
    public string? Hint { get; init; }
    public bool? Set { get; init; }
    public string? Problem { get; init; }
}

/// <summary>Header entry in a custom provider draft.</summary>
public sealed record CustomHeaderDraftDto(string? Name, string? Value, bool Hidden = false);

/// <summary>Model entry in a custom provider draft.</summary>
public sealed record CustomModelDraftDto
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? Api { get; init; }
    public string? BaseUrl { get; init; }
    public bool Reasoning { get; init; }
    public bool Images { get; init; }
    public double? ContextWindow { get; init; }
    public double? MaxTokens { get; init; }
    public bool OmitMaxTokens { get; init; }
    public double? CostInput { get; init; }
    public double? CostOutput { get; init; }
    public double? CostCacheRead { get; init; }
    public double? CostCacheWrite { get; init; }
    public Dictionary<string, JsonElement?>? Compat { get; init; }
    public Dictionary<string, string?>? ThinkingLevelMap { get; init; }
}

/// <summary>Discovered model metadata from GET /models (llama.cpp, OpenRouter, Ollama, vLLM, Azure, etc.).</summary>
public sealed record DiscoveredModelDto
{
    public string Id { get; init; } = "";
    public string? Name { get; init; }
    public double? ContextWindow { get; init; }
    public bool? Images { get; init; }
    public bool? Reasoning { get; init; }
    public bool Embedding { get; init; }
    public string? Status { get; init; }
}

/// <summary>Connection test and model discovery result.</summary>
public sealed record CustomProviderTestInfo
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public bool Supported { get; init; } = true;
    public int? StatusCode { get; init; }
    public long? LatencyMs { get; init; }
    public string? Endpoint { get; init; }
    public IReadOnlyList<string> Models { get; init; } = [];
    public IReadOnlyList<DiscoveredModelDto> DiscoveredModels { get; init; } = [];
    public IReadOnlyList<string> Embeddings { get; init; } = [];
    public DateTimeOffset TestedAt { get; init; }
}

/// <summary>POST /v1/desk/custom-providers/preview.</summary>
public sealed record CustomProviderPreviewInfo(string? Json, bool Valid, string? Error);

/// <summary>GET /v1/desk/custom-providers/export.</summary>
public sealed record CustomProviderExportInfo(string Path, string FileName, string Json);

/// <summary>POST /v1/desk/custom-providers/import.</summary>
public sealed record CustomProviderImportInfo(int Providers, int Overrides, int Keys, IReadOnlyList<string> Warnings);

/// <summary>GET /v1/desk/custom-providers/variable/{name}.</summary>
public sealed record VariableStateInfo(string Name, bool Set);

/// <summary>POST /v1/desk/custom-providers/overrides.</summary>
public sealed record OverrideResultInfo(bool Exists, CustomModelOverrideInfo? Override);

/// <summary>A quick-start custom provider preset for the Desktop editor.</summary>
public sealed record CustomProviderPreset(
    string Key,
    string Title,
    string Subtitle,
    string DefaultId,
    string DisplayName,
    string BaseUrl,
    string Api,
    string KeySource,
    string? ApiKeyHeader = null,
    string? AzureApiVersion = null,
    bool OmitMaxTokensByDefault = false,
    bool? SupportsMaxOutputTokens = null,
    string? DefaultModelId = null,
    string? DefaultModelName = null)
{
    /// <summary>Built-in presets covering OpenAI Chat Completions, OpenAI Responses, Azure Endpoints, llama.cpp, and local servers.</summary>
    public static IReadOnlyList<CustomProviderPreset> All { get; } =
    [
        new("llamacpp", "llama.cpp", "Local llama-server with /v1/models discovery & uncapped output",
            "llamacpp", "llama.cpp", "http://localhost:8080/v1", "openai-completions", "none",
            OmitMaxTokensByDefault: true, SupportsMaxOutputTokens: false),
        new("openai-completions", "OpenAI Chat Completions", "Any OpenAI /chat/completions endpoint or gateway",
            "openai-compat", "OpenAI Compatible", "https://api.openai.com/v1", "openai-completions", "stored"),
        new("openai-responses", "OpenAI Responses API", "OpenAI /responses compatible endpoint or proxy",
            "openai-responses", "OpenAI Responses", "https://api.openai.com/v1", "openai-responses", "stored"),
        new("azure-responses", "Azure OpenAI Responses", "Azure OpenAI / Foundry /responses with api-key auth",
            "azure-responses", "Azure OpenAI Responses", "https://YOUR-RESOURCE.openai.azure.com/openai/v1", "azure-openai-responses", "stored",
            AzureApiVersion: "v1"),
        new("azure-chat", "Azure OpenAI / Foundry Chat", "Azure Chat Completions (v1 or deployment URL) with api-key header",
            "azure-chat", "Azure OpenAI Chat", "https://YOUR-RESOURCE.openai.azure.com/openai/v1", "openai-completions", "stored",
            ApiKeyHeader: "api-key"),
        new("ollama", "Ollama", "Local Ollama OpenAI-compatible server (:11434)",
            "ollama", "Ollama", "http://localhost:11434/v1", "openai-completions", "none"),
        new("lmstudio", "LM Studio", "Local LM Studio server (:1234)",
            "lmstudio", "LM Studio", "http://localhost:1234/v1", "openai-completions", "none"),
        new("vllm", "vLLM", "Self-hosted vLLM server (:8000)",
            "vllm", "vLLM", "http://localhost:8000/v1", "openai-completions", "none"),
        new("anthropic", "Anthropic Compatible", "Anthropic Messages (/v1/messages) proxy or gateway",
            "anthropic-custom", "Anthropic Compatible", "https://api.anthropic.com", "anthropic-messages", "stored"),
        new("custom", "Custom Endpoint", "Configure URL, protocol, auth, and models manually",
            "custom", "Custom Provider", "http://localhost:8080/v1", "openai-completions", "none"),
    ];
}
