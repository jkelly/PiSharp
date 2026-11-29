// Decision 0020 (docs/desktop-host-api.md, section 5.4): the Tools/Skills seams of DeskTools: the desk-skills and scripts extensions in every
// session's registry, the Allow policy of read_skill and read script tools, the routes and the "session" operation desk-context reads.
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTools
{
    static partial void OpenSkills(Desk desk) => SkillsArea.Open(desk);

    static partial void InstallSkills(Desk desk, HostedSessionContext context, IRegistry registry) => SkillsArea.Of(desk)?.Install(context, registry);

    static partial void PolicySkills(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy) =>
        policy = SkillsArea.Of(desk)?.Policy(sessionId, tool);

    static partial void CloseSkills(Desk desk, ref Task? closing)
    {
        SkillsArea.Of(desk)?.Dispose();
        closing = Task.CompletedTask;
    }

    static partial void SkillsOperation(Desk desk, string operation, JsonObject arguments, CancellationToken token, ref Task<JsonNode?>? result)
    {
        try
        {
            var area = Area(desk);
            result = operation switch
            {
                "session" => Task.FromResult<JsonNode?>(area.SessionSummary(arguments["sessionId"] is JsonValue id && id.TryGetValue<string>(out var sessionId)
                    ? sessionId : throw new DeskException("invalid", "sessionId is required."))),
                _ => throw new DeskException("invalid", $"Unknown skills operation \"{operation}\"."),
            };
        }
        catch (DeskException error)
        {
            result = Task.FromException<JsonNode?>(error);
        }
    }

    static partial void MapSkills(Desk desk, RouteGroupBuilder group)
    {
        group.MapGet("/skills", (HttpContext http) => DeskRoutes.JsonResult(Area(desk).ListSkills(ProjectIdOf(http))));
        group.MapGet("/script-tools", (HttpContext http) => DeskRoutes.JsonResult(Area(desk).ListScriptTools(ProjectIdOf(http))));
        group.MapPatch("/script-tools/{name}", async Task<IResult> (HttpContext http, string name) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var trusted = body["trusted"] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : throw new DeskException("invalid", "trusted must be true or false.");
            return DeskRoutes.JsonResult(Area(desk).SetTrust(name, ProjectIdOf(http), trusted));
        });
        group.MapPost("/script-tools/reload", () =>
        {
            Area(desk).Reload(force: true);
            return Results.NoContent();
        });
    }

    private static SkillsArea Area(Desk desk) => SkillsArea.Of(desk) ?? throw new DeskException("unavailable", "Skills and script tools are closed.");

    private static string? ProjectIdOf(HttpContext http) => http.Request.Query["projectId"].ToString() is { Length: > 0 } id ? id : null;
}
