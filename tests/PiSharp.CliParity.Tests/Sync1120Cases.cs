// Pi v1.12.0 (MIT): --offline startup flag, Radius credit pool tracking/footer label, ResolveLinkUrl, and Paths @ preservation.
using System.Net;
using System.Text.Json.Nodes;
using PiSharp.Cli.Interactive.Mode.Components;
using PiSharp.Cli.Interactive.Mode.Utilities;
using PiSharp.Cli.Pi;
using PiSharp.Contracts;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync1120Cases() =>
    [
        ("sync1120.cli.offline-flag-and-version-check-skip", async () =>
        {
            var parsed = PiArgs.Parse(["--offline", "hello"]);
            Equal(true, parsed.Offline, "--offline flag parsed");
            var release = await VersionCheck.GetLatestRelease("1.12.0", new VersionCheckOptions
            {
                Env = name => name == "PI_OFFLINE" ? "1" : null,
                BaseUrl = "https://unreachable.invalid/index.json",
                Http = new HttpMessageInvoker(new ThrowingHttpHandler())
            });
            Check(release is null, "PI_OFFLINE skips release lookup");
        }),
        ("sync1120.cli.radius-billing-tracker-and-footer-label", async () =>
        {
            var tracker = new PiSharp.Cli.Commands.RadiusBillingTracker();
            var model = new ModelDescriptor("claude-sonnet-5", "pi-messages", "radius");
            string? notified = null;
            var handler = new PiSharp.Cli.Commands.RadiusBillingHttpHandler(
                new CreditPoolHandler("plan", "payg"), model, tracker, (msg, _) => { notified = msg; return Task.CompletedTask; });
            using var client = new HttpClient(handler);
            using var r1 = await client.GetAsync("https://radius.pi.dev/v1/messages");
            Equal("plan", tracker.GetCreditPool("radius", "claude-sonnet-5"), "tracks plan pool");
            Equal("(sub)", FooterComponent.GetBillingLabel(new BillingFooterSession("radius", "claude-sonnet-5", tracker)), "footer shows (sub)");
            Equal<string?>(null, notified, "no warning on first plan response");
            using var r2 = await client.GetAsync("https://radius.pi.dev/v1/messages");
            Equal("payg", tracker.GetCreditPool("radius", "claude-sonnet-5"), "transitions to payg pool");
            Equal("(payg)", FooterComponent.GetBillingLabel(new BillingFooterSession("radius", "claude-sonnet-5", tracker)), "footer shows (payg)");
            Check(notified is not null && notified.Contains("pay-as-you-go credits", StringComparison.Ordinal), "notifies on plan->payg transition");
        }),
        ("sync1120.cli.resolve-link-url-and-paths-at", Sync(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "pisharp-link-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "readme.md"), "hi");
                Equal("https://pi.dev/docs", Paths.ResolveLinkUrl("https://pi.dev/docs", dir), "http link kept");
                var resolved = Paths.ResolveLinkUrl("readme.md", dir);
                Check(resolved is not null && resolved.StartsWith("file://", StringComparison.OrdinalIgnoreCase), "relative path becomes file:// URL");
                Equal<string?>(null, Paths.ResolveLinkUrl("missing.md", dir), "missing relative path returns null");
                Equal("@literal-file.txt", Paths.NormalizePath("@literal-file.txt"), "NormalizePath preserves leading @");
            }
            finally { Directory.Delete(dir, true); }
        })),
    ];

    private sealed class ThrowingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("offline mode must not send HTTP requests");
    }

    private sealed class CreditPoolHandler(params string[] pools) : HttpMessageHandler
    {
        private int _index;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            var pool = pools[Math.Min(_index++, pools.Length - 1)];
            response.Headers.TryAddWithoutValidation("x-radius-credit-pool", pool);
            return Task.FromResult(response);
        }
    }

    private sealed class BillingFooterSession(string provider, string modelId, PiSharp.Cli.Commands.RadiusBillingTracker tracker) : IFooterSession
    {
        public JsonObject? StateModel => new() { ["provider"] = provider, ["id"] = modelId };
        public string? StateThinkingLevel => "off";
        public JsonObject? Model => StateModel;
        public FooterRoutedModel? RoutedModel => null;
        public FooterContextUsage? GetContextUsage() => null;
        public bool IsUsingSubscription(string p) => false;
        public string? GetRadiusCreditPool(string p, string m) => tracker.GetCreditPool(p, m);
        public int GetEntryCount() => 0;
        public string GetSessionId() => "s1";
        public string? GetLeafId() => null;
        public IReadOnlyList<JsonObject> GetEntries() => [];
        public string GetCwd() => "/";
        public string? GetSessionName() => null;
    }
}
