// Security review 2026-12-17 (M8): the host starts no external harness (Claude Code, Codex, Antigravity) in a project folder nobody trusted
// (docs/desktop-host-api.md, section 10). Before the first one in a folder, the app asks, naming the agent configuration the folder holds:
// Claude Code runs in --print mode, which skips its own trust dialog, so a cloned repo's .claude/ hooks would run at once.
using PiSharp.Desktop.Services;

namespace PiSharp.Desktop.ViewModels;

/// <summary>Asks the person to trust a project folder for external harnesses.</summary>
public static class HarnessTrustPrompt
{
    /// <summary>The confirmation's title.</summary>
    public const string Title = "Trust this folder?";

    /// <summary>What the caller shows when the person said no.</summary>
    public const string Declined = "The folder is not trusted, so no external agent was started in it.";

    /// <summary>True when project <paramref name="projectId"/>'s folder is trusted for external harnesses, asking first when it is not.</summary>
    public static async Task<bool> EnsureAsync(AppServices services, string projectId, string harnessName)
    {
        ArgumentNullException.ThrowIfNull(services);
        var trust = await services.Host.Desk.HarnessFolderTrustAsync(projectId).ConfigureAwait(true);
        if (trust.Trusted) return true;
        if (!services.Shell.Confirm(Title, Text(trust, harnessName))) return false;
        return (await services.Host.Desk.SetHarnessFolderTrustAsync(projectId, trusted: true).ConfigureAwait(true)).Trusted;
    }

    /// <summary>A harness id's display name: <c>claude</c> is Claude Code.</summary>
    public static string NameOf(string harness) => new DeskThread { SessionId = "", Harness = harness }.HarnessLabel ?? harness;

    /// <summary>The confirmation's text.</summary>
    public static string Text(DeskHarnessFolderTrust trust, string harnessName)
    {
        ArgumentNullException.ThrowIfNull(trust);
        var text = $"{harnessName} will run in {trust.Path} with its own settings from that folder, before PiSharp asks about anything. " +
            "Only trust folders whose contents you trust.";
        if (trust.Warnings.Count > 0)
            text += "\n\nThe folder holds agent configuration:\n" + string.Join("\n", trust.Warnings.Select(warning => "• " + warning));
        return text + "\n\nTrust this folder for external agents?";
    }
}
