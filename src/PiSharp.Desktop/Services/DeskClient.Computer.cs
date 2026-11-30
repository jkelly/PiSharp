// Decision 0021 (PiSharp Desktop computer use): the /v1/desk/computer routes of docs/desktop-host-api.md section 6.
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    /// <summary><c>GET /v1/desk/computer/settings</c>.</summary>
    public async Task<ComputerSettingsInfo> ComputerSettingsAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<ComputerSettingsInfo>(await device.GetAsync("/v1/desk/computer/settings", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>PUT /v1/desk/computer/settings</c>: every field of <paramref name="settings"/>; the host checks and normalises them.</summary>
    public async Task<ComputerSettingsInfo> SetComputerSettingsAsync(ComputerSettingsInfo settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var body = new JsonObject
        {
            ["mode"] = settings.Mode,
            ["blockedApps"] = Strings(settings.BlockedApps),
            ["fullScreenApps"] = Strings(settings.FullScreenApps),
            ["idleSeconds"] = settings.IdleSeconds,
            ["stopHotkey"] = settings.StopHotkey,
            ["screenshotLongEdge"] = settings.ScreenshotLongEdge,
            ["screenshotAfterActions"] = settings.ScreenshotAfterActions,
        };
        return DeskJson.Read<ComputerSettingsInfo>(await device.SendAsync(HttpMethod.Put, "/v1/desk/computer/settings", body, cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? settings;
    }

    /// <summary><c>GET /v1/desk/computer/status</c>.</summary>
    public async Task<ComputerStatusInfo> ComputerStatusAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<ComputerStatusInfo>(await device.GetAsync("/v1/desk/computer/status", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    /// <summary><c>POST /v1/desk/computer/stop</c>: aborts every computer-using run and turns computer use off. Answers the threads stopped.</summary>
    public async Task<IReadOnlyList<string>> StopComputerAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<string>>((await device.SendAsync(HttpMethod.Post, "/v1/desk/computer/stop", new JsonObject(), cancellationToken: cancellationToken)
            .ConfigureAwait(false))?["stopped"]) ?? [];

    /// <summary><c>GET /v1/desk/computer/threads/{sessionId}</c>.</summary>
    public async Task<ComputerChoiceInfo> ThreadComputerAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Choice(await device.GetAsync(ComputerPath("threads", sessionId), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>PUT /v1/desk/computer/threads/{sessionId}</c> with <c>{ enabled, mode }</c>; a null mode is the settings' mode.</summary>
    public async Task<ComputerChoiceInfo> SetThreadComputerAsync(string sessionId, bool enabled, string? mode, CancellationToken cancellationToken = default) =>
        Choice(await device.SendAsync(HttpMethod.Put, ComputerPath("threads", sessionId), ChoiceBody(enabled, mode), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>DELETE /v1/desk/computer/threads/{sessionId}/grants/{subject}</c>.</summary>
    public Task RevokeComputerGrantAsync(string sessionId, string subject, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, ComputerPath("threads", sessionId) + "/grants/" + Uri.EscapeDataString(subject), cancellationToken: cancellationToken);

    /// <summary><c>GET /v1/desk/computer/tasks/{taskId}</c>.</summary>
    public async Task<ComputerChoiceInfo> TaskComputerAsync(string taskId, CancellationToken cancellationToken = default) =>
        Choice(await device.GetAsync(ComputerPath("tasks", taskId), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>PUT /v1/desk/computer/tasks/{taskId}</c> with <c>{ enabled, mode }</c>.</summary>
    public async Task<ComputerChoiceInfo> SetTaskComputerAsync(string taskId, bool enabled, string? mode, CancellationToken cancellationToken = default) =>
        Choice(await device.SendAsync(HttpMethod.Put, ComputerPath("tasks", taskId), ChoiceBody(enabled, mode), cancellationToken: cancellationToken).ConfigureAwait(false));

    private static JsonObject ChoiceBody(bool enabled, string? mode) => new() { ["enabled"] = enabled, ["mode"] = mode };

    private static ComputerChoiceInfo Choice(JsonNode? answer) =>
        DeskJson.Read<ComputerChoiceInfo>(answer) ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no computer-use choice.");

    private static string ComputerPath(string kind, string id) => "/v1/desk/computer/" + kind + "/" + Uri.EscapeDataString(id);

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)JsonValue.Create(value)!)]);
}
