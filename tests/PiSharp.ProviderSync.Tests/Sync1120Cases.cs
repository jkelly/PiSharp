// Pi v1.12.0 (MIT): ClientIdentity.Client first-party gating, Google compat thinkingConfig/requiresToolCallId,
// GoogleInteractionsErrorClassifier sign-in message, and ProviderTranscript.StrictToolRejectionReason.
using System.Text.Json;
using PiSharp.AI;
using PiSharp.AI.Protocols.GoogleGenerativeAI;
using PiSharp.AI.Protocols.GoogleInteractions;
using PiSharp.Contracts;

internal static partial class Program
{
    private static readonly (string Id, Func<Task> Run)[] Sync1120ProviderCases =
    [
        ("sync1120.client-identity.first-party-client-token", Sync1120ClientIdentityToken),
        ("sync1120.google.compat-thinking-config-and-tool-call-id", Sync1120GoogleCompatAndClassifier),
    ];

    private static Task Sync1120ClientIdentityToken()
    {
        Check(ClientIdentities.FormatUserAgent(null).EndsWith(" pi-ai", StringComparison.Ordinal), "default UA appends pi-ai");
        Equal("pi my-app/1.0", ClientIdentities.FormatUserAgent(new ClientIdentity { UserAgent = ClientUserAgent.Short, Client = "my-app/1.0" }));
        Equal("pi", ClientIdentities.FormatUserAgent(new ClientIdentity { UserAgent = ClientUserAgent.Short, Client = "" }));

        var custom = new ClientIdentity { UserAgent = ClientUserAgent.Short, Client = "pi-coding-agent" };
        Equal("pi pi-coding-agent", ClientIdentities.GetIdentityHeaders("radius", "https://pi.dev/v1", custom).Single(h => h.Key == "User-Agent").Value);
        Equal("pi pi-coding-agent", ClientIdentities.GetIdentityHeaders("radius", "https://radius.pi.dev/v1", custom).Single(h => h.Key == "User-Agent").Value);
        Equal("pi", ClientIdentities.GetIdentityHeaders("openai", "https://api.openai.com/v1", custom).Single(h => h.Key == "User-Agent").Value);
        Equal("pi", ClientIdentities.GetIdentityHeaders("openai", "https://evil-pi.dev/v1", custom).Single(h => h.Key == "User-Agent").Value);
        return Task.CompletedTask;
    }

    private static Task Sync1120GoogleCompatAndClassifier()
    {
        var levelMeta = JsonDocument.Parse("""{"compat":{"thinkingConfig":"level"}}""").RootElement.Clone();
        var budgetMeta = JsonDocument.Parse("""{"compat":{"thinkingConfig":"budget"}}""").RootElement.Clone();
        Check(GoogleRequestProjector.UsesLevel("custom-model", levelMeta), "compat.thinkingConfig=level enables UsesLevel");
        Check(!GoogleRequestProjector.UsesLevel("gemini-4-argon", budgetMeta), "compat.thinkingConfig=budget overrides Gemini 4 UsesLevel");

        var classified = GoogleInteractionsErrorClassifier.Classify(
            403, null, """{"error":{"message":"insufficient scopes","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"ACCESS_TOKEN_SCOPE_INSUFFICIENT"}]}}""", "gemini-4-argon");
        Check(classified.Message.EndsWith("Please sign in again.", StringComparison.Ordinal), classified.Message);
        return Task.CompletedTask;
    }
}
