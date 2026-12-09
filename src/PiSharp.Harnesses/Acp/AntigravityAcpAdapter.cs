// Decision 0022: Google Antigravity adapter via the official unmodified `agy acp` binary (ACP v2 preview with v1 fallback).
using System.Diagnostics;

namespace PiSharp.Harnesses.Acp;

/// <summary>Drives Google Antigravity via its official built-in Agent Client Protocol server (<c>agy acp</c>).</summary>
public sealed class AntigravityAcpAdapter : IHarnessAdapter
{
    public string Id => HarnessIds.Antigravity;
    public string DisplayName => "Antigravity";
    public string Protocol => "ACP";

    public async Task<HarnessProbeResult> ProbeAsync(HarnessOverrideConfig? config, CancellationToken cancellationToken)
    {
        var enabled = config?.Enabled ?? true;
        var binary = BinaryDiscovery.Resolve(config?.BinaryPath, "agy");
        string? version = null;
        IReadOnlyList<HarnessModelInfo> models = [];
        if (enabled && binary is not null)
        {
            var versionTask = BinaryDiscovery.ProbeVersionAsync(binary, ["--version"], cancellationToken);
            var modelsTask = ProbeModelsAsync(binary, cancellationToken);
            version = await versionTask.ConfigureAwait(false);
            models = await modelsTask.ConfigureAwait(false);
        }

        var note = !enabled
            ? "Disabled in Settings › Harnesses"
            : binary is null
                ? "Install Google Antigravity CLI (`agy`) and run `agy` once to sign in."
                : models.Count > 0
                    ? $"Official ACP runtime ready ({models.Count} models)"
                    : $"Official ACP runtime ready ({Path.GetFileName(binary)})";

        return new HarnessProbeResult(
            Id,
            DisplayName,
            Protocol,
            Available: enabled && binary is not null,
            BinaryPath: binary,
            Version: version,
            StatusNote: note,
            SignInHint: "Sign in with your Google account via `agy` (uses native OAuth inside the official binary).",
            new HarnessCapabilities(Models: true, PlanMode: true, Resume: true, Approvals: true, McpServers: true),
            models);
    }

    private static readonly string[] EffortSuffixes = ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    /// <summary>Parses the tab-separated <c>&lt;modelId&gt;\t&lt;displayName&gt;</c> output of <c>agy models</c>, grouping suffixed
    /// effort variants (e.g. <c>gemini-4-neon-low/medium/high/xhigh</c>) into clean base models with per-model <c>ThinkingLevels</c>.</summary>
    internal static IReadOnlyList<HarnessModelInfo> ParseModelsOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var orderedKeys = new List<string>();
        var grouped = new Dictionary<string, (string BaseName, List<string> Levels, string? FirstLevel)>(StringComparer.Ordinal);

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = raw.IndexOf('\t');
            if (tab <= 0) continue;
            var id = raw[..tab].Trim();
            var display = raw[(tab + 1)..].Trim();
            if (id.Length == 0) continue;
            if (display.Length == 0) display = id;

            var (baseId, baseName, level) = SplitEffortVariant(id, display);
            if (!grouped.TryGetValue(baseId, out var entry))
            {
                entry = (baseName, [], level);
                grouped[baseId] = entry;
                orderedKeys.Add(baseId);
            }
            if (level is not null && !entry.Levels.Contains(level, StringComparer.Ordinal))
                entry.Levels.Add(level);
        }

        var list = new List<HarnessModelInfo>(orderedKeys.Count);
        foreach (var baseId in orderedKeys)
        {
            var (baseName, levels, firstLevel) = grouped[baseId];
            IReadOnlyList<string> sorted = levels.Count > 0
                ? [.. levels.OrderBy(l => Array.IndexOf(EffortSuffixes, l))]
                : [];
            var defaultLevel = firstLevel ?? (sorted.Contains("high", StringComparer.Ordinal) ? "high" : sorted.FirstOrDefault());
            list.Add(new HarnessModelInfo(
                baseId,
                baseName,
                Reasoning: sorted.Count > 0,
                ContextWindow: 1_000_000,
                ThinkingLevels: sorted,
                DefaultThinkingLevel: defaultLevel));
        }
        return list;
    }

    private static (string BaseId, string BaseName, string? Level) SplitEffortVariant(string id, string display)
    {
        var dash = id.LastIndexOf('-');
        if (dash > 0 && dash < id.Length - 1)
        {
            var suffix = id[(dash + 1)..].ToLowerInvariant();
            if (EffortSuffixes.Contains(suffix, StringComparer.Ordinal))
            {
                var baseId = id[..dash];
                var baseName = StripTrailingEffortLabel(display);
                return (baseId, baseName, suffix);
            }
        }
        return (id, display, null);
    }

    private static string StripTrailingEffortLabel(string display)
    {
        var open = display.LastIndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && display.EndsWith(')'))
        {
            var inner = display[(open + 2)..^1].Trim().ToLowerInvariant();
            if (inner is "off" or "minimal" or "low" or "medium" or "high" or "xhigh" or "extra" or "extra high" or "max" or "ultra")
                return display[..open].Trim();
        }
        return display;
    }

    private static async Task<IReadOnlyList<HarnessModelInfo>> ProbeModelsAsync(string binary, CancellationToken cancellationToken)
    {
        var psi = BinaryDiscovery.CreateStartInfo(binary, ["models"]);
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return [];
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return ParseModelsOutput(stdout);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            BinaryDiscovery.TryKillTree(process);
            return [];
        }
    }

    public Task<IHarnessSession> StartSessionAsync(HarnessSessionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Override?.Enabled == false)
            throw new HarnessException("unavailable", "Antigravity harness is disabled in Settings.");
        var binary = BinaryDiscovery.Resolve(options.Override?.BinaryPath, "agy")
            ?? throw new HarnessException("unavailable", "Google Antigravity CLI (`agy`) was not found on PATH. Install `agy` or set its path in Settings › Harnesses.");
        List<string> args = ["acp"];
        if (options.Override?.ExtraArgs is { Count: > 0 } extra) args.AddRange(extra);
        return StartWithBinaryAsync(binary, args, options, cancellationToken);
    }

    internal static async Task<IHarnessSession> StartWithBinaryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        HarnessSessionOptions options,
        CancellationToken cancellationToken) =>
        await AcpSession.StartAsync(HarnessIds.Antigravity, executable, arguments, options, cancellationToken).ConfigureAwait(false);
}
