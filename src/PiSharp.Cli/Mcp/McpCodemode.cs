// Pi 06a466935536f8c9bcacb2d5efc0fc021be1bdff (MIT): packages/coding-agent/src/extensions/codemode/index.ts
// (createCodemodeExtension: appendEntry, models, getToolNamespace, getToolGuidelines, getMode, getInlineBudget),
// packages/coding-agent/src/extensions/codemode/execute.ts (ctx.tools, ctx.executeTool, ctx.sessionManager.getBranch,
// ctx.modelRegistry) and packages/coding-agent/src/extensions/mcp/tools.ts (createMcpResultSchema, convertMcpResult: scripts
// receive the CallToolResult without _meta).
using System.Collections.Immutable;
using System.Text.Json;
using PiSharp.Cli.Extensions;
using PiSharp.Codemode;
using PiSharp.CodingAgent;
using PiSharp.Contracts;
using PiSharp.Contracts.ModelOperations;
using PiSharp.Extensions;
using PiSharp.Extensions.Facade.Context;

namespace PiSharp.Cli.Mcp;

/// <summary>The built-in <c>codemode</c> tool of production sessions: scripts run in a Jint sandbox (PiSharp.Codemode) and
/// call the session's nested tools through the shared invoker, with the codemode call as their parent. <c>store()</c> writes
/// are appended to the session as <c>codemode-store</c> custom entries, so each branch sees its own values.</summary>
internal static class McpCodemode
{
    internal const string Name = CodemodeToolDefinition.Name, RegistrationId = "codemode";

    /// <summary>A fresh definition for one generation; each binds to exactly one attachment.</summary>
    internal static McpDiscoveryExecutableDefinition Create(CodemodeMode mode, int? inlineBudget, Func<ICodemodeModelRuntime?> models,
        bool defaultActive = true, Func<IReadOnlySet<string>?>? getListedTools = null, Func<ImmutableArray<CodemodePendingNamespace>>? pending = null)
    {
        var withModels = true;
        return McpDiscoveryExecutableDefinition.CreateCodemode(RegistrationId, CodemodeToolDefinition.DescribeScripts(withModels),
            (code, attachment, invocation, token) => new(ExecuteAsync(code, attachment, invocation, models, pending?.Invoke() ?? [], token)),
            loadout => CodemodeToolDefinition.PrepareLoadout(loadout, mode,
                tool => tool.OutputSchema ?? OutputSchema(tool.Name, tool.Namespace), getListedTools),
            descriptor => descriptor with
            {
                DefaultActive = defaultActive, PromptGuidelines = CodemodeToolDefinition.PromptGuidelines,
                ConstrainedSampling = CodemodeToolDefinition.ConstrainedSampling,
                Renderers = CodemodeRenderer.Renderers,
                DirectCallError = CodemodeToolDefinition.DirectCallError
            });
    }

    /// <summary>tool.ts toCodemodeDeclaration's output schemas as PiSharp knows them when a tool does not carry one: read and bash
    /// declare theirs, MCP tools resolve to their CallToolResult (tools.ts createMcpResultSchema; the registered MCP tools carry it
    /// with their own output schema); other tools resolve to their text.</summary>
    internal static JsonData? OutputSchema(string name, ToolNamespace? toolNamespace) => name switch
    {
        "read" => PiSharp.Tools.Files.ReadWriteTools.ReadOutputSchema,
        "bash" => PiSharp.Tools.Processes.BashTool.OutputSchema,
        _ => IsMcpTool(name, toolNamespace) ? McpToolResults.ResultSchema(null) : null
    };

    /// <summary>index.ts reachesServer: whether a call that reaches <paramref name="reach"/> (<c>ToolDefinition.reachesTools</c>) needs
    /// the server: it reaches every tool, or one of its words contains the server's namespace, compared without case and punctuation
    /// as codemode resolves members (<c>tools.MCP__Docs__search</c> calls <c>mcp__docs__search</c>).</summary>
    internal static bool ReachesServer(ToolReach reach, string server)
    {
        ArgumentNullException.ThrowIfNull(reach);
        ArgumentNullException.ThrowIfNull(server);
        if (reach.IsAll) return true;
        var ns = Comparable(PiSharp.Extensions.Mcp.Configuration.McpCatalogPlanner.Namespace(server));
        return reach.Words.Any(word => Comparable(word).Contains(ns, StringComparison.Ordinal));
    }

    private static string Comparable(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");

    private static bool IsMcpTool(string name, ToolNamespace? toolNamespace) =>
        name.StartsWith("mcp__", StringComparison.Ordinal) && toolNamespace?.Name.StartsWith("mcp__", StringComparison.Ordinal) == true;

    private static async Task<JsonData> ExecuteAsync(string code, AgentSessionAttachment attachment, IExtensionToolInvocationContext invocation,
        Func<ICodemodeModelRuntime?> models, ImmutableArray<CodemodePendingNamespace> pending, CancellationToken token)
    {
        var host = new Host(attachment.Session, invocation, models, pending);
        try
        {
            return await CodemodeExecutor.ExecuteAsync(invocation.ToolCallId, code, host,
                partial => invocation.ReportUpdateAsync(partial, token), models: true, token).ConfigureAwait(false);
        }
        catch (CodemodeSourceException error)
        {
            // The agent loop reports a thrown error as an error result with the message.
            return JsonData.Parse(JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = error.Message } }, details = new { }, isError = true }));
        }
    }

    private sealed class Host(PersistentAgentSession session, IExtensionToolInvocationContext invocation, Func<ICodemodeModelRuntime?> models, ImmutableArray<CodemodePendingNamespace> pending) : ICodemodeHost
    {
        private ImmutableArray<CodemodeNestedTool> ReadTools()
        {
            // Tools of a catalog the session took during the run (a server that connected while the script waited) are callable too.
            var callable = invocation.Tools.Concat(session.GetLateNestedToolNames()).ToHashSet(StringComparer.Ordinal);
            return [.. session.CaptureToolCatalogRegistry().RegisteredTools
                .Select(tool => (Tool: tool, Name: tool.Declaration.Value.GetProperty("name").GetString()!))
                .Where(row => callable.Contains(row.Name) && row.Name != Name)
                .Select(row => new CodemodeNestedTool(row.Name,
                    row.Tool.Declaration.Value.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String ? description.GetString()! : "",
                    row.Tool.Declaration.Value.TryGetProperty("parameters", out var parameters) ? JsonData.FromElement(parameters) : JsonData.EmptyObject)
                {
                    Namespace = row.Tool.Namespace, PromptGuidelines = row.Tool.PromptGuidelines.IsDefault ? [] : row.Tool.PromptGuidelines,
                    OutputSchema = row.Tool.OutputSchema ?? OutputSchema(row.Name, row.Tool.Namespace)
                })];
        }
        private readonly Lazy<ICodemodeModelRuntime?> runtime = new(models);

        public ImmutableArray<CodemodeNestedTool> Tools => ReadTools();
        public ImmutableArray<CodemodePendingNamespace> PendingNamespaces => pending;
        public ICodemodeModelRuntime? Models => runtime.Value;
        public string? SessionId => session.Snapshot.Log.Header.Id;

        public async ValueTask<CodemodeNestedOutcome> ExecuteToolAsync(string name, JsonData? arguments, CancellationToken cancellationToken)
        {
            var outcome = await invocation.ExecuteToolAsync(name, arguments ?? JsonData.Null, new(cancellationToken)).ConfigureAwait(false);
            JsonData? scriptValue = null;
            if (IsMcpTool(name, Tools.FirstOrDefault(tool => tool.Name == name)?.Namespace) && outcome.Result.Value.ValueKind == JsonValueKind.Object &&
                outcome.Result.Value.TryGetProperty("structuredContent", out var callToolResult) && callToolResult.ValueKind == JsonValueKind.Object &&
                outcome.Result.Value.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object && details.TryGetProperty("server", out _))
                // convertMcpResult: the tool's structuredContent is the CallToolResult without _meta (production servers).
                scriptValue = JsonData.FromElement(callToolResult);
            else if (IsMcpTool(name, Tools.FirstOrDefault(tool => tool.Name == name)?.Namespace) && outcome.Result.Value.ValueKind == JsonValueKind.Object)
            {
                // A raw CallToolResult: the script receives it without _meta.
                var fields = outcome.Result.Value.EnumerateObject().Where(property => property.Name is not ("_meta" or "details" or "usage"))
                    .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
                scriptValue = JsonData.Parse(JsonSerializer.Serialize(fields));
            }
            return new(outcome.ToolCallId, outcome.Result, outcome.IsError) { ScriptValue = scriptValue };
        }

        public IReadOnlyList<KeyValuePair<string, JsonData>> ReadStore() =>
            CodemodeStore.Read(session.Snapshot.Context.Ancestry.Where(entry => entry.Type == "custom").Select(entry =>
                (entry.WireBody.Value.TryGetProperty("customType", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null,
                 entry.WireBody.Value.TryGetProperty("data", out var data) ? data : default)));

        public async ValueTask AppendStoreEntryAsync(JsonData data, CancellationToken cancellationToken) =>
            await session.AppendRunCustomEntryAsync(CodemodeToolDefinition.StoreEntryType, data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The CLI's model registry as scripts reach it (IMPL-B's facade): resolution by provider and id. Entries keep their
    /// headers for the model calls; <see cref="CodemodeExecutor"/> drops them from what scripts see.</summary>
    internal sealed class ModelRuntime(NativeExtensionModelOperations operations) : ICodemodeModelRuntime
    {
        public static ModelRuntime CreateDefault(Func<bool>? llamaProvider = null) => new(new(NativeExtensionModelOperations.CreateDefaultRegistry(
            PiSharp.Cli.Commands.LiveSessionRuntime.Default.ReadEnvironment, PiSharp.Cli.Commands.LiveSessionRuntime.Default.AuthPath,
            llamaProvider: llamaProvider, modelsPath: PiSharp.Cli.Commands.LiveSessionRuntime.Default.ModelsPath)));
        public ImmutableArray<JsonData> GetModelsOfType(ModelType type, string? provider) => operations.GetModelsOfType(type, provider);
        public Task<ImmutableArray<JsonData>> GetAvailableOfTypeAsync(ModelType type, string? provider, CancellationToken cancellationToken) =>
            operations.GetAvailableOfTypeAsync(type, provider, cancellationToken);
        public JsonData? GetModelOfType(ModelType type, string provider, string id) => operations.GetModelOfType(type, provider, id);
        public Task<ClassifierResult> ClassifyAsync(JsonData model, ClassifierContext context, CancellationToken cancellationToken) =>
            operations.ClassifyAsync(model, context, null, cancellationToken);
        public Task<ClassifierResult> ClassifyAsync(JsonData model, ClassifierContext context, string? sessionId, CancellationToken cancellationToken) =>
            operations.ClassifyAsync(model, context, string.IsNullOrEmpty(sessionId) ? null : new ExtensionModelRequestOptions { SessionId = sessionId }, cancellationToken);
        public Task<AssistantImages> GenerateImagesAsync(JsonData model, ImagesContext context, CancellationToken cancellationToken) =>
            GenerateImagesAsync(model, context, null, cancellationToken);
        public Task<AssistantImages> GenerateImagesAsync(JsonData model, ImagesContext context, CodemodeImageOptions? options, CancellationToken cancellationToken) =>
            operations.GenerateImagesAsync(model, context, options is null ? null : new ExtensionModelRequestOptions
            {
                AspectRatio = options.AspectRatio, Size = options.Size, SessionId = options.SessionId
            }, cancellationToken);
    }
}
