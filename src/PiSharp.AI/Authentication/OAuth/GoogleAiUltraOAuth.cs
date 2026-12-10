// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/auth/oauth/google-ai-ultra.ts.
// Blocked in PiSharp: only Google-approved harnesses are permitted to use Google AI Ultra OAuth, and PiSharp is not approved by Google.
namespace PiSharp.AI.Authentication.OAuth;

/// <summary>Placeholder client descriptor retained for API shape; Google AI Ultra OAuth is blocked in PiSharp.</summary>
public sealed record GoogleAiUltraClient(string ClientId, string ClientSecret);

/// <summary>Google AI Ultra plan OAuth: blocked in PiSharp because only Google-approved harnesses are permitted and PiSharp is not approved by Google.</summary>
public sealed class GoogleAiUltraOAuth : IProviderOAuth
{
    public const string QuotaScope = "https://www.googleapis.com/auth/generative-language.peruserquota";
    public const string Scopes = "openid email profile " + QuotaScope;
    public const string UnavailableReason = "not approved by Google";
    public const string NotApprovedByGoogleMessage =
        "Google AI Ultra plan authentication is not available in PiSharp: only Google-approved harnesses are permitted, and PiSharp is not approved by Google.";

    public GoogleAiUltraOAuth(HttpMessageInvoker? http = null, GoogleAiUltraClient? client = null, Func<string, string?>? environment = null,
        TimeProvider? time = null, string authorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth",
        string tokenUrl = "https://oauth2.googleapis.com/token")
    {
    }

    public string Name => "Google AI Ultra plan";
    public bool IsSubscription => true;
    public string? LoginLabel => "Sign in with Google (AI Ultra — not approved by Google)";
    public string? SignedInLabel => "Google AI Ultra plan connected";

    public Task<OAuthCredentialSnapshot> LoginAsync(IProviderAuthInteraction interaction, ProviderLoginOptions? options, CancellationToken cancellationToken) =>
        Task.FromException<OAuthCredentialSnapshot>(new InvalidOperationException(NotApprovedByGoogleMessage));

    public Task<OAuthCredentialSnapshot> RefreshAsync(string provider, OAuthCredentialSnapshot current, CancellationToken cancellationToken) =>
        Task.FromException<OAuthCredentialSnapshot>(new InvalidOperationException(NotApprovedByGoogleMessage));

    public ProviderModelAuth ToAuth(OAuthCredentialSnapshot credential) =>
        throw new InvalidOperationException(NotApprovedByGoogleMessage);
}
