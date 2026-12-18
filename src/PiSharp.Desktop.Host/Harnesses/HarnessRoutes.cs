// Decision 0022 (docs/desktop-host-api.md, section 7): /v1/desk/harnesses* and external thread routes.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace PiSharp.Desktop.Host.Harnesses;

/// <summary>Maps decision 0022's external harness routes under <c>/v1/desk</c>.</summary>
internal static class HarnessRoutes
{
    public static void Map(Desk desk, RouteGroupBuilder group, IHostApplicationLifetime lifetime)
    {
        group.MapGet("/harnesses", async Task<IResult> (HttpContext http) =>
            DeskRoutes.JsonResult(await desk.Harnesses.ListHarnessesAsync(http.RequestAborted).ConfigureAwait(false)));

        group.MapPost("/harnesses/{id}/probe", async Task<IResult> (HttpContext http, string id) =>
            DeskRoutes.JsonResult(await desk.Harnesses.ProbeAsync(id, http.RequestAborted).ConfigureAwait(false)));

        // Security review 2026-12-17 (M8): no external harness starts in a project folder until the person trusts it here.
        group.MapGet("/harnesses/trust/{projectId}", (string projectId) =>
            DeskRoutes.JsonResult(desk.Harnesses.FolderTrust(projectId)));

        group.MapPut("/harnesses/trust/{projectId}", async Task<IResult> (HttpContext http, string projectId) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var trusted = body["trusted"] is JsonValue value && value.TryGetValue<bool>(out var flag)
                ? flag
                : throw new DeskException("invalid", "trusted must be true or false.");
            return DeskRoutes.JsonResult(desk.Harnesses.SetFolderTrust(projectId, trusted));
        });

        group.MapGet("/settings/harnesses", () =>
            DeskRoutes.JsonResult(desk.Harnesses.Settings.Get()));

        group.MapPut("/settings/harnesses", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var parsed = body.Deserialize<HarnessesSettingsDocument>(DeskJson.Options) ?? new HarnessesSettingsDocument();
            return DeskRoutes.JsonResult(desk.Harnesses.SaveSettings(parsed));
        });

        // External harness thread endpoints (mirroring the durable /v1/sessions/{s}/agents/{a}/* operations).
        group.MapGet("/threads/{sessionId}/events", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.StartAsync(http.RequestAborted).ConfigureAwait(false);
            await runtime.StreamEventsAsync(new HttpContextLike(http), lifetime.ApplicationStopping).ConfigureAwait(false);
            return Results.Empty;
        });

        group.MapPost("/threads/{sessionId}/messages", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var content = body["content"] is JsonValue val && val.TryGetValue<string>(out var text) ? text : null;
            await runtime.SendMessageAsync(content ?? "", http.RequestAborted).ConfigureAwait(false);
            return DeskRoutes.JsonResult(new JsonObject { ["ok"] = true });
        });

        group.MapPost("/threads/{sessionId}/abort", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            await runtime.AbortAsync(http.RequestAborted).ConfigureAwait(false);
            return DeskRoutes.JsonResult(new JsonObject { ["ok"] = true });
        });

        group.MapPatch("/threads/{sessionId}/config", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            string? modelId = null;
            if (body["model"] is JsonObject modelObj && modelObj["modelId"] is JsonValue mv && mv.TryGetValue<string>(out var mid))
                modelId = mid;
            else if (body["modelId"] is JsonValue direct && direct.TryGetValue<string>(out var dmid))
                modelId = dmid;
            var thinkingLevel = body["thinkingLevel"] is JsonValue tv && tv.TryGetValue<string>(out var tl) ? tl : null;
            bool? planMode = body["planMode"] is JsonValue pv && pv.TryGetValue<bool>(out var pm) ? pm : null;
            await runtime.ConfigureAsync(modelId, thinkingLevel, planMode, http.RequestAborted).ConfigureAwait(false);
            return DeskRoutes.JsonResult(new JsonObject { ["ok"] = true });
        });

        group.MapGet("/threads/{sessionId}/plan-mode", (string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            return DeskRoutes.JsonResult(new JsonObject { ["enabled"] = runtime.GetPlanMode() });
        });

        group.MapPatch("/threads/{sessionId}/plan-mode", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var enabled = body["enabled"] is JsonValue pv && pv.TryGetValue<bool>(out var flag)
                ? flag
                : throw new DeskException("invalid", "enabled must be true or false.");
            await runtime.ConfigureAsync(modelId: null, thinkingLevel: null, planMode: enabled, http.RequestAborted).ConfigureAwait(false);
            return DeskRoutes.JsonResult(new JsonObject { ["enabled"] = enabled });
        });

        group.MapPost("/threads/{sessionId}/interactions/{taskId:long}", async Task<IResult> (HttpContext http, string sessionId, long taskId) =>
        {
            var runtime = desk.Harnesses.Require(sessionId);
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            runtime.AnswerInteraction(taskId, body);
            return DeskRoutes.JsonResult(new JsonObject { ["ok"] = true });
        });
    }
}
