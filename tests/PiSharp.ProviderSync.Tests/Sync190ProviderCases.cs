// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 Google Interactions error classifier, transport, and permanent retry rules.
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using PiSharp.AI;
using PiSharp.AI.Protocols.GoogleInteractions;
using PiSharp.CodingAgent.Configuration;
using PiSharp.Contracts;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync190ProviderCases() =>
    [
        ("sync190.google-interactions-error-classifier", Sync190GoogleInteractionsErrorClassifier),
        ("sync190.google-interactions-transport-streaming-and-retry", Sync190GoogleInteractionsTransport),
        ("sync190.google-ai-ultra-permanent-retry-policy", Sync190GoogleAiUltraPermanentRetryPolicy),
    ];

    private static Task Sync190GoogleInteractionsErrorClassifier()
    {
        static HttpResponseHeaders Headers(params (string Name, string Value)[] pairs)
        {
            using var msg = new HttpResponseMessage();
            foreach (var (k, v) in pairs) msg.Headers.TryAddWithoutValidation(k, v);
            return msg.Headers;
        }

        // 429 quotaLimit == 0 -> NotOnPlan (final)
        var notOnPlan = GoogleInteractionsErrorClassifier.Classify(429, null, """{"error":{"message":"Quota exceeded","details":[{"@type":"type.googleapis.com/google.rpc.QuotaFailure","violations":[{"quotaValue":0}]}]}}""", "gemini-4-test");
        Check(notOnPlan.Final, "quota_limit 0 is final");
        Check(notOnPlan.Message.Contains("gemini-4-test is not available on the Google AI Ultra plan. Choose another model.", StringComparison.Ordinal), notOnPlan.Message);

        // 429 monthly allowance + retry-after >= 300s -> final + formatted reset duration
        var allowance = GoogleInteractionsErrorClassifier.Classify(429, Headers(("retry-after", "3600")),
            """{"error":{"message":"You have reached your monthly quota allowance"}}""", "gemini-4-test");
        Check(allowance.Final, "allowance is final");
        Check(allowance.Message.Contains("Resets in 1h 0m. Learn more: https://ai.dev/connect", StringComparison.Ordinal), allowance.Message);

        // 429 transient short retry -> non-final
        var transient429 = GoogleInteractionsErrorClassifier.Classify(429, Headers(("retry-after", "10")),
            """{"error":{"message":"Too many requests"}}""", "gemini-4-test");
        Check(!transient429.Final, "transient 429 is not final");

        // 400 unsupported per-user quota
        var bad400 = GoogleInteractionsErrorClassifier.Classify(400, null, """{"error":{"message":"Model not supported for per-user quota"}}""", "gemini-4-test");
        Check(bad400.Message.Contains("gemini-4-test is not available on the Google AI Ultra plan.", StringComparison.Ordinal), bad400.Message);

        // 401 and 403 scope insufficient -> Run /login to sign in again.
        Equal("401 unauth Run /login to sign in again.", GoogleInteractionsErrorClassifier.Classify(401, null, """{"error":{"message":"unauth"}}""", "m").Message);
        var scope403 = GoogleInteractionsErrorClassifier.Classify(403, null, """{"error":{"message":"denied","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"ACCESS_TOKEN_SCOPE_INSUFFICIENT"}]}}""", "m");
        Check(scope403.Message.EndsWith("Run /login to sign in again.", StringComparison.Ordinal), scope403.Message);

        // 403 SERVICE_DISABLED -> plan unavailable
        var disabled = GoogleInteractionsErrorClassifier.Classify(403, null, """{"error":{"message":"disabled","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"SERVICE_DISABLED"}]}}""", "m");
        Check(disabled.Message.Contains("The Google AI Ultra plan is currently unavailable in Pi.", StringComparison.Ordinal), disabled.Message);

        // 402 / 403 generic -> upgrade hint
        var ineligible = GoogleInteractionsErrorClassifier.Classify(402, null, """{"error":{"message":"payment required"}}""", "m");
        Check(ineligible.Message.Contains("https://ai.dev/ultra", StringComparison.Ordinal), ineligible.Message);
        return Task.CompletedTask;
    }

    private static async Task Sync190GoogleInteractionsTransport()
    {
        var model = new ModelDescriptor("gemini-4-hydrogen", "google-interactions", "google-ai-ultra");
        var meta = JsonData.Parse("""{"id":"gemini-4-hydrogen","api":"google-interactions","provider":"google-ai-ultra","baseUrl":"https://generativelanguage.googleapis.com/v1beta","input":["text"]}""");
        var requests = 0;
        var seenUrl = "";
        var seenBody = "";
        using var handler = new Handler(async req =>
        {
            var attempt = Interlocked.Increment(ref requests);
            seenUrl = req.RequestUri!.AbsoluteUri;
            seenBody = await req.Content!.ReadAsStringAsync();
            if (attempt == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"error":{"message":"busy"}}""", Encoding.UTF8, "application/json") };
            var sse = string.Join("\n\n",
                "data: " + """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""",
                "data: " + """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"hello ultra"}}""",
                "data: " + """{"event_type":"step.stop","index":0}""",
                "data: " + """{"event_type":"interaction.completed","interaction":{"id":"int_1","status":"completed","usage":{"total_input_tokens":5,"total_output_tokens":3,"total_tokens":8}}}""") + "\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        });
        using var client = new HttpClient(handler);
        var options = new GoogleInteractionsOptions(meta)
        {
            AuthHeaders = ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create<string, string?>("Authorization", "Bearer ultra-token")]),
            Delay = (_, _) => Task.CompletedTask,
            MaxRetries = 2,
        };
        var transport = new GoogleInteractionsHttpTransport(client, model, options);
        var ask = new TranscriptEntry("user", JsonData.Parse("""{"role":"user","content":"hi"}"""));
        var answer = await new ChatClient(transport).CompleteAsync(new(model, [ask], 1)).WaitAsync(Deadline);
        Equal(2, requests);
        Equal("https://generativelanguage.googleapis.com/v1beta/interactions:createPerUserQuota", seenUrl);
        Check(seenBody.Contains("hello") || seenBody.Contains("gemini-4-hydrogen"), seenBody);
        Equal(StopReason.Stop, answer.Message.StopReason);
        Check(answer.Message.Content.Single() is TextContent { Text: "hello ultra" }, "streamed text content");

        // Final 429 allowance error must not retry
        var finalCalls = 0;
        using var finalHandler = new Handler(_ =>
        {
            Interlocked.Increment(ref finalCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"You have reached your monthly quota allowance"}}""", Encoding.UTF8, "application/json")
            });
        });
        using var finalClient = new HttpClient(finalHandler);
        var finalTransport = new GoogleInteractionsHttpTransport(finalClient, model, options);
        var failed = await new ChatClient(finalTransport).CompleteAsync(new(model, [ask], 1)).WaitAsync(Deadline);
        Equal(1, finalCalls);
        Equal(StopReason.Error, failed.Message.StopReason);
    }

    private static Task Sync190GoogleAiUltraPermanentRetryPolicy()
    {
        foreach (var message in new[]
        {
            "gemini-4-hydrogen is not available on the Google AI Ultra plan. Choose another model.",
            "429 quota exceeded Monthly Google AI Ultra allowance reached (resets in 2h 0m).",
            "You have reached your monthly allowance",
            "You have reached today's usage limit",
        })
            Check(!AgentRetryPolicy.IsRetryableError(StopReason.Error, message), "Must not retry permanent limit: " + message);
        return Task.CompletedTask;
    }
}
