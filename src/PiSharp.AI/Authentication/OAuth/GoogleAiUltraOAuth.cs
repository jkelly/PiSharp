// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/auth/oauth/google-ai-ultra.ts.
using System.Buffers.Text;
using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Contracts;

namespace PiSharp.AI.Authentication.OAuth;

/// <summary>An app's own Google Desktop app OAuth client, approved by Google for the AI Ultra plan.</summary>
public sealed record GoogleAiUltraClient(string ClientId, string ClientSecret);

/// <summary>Google AI Ultra plan OAuth: loopback PKCE sign-in and ES256 DPoP-bound refresh.</summary>
public sealed class GoogleAiUltraOAuth(HttpMessageInvoker http, GoogleAiUltraClient client, Func<string, string?>? environment = null,
    TimeProvider? time = null, string authorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth",
    string tokenUrl = "https://oauth2.googleapis.com/token") : IProviderOAuth
{
    public const string QuotaScope = "https://www.googleapis.com/auth/generative-language.peruserquota";
    public const string Scopes = "openid email profile " + QuotaScope;
    private const string CallbackPath = "/oauth2callback";
    private const string SignInAgain = "Your Google AI Ultra plan sign-in is no longer valid. Run /login to sign in again.";
    private const string UnpaidServicesTermsUrl = "https://ai.google.dev/gemini-api/terms#unpaid-services";
    private static readonly TimeSpan CallbackTimeout = TimeSpan.FromMinutes(10);
    private readonly HttpMessageInvoker _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly GoogleAiUltraClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly Func<string, string?> _environment = environment ?? (_ => null);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name => "Google AI Ultra plan";
    public bool IsSubscription => true;
    public string? LoginLabel => "Sign in with Google (AI Ultra)";
    public string? SignedInLabel => "Google AI Ultra plan connected";

    public async Task<OAuthCredentialSnapshot> LoginAsync(IProviderAuthInteraction interaction, ProviderLoginOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        var (verifier, challenge) = OAuthFlows.GeneratePkce();
        var state = OAuthFlows.RandomBase64Url(32);
        var nonce = OAuthFlows.RandomBase64Url(32);
        var dpopKey = CreateDpopKey();
        string redirectUri = "";
        Task<OAuthCredentialSnapshot> FinishAsync(string code, CancellationToken _) =>
            FinishSignInAsync(code, verifier, nonce, dpopKey, redirectUri, interaction, cancellationToken);

        var callback = OAuthLoopbackServer<OAuthCredentialSnapshot>.Start("Google AI Ultra plan",
            OAuthFlows.CallbackHost(_environment), 0, CallbackPath, state, FinishAsync, cancellationToken,
            redirectHost: "127.0.0.1", timeout: CallbackTimeout, time: _time);
        redirectUri = callback.RedirectUri;
        try
        {
            var authorize = authorizeUrl + "?" + OAuthFlows.Form(
                ("client_id", _client.ClientId), ("redirect_uri", redirectUri), ("response_type", "code"), ("scope", Scopes),
                ("code_challenge", challenge), ("code_challenge_method", "S256"), ("state", state), ("nonce", nonce));
            interaction.Notify(new(AuthEventKind.AuthUrl) { Url = authorize });
            interaction.Notify(new(AuthEventKind.Info)
            {
                Message = "Requests on the Google AI Ultra plan follow Google's Unpaid Services terms: Google may log and review prompts and responses.",
                Links = [new(UnpaidServicesTermsUrl, "Unpaid Services terms")]
            });
            var result = await OAuthFlows.WaitForCallbackOrManualInputAsync(interaction, callback,
                "Continue with Google in your browser. If the browser is on another machine, paste the final URL from its address bar here:",
                redirectUri, cancellationToken).ConfigureAwait(false);
            if (result.Callback) return result.Value!;
            if (!Uri.TryCreate((result.Input ?? "").Trim(), UriKind.Absolute, out var manualUrl))
                throw new InvalidOperationException("Invalid Google sign-in redirect URL");
            var query = manualUrl.Query.TrimStart('?');
            if (OAuthFlows.Query(query, "state") != state) throw new InvalidOperationException("Sign-in state mismatch");
            var oauthError = OAuthFlows.Query(query, "error");
            if (oauthError == "access_denied") throw new InvalidOperationException("Sign-in was canceled");
            if (!string.IsNullOrEmpty(oauthError)) throw new InvalidOperationException($"Google sign-in failed: {oauthError}");
            var code = OAuthFlows.Query(query, "code");
            if (string.IsNullOrEmpty(code)) throw new InvalidOperationException("Missing authorization code");
            return await FinishSignInAsync(code, verifier, nonce, dpopKey, redirectUri, interaction, cancellationToken).ConfigureAwait(false);
        }
        finally { callback.Close(); }
    }

    public async Task<OAuthCredentialSnapshot> RefreshAsync(string provider, OAuthCredentialSnapshot current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        var dpopKey = ReadDpopKey(current);
        string? nonce = current.ProviderData.TryGetValue("dpopNonce", out var storedNonce) && storedNonce.Length > 0 ? storedNonce : null;
        long? iat = null;
        var result = await PostRefreshAsync(current.Refresh, dpopKey, nonce, iat, cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < 2; retry++)
        {
            var err = OAuthFlows.OptionalText(result.Body, "error");
            if (err == "use_dpop_nonce" && result.Nonce is { Length: > 0 } nextNonce && nonce != nextNonce) nonce = nextNonce;
            else if (err == "invalid_dpop_proof" && iat is null && result.ServerTime is { } serverTime) iat = serverTime;
            else break;
            result = await PostRefreshAsync(current.Refresh, dpopKey, nonce, iat, cancellationToken).ConfigureAwait(false);
        }
        var bodyError = OAuthFlows.OptionalText(result.Body, "error");
        var access = OAuthFlows.OptionalText(result.Body, "access_token");
        if (result.Status != 200 || string.IsNullOrEmpty(access))
        {
            if (bodyError is "invalid_grant" or "unauthorized_client") throw new InvalidOperationException(SignInAgain);
            throw DescribeTokenError("Google token refresh failed", result.Status, result.Body);
        }
        var nextDpopNonce = result.Nonce ?? nonce;
        var data = current.ProviderData.SetItem("dpopNonce", nextDpopNonce ?? "");
        if (nextDpopNonce is null) data = data.Remove("dpopNonce");
        return new(access, current.Refresh, AccessExpiry(result.Body), data, current.ProviderJson);
    }

    public ProviderModelAuth ToAuth(OAuthCredentialSnapshot credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return new(null, ImmutableDictionary.CreateRange(StringComparer.Ordinal,
            [KeyValuePair.Create<string, string?>("Authorization", "Bearer " + credential.Access)]));
    }

    private async Task<OAuthCredentialSnapshot> FinishSignInAsync(string code, string verifier, string nonce, JsonObject dpopKey,
        string redirectUri, IProviderAuthInteraction interaction, CancellationToken token)
    {
        interaction.Notify(new(AuthEventKind.Progress) { Message = "Finishing sign-in..." });
        var jti = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
        var response = await PostTokenAsync(
            [
                ("grant_type", "authorization_code"),
                ("code", code),
                ("code_verifier", verifier),
                ("redirect_uri", redirectUri)
            ],
            CreateDpopProof(dpopKey, jti, null, null), token).ConfigureAwait(false);
        var access = OAuthFlows.OptionalText(response.Body, "access_token");
        var refresh = OAuthFlows.OptionalText(response.Body, "refresh_token");
        if (response.Status != 200 || string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh))
            throw DescribeTokenError("Google sign-in failed", response.Status, response.Body);
        var scope = OAuthFlows.OptionalText(response.Body, "scope") ?? "";
        if (!scope.Split(' ').Contains(QuotaScope, StringComparer.Ordinal))
            throw new InvalidOperationException("Google did not grant access to the Google AI Ultra plan. Try signing in again.");
        CheckIdToken(OAuthFlows.OptionalText(response.Body, "id_token"), nonce, _client.ClientId);
        var json = ImmutableDictionary.CreateRange(StringComparer.Ordinal,
            [KeyValuePair.Create("dpopKey", JsonData.Parse(dpopKey.ToJsonString()))]);
        return new(access, refresh, AccessExpiry(response.Body), null, json);
    }

    private sealed record TokenHttpResult(int Status, JsonObject? Body, string? Nonce, long? ServerTime);

    private Task<TokenHttpResult> PostRefreshAsync(string refreshToken, JsonObject dpopKey, string? nonce, long? iat, CancellationToken token) =>
        PostTokenAsync([("grant_type", "refresh_token"), ("refresh_token", refreshToken)],
            CreateDpopProof(dpopKey, OAuthFlows.RandomBase64Url(24), nonce, iat), token);

    private async Task<TokenHttpResult> PostTokenAsync((string Key, string Value)[] fields, string dpop, CancellationToken token)
    {
        var all = new (string Key, string Value)[fields.Length + 2];
        fields.CopyTo(all, 0);
        all[fields.Length] = ("client_id", _client.ClientId);
        all[fields.Length + 1] = ("client_secret", _client.ClientSecret);
        var result = await OAuthFlows.SendAsync(_http, HttpMethod.Post, tokenUrl, token, OAuthFlows.Form(all),
            "application/x-www-form-urlencoded",
            [new("Accept", "application/json"), new("DPoP", dpop)],
            TimeSpan.FromSeconds(30), _time).ConfigureAwait(false);
        var body = result.Json() ?? new JsonObject { ["error"] = $"HTTP {result.Status}", ["error_description"] = result.Body };
        long? serverTime = result.Header("date") is { } rawDate && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUnixTimeSeconds() : null;
        return new(result.Status, body, result.Header("dpop-nonce"), serverTime);
    }

    private long AccessExpiry(JsonObject? body)
    {
        var expiresIn = OAuthFlows.Number(body, "expires_in") ?? 3599;
        return _time.GetUtcNow().ToUnixTimeMilliseconds() + (long)(expiresIn * 1000);
    }

    private void CheckIdToken(string? idToken, string nonce, string clientId)
    {
        if (string.IsNullOrEmpty(idToken)) throw new InvalidOperationException("Google sign-in returned no ID token");
        var claims = OAuthFlows.JwtPayload(idToken)
            ?? throw new InvalidOperationException("Google sign-in returned an ID token that failed validation");
        var iss = OAuthFlows.OptionalText(claims, "iss");
        var aud = OAuthFlows.OptionalText(claims, "aud");
        var tokenNonce = OAuthFlows.OptionalText(claims, "nonce");
        var exp = OAuthFlows.Number(claims, "exp") ?? 0;
        var issuerOk = iss is "https://accounts.google.com" or "accounts.google.com";
        var notExpired = exp * 1000 > _time.GetUtcNow().ToUnixTimeMilliseconds() - 60_000;
        if (!issuerOk || aud != clientId || tokenNonce != nonce || !notExpired)
            throw new InvalidOperationException("Google sign-in returned an ID token that failed validation");
    }

    private static InvalidOperationException DescribeTokenError(string prefix, int status, JsonObject? body) =>
        new($"{prefix}: {status} {OAuthFlows.Text(body, "error")} {OAuthFlows.Text(body, "error_description")}".Trim());

    private static JsonObject CreateDpopKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(includePrivateParameters: true);
        return new JsonObject
        {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"] = Base64Url.EncodeToString(p.Q.X!),
            ["y"] = Base64Url.EncodeToString(p.Q.Y!),
            ["d"] = Base64Url.EncodeToString(p.D!)
        };
    }

    private static JsonObject ReadDpopKey(OAuthCredentialSnapshot credential)
    {
        if (!credential.ProviderJson.TryGetValue("dpopKey", out var data) || data.Value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(SignInAgain);
        var raw = JsonNode.Parse(data.ToString()) as JsonObject ?? throw new InvalidOperationException(SignInAgain);
        foreach (var field in new[] { "kty", "crv", "x", "y", "d" })
            if (OAuthFlows.OptionalText(raw, field) is not { Length: > 0 })
                throw new InvalidOperationException(SignInAgain);
        return raw;
    }

    private string CreateDpopProof(JsonObject key, string jti, string? nonce, long? iat)
    {
        var header = new JsonObject
        {
            ["typ"] = "dpop+jwt",
            ["alg"] = "ES256",
            ["jwk"] = new JsonObject
            {
                ["kty"] = key["kty"]!.DeepClone(),
                ["crv"] = key["crv"]!.DeepClone(),
                ["x"] = key["x"]!.DeepClone(),
                ["y"] = key["y"]!.DeepClone(),
            }
        };
        var payload = new JsonObject { ["jti"] = jti };
        if (nonce is not null) payload["nonce"] = nonce;
        payload["htm"] = "POST";
        payload["htu"] = tokenUrl;
        payload["iat"] = iat ?? _time.GetUtcNow().ToUnixTimeSeconds();
        var input = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." +
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Base64Url.DecodeFromChars(OAuthFlows.Text(key, "x")),
                Y = Base64Url.DecodeFromChars(OAuthFlows.Text(key, "y")),
            },
            D = Base64Url.DecodeFromChars(OAuthFlows.Text(key, "d")),
        };
        using var ecdsa = ECDsa.Create(parameters);
        var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + Base64Url.EncodeToString(signature);
    }
}
