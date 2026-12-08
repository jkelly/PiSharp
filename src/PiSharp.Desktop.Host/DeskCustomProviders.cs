// Desktop Host /v1/desk/custom-providers routes and DTOs (docs/desktop-host-api.md, section 7).
// Delegates persistence, validation, DPAPI vault key management, and connection testing to Workbench's CustomProviderService
// and CustomProviderTester, and signals DeskEventKinds.Models whenever custom providers or built-in overrides change.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable.Client;
using PiSharp.WebAgent.Credentials;
using PiSharp.WebAgent.CustomProviders;

namespace PiSharp.Desktop.Host;

/// <summary>JSON options for custom-provider payloads (camelCase enums, omit nulls).</summary>
internal static class DeskCustomProviderJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

/// <summary>GET /v1/desk/custom-providers.</summary>
internal sealed record DeskCustomProviderList(
    string Path,
    bool Exists,
    bool Valid,
    string? Error,
    DateTimeOffset? Saved,
    long Size,
    bool Offline,
    string? CliModelsPath,
    bool HasCliModels,
    IReadOnlyList<string> Apis,
    IReadOnlyDictionary<string, IReadOnlyList<string>?> EditableCompat,
    IReadOnlyList<DeskCustomProviderRow> Providers,
    IReadOnlyList<DeskModelOverride> Overrides,
    IReadOnlyList<BuiltinIgnoredInfo> Ignored);

/// <summary>One custom provider row with its key state and last connection test (never a secret).</summary>
internal sealed record DeskCustomProviderRow(
    CustomProviderInfo Provider,
    string KeySource,
    string? KeyHint,
    bool? VariableSet,
    CustomProviderTest? LastTest);

/// <summary>One built-in model override.</summary>
internal sealed record DeskModelOverride(string Provider, string Model, JsonObject Fields);

/// <summary>GET /v1/desk/custom-providers/export.</summary>
internal sealed record DeskCustomProviderExport(string Path, string FileName, string Json);

/// <summary>GET /v1/desk/custom-providers/variable/{name}.</summary>
internal sealed record DeskVariableState(string Name, bool Set);

/// <summary>POST /v1/desk/custom-providers/overrides response.</summary>
internal sealed record DeskOverrideResult(bool Exists, DeskModelOverride? Override);

/// <summary>Maps <c>/v1/desk/custom-providers</c>.</summary>
internal static class DeskCustomProviders
{
    public static void Map(Desk desk, RouteGroupBuilder deskGroup)
    {
        var group = deskGroup.MapGroup("/custom-providers");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context).ConfigureAwait(false);
        });

        group.MapGet("", () => Json(List(desk)));
        group.MapGet("/export", () => Json(new DeskCustomProviderExport(desk.CustomProviders.Current.Path, CustomProviderStore.FileName, desk.CustomProviders.Export())));
        group.MapGet("/variable/{name}", (string name) =>
        {
            var trimmed = name.Trim().TrimStart('$');
            if (!CustomProviderJson.IsVariable(trimmed))
                throw new DeskException(DurableErrorCodes.Invalid, "Enter a variable name: letters, digits and underscores.");
            return Json(new DeskVariableState(trimmed, desk.CustomProviders.IsSet(trimmed)));
        });
        group.MapGet("/{id}", (string id) =>
            desk.CustomProviders.Draft(id) is { } draft
                ? Json(draft)
                : throw new DeskException(DurableErrorCodes.NotFound, $"There is no custom provider {id}."));

        group.MapPost("", async Task<IResult> (HttpContext http) =>
        {
            var draft = await ReadDraftAsync(http).ConfigureAwait(false);
            var saved = await desk.CustomProviders.SaveAsync(draft, http.RequestAborted).ConfigureAwait(false);
            desk.Events.Signal(DeskEventKinds.Models);
            return Json(Row(desk.CustomProviders, saved));
        });
        group.MapPost("/preview", async Task<IResult> (HttpContext http) =>
        {
            var draft = await ReadDraftAsync(http).ConfigureAwait(false);
            return Json(desk.CustomProviders.Preview(draft));
        });
        group.MapPost("/test", async Task<IResult> (HttpContext http) =>
        {
            var draft = await ReadDraftAsync(http).ConfigureAwait(false);
            return Json(await desk.CustomProviderTester.TestAsync(draft, http.RequestAborted).ConfigureAwait(false));
        });
        group.MapPost("/import", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var replace = body["replace"] is JsonValue replaceVal && replaceVal.TryGetValue<bool>(out var replaceFlag) && replaceFlag;
            var fromCli = body["fromCli"] is JsonValue cliVal && cliVal.TryGetValue<bool>(out var cliFlag) && cliFlag;
            string text;
            if (fromCli)
            {
                var cliPath = CliModelsPath();
                if (!File.Exists(cliPath))
                    throw new DeskException(DurableErrorCodes.NotFound, $"Pi CLI models.json was not found at {cliPath}.");
                text = await File.ReadAllTextAsync(cliPath, http.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                text = body["json"] is JsonValue jsonVal && jsonVal.TryGetValue<string>(out var rawJson) ? rawJson
                    : body["text"] is JsonValue textVal && textVal.TryGetValue<string>(out var rawText) ? rawText
                    : throw new DeskException(DurableErrorCodes.Invalid, "Send json text or set fromCli: true.");
            }
            var result = await desk.CustomProviders.ImportAsync(text, replace, http.RequestAborted).ConfigureAwait(false);
            desk.Events.Signal(DeskEventKinds.Models);
            return Json(result);
        });
        group.MapPost("/overrides", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var provider = ReadString(body, "provider") ?? "";
            var model = ReadString(body, "model") ?? "";
            var json = ReadString(body, "json");
            var field = ReadString(body, "field");
            var value = ReadString(body, "value");
            JsonObject? fields = null;
            if (json is not null)
            {
                fields = CustomProviderJson.ParseObject(json, out var parseError)
                    ?? throw new DeskException(DurableErrorCodes.Invalid, parseError?.Replace("models.json", "The override", StringComparison.Ordinal) ?? "Enter a JSON object.");
            }
            var saved = await desk.CustomProviders.SaveOverrideAsync(provider, model, fields, field, value, http.RequestAborted).ConfigureAwait(false);
            desk.Events.Signal(DeskEventKinds.Models);
            return Json(new DeskOverrideResult(saved is not null, saved is null ? null : new DeskModelOverride(saved.Provider, saved.Model, saved.Fields)));
        });
        group.MapPost("/overrides/remove", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var provider = ReadString(body, "provider") ?? "";
            var model = ReadString(body, "model") ?? "";
            var removed = await desk.CustomProviders.RemoveOverrideAsync(provider, model, http.RequestAborted).ConfigureAwait(false);
            if (!removed) throw new DeskException(DurableErrorCodes.NotFound, "That model has no override.");
            desk.Events.Signal(DeskEventKinds.Models);
            return Results.NoContent();
        });
        group.MapDelete("/{id}", async Task<IResult> (HttpContext http, string id) =>
        {
            _ = await desk.CustomProviders.RemoveAsync(id, http.RequestAborted).ConfigureAwait(false);
            desk.Events.Signal(DeskEventKinds.Models);
            return Results.NoContent();
        });
        group.MapPost("/{id}/duplicate", async Task<IResult> (HttpContext http, string id) =>
        {
            var copy = await desk.CustomProviders.DuplicateAsync(id, http.RequestAborted).ConfigureAwait(false);
            desk.Events.Signal(DeskEventKinds.Models);
            return Json(Row(desk.CustomProviders, copy));
        });
        group.MapPost("/{id}/test", async Task<IResult> (HttpContext http, string id) =>
            Json(await desk.CustomProviderTester.TestSavedAsync(id, http.RequestAborted).ConfigureAwait(false)));
    }

    internal static DeskCustomProviderList List(Desk desk)
    {
        var service = desk.CustomProviders;
        var snapshot = service.Current;
        var cliPath = CliModelsPath();
        return new DeskCustomProviderList(
            snapshot.Path,
            snapshot.Exists,
            snapshot.Valid,
            snapshot.Error,
            snapshot.Saved,
            snapshot.Size,
            desk.CredentialsOptions.Offline,
            cliPath,
            File.Exists(cliPath),
            CustomProviderJson.Apis,
            CustomProviderJson.EditableCompat,
            [.. snapshot.Providers.Select(provider => Row(service, provider))],
            [.. snapshot.Overrides.Select(item => new DeskModelOverride(item.Provider, item.Model, item.Fields))],
            snapshot.Ignored);
    }

    internal static DeskCustomProviderRow Row(CustomProviderService service, CustomProviderInfo provider) =>
        new(
            provider,
            service.KeySource(provider) switch
            {
                CustomKeySource.Stored => "stored",
                CustomKeySource.Environment => "env",
                CustomKeySource.Unsupported => "unsupported",
                _ => "none",
            },
            service.StoredKey(provider.Id)?.Hint,
            provider.KeyVariable is { } variable ? service.IsSet(variable) : null,
            service.LastTest(provider.Id));

    internal static string CliModelsPath()
    {
        var agentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        if (!string.IsNullOrWhiteSpace(agentDir)) return Path.Join(agentDir.Trim(), CustomProviderStore.FileName);
        return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent", CustomProviderStore.FileName);
    }

    private static async Task<CustomProviderDraft> ReadDraftAsync(HttpContext http)
    {
        var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
        return body.Deserialize<CustomProviderDraft>(DeskCustomProviderJson.Options)
            ?? throw new DeskException(DurableErrorCodes.Invalid, "Send a custom provider JSON object.");
    }

    private static string? ReadString(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be a string."),
        };

    private static IResult Json<T>(T value, int status = 200) => Results.Json(value, DeskCustomProviderJson.Options, statusCode: status);
}
