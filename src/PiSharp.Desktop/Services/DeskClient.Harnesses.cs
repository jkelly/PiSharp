// Decision 0022 (docs/desktop-host-api.md, section 7): /v1/desk/harnesses* and external harness thread operations.
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    /// <summary>SSE path for an external-harness thread's <c>AgentModel</c> stream.</summary>
    public static string ExternalThreadEventsPath(string sessionId) =>
        "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/events";

    /// <summary><c>GET /v1/desk/harnesses</c>.</summary>
    public async Task<IReadOnlyList<DeskHarnessInfo>> HarnessesAsync(CancellationToken cancellationToken = default) =>
        await device.GetAsync("/v1/desk/harnesses", cancellationToken: cancellationToken).ConfigureAwait(false) is JsonArray arr
            ? DeskJson.Read<List<DeskHarnessInfo>>(arr) ?? []
            : [];

    /// <summary><c>POST /v1/desk/harnesses/{id}/probe</c>.</summary>
    public async Task<DeskHarnessInfo> ProbeHarnessAsync(string harnessId, CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskHarnessInfo>(await device.SendAsync(HttpMethod.Post, "/v1/desk/harnesses/" + Uri.EscapeDataString(harnessId) + "/probe",
            new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no harness probe result.");

    /// <summary><c>GET /v1/desk/harnesses/trust/{projectId}</c>.</summary>
    public async Task<DeskHarnessFolderTrust> HarnessFolderTrustAsync(string projectId, CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskHarnessFolderTrust>(await device.GetAsync("/v1/desk/harnesses/trust/" + Uri.EscapeDataString(projectId),
            cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no folder trust.");

    /// <summary><c>PUT /v1/desk/harnesses/trust/{projectId}</c>.</summary>
    public async Task<DeskHarnessFolderTrust> SetHarnessFolderTrustAsync(string projectId, bool trusted, CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskHarnessFolderTrust>(await device.SendAsync(HttpMethod.Put, "/v1/desk/harnesses/trust/" + Uri.EscapeDataString(projectId),
            new JsonObject { ["trusted"] = trusted }, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no folder trust.");

    /// <summary><c>GET /v1/desk/settings/harnesses</c>.</summary>
    public async Task<DeskHarnessesSettings> HarnessSettingsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskHarnessesSettings>(await device.GetAsync("/v1/desk/settings/harnesses", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>PUT /v1/desk/settings/harnesses</c>.</summary>
    public async Task<DeskHarnessesSettings> SaveHarnessSettingsAsync(DeskHarnessesSettings settings, CancellationToken cancellationToken = default) =>
        DeskJson.Read<DeskHarnessesSettings>(await device.SendAsync(HttpMethod.Put, "/v1/desk/settings/harnesses",
            DeskJson.Write(settings), cancellationToken: cancellationToken).ConfigureAwait(false)) ?? settings;

    /// <summary><c>POST /v1/desk/threads/{sessionId}/messages</c>.</summary>
    public Task SendExternalMessageAsync(string sessionId, string content, string? requestId = null, string? whenBusy = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["content"] = content };
        if (!string.IsNullOrWhiteSpace(requestId)) body["requestId"] = requestId;
        if (!string.IsNullOrWhiteSpace(whenBusy)) body["whenBusy"] = whenBusy;
        return device.SendAsync(HttpMethod.Post, "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/messages", body, cancellationToken: cancellationToken);
    }

    /// <summary><c>POST /v1/desk/threads/{sessionId}/abort</c>.</summary>
    public Task AbortExternalAsync(string sessionId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/abort", new JsonObject(), cancellationToken: cancellationToken);

    /// <summary><c>PATCH /v1/desk/threads/{sessionId}/config</c>.</summary>
    public Task ConfigureExternalAsync(string sessionId, JsonObject change, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/config", change, cancellationToken: cancellationToken);

    /// <summary><c>GET /v1/desk/threads/{sessionId}/plan-mode</c>.</summary>
    public async Task<bool> ExternalPlanModeAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var answer = await device.GetAsync("/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/plan-mode", cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer?["enabled"] is JsonValue val && val.TryGetValue<bool>(out var on) && on;
    }

    /// <summary><c>PATCH /v1/desk/threads/{sessionId}/plan-mode</c>.</summary>
    public Task SetExternalPlanModeAsync(string sessionId, bool enabled, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/plan-mode",
            new JsonObject { ["enabled"] = enabled }, cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/threads/{sessionId}/interactions/{taskId}</c>.</summary>
    public Task AnswerExternalInteractionAsync(string sessionId, long taskId, JsonObject answer, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post,
            "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/interactions/" + taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            answer, cancellationToken: cancellationToken);
}
