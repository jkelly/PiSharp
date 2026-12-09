// Decision 0022 (PiSharp Desktop external harnesses): canonical harness identifiers and contracts.
namespace PiSharp.Harnesses;

/// <summary>Known harness identifiers.</summary>
public static class HarnessIds
{
    public const string PiSharp = "pisharp";
    public const string Antigravity = "antigravity";
    public const string Codex = "codex";
    public const string Claude = "claude";

    /// <summary>All external harnesses in display order.</summary>
    public static IReadOnlyList<string> External { get; } = [Antigravity, Codex, Claude];

    /// <summary>True when <paramref name="id"/> names a known harness (built-in or external).</summary>
    public static bool IsKnown(string? id) =>
        id is PiSharp or Antigravity or Codex or Claude;

    /// <summary>True when <paramref name="id"/> names an external harness.</summary>
    public static bool IsExternal(string? id) =>
        id is Antigravity or Codex or Claude;
}
