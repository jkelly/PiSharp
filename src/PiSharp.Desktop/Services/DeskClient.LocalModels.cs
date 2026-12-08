// Client methods for /v1/desk/local-models (docs/desktop-host-api.md, section 8).
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    /// <summary><c>GET /v1/desk/local-models</c>: live GPU VRAM, binary probe, settings, and configured local GGUF models.</summary>
    public async Task<LocalLlamaSnapshotDto> LocalModelsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaSnapshotDto>(await device.GetAsync("/v1/desk/local-models", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>PUT /v1/desk/local-models/settings</c>: updates global llama-server path, eviction policy, VRAM reserve, and idle timeout.</summary>
    public async Task<LocalLlamaSettingsDto> SaveLocalModelSettingsAsync(LocalLlamaSettingsDto settings, CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaSettingsDto>(await device.SendAsync(HttpMethod.Put, "/v1/desk/local-models/settings", DeskJson.Write(settings), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? settings;

    /// <summary><c>POST /v1/desk/local-models/inspect</c>: reads a .gguf header and calculates VRAM estimate and live GPU fit.</summary>
    public async Task<LocalLlamaInspectDto> InspectLocalModelAsync(string modelPath, string? mmprojPath = null, LocalLlamaModelConfigDto? config = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["modelPath"] = modelPath };
        if (mmprojPath is not null) body["mmprojPath"] = mmprojPath;
        if (config is not null) body["config"] = DeskJson.Write(config);
        return DeskJson.Read<LocalLlamaInspectDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/local-models/inspect", body, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no GGUF inspection result.");
    }

    /// <summary><c>POST /v1/desk/local-models</c>: adds or updates a local GGUF model configuration.</summary>
    public async Task<LocalLlamaModelStatusDto> SaveLocalModelAsync(LocalLlamaModelConfigDto config, string? originalId = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["config"] = DeskJson.Write(config) };
        if (!string.IsNullOrWhiteSpace(originalId)) body["originalId"] = originalId;
        return DeskJson.Read<LocalLlamaModelStatusDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/local-models", body, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no saved local model.");
    }

    /// <summary><c>DELETE /v1/desk/local-models/{id}</c>: stops (if loaded) and removes a local GGUF model.</summary>
    public Task RemoveLocalModelAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/local-models/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    /// <summary><c>PUT /v1/desk/local-models/{id}/pin</c>: pins or unpins a local model against auto-eviction.</summary>
    public async Task<LocalLlamaModelConfigDto> SetLocalModelPinnedAsync(string id, bool pinned, CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaModelConfigDto>(await device.SendAsync(HttpMethod.Put, $"/v1/desk/local-models/{Uri.EscapeDataString(id)}/pin",
            new JsonObject { ["pinned"] = pinned }, cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no updated local model.");

    /// <summary><c>POST /v1/desk/local-models/{id}/load</c>: loads a local GGUF model into GPU VRAM.</summary>
    public async Task<LocalLlamaLoadResultDto> LoadLocalModelAsync(string id, bool? forceEvict = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject();
        if (forceEvict is { } flag) body["forceEvict"] = flag;
        return DeskJson.Read<LocalLlamaLoadResultDto>(await device.SendAsync(HttpMethod.Post, $"/v1/desk/local-models/{Uri.EscapeDataString(id)}/load", body,
            timeout: TimeSpan.FromMinutes(11), cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no load result.");
    }

    /// <summary><c>POST /v1/desk/local-models/{id}/unload</c>: unloads a running local model to reclaim GPU VRAM.</summary>
    public async Task<bool> UnloadLocalModelAsync(string id, bool force = false, CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaUnloadResultDto>(await device.SendAsync(HttpMethod.Post, $"/v1/desk/local-models/{Uri.EscapeDataString(id)}/unload",
            new JsonObject { ["force"] = force }, cancellationToken: cancellationToken).ConfigureAwait(false))?.Unloaded ?? false;

    /// <summary><c>POST /v1/desk/local-models/unload-idle</c>: unloads all idle non-pinned local models.</summary>
    public async Task<IReadOnlyList<string>> UnloadIdleLocalModelsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaUnloadIdleResultDto>(await device.SendAsync(HttpMethod.Post, "/v1/desk/local-models/unload-idle",
            new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))?.Unloaded ?? [];

    /// <summary><c>GET /v1/desk/local-models/{id}/logs</c>: recent llama-server stdout/stderr lines.</summary>
    public async Task<IReadOnlyList<string>> LocalModelLogsAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<LocalLlamaLogsDto>(await device.GetAsync($"/v1/desk/local-models/{Uri.EscapeDataString(id)}/logs", cancellationToken: cancellationToken).ConfigureAwait(false))?.Lines ?? [];
}
