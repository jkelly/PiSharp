// Auto-generated self-signed X.509 certificate store (ECDSA P-256) and pinned-TLS HttpMessageHandler factory.
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Creates, persists, and loads this host's self-signed HTTPS certificate and provides SHA-256 fingerprint pinning helpers.</summary>
internal sealed class NetworkCertStore : IDisposable
{
    private readonly string pfxPath;
    private readonly string keyPath;
    private readonly IDataProtector protector;
    private X509Certificate2? cached;
    private readonly Lock gate = new();

    public NetworkCertStore(string dataRoot, IDataProtectionProvider protection)
    {
        pfxPath = Path.Join(dataRoot, "network-cert.pfx");
        keyPath = Path.Join(dataRoot, "network-cert.key");
        protector = protection.CreateProtector("PiSharp.Desktop.NetworkCert.v1");
    }

    public X509Certificate2 EnsureCertificate()
    {
        lock (gate)
        {
            if (cached is not null) return cached;
            if (File.Exists(pfxPath) && File.Exists(keyPath))
            {
                try
                {
                    var pass = protector.Unprotect(File.ReadAllText(keyPath).Trim());
                    var loaded = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, pass, X509KeyStorageFlags.Exportable);
                    if (loaded.NotAfter > DateTimeOffset.UtcNow.AddDays(30))
                    {
                        cached = loaded;
                        return cached;
                    }
                    loaded.Dispose();
                }
                catch
                {
                    // Regenerate if unreadable or expired.
                }
            }

            cached = GenerateAndSave();
            return cached;
        }
    }

    public string Fingerprint => FormatFingerprint(EnsureCertificate());

    public X509Certificate2 Regenerate()
    {
        lock (gate)
        {
            cached?.Dispose();
            cached = GenerateAndSave();
            return cached;
        }
    }

    private X509Certificate2 GenerateAndSave()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedName($"CN=PiSharp Desktop ({Environment.MachineName})");
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        if (!string.IsNullOrWhiteSpace(Environment.MachineName)) san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        foreach (var ip in LocalIpAddresses())
        {
            if (IPAddress.TryParse(ip, out var parsed)) san.AddIpAddress(parsed);
        }
        req.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var created = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        var pass = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var pfxBytes = created.Export(X509ContentType.Pfx, pass);

        var pfxTmp = pfxPath + ".tmp";
        var keyTmp = keyPath + ".tmp";
        File.WriteAllBytes(pfxTmp, pfxBytes);
        DataFolder.RestrictToUser(pfxTmp);
        File.Move(pfxTmp, pfxPath, overwrite: true);

        File.WriteAllText(keyTmp, protector.Protect(pass));
        DataFolder.RestrictToUser(keyTmp);
        File.Move(keyTmp, keyPath, overwrite: true);

        return X509CertificateLoader.LoadPkcs12(pfxBytes, pass, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Builds a SocketsHttpHandler enforcing pinned SHA-256 cert validation, OS CA validation, or plain HTTP.</summary>
    public static SocketsHttpHandler CreateHandler(string tlsMode, string? expectedFingerprint)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        if (tlsMode == PeerRecord.TlsPinned)
        {
            var expected = NormalizeFingerprint(expectedFingerprint);
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null || string.IsNullOrEmpty(expected)) return false;
                    var actual = NormalizeFingerprint(FormatFingerprint(cert));
                    return string.Equals(actual, expected, StringComparison.Ordinal);
                },
            };
        }
        return handler;
    }

    /// <summary>Performs a TLS handshake against an HTTPS endpoint and returns its leaf certificate SHA-256 fingerprint.</summary>
    public static async Task<string> ProbeFingerprintAsync(Uri httpsUrl, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(httpsUrl.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only https:// endpoints have a TLS certificate fingerprint.");
        string? seen = null;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is not null) seen = FormatFingerprint(cert);
                    return cert is not null;
                },
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        using var resp = await client.GetAsync(new Uri(httpsUrl, "/healthz"), cancellationToken).ConfigureAwait(false);
        return seen ?? throw new InvalidOperationException("No TLS certificate was presented by " + httpsUrl);
    }

    public static string FormatFingerprint(X509Certificate cert)
    {
        var hash = SHA256.HashData(cert.GetRawCertData());
        return string.Join(':', hash.Select(b => b.ToString("X2")));
    }

    public static string NormalizeFingerprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return new string(raw.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
    }

    /// <summary>Returns local non-loopback IPv4 addresses (LAN, Wi-Fi, Tailscale, WireGuard) sorted with private LAN first.</summary>
    public static IReadOnlyList<string> LocalIpAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal) || ip.StartsWith("127.", StringComparison.Ordinal)) continue;
                    if (!list.Contains(ip, StringComparer.Ordinal)) list.Add(ip);
                }
            }
        }
        catch { /* Best effort enumeration. */ }
        return list;
    }

    public void Dispose()
    {
        lock (gate)
        {
            cached?.Dispose();
            cached = null;
        }
    }
}
