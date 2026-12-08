// Single-use, 5-minute, rate-limited 6-digit pairing handshake for securely minting per-peer scoped tokens.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PiSharp.Durable.Server;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Parsed compact pairing URI (<c>pisharp-pair://host:port?fp=...&amp;code=...&amp;name=...</c>).</summary>
internal sealed record ParsedPairingUri(string BaseUrl, string Code, string? CertFingerprint, string? Name);

/// <summary>Manages one active inbound pairing offer and redeems codes into scoped per-client bearer tokens.</summary>
internal sealed class PairingService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(5);

    private readonly Lock gate = new();
    private ActiveOffer? active;

    private sealed class ActiveOffer
    {
        public required string Code { get; init; }
        public required long ExpiresAt { get; init; }
        public required IReadOnlyList<string> Scopes { get; init; }
        public required string PairString { get; init; }
        public int AttemptsRemaining { get; set; } = MaxAttempts;
    }

    public bool IsOpen
    {
        get
        {
            lock (gate)
            {
                ExpireIfNeededLocked();
                return active is not null;
            }
        }
    }

    public PairingOfferView? CurrentOffer()
    {
        lock (gate)
        {
            ExpireIfNeededLocked();
            return active is null ? null : new PairingOfferView(active.Code, active.ExpiresAt, active.Scopes, active.AttemptsRemaining, active.PairString);
        }
    }

    public PairingOfferView StartOffer(IReadOnlyList<string> scopes, string advertisedHost, int httpsPort, string certFingerprint, string displayName)
    {
        var cleanScopes = NetworkScopes.Sanitize(scopes);
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var expiresAt = DateTimeOffset.UtcNow.Add(OfferLifetime).ToUnixTimeMilliseconds();
        var compactFp = NetworkCertStore.NormalizeFingerprint(certFingerprint);
        var pairString = $"pisharp-pair://{advertisedHost}:{httpsPort}?fp={compactFp}&code={code}&name={Uri.EscapeDataString(displayName)}";
        lock (gate)
        {
            active = new ActiveOffer
            {
                Code = code,
                ExpiresAt = expiresAt,
                Scopes = cleanScopes,
                PairString = pairString,
                AttemptsRemaining = MaxAttempts,
            };
            return new PairingOfferView(active.Code, active.ExpiresAt, active.Scopes, active.AttemptsRemaining, active.PairString);
        }
    }

    public void CancelOffer()
    {
        lock (gate) active = null;
    }

    /// <summary>Validates a 6-digit pairing code and mints a revocable per-client token.</summary>
    public (PairedClientRecord Record, string PlainToken) Redeem(string code, string clientName, string? clientDeviceId, IReadOnlyList<string>? requestedScopes)
    {
        lock (gate)
        {
            ExpireIfNeededLocked();
            if (active is null)
                throw new DeskException("forbidden", "Pairing is not open on this host. Click \"Pair a device\" in Settings › Network first.");
            if (active.AttemptsRemaining <= 0)
            {
                active = null;
                throw new DeskException("forbidden", "Too many invalid pairing attempts. Start a new pairing code.");
            }

            var submitted = (code ?? "").Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
            var expectedBytes = Encoding.UTF8.GetBytes(active.Code);
            var submittedBytes = Encoding.UTF8.GetBytes(submitted);
            if (expectedBytes.Length != submittedBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, submittedBytes))
            {
                active.AttemptsRemaining--;
                var left = active.AttemptsRemaining;
                if (left <= 0) active = null;
                throw new DeskException("unauthorized", left > 0
                    ? $"Invalid pairing code ({left} attempt(s) remaining)."
                    : "Invalid pairing code. Pairing offer closed; generate a new code.");
            }

            // Intersect requested scopes with the host-approved offer scopes (or grant all offer scopes if omitted).
            IReadOnlyList<string> granted = requestedScopes is { Count: > 0 }
                ? NetworkScopes.Sanitize(requestedScopes.Where(s => active.Scopes.Contains(s, StringComparer.OrdinalIgnoreCase)))
                : active.Scopes;
            if (granted.Count == 0) granted = [NetworkScopes.Observe];

            var plainToken = "dpi_peer_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var hash = Convert.ToHexString(DeviceTokens.Hash(plainToken));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var record = new PairedClientRecord
            {
                Id = "cli_" + Guid.NewGuid().ToString("N")[..12],
                Name = string.IsNullOrWhiteSpace(clientName) ? "Remote PiSharp" : clientName.Trim(),
                DeviceId = string.IsNullOrWhiteSpace(clientDeviceId) ? null : clientDeviceId.Trim(),
                TokenHash = hash,
                TokenPrefix = plainToken[..15] + "…",
                Scopes = granted,
                CreatedAt = now,
                LastSeenAt = now,
            };

            // Single-use offer closes immediately upon successful pairing.
            active = null;
            return (record, plainToken);
        }
    }

    public static bool TryParsePairString(string? input, out ParsedPairingUri? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();
        if (!trimmed.StartsWith("pisharp-pair://", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host) || uri.Port <= 0)
            return false;

        string? fp = null, code = null, name = null;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq];
            var v = Uri.UnescapeDataString(part[(eq + 1)..]);
            if (k == "fp") fp = v;
            else if (k == "code") code = v;
            else if (k == "name") name = v;
        }
        if (string.IsNullOrWhiteSpace(code)) return false;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host}]" : uri.Host;
        parsed = new ParsedPairingUri($"https://{host}:{uri.Port}", code.Trim(), fp, name);
        return true;
    }

    private void ExpireIfNeededLocked()
    {
        if (active is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= active.ExpiresAt)
            active = null;
    }
}
