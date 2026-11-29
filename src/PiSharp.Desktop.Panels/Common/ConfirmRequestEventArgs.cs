// Decision 0019 (P7): a panel asks before it changes state (revert, commit, push, create a pull request). The control raises
// ConfirmRequested; the app answers with its own dialog, synchronously (Confirmed) or later (Respond with a task). When no handler answers,
// the control shows a MessageBox. Nothing that changes the repository runs without a yes.
namespace PiSharp.Desktop.Panels.Common;

/// <summary>What a panel wants to do.</summary>
public enum PanelAction
{
    /// <summary>Discard one file's changes.</summary>
    RevertFile,

    /// <summary>Discard every listed change.</summary>
    RevertAll,

    /// <summary>Commit.</summary>
    Commit,

    /// <summary>Push the branch.</summary>
    Push,

    /// <summary>Pull into the branch.</summary>
    Pull,

    /// <summary>Open a pull request with <c>gh pr create --fill</c>.</summary>
    CreatePullRequest,
}

/// <summary>A request to confirm a state-changing action.</summary>
public sealed class ConfirmRequestEventArgs(PanelAction action, string title, string message, string confirmText, bool destructive) : EventArgs
{
    private Task<bool>? answer;

    /// <summary>The action.</summary>
    public PanelAction Action { get; } = action;

    /// <summary>A short title ("Revert file?").</summary>
    public string Title { get; } = title;

    /// <summary>What will happen, in a sentence or two.</summary>
    public string Message { get; } = message;

    /// <summary>The confirm button's text ("Revert").</summary>
    public string ConfirmText { get; } = confirmText;

    /// <summary>Whether the action discards work (show it as dangerous).</summary>
    public bool IsDestructive { get; } = destructive;

    /// <summary>Set by a handler that answered synchronously.</summary>
    public bool? Confirmed { get; set; }

    /// <summary>Answers later: the action runs if <paramref name="response"/> completes with true.</summary>
    public void Respond(Task<bool> response) => answer = response ?? throw new ArgumentNullException(nameof(response));

    /// <summary>Whether a handler answered.</summary>
    public bool Answered => Confirmed is not null || answer is not null;

    internal Task<bool> AnswerAsync() => answer ?? Task.FromResult(Confirmed == true);
}

/// <summary>Asks a question through a <see cref="ConfirmRequestEventArgs"/>.</summary>
public delegate Task<bool> ConfirmAsync(ConfirmRequestEventArgs request);
