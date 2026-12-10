// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/api/google-interactions.ts.
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI.ModelOperations;
using PiSharp.AI.Protocols.GoogleGenerativeAI;
using PiSharp.AI.Protocols.ProviderShared;
using PiSharp.Contracts;
using PiSharp.Contracts.Compatibility;

namespace PiSharp.AI.Protocols.GoogleInteractions;

/// <summary>Google Interactions SSE transport for the Google AI Ultra plan (<c>:createPerUserQuota</c>).</summary>
public sealed class GoogleInteractionsHttpTransport : IChatTransport
{
    private const string SkipThoughtSignature = "skip_thought_signature_validator";
    private readonly HttpClient _client;
    private readonly ModelDescriptor _model;
    private readonly GoogleInteractionsOptions _options;
    private readonly string _endpoint;

    public GoogleInteractionsHttpTransport(HttpClient client, ModelDescriptor model, GoogleInteractionsOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var raw = options.ModelMetadata.Value;
        var baseUrl = raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("baseUrl", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("Google Interactions model metadata requires baseUrl.");
        _client = client;
        _model = model;
        _options = options;
        _endpoint = baseUrl.TrimEnd('/') + "/interactions:createPerUserQuota";
    }

    public IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
        new Invocation(this, request, cancellationToken);

    private sealed class Invocation(GoogleInteractionsHttpTransport owner, ChatRequest request, CancellationToken token) : IAsyncEnumerable<StreamEvent>
    {
        private int _claimed;
        public IAsyncEnumerator<StreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _claimed, 1) != 0) throw new InvalidOperationException("Google Interactions invocation has one reader.");
            return owner.CoreAsync(request, token).GetAsyncEnumerator(cancellationToken);
        }
    }

    private sealed class RetryableResponseException(int status, System.Net.Http.Headers.HttpResponseHeaders headers, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public System.Net.Http.Headers.HttpResponseHeaders Headers { get; } = headers;
    }

    private sealed class FinalResponseException(string message) : Exception(message);

    private async IAsyncEnumerable<StreamEvent> CoreAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken token)
    {
        var blocks = new List<AssistantContent>();
        var usage = TokenUsage.Zero;
        var responseId = (string?)null;
        var openBlocks = new Dictionary<int, int>();
        var toolArgs = new Dictionary<int, ToolCallArgumentsStream>();
        HttpResponseMessage? response = null;
        Stream? body = null;
        IAsyncEnumerator<string>? sse = null;
        Exception? failure = null;
        Exception? cleanup = null;
        StreamTerminalEvent? terminal = null;
        string? statusValue = null;
        var loopExited = false;

        try
        {
            try
            {
                var mergedHeaders = MergeHeaders(request);
                if (!mergedHeaders.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"No credentials for provider: {_model.Provider}");
                var payload = BuildPayload(request);
                if (_options.Hooks.OnPayload is { } onPayload)
                {
                    var modified = await onPayload(payload, _model, token).ConfigureAwait(false);
                    if (modified is not null) payload = modified;
                }
                var bodyJson = EcmaScriptJsonProjection.Project(payload, new(
                    MaximumInputCharacters: _options.MaximumPayloadBytes,
                    MaximumInputBytes: _options.MaximumPayloadBytes,
                    MaximumOutputCharacters: _options.MaximumPayloadBytes,
                    MaximumOutputBytes: _options.MaximumPayloadBytes));

                response = await SendWithRetryAsync(bodyJson, mergedHeaders, token).ConfigureAwait(false);
                body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                if (body is null) throw new InvalidOperationException($"{_model.Provider} response has no body");
                sse = ProviderSseData.ReadAsync((dest, ct) => body.ReadAsync(dest, ct), _options.ReadBufferBytes,
                    _options.MaximumFrameCharacters, _options.MaximumStreamCharacters,
                    () => new StreamLimitException("Google Interactions SSE limit exceeded."), token).GetAsyncEnumerator(token);
            }
            catch (Exception error) { failure = error; }

            if (failure is null)
            {
                yield return new StreamStarted(BuildMessage(request.Timestamp, blocks, usage, StopReason.Pending, responseId, null));
            }

            while (failure is null)
            {
                List<StreamEvent> emitted = [];
                var moved = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    moved = await sse!.MoveNextAsync().ConfigureAwait(false);
                    if (moved)
                    {
                        var data = sse.Current;
                        if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;
                        var parsed = JsonData.Parse(data);
                        if (_options.Hooks.OnProviderStreamEvent is { } hook)
                            await hook(parsed, _model, token).ConfigureAwait(false);
                        HandleSseEvent(parsed.Value, blocks, openBlocks, toolArgs, emitted, ref usage, ref responseId, ref statusValue);
                    }
                }
                catch (Exception error) { failure = error; }
                if (failure is not null) break;
                foreach (var frame in emitted) yield return frame;
                if (!moved || statusValue is not null) break;
            }

            if (failure is null)
            {
                if (token.IsCancellationRequested) failure = new OperationCanceledException("Request was aborted", token);
                else if (statusValue is null) failure = new InvalidOperationException("Google stream ended before interaction.completed");
                else
                {
                    var stopReason = MapStatus(statusValue);
                    if (stopReason == StopReason.Error) failure = new InvalidOperationException($"Interaction ended with status {statusValue}");
                    else terminal = new StreamDone(stopReason, BuildMessage(request.Timestamp, blocks, usage, stopReason, responseId, statusValue));
                }
            }
            loopExited = true;
        }
        finally
        {
            if (sse is not null) try { await sse.DisposeAsync().ConfigureAwait(false); } catch (Exception err) { cleanup ??= err; }
            if (body is not null) try { await body.DisposeAsync().ConfigureAwait(false); } catch (Exception err) { cleanup ??= err; }
            try { response?.Dispose(); } catch (Exception err) { cleanup ??= err; }
            if (!loopExited && cleanup is not null) failure ??= cleanup;
        }

        if (failure is null && terminal is not StreamError && cleanup is not null) failure = cleanup;
        if (failure is not null || token.IsCancellationRequested)
        {
            var reason = token.IsCancellationRequested ? StopReason.Aborted : StopReason.Error;
            var message = failure is OperationCanceledException && token.IsCancellationRequested ? "Request was aborted" : (failure?.Message ?? "Request was aborted");
            var failed = BuildMessage(request.Timestamp, blocks, usage, reason, responseId, statusValue, message);
            yield return new StreamError(reason, failed) { NativeDiagnostic = new(NativeChatAdapter.GoogleGenerativeAI, token.IsCancellationRequested ? NativeChatFailureCode.Cancelled : NativeChatFailureCode.ProviderError) };
        }
        else if (terminal is not null)
        {
            yield return terminal;
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(string bodyJson, Dictionary<string, string> headers, CancellationToken token)
    {
        var delay = _options.Delay ?? ((wait, ct) => Task.Delay(wait, ct));
        var maxRetries = _options.MaxRetries;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            HttpResponseMessage? res = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                    req.Headers.TryAddWithoutValidation(k, v);
                }
                using var timeoutCts = _options.Timeout is { } t && t > TimeSpan.Zero ? new CancellationTokenSource(t) : null;
                using var linked = timeoutCts is not null ? CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token) : null;
                var sendToken = linked?.Token ?? token;
                res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, sendToken).ConfigureAwait(false);
                if (_options.Hooks.OnResponse is { } onResponse)
                {
                    var observed = res.Headers.Select(h => KeyValuePair.Create(h.Key.ToLowerInvariant(), string.Join(", ", h.Value)))
                        .ToImmutableDictionary(StringComparer.Ordinal);
                    await onResponse(new((int)res.StatusCode, observed), _model, token).ConfigureAwait(false);
                }
                if (res.IsSuccessStatusCode) return res;
                var errorBody = await res.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                var classified = GoogleInteractionsErrorClassifier.Classify((int)res.StatusCode, res.Headers, errorBody, _model.Id);
                var status = (int)res.StatusCode;
                var responseHeaders = res.Headers;
                res.Dispose();
                res = null;
                if (classified.Final) throw new FinalResponseException(classified.Message);
                throw new RetryableResponseException(status, responseHeaders, classified.Message);
            }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < maxRetries && IsRetryableAttempt(error, attempt, out var retryDelay))
            {
                res?.Dispose();
                if (retryDelay.TotalMilliseconds > _options.MaxRetryDelayMs) throw;
                await delay(retryDelay, token).ConfigureAwait(false);
            }
            catch
            {
                res?.Dispose();
                throw;
            }
        }
    }

    private bool IsRetryableAttempt(Exception error, int attempt, out TimeSpan delay)
    {
        delay = default;
        if (error is FinalResponseException) return false;
        if (error is RetryableResponseException retryable)
        {
            if (retryable.Headers.TryGetValues("x-should-retry", out var sr) && sr.FirstOrDefault()?.Equals("false", StringComparison.OrdinalIgnoreCase) == true)
                return false;
            var retryStatus = retryable.Status is 408 or 409 or 429 or >= 500 ||
                (retryable.Headers.TryGetValues("x-should-retry", out var sr2) && sr2.FirstOrDefault()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true);
            if (!retryStatus) return false;
            delay = ParseRetryDelay(retryable.Headers) ?? TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(2, attempt), 8000));
            return true;
        }
        if (TransportRetryClassifier.IsTransientConnectionFailure(error))
        {
            delay = TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(2, attempt), 8000));
            return true;
        }
        return false;
    }

    private static TimeSpan? ParseRetryDelay(System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("retry-after-ms", out var msValues) &&
            double.TryParse(msValues.FirstOrDefault(), CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms) && ms >= 0)
            return TimeSpan.FromMilliseconds(ms);
        if (headers.TryGetValues("retry-after", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (double.TryParse(raw, CultureInfo.InvariantCulture, out var sec) && double.IsFinite(sec) && sec >= 0)
                return TimeSpan.FromSeconds(sec);
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                var diff = date - DateTimeOffset.UtcNow;
                return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
            }
        }
        return null;
    }

    private Dictionary<string, string> MergeHeaders(ChatRequest request)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in ClientIdentities.HeadersFor(_model.Provider, _endpoint, _options.Identity, request.Identity))
            headers[name] = value;
        headers["accept"] = "text/event-stream";
        headers["content-type"] = "application/json";
        if (_options.AuthHeaders is { } auth)
            foreach (var (name, value) in auth)
            {
                foreach (var k in headers.Keys.Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()) headers.Remove(k);
                if (value is not null) headers[name] = value;
            }
        if (_options.Headers is { } custom && custom.Value.ValueKind == JsonValueKind.Object)
            foreach (var field in custom.Value.EnumerateObject())
            {
                foreach (var k in headers.Keys.Where(k => k.Equals(field.Name, StringComparison.OrdinalIgnoreCase)).ToArray()) headers.Remove(k);
                if (field.Value.ValueKind == JsonValueKind.String) headers[field.Name] = field.Value.GetString()!;
            }
        return headers;
    }

    private JsonData BuildPayload(ChatRequest request)
    {
        var rawMessages = ProviderTranscript.Parse(request.Messages);
        var normalized = ProviderTranscript.CollapseSystemMessages(rawMessages);
        var systemMsg = normalized.FirstOrDefault(m => ProviderTranscript.Role(m) == "system");
        var systemText = systemMsg is null ? "" : ProviderTranscript.SystemText(systemMsg);
        var tools = ProviderTranscript.CurrentTools(normalized);
        var transformed = ProviderTranscript.Transform(
            normalized.Where(m => ProviderTranscript.Role(m) != "system").ToList(),
            _model,
            supportsImages: _options.ModelMetadata.Value.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Array &&
                inp.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == "image"),
            normalizeToolCallId: null,
            timestamp: request.Timestamp);

        var genConfig = new JsonObject();
        if (!string.IsNullOrEmpty(_options.ThinkingLevel))
        {
            genConfig["thinking_level"] = _options.ThinkingLevel;
            genConfig["thinking_summaries"] = "auto";
        }
        if (_options.MaxTokens is { } maxTokens) genConfig["max_output_tokens"] = maxTokens;
        if (tools.Count > 0 && !string.IsNullOrEmpty(_options.ToolChoice)) genConfig["tool_choice"] = _options.ToolChoice;

        var steps = new JsonArray();
        foreach (var message in transformed)
        {
            var role = ProviderTranscript.Role(message);
            if (role == "user")
            {
                var content = new JsonArray();
                if (message["content"] is JsonValue str && str.TryGetValue<string>(out var text))
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(text) });
                else if (message["content"] is JsonArray arr)
                    foreach (var item in arr.OfType<JsonObject>()) content.Add(ConvertContentBlock(item));
                if (content.Count > 0) steps.Add(new JsonObject { ["type"] = "user_input", ["content"] = content });
            }
            else if (role == "assistant" && message["content"] is JsonArray assistantBlocks)
            {
                var signed = false;
                foreach (var block in assistantBlocks.OfType<JsonObject>())
                {
                    var type = ProviderTranscript.Text(block, "type");
                    if (type == "thinking")
                    {
                        var sig = ProviderTranscript.Text(block, "thinkingSignature");
                        if (!string.IsNullOrEmpty(sig)) signed = true;
                        var step = new JsonObject { ["type"] = "thought" };
                        if (!string.IsNullOrEmpty(sig)) step["signature"] = sig;
                        var thoughtText = ProviderTranscript.Text(block, "thinking") ?? "";
                        if (!string.IsNullOrWhiteSpace(thoughtText))
                            step["summary"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(thoughtText) });
                        steps.Add(step);
                    }
                    else if (type == "text")
                    {
                        var t = ProviderTranscript.Text(block, "text");
                        if (string.IsNullOrEmpty(t)) continue;
                        var textStepBlock = new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(t) };
                        if (steps.LastOrDefault() is JsonObject prev && ProviderTranscript.Text(prev, "type") == "model_output" && prev["content"] is JsonArray prevContent)
                            prevContent.Add(textStepBlock);
                        else
                            steps.Add(new JsonObject { ["type"] = "model_output", ["content"] = new JsonArray(textStepBlock) });
                    }
                    else if (type == "toolCall")
                    {
                        if (!signed)
                        {
                            steps.Add(new JsonObject { ["type"] = "thought", ["signature"] = SkipThoughtSignature });
                            signed = true;
                        }
                        steps.Add(new JsonObject
                        {
                            ["type"] = "function_call",
                            ["id"] = ProviderTranscript.Text(block, "id") ?? "",
                            ["name"] = ProviderTranscript.Text(block, "name") ?? "",
                            ["arguments"] = block["arguments"]?.DeepClone() ?? new JsonObject()
                        });
                    }
                }
            }
            else if (role == "toolResult")
            {
                var blocks = (message["content"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                var images = blocks.Where(b => ProviderTranscript.Text(b, "type") == "image").ToList();
                var text = string.Join('\n', blocks.Where(b => ProviderTranscript.Text(b, "type") == "text").Select(b => ProviderTranscript.Text(b, "text") ?? ""));
                JsonNode resultNode;
                if (images.Count > 0)
                {
                    var items = new JsonArray();
                    if (!string.IsNullOrEmpty(text)) items.Add(new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(text) });
                    foreach (var img in images) items.Add(ConvertContentBlock(img));
                    resultNode = items;
                }
                else resultNode = JsonValue.Create(ProviderRequest.SanitizeSurrogates(text));
                var step = new JsonObject
                {
                    ["type"] = "function_result",
                    ["call_id"] = ProviderTranscript.Text(message, "toolCallId") ?? "",
                    ["name"] = ProviderTranscript.Text(message, "toolName") ?? "",
                    ["result"] = resultNode
                };
                if (message["isError"] is JsonValue errVal && errVal.TryGetValue<bool>(out var isErr) && isErr) step["is_error"] = true;
                steps.Add(step);
            }
        }

        var root = new JsonObject
        {
            ["model"] = _model.Id,
            ["store"] = false,
            ["stream"] = true,
        };
        if (!string.IsNullOrEmpty(systemText)) root["system_instruction"] = ProviderRequest.SanitizeSurrogates(systemText);
        if (tools.Count > 0)
        {
            var toolArray = new JsonArray();
            foreach (var tool in tools)
            {
                toolArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = ProviderTranscript.Text(tool, "name") ?? "",
                    ["description"] = ProviderTranscript.Text(tool, "description") ?? "",
                    ["parameters"] = tool["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object" }
                });
            }
            root["tools"] = toolArray;
        }
        if (genConfig.Count > 0) root["generation_config"] = genConfig;
        root["input"] = steps;
        return JsonData.Parse(root.ToJsonString());
    }

    private static JsonObject ConvertContentBlock(JsonObject item) =>
        ProviderTranscript.Text(item, "type") == "text"
            ? new JsonObject { ["type"] = "text", ["text"] = ProviderRequest.SanitizeSurrogates(ProviderTranscript.Text(item, "text") ?? "") }
            : new JsonObject { ["type"] = "image", ["mime_type"] = ProviderTranscript.Text(item, "mimeType") ?? "", ["data"] = ProviderTranscript.Text(item, "data") ?? "" };

    private void HandleSseEvent(JsonElement ev, List<AssistantContent> blocks, Dictionary<int, int> openBlocks,
        Dictionary<int, ToolCallArgumentsStream> toolArgs, List<StreamEvent> emitted, ref TokenUsage usage, ref string? responseId, ref string? statusValue)
    {
        if (ev.ValueKind != JsonValueKind.Object || !ev.TryGetProperty("event_type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
            return;
        var eventType = typeProp.GetString();
        switch (eventType)
        {
            case "step.start":
            {
                var idx = ev.GetProperty("index").GetInt32();
                var step = ev.GetProperty("step");
                var stepType = step.GetProperty("type").GetString();
                if (stepType == "thought")
                {
                    var sig = step.TryGetProperty("signature", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
                    var extras = sig is null ? null : JsonFields.Empty.Set("thinkingSignature", JsonData.Parse(JsonSerializer.Serialize(sig)));
                    var block = new ThinkingContent("", extras);
                    blocks.Add(block);
                    openBlocks[idx] = blocks.Count - 1;
                    emitted.Add(new ThinkingStarted(blocks.Count - 1, block));
                }
                else if (stepType == "model_output")
                {
                    var block = new TextContent("");
                    blocks.Add(block);
                    openBlocks[idx] = blocks.Count - 1;
                    emitted.Add(new TextStarted(blocks.Count - 1, block));
                }
                else if (stepType == "function_call")
                {
                    var id = step.GetProperty("id").GetString() ?? "";
                    var name = step.GetProperty("name").GetString() ?? "";
                    var block = new ToolCallContent(id, name, JsonData.EmptyObject);
                    blocks.Add(block);
                    var contentIdx = blocks.Count - 1;
                    openBlocks[idx] = contentIdx;
                    toolArgs[idx] = new ToolCallArgumentsStream();
                    emitted.Add(new ToolCallStarted(contentIdx, block));
                }
                break;
            }
            case "step.delta":
            {
                var idx = ev.GetProperty("index").GetInt32();
                if (!openBlocks.TryGetValue(idx, out var contentIdx)) return;
                var delta = ev.GetProperty("delta");
                var deltaType = delta.GetProperty("type").GetString();
                if (deltaType == "text" && blocks[contentIdx] is TextContent textBlock)
                {
                    var text = delta.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "" : "";
                    blocks[contentIdx] = textBlock with { Text = textBlock.Text + text };
                    emitted.Add(new TextDelta(contentIdx, text));
                }
                else if (deltaType == "thought_summary" && blocks[contentIdx] is ThinkingContent thinkingBlock)
                {
                    var text = delta.TryGetProperty("content", out var cp) && cp.ValueKind == JsonValueKind.Object &&
                        cp.TryGetProperty("type", out var ctp) && ctp.GetString() == "text" &&
                        cp.TryGetProperty("text", out var ctxt) && ctxt.ValueKind == JsonValueKind.String ? ctxt.GetString() ?? "" : "";
                    if (text.Length == 0) return;
                    blocks[contentIdx] = thinkingBlock with { Thinking = thinkingBlock.Thinking + text };
                    emitted.Add(new ThinkingDelta(contentIdx, text));
                }
                else if (deltaType == "thought_signature" && blocks[contentIdx] is ThinkingContent sigBlock)
                {
                    var part = delta.TryGetProperty("signature", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() ?? "" : "";
                    var existing = sigBlock.ExtraProperties is { } ex && ex.TryGet("thinkingSignature", out var s) && s?.Value.ValueKind == JsonValueKind.String
                        ? s.Value.GetString() ?? "" : "";
                    var nextSig = existing + part;
                    var extras = (sigBlock.ExtraProperties ?? JsonFields.Empty).Set("thinkingSignature", JsonData.Parse(JsonSerializer.Serialize(nextSig)));
                    blocks[contentIdx] = sigBlock with { ExtraProperties = extras };
                }
                else if (deltaType == "arguments_delta" && blocks[contentIdx] is ToolCallContent callBlock && toolArgs.TryGetValue(idx, out var stream))
                {
                    var argDelta = delta.TryGetProperty("arguments", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() ?? "" : "";
                    if (argDelta.Length == 0) return;
                    var partial = stream.Append(argDelta);
                    blocks[contentIdx] = callBlock with { Arguments = partial };
                    emitted.Add(new ToolCallDelta(contentIdx, argDelta));
                }
                break;
            }
            case "step.stop":
            {
                var idx = ev.GetProperty("index").GetInt32();
                if (!openBlocks.Remove(idx, out var contentIdx)) return;
                if (blocks[contentIdx] is TextContent textBlock)
                    emitted.Add(new TextEnded(contentIdx, textBlock.Text, textBlock.ExtraProperties));
                else if (blocks[contentIdx] is ThinkingContent thinkingBlock)
                    emitted.Add(new ThinkingEnded(contentIdx, thinkingBlock.Thinking, thinkingBlock.ExtraProperties));
                else if (blocks[contentIdx] is ToolCallContent callBlock)
                {
                    toolArgs.Remove(idx, out var stream);
                    var parsed = StreamingJson.ParseToolCallArguments(stream?.Text);
                    var finalBlock = parsed.AssignTo(callBlock);
                    blocks[contentIdx] = finalBlock;
                    emitted.Add(new ToolCallEnded(contentIdx, finalBlock));
                }
                break;
            }
            case "interaction.completed":
            {
                var interaction = ev.GetProperty("interaction");
                if (string.IsNullOrEmpty(responseId) && interaction.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    responseId = idProp.GetString();
                if (interaction.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    usage = ComputeUsage(u);
                if (interaction.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                    statusValue = st.GetString();
                break;
            }
            case "error":
            {
                var msg = ev.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() : "Google stream error";
                throw new FinalResponseException(msg ?? "Google stream error");
            }
        }
    }

    private TokenUsage ComputeUsage(JsonElement u)
    {
        double Num(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;
        var cached = Num("total_cached_tokens");
        var thought = Num("total_thought_tokens");
        var input = Num("total_input_tokens") - cached;
        var output = Num("total_output_tokens") + thought;
        var total = Num("total_tokens");
        double CostRate(string k) => _options.ModelMetadata.Value.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty(k, out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0;
        var ci = (CostRate("input") / 1_000_000d) * input;
        var co = (CostRate("output") / 1_000_000d) * output;
        var cr = (CostRate("cacheRead") / 1_000_000d) * cached;
        var cw = 0d;
        var costExtras = ProviderCost.TotalFromProvider(false);
        var cost = new UsageCost((decimal)ci, (decimal)co, (decimal)cr, (decimal)cw, (decimal)(ci + co + cr + cw), costExtras);
        var usageExtras = JsonFields.Empty.Set("reasoning", JsonData.Parse(JsonNumber.Text(thought)));
        return new(input, output, cached, 0, total, cost, usageExtras) { ExtrasBeforeTotal = true };
    }

    private AssistantMessage BuildMessage(long timestamp, List<AssistantContent> blocks, TokenUsage usage, StopReason reason,
        string? responseId, string? rawStatus, string? errorMessage = null)
    {
        var extra = JsonFields.Empty;
        if (!string.IsNullOrEmpty(responseId)) extra = extra.Set("responseId", JsonData.Parse(JsonSerializer.Serialize(responseId)));
        if (!string.IsNullOrEmpty(rawStatus)) extra = extra.Set("rawStopReason", JsonData.Parse(JsonSerializer.Serialize(rawStatus)));
        if (!string.IsNullOrEmpty(errorMessage)) extra = extra.Set("errorMessage", JsonData.Parse(JsonSerializer.Serialize(errorMessage)));
        return new(_model.Api, _model.Provider, _model.Id, timestamp, [.. blocks], usage, reason, extra);
    }

    private static StopReason MapStatus(string status) => status switch
    {
        "completed" => StopReason.Stop,
        "requires_action" => StopReason.ToolUse,
        "incomplete" => StopReason.Length,
        _ => StopReason.Error
    };
}
