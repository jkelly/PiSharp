// Client methods for /v1/desk/custom-providers (docs/desktop-host-api.md, section 7).
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    /// <summary><c>GET /v1/desk/custom-providers</c>: all custom providers, built-in overrides, schema metadata, and CLI path status.</summary>
    public async Task<CustomProviderListInfo> CustomProvidersAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderListInfo>(await device.GetAsync("/v1/desk/custom-providers", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>GET /v1/desk/custom-providers/{id}</c>: editable draft of a custom provider (never includes secrets).</summary>
    public async Task<CustomProviderDraftDto> CustomProviderDraftAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderDraftDto>(await device.GetAsync("/v1/desk/custom-providers/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no custom provider draft.");

    /// <summary><c>POST /v1/desk/custom-providers</c>: saves (adds or updates/renames) a custom provider.</summary>
    public async Task<CustomProviderRowData> SaveCustomProviderAsync(CustomProviderDraftDto draft, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderRowData>(await device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers", DeskJson.Write(draft), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no saved provider.");

    /// <summary><c>DELETE /v1/desk/custom-providers/{id}</c>: removes a custom provider and its stored vault keys.</summary>
    public Task RemoveCustomProviderAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/custom-providers/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/custom-providers/{id}/duplicate</c>: copies an existing custom provider without its stored key.</summary>
    public async Task<CustomProviderRowData> DuplicateCustomProviderAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderRowData>(await device.SendAsync(HttpMethod.Post, $"/v1/desk/custom-providers/{Uri.EscapeDataString(id)}/duplicate", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no duplicated provider.");

    /// <summary><c>POST /v1/desk/custom-providers/preview</c>: validates a draft and returns the formatted models.json fragment.</summary>
    public async Task<CustomProviderPreviewInfo> PreviewCustomProviderAsync(CustomProviderDraftDto draft, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderPreviewInfo>(await device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers/preview", DeskJson.Write(draft), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? new CustomProviderPreviewInfo(null, false, "The host sent no preview.");

    /// <summary><c>POST /v1/desk/custom-providers/test</c>: tests an unsaved draft and discovers models via GET /models.</summary>
    public async Task<CustomProviderTestInfo> TestCustomProviderAsync(CustomProviderDraftDto draft, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderTestInfo>(await device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers/test", DeskJson.Write(draft),
            timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? new CustomProviderTestInfo { Ok = false, Message = "The host sent no test result." };

    /// <summary><c>POST /v1/desk/custom-providers/{id}/test</c>: tests a saved custom provider and records the result.</summary>
    public async Task<CustomProviderTestInfo> TestSavedCustomProviderAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderTestInfo>(await device.SendAsync(HttpMethod.Post, $"/v1/desk/custom-providers/{Uri.EscapeDataString(id)}/test", new JsonObject(),
            timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? new CustomProviderTestInfo { Ok = false, Message = "The host sent no test result." };

    /// <summary><c>GET /v1/desk/custom-providers/export</c>: exports redacted models.json.</summary>
    public async Task<CustomProviderExportInfo> ExportCustomProvidersAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<CustomProviderExportInfo>(await device.GetAsync("/v1/desk/custom-providers/export", cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no export.");

    /// <summary><c>POST /v1/desk/custom-providers/import</c>: imports models.json text or ~/.pi/agent/models.json.</summary>
    public async Task<CustomProviderImportInfo> ImportCustomProvidersAsync(string? json, bool fromCli = false, bool replace = false, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["replace"] = replace };
        if (fromCli) body["fromCli"] = true;
        else if (json is not null) body["json"] = json;
        return DeskJson.Read<CustomProviderImportInfo>(await device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers/import", body, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? new CustomProviderImportInfo(0, 0, 0, []);
    }

    /// <summary><c>GET /v1/desk/custom-providers/variable/{name}</c>: checks whether an env var is set on the host.</summary>
    public async Task<VariableStateInfo> CheckVariableAsync(string name, CancellationToken cancellationToken = default) =>
        DeskJson.Read<VariableStateInfo>(await device.GetAsync("/v1/desk/custom-providers/variable/" + Uri.EscapeDataString(name), cancellationToken: cancellationToken).ConfigureAwait(false))
        ?? new VariableStateInfo(name, false);

    /// <summary><c>POST /v1/desk/custom-providers/overrides</c>: saves a built-in model override.</summary>
    public async Task<OverrideResultInfo> SaveModelOverrideAsync(string provider, string model, string? json = null, string? field = null, string? value = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["provider"] = provider, ["model"] = model };
        if (json is not null) body["json"] = json;
        if (field is not null) body["field"] = field;
        if (value is not null) body["value"] = value;
        return DeskJson.Read<OverrideResultInfo>(await device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers/overrides", body, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? new OverrideResultInfo(false, null);
    }

    /// <summary><c>POST /v1/desk/custom-providers/overrides/remove</c>: removes a built-in model override.</summary>
    public Task RemoveModelOverrideAsync(string provider, string model, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, "/v1/desk/custom-providers/overrides/remove", new JsonObject { ["provider"] = provider, ["model"] = model }, cancellationToken: cancellationToken);
}
