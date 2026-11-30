// Decision 0019 (PiSharp Desktop): the rows of a thread's transcript. PiSharp.Durable.Client's AgentModel reduces the agent stream into
// TranscriptItems (calls stitched to their results, nested code-mode calls, the live message); TranscriptProjection turns those items into
// the rows the mockup draws: user bubbles, Markdown, a "Thought" line, tool cards, groups of consecutive exploring calls ("Explored 3 files,
// 1 search"), event notes and errors. Each row has a stable Key and a Signature; Reconcile keeps a row whose signature did not change, so
// a streaming frame re-renders only the Markdown that grew.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>One row of the transcript.</summary>
public abstract partial class TranscriptRow : ObservableObject
{
    /// <summary>Unique within the transcript and stable across rebuilds.</summary>
    public required string Key { get; init; }

    /// <summary>What a rebuild compares: equal signatures mean nothing visible changed.</summary>
    public abstract string Signature { get; }

    /// <summary>Takes the content of a newer row with the same key and type, keeping view state (expanded, typed text).</summary>
    public abstract void CopyFrom(TranscriptRow newer);
}

/// <summary>A user message.</summary>
public sealed partial class UserRow : TranscriptRow
{
    [ObservableProperty] private string text = "";
    [ObservableProperty] private int imageCount;

    public override string Signature => $"{Text.Length}:{Text.GetHashCode(StringComparison.Ordinal)}:{ImageCount}";

    public override void CopyFrom(TranscriptRow newer)
    {
        var row = (UserRow)newer;
        Text = row.Text;
        ImageCount = row.ImageCount;
    }
}

/// <summary>Assistant Markdown.</summary>
public sealed partial class MarkdownRow : TranscriptRow
{
    [ObservableProperty] private string text = "";
    [ObservableProperty] private bool streaming;
    /// <summary>The model, under the last block of a finished message.</summary>
    [ObservableProperty] private string? footer;

    public override string Signature => $"{Text.Length}:{Text.GetHashCode(StringComparison.Ordinal)}:{Streaming}:{Footer}";

    public override void CopyFrom(TranscriptRow newer)
    {
        var row = (MarkdownRow)newer;
        Text = row.Text;
        Streaming = row.Streaming;
        Footer = row.Footer;
    }
}

/// <summary>A thinking block, collapsed to one line.</summary>
public sealed partial class ThinkingRow : TranscriptRow
{
    [ObservableProperty] private string text = "";
    [ObservableProperty] private bool streaming;
    [ObservableProperty] private bool isExpanded;

    public string Label => Streaming ? "Thinking…" : "Thought";

    partial void OnStreamingChanged(bool value) => OnPropertyChanged(nameof(Label));

    public override string Signature => $"{Text.Length}:{Streaming}";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    public override void CopyFrom(TranscriptRow newer)
    {
        var row = (ThinkingRow)newer;
        Text = row.Text;
        Streaming = row.Streaming;
    }
}

/// <summary>A tool call card: icon, name, argument summary, status, and a collapsible body.</summary>
public sealed partial class ToolRow : TranscriptRow
{
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string argument = "";
    [ObservableProperty] private string stat = "";
    /// <summary><c>ok</c>, <c>error</c>, <c>running</c>, <c>add</c> or empty: the colour of <see cref="Stat"/>.</summary>
    [ObservableProperty] private string statTone = "";
    [ObservableProperty] private string body = "";
    /// <summary>The body is added lines (a write): drawn in the diff's add colour.</summary>
    [ObservableProperty] private bool bodyIsAdded;
    [ObservableProperty] private bool isExpanded;
    [ObservableProperty] private string glyph = ToolGlyphs.Tool;
    [ObservableProperty] private ToolStatus status;
    /// <summary>The result's images (a screenshot), shown under the card's header whether or not the body is open.</summary>
    [ObservableProperty] private IReadOnlyList<TranscriptImage> images = [];
    /// <summary>The images at full width instead of as thumbnails.</summary>
    [ObservableProperty] private bool imagesLarge;

    public string CallId { get; init; } = "";

    public bool IsRunning => Status is ToolStatus.Running or ToolStatus.Pending;

    public bool HasImages => Images.Count > 0;

    partial void OnStatusChanged(ToolStatus value) => OnPropertyChanged(nameof(IsRunning));

    partial void OnImagesChanged(IReadOnlyList<TranscriptImage> value) => OnPropertyChanged(nameof(HasImages));

    public override string Signature => $"{Name}|{Argument}|{Stat}|{Status}|{Body.Length}|{Images.Count}|{(Images.Count > 0 ? Images[0].Data.Length : 0)}";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleImages() => ImagesLarge = !ImagesLarge;

    public override void CopyFrom(TranscriptRow newer)
    {
        var row = (ToolRow)newer;
        Name = row.Name;
        Argument = row.Argument;
        Stat = row.Stat;
        StatTone = row.StatTone;
        Body = row.Body;
        BodyIsAdded = row.BodyIsAdded;
        Glyph = row.Glyph;
        Status = row.Status;
        Images = row.Images;
        if (row.Status == ToolStatus.Error) IsExpanded = true;
    }
}

/// <summary>Consecutive exploring calls (read, grep, find, ls, glob), folded under one line.</summary>
public sealed partial class ToolGroupRow : TranscriptRow
{
    [ObservableProperty] private string summary = "";
    [ObservableProperty] private bool isExpanded;

    public ObservableCollection<ToolRow> Tools { get; } = [];

    public override string Signature => Summary + "|" + string.Join(",", Tools.Select(tool => tool.Signature));

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    public override void CopyFrom(TranscriptRow newer)
    {
        var row = (ToolGroupRow)newer;
        Summary = row.Summary;
        TranscriptProjection.Reconcile(Tools, row.Tools);
    }
}

/// <summary>A reset, a compaction, or another entry the transcript shows as a note.</summary>
public sealed partial class EventRow : TranscriptRow
{
    [ObservableProperty] private string text = "";

    public override string Signature => Text;

    public override void CopyFrom(TranscriptRow newer) => Text = ((EventRow)newer).Text;
}

/// <summary>Why an assistant message has no full answer.</summary>
public sealed partial class ErrorRow : TranscriptRow
{
    [ObservableProperty] private string text = "";

    public override string Signature => Text;

    public override void CopyFrom(TranscriptRow newer) => Text = ((ErrorRow)newer).Text;
}

/// <summary>Segoe Fluent Icons glyphs of the tool cards.</summary>
public static class ToolGlyphs
{
    public const string Read = "";
    public const string Write = "";
    public const string Terminal = "";
    public const string Search = "";
    public const string Tool = "";
    public const string Files = "";

    public static string For(string tool) => tool switch
    {
        "read" or "ls" => Read,
        "write" or "edit" or "multi_edit" => Write,
        "bash" or "powershell" or "shell" => Terminal,
        "grep" or "find" or "glob" or "search" => Search,
        _ => Tool,
    };
}

/// <summary>Builds rows from transcript items.</summary>
public static class TranscriptProjection
{
    private static readonly HashSet<string> Exploring = new(["read", "grep", "find", "ls", "glob"], StringComparer.Ordinal);

    /// <summary>The rows of <paramref name="items"/>, in order.</summary>
    public static List<TranscriptRow> Rows(IReadOnlyList<TranscriptItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var rows = new List<TranscriptRow>();
        foreach (var item in items)
        {
            switch (item)
            {
                case UserItem user:
                    rows.Add(new UserRow { Key = user.Key, Text = user.Text, ImageCount = user.Images.Count });
                    break;
                case AssistantItem assistant:
                {
                    var index = 0;
                    MarkdownRow? lastText = null;
                    foreach (var block in assistant.Blocks)
                    {
                        var key = $"{assistant.Key}-{index++.ToString(CultureInfo.InvariantCulture)}";
                        switch (block)
                        {
                            case TextBlockView text:
                                rows.Add(lastText = new MarkdownRow { Key = key, Text = text.Text, Streaming = assistant.Streaming });
                                break;
                            case ThinkingBlockView thinking:
                                rows.Add(new ThinkingRow { Key = key, Text = thinking.Text, Streaming = assistant.Streaming && index == assistant.Blocks.Count });
                                break;
                            case ToolBlockView tool:
                                rows.Add(Tool("c" + tool.Call.CallId, tool.Call));
                                break;
                        }
                    }
                    if (lastText is not null)
                    {
                        if (!assistant.Streaming && assistant.Model is { Length: > 0 } model) lastText.Footer = model;
                        if (assistant.Streaming && !ReferenceEquals(rows[^1], lastText)) lastText.Streaming = false;
                    }
                    if (assistant.Error is { } error) rows.Add(new ErrorRow { Key = assistant.Key + "-error", Text = error });
                    break;
                }
                case ToolResultItem result:
                    rows.Add(new ToolRow
                    {
                        Key = result.Key,
                        Name = result.Name,
                        Argument = "result",
                        Stat = result.IsError ? "failed" : "",
                        StatTone = result.IsError ? "error" : "",
                        Body = result.Text,
                        Glyph = ToolGlyphs.For(result.Name),
                        Status = result.IsError ? ToolStatus.Error : ToolStatus.Done,
                        IsExpanded = result.IsError,
                        Images = result.Images,
                    });
                    break;
                case ToolItem running:
                    rows.Add(Tool(running.Key, running.Call));
                    break;
                case EventItem note:
                    rows.Add(new EventRow { Key = note.Key, Text = note.Note is { Length: > 0 } extra ? $"{note.Text} {extra}" : note.Text });
                    break;
            }
        }
        return Group(rows);
    }

    /// <summary>A tool card for <paramref name="call"/>.</summary>
    public static ToolRow Tool(string key, ToolCallView call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var (stat, tone) = Stat(call);
        var write = call.Name == "write" && call.Args is JsonObject args && Text(args["content"]) is { } content ? content : null;
        var body = write is not null && call.Status != ToolStatus.Error
            ? string.Join("\n", write.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => "+" + line))
            : call.Result ?? call.Output ?? (call.Args is null ? "" : Transcript.Describe(call.Args));
        return new ToolRow
        {
            Key = key,
            CallId = call.CallId,
            Name = call.Name,
            Argument = Argument(call.Name, call.Args),
            Stat = stat,
            StatTone = tone,
            Body = Cut(body, 20000),
            BodyIsAdded = write is not null && call.Status != ToolStatus.Error,
            Glyph = ToolGlyphs.For(call.Name),
            Status = call.Status,
            IsExpanded = write is not null || call.Status == ToolStatus.Error,
            Images = call.Images,
        };
    }

    /// <summary>The one-line summary of a call's arguments: its command, path or pattern.</summary>
    public static string Argument(string tool, JsonNode? args)
    {
        if (args is not JsonObject json) return args is null ? "" : Cut(Transcript.Describe(args), 200);
        var pattern = Text(json["pattern"]) ?? Text(json["query"]);
        var path = Text(json["path"]) ?? Text(json["file_path"]) ?? Text(json["filePath"]);
        if (pattern is not null) return path is not null ? $"\"{pattern}\" {path}" : $"\"{pattern}\"";
        var first = Text(json["command"]) ?? path ?? Text(json["url"]) ?? Text(json["prompt"]) ?? Text(json["description"]);
        return Cut((first ?? json.ToJsonString()).Replace('\n', ' '), 300);
    }

    private static (string Stat, string Tone) Stat(ToolCallView call)
    {
        switch (call.Status)
        {
            case ToolStatus.Pending: return ("pending", "");
            case ToolStatus.Running: return ("running…", "running");
            case ToolStatus.Sleeping: return ("sleeping", "");
            case ToolStatus.Waiting: return ("waiting", "");
            case ToolStatus.Error: return ("failed", "error");
        }
        if (call.Name == "write" && call.Args is JsonObject args && Text(args["content"]) is { } content)
            return ("+" + Lines(content).ToString(CultureInfo.InvariantCulture), "add");
        if (call.Name is "read" && call.Result is { } read) return ($"{Lines(read).ToString(CultureInfo.InvariantCulture)} lines", "");
        if (call.Name is "grep" or "find" or "glob" && call.Result is { } found)
        {
            var count = found.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            return ($"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "match" : "matches")}", "");
        }
        return ("done", "ok");
    }

    /// <summary>Folds two or more consecutive exploring calls into a group.</summary>
    private static List<TranscriptRow> Group(List<TranscriptRow> rows)
    {
        var grouped = new List<TranscriptRow>();
        var i = 0;
        while (i < rows.Count)
        {
            var j = i;
            while (j < rows.Count && rows[j] is ToolRow { Status: ToolStatus.Done or ToolStatus.Error } tool && Exploring.Contains(tool.Name)) j++;
            if (j - i >= 2)
            {
                var tools = rows.Skip(i).Take(j - i).Cast<ToolRow>().ToList();
                foreach (var tool in tools) tool.IsExpanded = tool.Status == ToolStatus.Error;
                var group = new ToolGroupRow { Key = tools[0].Key + "-group", Summary = Summary(tools) };
                foreach (var tool in tools) group.Tools.Add(tool);
                grouped.Add(group);
                i = j;
            }
            else
            {
                grouped.Add(rows[i]);
                i++;
            }
        }
        return grouped;
    }

    /// <summary>"Explored 3 files, 1 search".</summary>
    public static string Summary(IReadOnlyCollection<ToolRow> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var files = tools.Count(tool => tool.Name is "read");
        var searches = tools.Count(tool => tool.Name is "grep" or "find" or "glob");
        var lists = tools.Count - files - searches;
        var parts = new List<string>();
        if (files > 0) parts.Add($"{files.ToString(CultureInfo.InvariantCulture)} {(files == 1 ? "file" : "files")}");
        if (searches > 0) parts.Add($"{searches.ToString(CultureInfo.InvariantCulture)} {(searches == 1 ? "search" : "searches")}");
        if (lists > 0) parts.Add($"{lists.ToString(CultureInfo.InvariantCulture)} {(lists == 1 ? "listing" : "listings")}");
        return "Explored " + string.Join(", ", parts);
    }

    /// <summary>Makes <paramref name="target"/> match <paramref name="rows"/>: rows with the same key and type are kept (and updated when
    /// their signature changed), others are inserted, replaced or removed.</summary>
    public static void Reconcile<T>(ObservableCollection<T> target, IReadOnlyList<T> rows) where T : TranscriptRow
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(rows);
        var existing = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var row in target) existing.TryAdd(row.Key, row);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var keep = existing.TryGetValue(row.Key, out var old) && old.GetType() == row.GetType() ? old : null;
            if (keep is not null && keep.Signature != row.Signature) keep.CopyFrom(row);
            var wanted = keep ?? row;
            if (i < target.Count && ReferenceEquals(target[i], wanted)) continue;
            var at = target.IndexOf(wanted);
            if (at > i) target.Move(at, i);
            else if (i < target.Count && target[i].Key == wanted.Key) target[i] = wanted;
            else target.Insert(i, wanted);
        }
        while (target.Count > rows.Count) target.RemoveAt(target.Count - 1);
    }

    private static int Lines(string text) => text.Length == 0 ? 0 : text.TrimEnd('\n').Split('\n').Length;

    private static string Cut(string text, int length) => text.Length > length ? text[..length] + "…" : text;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
