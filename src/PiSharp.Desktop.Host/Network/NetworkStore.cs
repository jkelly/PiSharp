// Atomic persistence for <data>\network.json with Data Protection (DPAPI) encryption for outbound peer tokens.
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace PiSharp.Desktop.Host.Network;

/// <summary>Loads and atomically saves network settings, inbound paired clients, and outbound peers.</summary>
internal sealed class NetworkStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock gate = new();
    private readonly IDataProtector protector;
    private NetworkDocument current;

    public NetworkStore(string dataRoot, IDataProtectionProvider protection)
    {
        FilePath = Path.Join(dataRoot, "network.json");
        protector = protection.CreateProtector("PiSharp.Desktop.NetworkPeerTokens.v1");
        current = LoadInitial();
    }

    public string FilePath { get; }

    public NetworkDocument Current
    {
        get { lock (gate) return current; }
    }

    public string ProtectToken(string plaintext) => protector.Protect(plaintext);

    public string UnprotectToken(string protectedText) => protector.Unprotect(protectedText);

    public NetworkDocument Update(Func<NetworkDocument, NetworkDocument> mutate)
    {
        lock (gate)
        {
            var next = mutate(current);
            SaveLocked(next);
            current = next;
            return next;
        }
    }

    private NetworkDocument LoadInitial()
    {
        NetworkDocument? loaded = null;
        try
        {
            if (File.Exists(FilePath))
                loaded = JsonSerializer.Deserialize<NetworkDocument>(File.ReadAllText(FilePath), Json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            loaded = null;
        }
        if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.DeviceId))
            return loaded;

        var fresh = (loaded ?? new NetworkDocument()) with
        {
            DeviceId = "dev_" + Guid.NewGuid().ToString("N")[..16],
        };
        try { SaveLocked(fresh); }
        catch { /* Best effort on first boot. */ }
        return fresh;
    }

    private void SaveLocked(NetworkDocument doc)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc, Json));
        DataFolder.RestrictToUser(tmp);
        File.Move(tmp, FilePath, overwrite: true);
    }
}
