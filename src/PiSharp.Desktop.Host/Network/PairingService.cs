// Single-use, 5-minute, rate-limited 6-digit pairing handshake for securely minting per-peer scoped tokens.
//
// Security review 2026-12-17 (M4): the code never crosses the wire. The device that pairs sends a proof, an HMAC keyed by the code (stretched
// with PBKDF2) over both certificate fingerprints and its nonce; this host checks it against its own certificate, so a request relayed by
// someone in the middle (whose certificate the client pinned) fails. The answer carries this host's proof, which the client checks before it
// keeps the token. LAN beacons are only hints: the fingerprint a client pins is bound by the code. Older hosts that send the plain code are
// refused, and an older host can't pair with this one. What is left: someone in the middle who records a proof can try all 10^6 codes
// offline. PBKDF2 makes each try slow (days on one CPU core, a few minutes on a fast GPU), and the attacker must finish before the client
// gives up (15 seconds) and the offer closes. Comparing the fingerprint both screens show, or pasting the pairing link (it carries the
// fingerprint), closes that gap.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PiSharp.Durable.Server;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Parsed compact pairing URI (<c>pisharp-pair://host:port?fp=...&amp;code=...&amp;name=...</c>).</summary>
internal sealed record ParsedPairingUri(string BaseUrl, string Code, string? CertFingerprint, string? Name);

/// <summary>The pairing proofs (version 2; see the header).</summary>
internal static class PairingProof
{
    /// <summary>The handshake version this host speaks.</summary>
    public const int Version = 2;

    /// <summary>PBKDF2-SHA256 iterations.</summary>
    public const int Iterations = 1_000_000;

    /// <summary>A new nonce, base64url of 16 random bytes.</summary>
    public static string NewNonce() => Base64Url(RandomNumberGenerator.GetBytes(16));

    /// <summary>The key both sides derive from the code, both fingerprints (compact hex) and the client's nonce.</summary>
    public static byte[] Key(string code, string serverFingerprint, string clientFingerprint, string nonce)
    {
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"pisharp-pair/v2\n{NetworkCertStore.NormalizeFingerprint(serverFingerprint)}\n{NetworkCertStore.NormalizeFingerprint(clientFingerprint)}\n{nonce}"));
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(NormalizeCode(code)), salt, Iterations, HashAlgorithmName.SHA256, 32);
    }

    /// <summary>The client's proof.</summary>
    public static string Client(byte[] key) => Base64Url(HMACSHA256.HashData(key, "pisharp-pair/v2 client"u8));

    /// <summary>The host's proof.</summary>
    public static string Server(byte[] key) => Base64Url(HMACSHA256.HashData(key, "pisharp-pair/v2 server"u8));

    /// <summary>Whether two proofs are equal, in constant time.</summary>
    public static bool Same(string? expected, string? presented)
    {
        if (expected is null || presented is null) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(presented);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>A code as typed: spaces and dashes dropped.</summary>
    public static string NormalizeCode(string? code) =>
        (code ?? "").Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>A pairing request (handshake version 2).</summary>
/// <param name="Nonce">The client's nonce.</param>
/// <param name="ClientFingerprint">The client's own certificate fingerprint.</param>
/// <param name="Proof">The client's proof (<see cref="PairingProof.Client"/>).</param>
internal sealed record PairingRequest(string Nonce, string ClientFingerprint, string Proof, string ClientName, string? ClientDeviceId,
    IReadOnlyList<string>? RequestedScopes);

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

    /// <summary>Checks a pairing proof against the open offer's code and <paramref name="serverFingerprint"/> (this host's certificate; an empty one
    /// is refused) and mints a revocable per-client token; returns this host's proof too.</summary>
    public (PairedClientRecord Record, string PlainToken, string ServerProof) Redeem(PairingRequest request, string serverFingerprint)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Nonce is not { Length: >= 16 and <= 128 })
            throw new DeskException("invalid", "nonce must be 16 to 128 characters.");
        if (NetworkCertStore.NormalizeFingerprint(request.ClientFingerprint).Length != 64)
            throw new DeskException("invalid", "clientFingerprint must be a SHA-256 certificate fingerprint.");
        if (string.IsNullOrWhiteSpace(request.Proof))
            throw new DeskException("invalid", "proof is required.");
        // Security review 2026-12-17 (round 3): only over the HTTPS network listener, bound to its certificate. A proof keyed on "" (plain HTTP,
        // loopback) would let anything on this PC that learns the code pair without the certificate.
        if (NetworkCertStore.NormalizeFingerprint(serverFingerprint).Length != 64)
            throw new DeskException("forbidden", "Pairing is accepted only on this host's network listener (HTTPS).");
        var clientName = request.ClientName;
        var clientDeviceId = request.ClientDeviceId;
        var requestedScopes = request.RequestedScopes;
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

            var key = PairingProof.Key(active.Code, serverFingerprint, request.ClientFingerprint, request.Nonce);
            if (!PairingProof.Same(PairingProof.Client(key), request.Proof.Trim()))
            {
                active.AttemptsRemaining--;
                var left = active.AttemptsRemaining;
                if (left <= 0) active = null;
                throw new DeskException("unauthorized", left > 0
                    ? $"Invalid pairing code, or a certificate other than this host's ({left} attempt(s) remaining)."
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
                ClientFingerprint = NetworkCertStore.NormalizeFingerprint(request.ClientFingerprint),
            };

            // Single-use offer closes immediately upon successful pairing.
            active = null;
            return (record, plainToken, PairingProof.Server(key));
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
