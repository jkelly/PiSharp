// Decision 0022: per-harness overrides persisted to `<data>\harnesses.json`.
using System.Text.Json;
using System.Text.Json.Serialization;
using PiSharp.Harnesses;

namespace PiSharp.Desktop.Host.Harnesses;

/// <summary>Wire document for <c>GET/PUT /v1/desk/settings/harnesses</c> and <c>harnesses.json</c>.</summary>
internal sealed record HarnessesSettingsDocument
{
    public Dictionary<string, HarnessOverrideConfig> Harnesses { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Atomic file store for <c>&lt;data&gt;\harnesses.json</c>.</summary>
internal sealed class HarnessSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    private readonly Lock gate = new();
    private HarnessesSettingsDocument document;

    public HarnessSettingsStore(string path)
    {
        this.path = path;
        document = Load(path);
    }

    public HarnessesSettingsDocument Get()
    {
        lock (gate)
        {
            var copy = new Dictionary<string, HarnessOverrideConfig>(StringComparer.Ordinal);
            foreach (var (key, value) in document.Harnesses) copy[key] = value;
            return new HarnessesSettingsDocument { Harnesses = copy };
        }
    }

    public HarnessOverrideConfig GetFor(string harnessId)
    {
        lock (gate)
            return document.Harnesses.TryGetValue(harnessId, out var found) ? found : new HarnessOverrideConfig();
    }

    public HarnessesSettingsDocument Save(HarnessesSettingsDocument next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var normalized = new Dictionary<string, HarnessOverrideConfig>(StringComparer.Ordinal);
        foreach (var id in HarnessIds.External)
        {
            if (next.Harnesses.TryGetValue(id, out var cfg) && cfg is not null)
            {
                normalized[id] = new HarnessOverrideConfig
                {
                    Enabled = cfg.Enabled,
                    BinaryPath = string.IsNullOrWhiteSpace(cfg.BinaryPath) ? null : cfg.BinaryPath.Trim(),
                    ExtraArgs = cfg.ExtraArgs is null ? [] : [.. cfg.ExtraArgs.Where(a => !string.IsNullOrWhiteSpace(a))],
                    PassDeskMcp = cfg.PassDeskMcp,
                };
            }
        }
        var doc = new HarnessesSettingsDocument { Harnesses = normalized };
        lock (gate)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, Json));
            File.Move(tmp, path, overwrite: true);
            document = doc;
        }
        return Get();
    }

    private static HarnessesSettingsDocument Load(string path)
    {
        if (!File.Exists(path)) return new HarnessesSettingsDocument();
        try
        {
            var parsed = JsonSerializer.Deserialize<HarnessesSettingsDocument>(File.ReadAllText(path), Json);
            if (parsed?.Harnesses is null) return new HarnessesSettingsDocument();
            return new HarnessesSettingsDocument
            {
                Harnesses = new Dictionary<string, HarnessOverrideConfig>(parsed.Harnesses, StringComparer.Ordinal),
            };
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return new HarnessesSettingsDocument();
        }
    }
}
