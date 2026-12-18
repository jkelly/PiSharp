// Decision 0019 (PiSharp Desktop): the cards a thread shows under its transcript while it waits for a person. Approvals come from the host's
// /v1/desk/approvals (allow once, always, deny: POST /v1/desk/approvals/{id}); questions (ask_user_question) and plan reviews
// (exit_plan_mode) are the agent's pending calls, answered through the durable API's /interactions/{taskId}; a failed run offers a retry.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>What the cards call; the thread view model implements it.</summary>
public interface IThreadActions
{
    Task DecideAsync(DeskApproval approval, string choice, string? reason);
    Task AnswerAsync(long taskId, JsonObject answer);
    Task RetryAsync();
    void ChooseAnotherModel();
}

/// <summary>An approval: "Allow this command?".</summary>
public sealed partial class ApprovalRow : TranscriptRow
{
    private readonly IThreadActions actions;

    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public ApprovalRow(DeskApproval approval, IThreadActions actions)
    {
        Approval = approval;
        this.actions = actions;
        Key = "approval-" + approval.Id;
        Title = TitleOf(approval);
        // Security review 2026-12-17 (L2): hidden and direction-changing characters show as [U+XXXX] marks.
        var described = Describe(approval);
        Detail = VisibleText.Of(described);
        HasHiddenCharacters = !string.Equals(Detail, described, StringComparison.Ordinal);
        AlwaysLabel = AlwaysText(approval);
        IsAlwaysAsk = DeskToolCatalog.AlwaysAsks(approval.Tool) || approval.EveryTime;
        CanAlways = !approval.EveryTime;
    }

    public DeskApproval Approval { get; }
    /// <summary>A tool that changes the app: it asks in every access mode (decision 0020), so the card says so. Also a call that reaches
    /// the app's data folder (security review 2026-12-17, H3).</summary>
    public bool IsAlwaysAsk { get; }
    /// <summary>Whether the card offers "Always": not for a call that asks every time (H3).</summary>
    public bool CanAlways { get; }
    /// <summary>Why the call asks whatever the access mode, from the host (H3, M6), else null.</summary>
    public string? Notice => Approval.Notice;
    /// <summary>Whether <see cref="Detail"/> shows marks for hidden or direction-changing characters (L2).</summary>
    public bool HasHiddenCharacters { get; }
    public string Title { get; }
    public string Tool => Approval.Tool;
    /// <summary>The command or path, as the card's code block, in full.</summary>
    public string Detail { get; }
    public string AlwaysLabel { get; }
    [ObservableProperty] private string? resolved;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string reason = "";
    [ObservableProperty] private bool busy;

    public override string Signature => Approval.Id + "|" + Resolved;

    public override void CopyFrom(TranscriptRow newer)
    {
        // The approval does not change; a decided card keeps its resolved line until the host drops it.
    }

    [RelayCommand] private Task AllowOnce() => Decide(ApprovalChoices.AllowOnce, "Allowed once");
    [RelayCommand] private Task AllowAlways() => CanAlways ? Decide(ApprovalChoices.Always, "Always allowed") : Decide(ApprovalChoices.AllowOnce, "Allowed once");
    [RelayCommand] private Task Deny() => Decide(ApprovalChoices.Deny, "Denied");

    private async Task Decide(string choice, string label)
    {
        if (Busy || Resolved is not null) return;
        Busy = true;
        Error = null;
        try
        {
            await actions.DecideAsync(Approval, choice, Reason.Length > 0 ? Reason : null);
            Resolved = $"{label} · {DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture)}";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    /// <summary>"Allow this command?", "Let the agent control notepad?" (decision 0021) or "Allow &lt;tool&gt;?".</summary>
    public static string TitleOf(DeskApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.Tool.Equals("bash", StringComparison.OrdinalIgnoreCase)
            || approval.Tool.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || approval.Tool.Equals("shell", StringComparison.OrdinalIgnoreCase))
            return "Allow this command?";
        if (ComputerToolCatalog.IsComputerTool(approval.Tool))
            return approval.Subject is null or "screen" ? "Let the agent see your screen?" : $"Let the agent control {approval.Subject}?";
        return $"Allow {approval.Tool}?";
    }

    /// <summary>What a computer action does, in words: "click at 784, 441", "type “hello”", "press ctrl+s".</summary>
    public static string? DescribeComputer(string tool, JsonObject args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? Text(string name) => args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        string Number(string name) => args[name]?.ToJsonString() ?? "?";
        return tool switch
        {
            "computer_screenshot" => args["window"] is { } window ? $"take a screenshot of window {window.ToJsonString()}" : "take a screenshot",
            "computer_windows" => "list the open windows",
            "computer_focus" => $"bring window {args["window"]?.ToJsonString() ?? "?"} to the front",
            "computer_click" => $"{Text("button") ?? "left"} click{(args["count"] is { } count && count.ToJsonString() != "1" ? " ×" + count.ToJsonString() : "")} at {Number("x")}, {Number("y")}",
            "computer_move" => $"move the mouse to {Number("x")}, {Number("y")}",
            "computer_drag" => $"drag from {Number("fromX")}, {Number("fromY")} to {Number("toX")}, {Number("toY")}",
            "computer_scroll" => $"scroll at {Number("x")}, {Number("y")}",
            "computer_type" => $"type “{Text("text")}”",
            "computer_key" => $"press {Text("keys")}",
            _ => null,
        };
    }

    /// <summary>The command, path or arguments of an approval.</summary>
    public static string Describe(DeskApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.Arguments is JsonObject computer && ComputerToolCatalog.IsComputerTool(approval.Tool) && DescribeComputer(approval.Tool, computer) is { } action)
            return action;
        if (approval.Arguments is JsonObject args)
        {
            foreach (var name in new[] { "command", "path", "file_path", "url" })
                if (args[name] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
            return args.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }
        return Transcript.Describe(approval.Arguments);
    }

    /// <summary>"Always allow <c>dotnet add …</c> exactly here": the first two words of a command (the grant is that exact command, security
    /// review 2026-12-17 L1), or the tool.</summary>
    public static string AlwaysText(DeskApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var where = approval.Source?.Kind == "task-run" ? "for this task" : "here";
        if (ComputerToolCatalog.IsComputerTool(approval.Tool))
            return approval.Subject is null or "screen" ? $"Always let it see the screen {where}" : $"Always allow {approval.Subject} {where}";
        if (approval.Tool is "bash" or "powershell" && approval.Arguments?["command"] is JsonValue value && value.TryGetValue<string>(out var command))
        {
            var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var prefix = string.Join(' ', words.Take(2));
            return words.Length > 2 ? $"Always allow {prefix} … exactly {where}" : $"Always allow {prefix} exactly {where}";
        }
        return $"Always allow {approval.Tool} {where}";
    }
}

/// <summary>One option of a question.</summary>
public sealed partial class QuestionOption : ObservableObject
{
    public required string Label { get; init; }
    public string Description { get; init; } = "";
    [ObservableProperty] private bool isSelected;
}

/// <summary>One question of an <c>ask_user_question</c> call.</summary>
public sealed partial class QuestionItem : ObservableObject
{
    public required string Question { get; init; }
    public string Header { get; init; } = "";
    public bool MultiSelect { get; init; }
    public ObservableCollection<QuestionOption> Options { get; } = [];
    [ObservableProperty] private string other = "";

    [RelayCommand]
    private void Pick(QuestionOption option)
    {
        if (MultiSelect) option.IsSelected = !option.IsSelected;
        else foreach (var each in Options) each.IsSelected = ReferenceEquals(each, option);
    }
}

/// <summary>"The agent has a question".</summary>
public sealed partial class QuestionRow : TranscriptRow
{
    private readonly IThreadActions actions;

    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public QuestionRow(PendingCall call, IThreadActions actions)
    {
        Call = call;
        this.actions = actions;
        Key = "question-" + call.TaskId.ToString(CultureInfo.InvariantCulture);
        if (call.Details["questions"] is JsonArray questions)
            foreach (var node in questions.OfType<JsonObject>())
            {
                var item = new QuestionItem
                {
                    Question = Str(node["question"]) ?? "",
                    Header = Str(node["header"]) ?? "",
                    MultiSelect = node["multiSelect"] is JsonValue multi && multi.TryGetValue<bool>(out var on) && on,
                };
                if (node["options"] is JsonArray options)
                    foreach (var option in options.OfType<JsonObject>())
                        item.Options.Add(new QuestionOption { Label = Str(option["label"]) ?? "", Description = Str(option["description"]) ?? "" });
                if (!item.MultiSelect && item.Options.Count > 0) item.Options[0].IsSelected = true;
                Questions.Add(item);
            }
    }

    public PendingCall Call { get; }
    public ObservableCollection<QuestionItem> Questions { get; } = [];
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;

    public override string Signature => Key;

    public override void CopyFrom(TranscriptRow newer)
    {
        // Keep what the person picked.
    }

    /// <summary><c>{answers: [{selected, other?}]}</c>: each question's picked labels and its typed answer.</summary>
    public JsonObject AnswerBody()
    {
        var answers = new JsonArray();
        foreach (var question in Questions)
        {
            var typed = question.Other.Trim();
            var selected = typed.Length > 0 && !question.MultiSelect
                ? new JsonArray()
                : new JsonArray([.. question.Options.Where(option => option.IsSelected).Select(option => (JsonNode)JsonValue.Create(option.Label)!)]);
            var answer = new JsonObject { ["selected"] = selected };
            if (typed.Length > 0) answer["other"] = typed;
            answers.Add(answer);
        }
        return new JsonObject { ["answers"] = answers };
    }

    [RelayCommand]
    private async Task Answer()
    {
        await Send(AnswerBody());
    }

    [RelayCommand]
    private async Task Decline()
    {
        await Send(new JsonObject { ["decline"] = true });
    }

    private async Task Send(JsonObject body)
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        try { await actions.AnswerAsync(Call.TaskId, body); }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>"Plan ready for review".</summary>
public sealed partial class PlanReviewRow : TranscriptRow
{
    private readonly IThreadActions actions;

    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public PlanReviewRow(PendingCall call, IThreadActions actions)
    {
        Call = call;
        this.actions = actions;
        Key = "plan-" + call.TaskId.ToString(CultureInfo.InvariantCulture);
        Plan = call.Details["plan"] is JsonValue value && value.TryGetValue<string>(out var plan) ? plan : "";
        PlanFile = call.Details["planFile"] is JsonValue file && file.TryGetValue<string>(out var name) ? name : null;
    }

    public PendingCall Call { get; }
    public string Plan { get; }
    public string? PlanFile { get; }
    [ObservableProperty] private string feedback = "";
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string? error;

    public override string Signature => Key;

    public override void CopyFrom(TranscriptRow newer)
    {
        // Keep the typed feedback.
    }

    [RelayCommand]
    private Task Approve() => Send(new JsonObject { ["approved"] = true });

    [RelayCommand]
    private Task KeepPlanning()
    {
        var body = new JsonObject { ["approved"] = false };
        if (Feedback.Trim().Length > 0) body["feedback"] = Feedback.Trim();
        return Send(body);
    }

    private async Task Send(JsonObject body)
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        try { await actions.AnswerAsync(Call.TaskId, body); }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}

/// <summary>"Run failed".</summary>
public sealed partial class FailedRow : TranscriptRow
{
    private readonly IThreadActions actions;

    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public FailedRow(RunFailureInfo failure, IThreadActions actions)
    {
        this.actions = actions;
        Key = "failed";
        Reason = failure.Reason;
        Detail = failure.Detail ?? Explain(failure.Reason);
    }

    public string Reason { get; }
    public string Detail { get; }
    [ObservableProperty] private bool showDetails;

    public override string Signature => Reason + "|" + Detail;

    public override void CopyFrom(TranscriptRow newer)
    {
        // A newer failure has another signature only when its text changed, and then the row is rebuilt.
    }

    [RelayCommand] private Task Retry() => actions.RetryAsync();
    [RelayCommand] private void RetryWithAnotherModel() => actions.ChooseAnotherModel();
    [RelayCommand] private void ToggleDetails() => ShowDetails = !ShowDetails;

    private static string Explain(string reason) => reason switch
    {
        "model_error" => "The provider returned an error. The thread is saved; nothing was lost.",
        "no_model" => "The thread has no model. Pick one in the composer.",
        "turn_limit" => "The run reached its turn limit.",
        "restart_limit" => "The run restarted too many times.",
        "interrupted" or "orphaned" => "The run was interrupted. The thread is saved; nothing was lost.",
        _ => "The run ended without an answer (" + reason + ").",
    };
}
