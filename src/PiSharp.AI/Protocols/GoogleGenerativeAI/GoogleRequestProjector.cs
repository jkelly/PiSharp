// Pi fb0fe823539f6d04850f6e34748c01f01f212e1f (MIT): packages/ai/src/api/google-generative-ai.ts, google-vertex.ts (buildParams), google-shared.ts,
// constrained-sampling.ts, transform-messages.ts and utils/transcript.ts.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Contracts;

namespace PiSharp.AI.Protocols.GoogleGenerativeAI;

/// <summary>Pure direct-stream SDK parameter projection. Inputs and full model JSON remain owned.</summary>
public static class GoogleRequestProjector
{
    public static JsonData Project(ChatRequest request, GoogleGenerativeAIOptions options)
        => ProjectCore(request, options, "google-generative-ai");
    internal static JsonData ProjectVertex(ChatRequest request, GoogleGenerativeAIOptions options)
        => ProjectCore(request, options, "google-vertex");
    private static JsonData ProjectCore(ChatRequest request, GoogleGenerativeAIOptions options, string api)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(options); options.Validate();
        var model = options.ModelMetadata.Value;
        if (request.Model.Api != api || GoogleData.String(model, "api") != request.Model.Api ||
            GoogleData.String(model, "provider") != request.Model.Provider || GoogleData.String(model, "id") != request.Model.Id)
            throw GoogleData.Fail(GoogleFailure.Configuration);
        if (request.Messages.Sum(m => (long)Encoding.UTF8.GetByteCount(m.WireBody.ToString())) > options.MaximumPayloadBytes)
            throw GoogleData.Fail(GoogleFailure.ResourceLimit);
        var prompts = new List<string>(); var sections = new List<KeyValuePair<string, string>>();
        var tools = new List<JsonObject>(); var conversation = new List<JsonObject>();
        foreach (var message in request.Messages)
        {
            // A tool call's arguments may hold lone surrogates in names and strings (TranscriptSurrogates keeps them for the SDK's
            // JSON.stringify): such a message becomes a tree that holds them.
            var raw = message.WireBody.ToString();
            var body = (JsonUtf16.HasEscapedSurrogate(raw) ? JsonUtf16.MutableNode(message.WireBody.Value)
                : JsonNode.Parse(raw, documentOptions: PiSharp.Contracts.JsonData.DocumentOptions)) as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
            if (Text(body, "role") != message.Role) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
            if (message.Role != "system") { conversation.Add(body); continue; }
            var text = ContentText(body["content"]); if (text.Length > 0) prompts.Add(text);
            if (body["sections"] is JsonObject patches)
                foreach (var patch in patches)
                {
                    var index = sections.FindIndex(x => x.Key == patch.Key);
                    if (patch.Value is null) { if (index >= 0) sections.RemoveAt(index); }
                    else { var next = new KeyValuePair<string, string>(patch.Key, patch.Value.GetValue<string>());
                        if (index < 0) sections.Add(next); else sections[index] = next; }
                }
            if (body["toolsRemoved"] is JsonArray removed)
                foreach (var item in removed) tools.RemoveAll(t => Text(t, "name") == Text(item, "name"));
            if (body["toolsAdded"] is JsonArray added)
                foreach (var item in added)
                {
                    var tool = item as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                    var index = tools.FindIndex(t => Text(t, "name") == Text(tool, "name"));
                    if (index < 0) tools.Add(tool); else tools[index] = tool;
                }
        }
        var prompt = string.Join("\n\n", prompts);
        foreach (var section in sections.Where(x => IsIndex(x.Key)).OrderBy(x => uint.Parse(x.Key, System.Globalization.CultureInfo.InvariantCulture))
            .Concat(sections.Where(x => !IsIndex(x.Key))))
        { if (section.Value.Length == 0) continue; if (prompt.Length > 0) prompt += "\n\n"; prompt += section.Value; }
        var contents = ConvertConversation(conversation, request.Model, model);
        var config = new JsonObject();
        if (options.Temperature is { } temperature) config["temperature"] = temperature;
        if (options.MaxTokens is { } maximum) config["maxOutputTokens"] = maximum;
        if (prompt.Length > 0) config["systemInstruction"] = Sanitize(prompt);
        if (tools.Count > 0)
        {
            var declarations = new JsonArray(); var strictAny = false;
            foreach (var tool in tools)
            {
                var parameters = tool["parameters"]?.DeepClone() ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                var sampling = tool["constrainedSampling"] as JsonObject;
                if (Text(sampling, "type") == "json_schema")
                {
                    var strict = model.TryGetProperty("compat", out var compat) && compat.ValueKind == JsonValueKind.Object &&
                        compat.TryGetProperty("supportsStrictMode", out var setting) && setting.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? setting.GetBoolean() : Major(request.Model.Id) >= 3;
                    if (strict) try { MakeStrict(parameters); if (Text(parameters, "type") != "object") throw GoogleData.Fail(GoogleFailure.UnsupportedValue); }
                        catch (Exception error) when (error is GoogleGenerativeAIException or InvalidOperationException)
                        { strict = false; parameters = tool["parameters"]!.DeepClone(); }
                    if (!strict && Text(sampling, "strict") == "require") throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                    strictAny |= strict;
                }
                // google-shared.ts convertTools: { name, description, parametersJsonSchema }, const rewritten as enum.
                var declaration = new JsonObject { ["name"] = Text(tool, "name") };
                if (tool.ContainsKey("description")) declaration["description"] = tool["description"]?.DeepClone();
                RewriteConstAsEnum(parameters);
                declaration["parametersJsonSchema"] = parameters;
                declarations.Add(declaration);
            }
            config["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
            var mode = options.ToolChoice is "none" or "any" ? options.ToolChoice.ToUpperInvariant() :
                strictAny ? "VALIDATED" : options.ToolChoice is null ? null : "AUTO";
            if (mode is not null) config["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = mode } };
        }
        // Pi 1.6.0 buildParams: the SDK parameters turn off @google/genai 2.32.0's automatic continuation (extra requests and stream
        // resumes inside the SDK). The member is part of the parameters a payload hook sees; it is an SDK switch, not a REST field.
        config["automaticContinuation"] = false;
        if (GoogleData.True(model, "reasoning") && options.Thinking is { } thinking)
        {
            var control = new JsonObject();
            if (thinking.Enabled)
            {
                control["includeThoughts"] = true;
                if (thinking.Level is { } level)
                {
                    if (level is not ("THINKING_LEVEL_UNSPECIFIED" or "MINIMAL" or "LOW" or "MEDIUM" or "HIGH" or "XHIGH"))
                        throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                    control["thinkingLevel"] = level;
                }
                else if (thinking.BudgetTokens is { } budget) control["thinkingBudget"] = budget;
            }
            else
            {
                // Gemini 3+ cannot always switch off; use its first declared supported level.
                if (UsesLevel(request.Model.Id, model) && model.TryGetProperty("thinkingLevelMap", out var levels) && levels.ValueKind == JsonValueKind.Object)
                {
                    var fallback = new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" }.FirstOrDefault(level =>
                        levels.TryGetProperty(level, out var mapped) ? mapped.ValueKind != JsonValueKind.Null : level is not ("xhigh" or "max")) ?? "off";
                    if (fallback == "off") control["thinkingBudget"] = 0;
                    else
                    {
                        var resolved = levels.TryGetProperty(fallback, out var mapped) && mapped.ValueKind == JsonValueKind.String ? mapped.GetString()!.ToLowerInvariant() : fallback;
                        if (resolved is not ("minimal" or "low" or "medium" or "high" or "xhigh")) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                        control["thinkingLevel"] = resolved.ToUpperInvariant();
                    }
                }
                else control["thinkingBudget"] = 0;
            }
            config["thinkingConfig"] = control;
        }
        return GoogleData.Admit(JsonData.Parse(JsonUtf16.ToJsonString(new JsonObject { ["model"] = request.Model.Id, ["contents"] = contents, ["config"] = config })), options);
    }

    // @google/genai 2.21.0 generateContentConfigToMldev/ToVertex: generation fields in the converter's order (pass-through ones only).
    private static readonly string[] GenerationFields = ["temperature", "topP", "topK", "candidateCount", "maxOutputTokens", "stopSequences",
        "responseLogprobs", "logprobs", "presencePenalty", "frequencyPenalty", "seed", "responseMimeType", "responseModalities", "mediaResolution",
        "thinkingConfig"];
    private static readonly string[] BodyConfigFields = ["serviceTier", "systemInstruction", "tools", "toolConfig"];
    // SDK switches that never reach the REST body. This transport sends one request per call whatever automaticContinuation says: a
    // CONTINUATION finish ends the turn as "length" and no continuation request follows.
    private static readonly string[] ClientConfigFields = ["automaticContinuation"];

    /// <summary>
    /// The REST body @google/genai 2.21.0 sends for the SDK parameters <c>{ model, contents, config }</c>
    /// (generateContentParametersToMldev, or ToVertex for google-vertex): <c>contents</c>, then the config's body-level fields
    /// (serviceTier, systemInstruction through tContent, tools, toolConfig) in the converter's order, then <c>generationConfig</c>
    /// (always present). Content becomes <c>{parts, role}</c> and each part, tool and tool config is rebuilt in the converter's
    /// field order (Gemini API: functionCall <c>{args, id, name}</c>, inlineData <c>{data, mimeType}</c>; Vertex keeps both as given).
    /// Null fields are dropped. Fields the converters would transform further are refused rather than approximated.
    /// </summary>
    internal static JsonObject WireBody(JsonData parameters, bool vertex = false)
    {
        var root = (JsonUtf16.HasEscapedSurrogate(parameters.ToString()) ? JsonUtf16.MutableNode(parameters.Value) : JsonNode.Parse(parameters.ToString(), documentOptions: PiSharp.Contracts.JsonData.DocumentOptions)) as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var config = root["config"] as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        // tContents: an array of Content objects (a parts array each); no other shape is projected here.
        if (root["contents"] is not JsonArray { Count: > 0 } contents) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        foreach (var field in config)
            if (!GenerationFields.Contains(field.Key) && !BodyConfigFields.Contains(field.Key) && !ClientConfigFields.Contains(field.Key))
                throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var body = new JsonObject { ["contents"] = new JsonArray([.. contents.Select(content => (JsonNode)WireContent(Content(content), vertex))]) };
        if (Present(config, "serviceTier") is { } tier) body["serviceTier"] = tier.DeepClone();
        if (Present(config, "systemInstruction") is { } system) body["systemInstruction"] = WireContent(SystemContent(system), vertex);
        if (Present(config, "tools") is { } tools)
            body["tools"] = tools is JsonArray list ? new JsonArray([.. list.Select(tool => (JsonNode)WireTool(tool as JsonObject, vertex))])
                : throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        if (Present(config, "toolConfig") is { } toolConfig) body["toolConfig"] = WireToolConfig(toolConfig as JsonObject, vertex);
        var generation = new JsonObject();
        foreach (var name in GenerationFields) if (Present(config, name) is { } value) generation[name] = value.DeepClone();
        body["generationConfig"] = generation;
        return body;
    }
    private static JsonNode? Present(JsonObject? value, string name) => value is not null && value.TryGetPropertyValue(name, out var node) ? node : null;
    private static JsonObject Content(JsonNode? value) =>
        value is JsonObject content && content["parts"] is JsonArray ? content : throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
    /// <summary>tContent: a Content as given; a string, part or list of parts becomes <c>{ role: "user", parts }</c>.</summary>
    private static JsonObject SystemContent(JsonNode value)
    {
        static JsonNode Part(JsonNode? part) => part is JsonValue text && text.TryGetValue<string>(out var s) ? new JsonObject { ["text"] = s }
            : part is JsonObject ? part.DeepClone() : throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        if (value is JsonObject content && content["parts"] is JsonArray) return content;
        var parts = value is JsonArray list ? new JsonArray([.. list.Select(Part)]) : new JsonArray(Part(value));
        if (parts.Count == 0) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        return new JsonObject { ["role"] = "user", ["parts"] = parts };
    }
    private static JsonObject WireContent(JsonObject content, bool vertex)
    {
        var wire = new JsonObject();
        if (Present(content, "parts") is { } parts)
            wire["parts"] = parts is JsonArray list ? new JsonArray([.. list.Select(part => (JsonNode)WirePart(part as JsonObject, vertex))]) : parts.DeepClone();
        if (Present(content, "role") is { } role) wire["role"] = role.DeepClone();
        return wire;
    }
    private static JsonObject WirePart(JsonObject? part, bool vertex)
    {
        var wire = new JsonObject(); if (part is null) return wire;
        void Copy(string name) { if (Present(part, name) is { } value) wire[name] = value.DeepClone(); }
        void Refuse(params string[] names) { foreach (var name in names) if (part.ContainsKey(name)) throw GoogleData.Fail(GoogleFailure.UnsupportedValue); }
        JsonObject Ordered(JsonNode value, string[] names, string[] refused)
        {
            var source = value as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
            if (refused.Any(source.ContainsKey)) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
            var ordered = new JsonObject();
            foreach (var name in names) if (Present(source, name) is { } field) ordered[name] = field.DeepClone();
            return ordered;
        }
        Copy("mediaResolution");
        if (vertex) Refuse("toolCall", "toolResponse"); else { Copy("toolCall"); Copy("toolResponse"); }
        Copy("audioTranscription"); Copy("codeExecutionResult"); Copy("executableCode");
        if (Present(part, "fileData") is { } file) wire["fileData"] = vertex ? file.DeepClone() : Ordered(file, ["fileUri", "mimeType"], ["displayName"]);
        if (Present(part, "functionCall") is { } call)
            wire["functionCall"] = vertex ? call.DeepClone() : Ordered(call, ["args", "id", "name"], ["partialArgs", "willContinue"]);
        Copy("functionResponse");
        if (Present(part, "inlineData") is { } inline) wire["inlineData"] = vertex ? inline.DeepClone() : Ordered(inline, ["data", "mimeType"], ["displayName"]);
        Copy("text"); Copy("thought"); Copy("thoughtSignature"); Copy("videoMetadata");
        if (vertex) Refuse("partMetadata"); else Copy("partMetadata");
        Copy("mediaProcessing");
        return wire;
    }
    private static JsonObject WireTool(JsonObject? tool, bool vertex)
    {
        if (tool is null) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        // tTool rewrites a declaration's `parameters`/`response` (processJsonSchema); Pi sends parametersJsonSchema only.
        if (Present(tool, "functionDeclarations") is JsonArray declarations &&
            declarations.Any(item => item is JsonObject declaration && (Present(declaration, "parameters") is not null || Present(declaration, "response") is not null)))
            throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        // Fields whose converters transform them further are refused; the rest pass through in the converter's order.
        var transformed = vertex ? new[] { "mcpServers", "computerUse" } : ["googleMaps", "googleSearch"];
        var refused = vertex ? new[] { "fileSearch" } : ["retrieval", "enterpriseWebSearch", "exaAiSearch", "parallelAiSearch"];
        if (transformed.Concat(refused).Any(tool.ContainsKey)) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var order = vertex
            ? new[] { "retrieval", "googleMaps", "codeExecution", "enterpriseWebSearch", "exaAiSearch", "functionDeclarations", "googleSearch",
                "googleSearchRetrieval", "parallelAiSearch", "urlContext" }
            : ["mcpServers", "codeExecution", "computerUse", "functionDeclarations", "googleSearchRetrieval", "urlContext", "fileSearch"];
        var wire = new JsonObject();
        foreach (var name in order) if (Present(tool, name) is { } value) wire[name] = value.DeepClone();
        return wire;
    }
    private static JsonObject WireToolConfig(JsonObject? toolConfig, bool vertex)
    {
        if (toolConfig is null) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var wire = new JsonObject();
        if (Present(toolConfig, "functionCallingConfig") is { } calling)
        {
            if (vertex) wire["functionCallingConfig"] = calling.DeepClone();
            else
            {
                var source = calling as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                if (source.ContainsKey("streamFunctionCallArguments")) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                var mapped = new JsonObject();
                foreach (var name in new[] { "allowedFunctionNames", "mode" }) if (Present(source, name) is { } value) mapped[name] = value.DeepClone();
                wire["functionCallingConfig"] = mapped;
            }
        }
        if (Present(toolConfig, "retrievalConfig") is { } retrieval) wire["retrievalConfig"] = retrieval.DeepClone();
        if (vertex) { if (toolConfig.ContainsKey("includeServerSideToolInvocations")) throw GoogleData.Fail(GoogleFailure.UnsupportedValue); }
        else if (Present(toolConfig, "includeServerSideToolInvocations") is { } include) wire["includeServerSideToolInvocations"] = include.DeepClone();
        return wire;
    }
    private static JsonArray ConvertConversation(List<JsonObject> messages, ModelDescriptor model, JsonElement metadata)
    {
        var result = new JsonArray(); var pending = new List<JsonObject>(); var answered = new HashSet<string>(StringComparer.Ordinal);
        var images = metadata.TryGetProperty("input", out var input) && input.EnumerateArray().Any(x => x.GetString() == "image");
        var includeId = model.Id.StartsWith("claude-", StringComparison.Ordinal) || model.Id.StartsWith("gpt-oss-", StringComparison.Ordinal) || Major(model.Id) >= 3;
        if (metadata.TryGetProperty("compat", out var c) && c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty("requiresToolCallId", out var reqId) && reqId.ValueKind is JsonValueKind.True or JsonValueKind.False)
            includeId = reqId.GetBoolean();
        // transformMessages normalizes the entire history before filtering failed turns or
        // inserting missing results. Keep mappings only for changed foreign IDs and bind
        // each real result at its original position; synthetic results are already normalized.
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (Text(message, "role") == "assistant" && includeId &&
                !(Text(message, "provider") == model.Provider && Text(message, "model") == model.Id && Text(message, "api") == model.Api))
            {
                foreach (var block in message["content"] as JsonArray ?? new JsonArray())
                {
                    if (Text(block, "type") != "toolCall") continue;
                    var id = Text(block, "id") ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                    var normalized = Regex.Replace(id, "[^a-zA-Z0-9_-]", "_")[..Math.Min(id.Length, 64)];
                    if (normalized == id) continue;
                    ids[id] = normalized;
                    block!["id"] = normalized;
                }
            }
            else if (Text(message, "role") == "toolResult" && Text(message, "toolCallId") is { } resultId && ids.TryGetValue(resultId, out var resultIdNormalized))
                message["toolCallId"] = resultIdNormalized;
        }
        void Response(JsonObject tool, JsonArray blocks, bool error)
        {
            var texts = new List<string>(); var imageParts = new JsonArray(); var previousPlaceholder = false;
            foreach (var block in blocks)
            {
                if (Text(block, "type") == "image")
                {
                    if (images) imageParts.Add(Image(block!));
                    else if (!previousPlaceholder) texts.Add("(tool image omitted: model does not support images)");
                    previousPlaceholder = true;
                }
                else { var text = Text(block, "text") ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue); texts.Add(text); previousPlaceholder = text == "(tool image omitted: model does not support images)"; }
            }
            var value = string.Join("\n", texts);
            // google-shared.ts: hasText = textResult.trim().length > 0, so whitespace-only output counts as empty.
            var response = new JsonObject { ["name"] = Text(tool, "toolName") ?? Text(tool, "name"),
                ["response"] = new JsonObject { [error ? "error" : "output"] = !IsBlank(value) ? Sanitize(value) : imageParts.Count > 0 ? "(see attached image)" : "" } };
            var id = Text(tool, "toolCallId") ?? Text(tool, "id") ?? "";
            if (includeId) response["id"] = id;
            var multimodal = Major(model.Id) is null or >= 3;
            if (imageParts.Count > 0 && multimodal) response["parts"] = imageParts.DeepClone();
            var part = new JsonObject { ["functionResponse"] = response };
            if (result.LastOrDefault() is JsonObject last && Text(last, "role") == "user" &&
                last["parts"] is JsonArray parts && parts.Any(p => p is JsonObject obj && obj.ContainsKey("functionResponse"))) parts.Add(part);
            else result.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(part) });
            if (imageParts.Count > 0 && !multimodal)
            {
                var separate = new JsonArray(new JsonObject { ["text"] = "Tool result image:" });
                foreach (var image in imageParts) separate.Add(image!.DeepClone());
                result.Add(new JsonObject { ["role"] = "user", ["parts"] = separate });
            }
        }
        void ClosePending()
        {
            foreach (var call in pending)
                if (!answered.Contains(Text(call, "id")!)) Response(call, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "No result provided" }), true);
            pending.Clear(); answered.Clear();
        }
        foreach (var message in messages)
        {
            var role = Text(message, "role"); var content = message["content"];
            if (role is "user" or "assistant") ClosePending();
            if (role == "user")
            {
                var parts = new JsonArray(); var previousPlaceholder = false;
                if (content is JsonValue scalar) parts.Add(new JsonObject { ["text"] = Sanitize(scalar.GetValue<string>()) });
                else foreach (var block in content as JsonArray ?? new JsonArray())
                {
                    if (Text(block, "type") == "image")
                    {
                        if (images) parts.Add(Image(block!));
                        else if (!previousPlaceholder) parts.Add(new JsonObject { ["text"] = "(image omitted: model does not support images)" });
                        previousPlaceholder = true;
                    }
                    else { var text = Text(block, "text") ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                        parts.Add(new JsonObject { ["text"] = Sanitize(text) }); previousPlaceholder = text == "(image omitted: model does not support images)"; }
                }
                if (parts.Count > 0) result.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
            }
            else if (role == "assistant")
            {
                if (Text(message, "stopReason") is "error" or "aborted") continue;
                var same = Text(message, "provider") == model.Provider && Text(message, "model") == model.Id && Text(message, "api") == model.Api;
                var parts = new JsonArray();
                foreach (var block in content as JsonArray ?? new JsonArray())
                {
                    var type = Text(block, "type");
                    var signature = same ? Text(block, type == "text" ? "textSignature" : type == "thinking" ? "thinkingSignature" : "thoughtSignature") : null;
                    if (!ValidSignature(signature)) signature = null;
                    if (type is "text" or "thinking")
                    {
                        // transformMessages drops thinking from another model instead of replaying it as text.
                        if (type == "thinking" && !same) continue;
                        var text = Text(block, type == "text" ? "text" : "thinking") ?? "";
                        if (IsBlank(text) && signature is null) continue;
                        var part = new JsonObject { ["text"] = Sanitize(text) };
                        if (type == "thinking" && same) part["thought"] = true;
                        if (signature is not null) part["thoughtSignature"] = signature;
                        parts.Add(part);
                    }
                    else if (type == "toolCall")
                    {
                        var id = Text(block, "id") ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                        var call = new JsonObject { ["name"] = Text(block, "name"), ["args"] = block!["arguments"]?.DeepClone() ?? new JsonObject() };
                        if (includeId) call["id"] = id;
                        var part = new JsonObject { ["functionCall"] = call }; if (signature is not null) part["thoughtSignature"] = signature;
                        parts.Add(part); var pendingCall = (JsonObject)block!.DeepClone(); pending.Add(pendingCall);
                    }
                    else throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                }
                if (parts.Count > 0) result.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
            }
            else if (role == "toolResult")
            {
                var id = Text(message, "toolCallId") ?? ""; answered.Add(id);
                Response(message, content as JsonArray ?? new JsonArray(), message["isError"]?.GetValue<bool>() == true);
            }
            else throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        }
        ClosePending(); return result;
    }
    private static JsonObject Image(JsonNode block) => new() { ["inlineData"] = new JsonObject { ["mimeType"] = Text(block, "mimeType"), ["data"] = Text(block, "data") } };
    private static string? Text(JsonNode? value, string name) => value is JsonObject obj && obj[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static string ContentText(JsonNode? content) => content is JsonValue value ? value.GetValue<string>() :
        string.Join("\n", (content as JsonArray ?? new JsonArray()).Where(x => Text(x, "type") == "text").Select(x => Text(x, "text") ?? ""));
    internal static int? Major(string id) => Regex.Match(id.ToLowerInvariant(), @"gemini(?:-live)?-(\d+)") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    // usesGoogleThinkingLevel: compat.thinkingConfig ("level" | "budget"), else Gemini 3 Pro/Flash, Gemini 4+, Flash aliases, Gemma 4.
    internal static bool UsesLevel(string id, JsonElement metadata = default)
    {
        if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("compat", out var compat) &&
            compat.ValueKind == JsonValueKind.Object && compat.TryGetProperty("thinkingConfig", out var config) &&
            config.ValueKind == JsonValueKind.String)
            return config.GetString() == "level";
        var normalized = id.ToLowerInvariant();
        return Regex.IsMatch(normalized, @"gemini-3(?:\.[0-9]+)?-(?:pro|flash)|gemma-?4") || Major(normalized) >= 4 || normalized is "gemini-flash-latest" or "gemini-flash-lite-latest";
    }
    private static bool ValidSignature(string? value) => value is { Length: > 0 } && value.Length % 4 == 0 && Regex.IsMatch(value, @"^[A-Za-z0-9+/_-]+={0,2}$");
    private static bool IsIndex(string key) => uint.TryParse(key, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out var index) && index != uint.MaxValue &&
        index.ToString(System.Globalization.CultureInfo.InvariantCulture) == key;
    private static bool IsBlank(string text) => text.All(c => c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00A0' or '\u1680' or
        '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF' || c is >= '\u2000' and <= '\u200A');
    private static string Sanitize(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { result.Append(c).Append(text[++i]); }
            else result.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
        }
        return result.ToString();
    }
    // google-shared.ts rewriteConstAsEnum (Pi f9a26365568127461c47a07a37dcb42c140a3ac5): Gemini ignores `const` in parametersJsonSchema but
    // honors `enum`, so a string or number const becomes a one-value enum when no enum is present. Only subschema keywords and the name maps'
    // values are schemas; a property named const or enum is a name, not a keyword.
    private static readonly HashSet<string> SchemaNameMaps = new(StringComparer.Ordinal)
        { "properties", "patternProperties", "$defs", "definitions", "dependentSchemas", "dependencies" };
    private static readonly HashSet<string> Subschemas = new(StringComparer.Ordinal)
    {
        "additionalProperties", "unevaluatedProperties", "propertyNames", "items", "prefixItems", "additionalItems", "unevaluatedItems",
        "contains", "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "contentSchema",
    };
    internal static void RewriteConstAsEnum(JsonNode? schema, bool nameMap = false)
    {
        if (schema is JsonArray items) { foreach (var item in items) RewriteConstAsEnum(item); return; }
        if (schema is not JsonObject value) return;
        foreach (var (key, child) in value)
        {
            if (nameMap || Subschemas.Contains(key)) RewriteConstAsEnum(child);
            else if (SchemaNameMaps.Contains(key)) RewriteConstAsEnum(child, true);
        }
        if (nameMap || !value.TryGetPropertyValue("const", out var constant) || value.ContainsKey("enum")) return;
        if (constant is not JsonValue scalar || scalar.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number)) return;
        value.Remove("const");
        value["enum"] = new JsonArray(scalar);
    }
    private static void MakeStrict(JsonNode node)
    {
        var schema = node as JsonObject ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        foreach (var name in new[] { "$ref", "$defs", "definitions", "allOf", "oneOf", "patternProperties", "dependentSchemas", "dependencies", "unevaluatedProperties", "propertyNames", "contains", "prefixItems", "not", "if", "then", "else" })
            if (schema.ContainsKey(name)) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        // Pi 1.6.0 constrained-sampling.ts (#12049): a node without a type is not strict; a bare enum counts as typed, a bare const does not.
        if (!schema.ContainsKey("type") && !schema.ContainsKey("anyOf") && !schema.ContainsKey("enum")) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        if (schema.ContainsKey("anyOf"))
        {
            if (schema["anyOf"] is not JsonArray variants || variants.Count == 0) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
            foreach (var variant in variants)
            {
                if (IsStructuredSchema(variant))
                    throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
                MakeStrict(variant ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue));
            }
        }
        if (schema.ContainsKey("items")) MakeStrict(schema["items"] ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue));
        if (Text(schema, "type") != "object")
        {
            if (schema.ContainsKey("properties")) throw GoogleData.Fail(GoogleFailure.UnsupportedValue); return;
        }
        if (schema.ContainsKey("additionalProperties") && schema["additionalProperties"]?.ToJsonString() != "false")
            throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        if (schema.ContainsKey("properties") && schema["properties"] is not JsonObject) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        if (schema.ContainsKey("required") && schema["required"] is not JsonArray) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        var required = (schema["required"] as JsonArray ?? new JsonArray()).Select(x => x?.GetValue<string>() ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue)).ToHashSet(StringComparer.Ordinal);
        if (required.Any(name => !properties.ContainsKey(name))) throw GoogleData.Fail(GoogleFailure.UnsupportedValue);
        foreach (var property in properties.ToArray())
        {
            MakeStrict(property.Value ?? throw GoogleData.Fail(GoogleFailure.UnsupportedValue));
            if (!required.Contains(property.Key) && !AllowsNull(property.Value!))
                properties[property.Key] = new JsonObject { ["anyOf"] = new JsonArray(property.Value!.DeepClone(), new JsonObject { ["type"] = "null" }) };
        }
        schema["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray());
        schema["additionalProperties"] = false;
    }
    // Source checks structured shapes only in incoming anyOf branches; do not
    // globally rewrite or reject array-valued types that its other paths allow.
    private static bool IsStructuredSchema(JsonNode? node)
    {
        if (node is not JsonObject schema) return false;
        var type = Text(schema, "type");
        return type is "object" or "array" ||
            schema["type"] is JsonArray types && types.Any(value =>
                value is JsonValue scalar && scalar.TryGetValue<string>(out var name) && name is "object" or "array") ||
            schema.ContainsKey("properties") || schema.ContainsKey("items");
    }
    private static bool AllowsNull(JsonNode node) => node is JsonObject obj &&
        (Text(obj, "type") == "null" || obj["type"] is JsonArray types && types.Any(x => x?.ToJsonString() == "\"null\"") ||
        obj.ContainsKey("const") && obj["const"] is null || obj["enum"] is JsonArray values && values.Any(x => x is null) ||
        obj["anyOf"] is JsonArray variants && variants.Any(x => x is not null && AllowsNull(x)));
}
