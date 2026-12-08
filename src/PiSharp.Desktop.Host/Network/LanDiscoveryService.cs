// Zero-dependency UDP multicast LAN discovery (239.255.77.80:4797, local subnet TTL=1) + deterministic test seam.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Discovers nearby PiSharp Desktop Hosts on the local network.</summary>
internal interface ILanDiscovery : IDisposable
{
    IReadOnlyList<DiscoveredPeer> Discovered { get; }
    event Action? Changed;
    void Configure(string ownDeviceId, Func<DiscoveredPeer> buildBeacon, bool enabled, bool broadcast, int port);
}

/// <summary>UDP multicast beacon &amp; listener on 239.255.77.80 (local subnet only; never carries tokens or secrets).</summary>
internal sealed class UdpLanDiscoveryService : ILanDiscovery
{
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.77.80");
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(22);

    private readonly ConcurrentDictionary<string, DiscoveredPeer> seen = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private CancellationTokenSource? cts;
    private UdpClient? listener;
    private Timer? broadcastTimer;
    private Timer? pruneTimer;
    private string ownId = "";

    public event Action? Changed;

    public IReadOnlyList<DiscoveredPeer> Discovered =>
        [.. seen.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    public void Configure(string ownDeviceId, Func<DiscoveredPeer> buildBeacon, bool enabled, bool broadcast, int port)
    {
        lock (gate)
        {
            StopLocked();
            ownId = ownDeviceId;
            if (!enabled)
            {
                if (!seen.IsEmpty)
                {
                    seen.Clear();
                    Changed?.Invoke();
                }
                return;
            }

            var tokenSource = cts = new CancellationTokenSource();
            try
            {
                var udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                udp.JoinMulticastGroup(MulticastGroup);
                udp.MulticastLoopback = false;
                listener = udp;
                _ = ReceiveLoopAsync(udp, tokenSource.Token);
            }
            catch
            {
                // Port or multicast unavailable; manual URL pairing still works seamlessly.
            }

            if (broadcast)
            {
                broadcastTimer = new Timer(_ => SendBeacon(buildBeacon, port), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
            }
            pruneTimer = new Timer(_ => PruneStale(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }
    }

    private static void SendBeacon(Func<DiscoveredPeer> buildBeacon, int port)
    {
        try
        {
            var beacon = buildBeacon();
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon, DeskJson.Options));
            if (bytes.Length > 1400) return;
            using var sender = new UdpClient();
            sender.Ttl = 1;
            sender.Send(bytes, bytes.Length, new IPEndPoint(MulticastGroup, port));
        }
        catch { /* Best effort LAN beacon. */ }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                var packet = JsonSerializer.Deserialize<DiscoveredPeer>(result.Buffer, DeskJson.Options);
                if (packet is null || string.IsNullOrWhiteSpace(packet.DeviceId) || packet.DeviceId == ownId || packet.HttpsPort <= 0)
                    continue;
                var senderIp = result.RemoteEndPoint.Address.ToString();
                var addrs = packet.Addresses.Count > 0 ? packet.Addresses : [senderIp];
                if (!addrs.Contains(senderIp, StringComparer.Ordinal)) addrs = [senderIp, .. addrs];
                var updated = packet with
                {
                    Addresses = addrs,
                    LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                var isNew = !seen.TryGetValue(updated.DeviceId, out var prev) ||
                    prev.Name != updated.Name || prev.PairingOpen != updated.PairingOpen || prev.GpuSummary != updated.GpuSummary;
                seen[updated.DeviceId] = updated;
                if (isNew) Changed?.Invoke();
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* Ignore malformed UDP packets. */ }
        }
    }

    private void PruneStale()
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(StaleAfter).ToUnixTimeMilliseconds();
        var removed = false;
        foreach (var (id, peer) in seen)
        {
            if (peer.LastSeenAt < cutoff && seen.TryRemove(id, out _)) removed = true;
        }
        if (removed) Changed?.Invoke();
    }

    private void StopLocked()
    {
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        cts = null;
        broadcastTimer?.Dispose();
        broadcastTimer = null;
        pruneTimer?.Dispose();
        pruneTimer = null;
        try { listener?.Dispose(); } catch { }
        listener = null;
    }

    public void Dispose()
    {
        lock (gate) StopLocked();
    }
}

/// <summary>Deterministic fake LAN discovery driven by PISHARP_DESKTOP_NETWORK_FAKE for automated tests.</summary>
internal sealed class FakeLanDiscoveryService : ILanDiscovery
{
    private readonly List<DiscoveredPeer> peers = [];
    public event Action? Changed;

    public FakeLanDiscoveryService(string configPath)
    {
        if (!File.Exists(configPath)) return;
        var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
        if (root?["discovered"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var p = item?.Deserialize<DiscoveredPeer>(DeskJson.Options);
                if (p is not null) peers.Add(p);
            }
        }
    }

    public IReadOnlyList<DiscoveredPeer> Discovered => peers;

    public void Configure(string ownDeviceId, Func<DiscoveredPeer> buildBeacon, bool enabled, bool broadcast, int port)
    {
        Changed?.Invoke();
    }

    public void Dispose() { }
}
