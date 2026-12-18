// Decision 0022 (docs/desktop-host-api.md, section 7): client DTOs for /v1/desk/harnesses* and harness settings.
namespace PiSharp.Desktop.Services;

/// <summary>Capabilities reported by an external harness.</summary>
public sealed record DeskHarnessCapabilities
{
    public bool Models { get; init; } = true;
    public bool PlanMode { get; init; }
    public bool Resume { get; init; } = true;
    public bool Approvals { get; init; } = true;
    public bool McpServers { get; init; }
}

/// <summary>A model advertised by an external harness.</summary>
public sealed record DeskHarnessModelInfo
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public bool Reasoning { get; init; } = true;
    public int ContextWindow { get; init; } = 200_000;
    public IReadOnlyList<string>? ThinkingLevels { get; init; }
    public string? DefaultThinkingLevel { get; init; }
}

/// <summary>Per-harness override settings stored in <c>&lt;data&gt;\harnesses.json</c>.</summary>
public sealed record DeskHarnessOverride
{
    public bool Enabled { get; init; } = true;
    public string? BinaryPath { get; init; }
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];
    public bool PassDeskMcp { get; init; }
}

/// <summary>One harness row from <c>GET /v1/desk/harnesses</c>.</summary>
public sealed record DeskHarnessInfo
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Protocol { get; init; } = "";
    public bool Available { get; init; }
    public string? BinaryPath { get; init; }
    public string? Version { get; init; }
    public string? StatusNote { get; init; }
    public string SignInHint { get; init; } = "";
    public DeskHarnessCapabilities Capabilities { get; init; } = new();
    public IReadOnlyList<DeskHarnessModelInfo> Models { get; init; } = [];
    public DeskHarnessOverride Settings { get; init; } = new();
}

/// <summary><c>GET/PUT /v1/desk/settings/harnesses</c>.</summary>
public sealed record DeskHarnessesSettings
{
    public Dictionary<string, DeskHarnessOverride> Harnesses { get; init; } = new(StringComparer.Ordinal);
}

/// <summary><c>GET/PUT /v1/desk/harnesses/trust/{projectId}</c>: whether external harnesses may start in a project's folder, and the
/// agent configuration the folder holds (security review 2026-12-17, M8).</summary>
public sealed record DeskHarnessFolderTrust
{
    public string? ProjectId { get; init; }
    public string Path { get; init; } = "";
    public bool Trusted { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
