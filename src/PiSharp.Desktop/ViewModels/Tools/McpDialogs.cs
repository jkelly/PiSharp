// Decision 0020 (PiSharp Desktop tools): the MCP dialogs of Settings › Tools & MCP. Add/Edit a server: stdio (command, args one per line, env
// rows, cwd) or HTTP (URL, header rows); a value marked secret is stored first with PUT /v1/desk/mcp/secrets/{key} and the config then
// carries "secret:<key>". An edited server's masked "•••" values go back as they are, so the host keeps them. Import: the other apps'
// config files (GET /v1/desk/mcp/import), a checkbox per server, the scope, and a warning for a name that already exists. Logs: the
// server's last lines.
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tools;

/// <summary>An env variable or a header: key, value, and whether the value is kept as a host secret.</summary>
public sealed partial class McpValueRow : ObservableObject
{
    /// <summary>What the host shows for a stored value that is not a secret reference.</summary>
    public const string Masked = "•••";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStored))] private string key = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStored))] private string value = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStored))] private bool isSecret;

    /// <summary>The secret key the entry already refers to (<c>secret:&lt;key&gt;</c>), when it does.</summary>
    public string? StoredSecret { get; init; }

    /// <summary>A stored secret is kept: nothing typed over it.</summary>
    public bool ShowsStored => IsSecret && StoredSecret is not null && Value.Length == 0;

    /// <summary>A row read from a config value.</summary>
    public static McpValueRow From(string key, string? value)
    {
        if (value is not null && value.StartsWith("secret:", StringComparison.Ordinal))
            return new McpValueRow { Key = key, IsSecret = true, StoredSecret = value["secret:".Length..] };
        return new McpValueRow { Key = key, Value = value ?? "" };
    }
}

/// <summary>Add or edit an MCP server.</summary>
public sealed partial class McpServerEditorViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly ToolsPageViewModel owner;
    private readonly JsonObject? original;

    public McpServerEditorViewModel(AppServices services, ToolsPageViewModel owner, McpServerInfo? existing, string? projectId, string? projectName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(owner);
        this.services = services;
        this.owner = owner;
        ProjectId = projectId;
        ProjectName = projectName;
        IsEdit = existing is not null;
        if (existing is null)
        {
            scope = "user";
            return;
        }
        name = existing.Name;
        scope = existing.Scope;
        original = existing.Config?.DeepClone() as JsonObject;
        var config = existing.Config ?? new JsonObject();
        transport = existing.Transport == "http" || config["url"] is not null ? "http" : "stdio";
        command = Text(config["command"]) ?? existing.Command ?? "";
        IEnumerable<string> args = config["args"] is JsonArray list ? list.Select(Text).OfType<string>() : existing.Args ?? (IEnumerable<string>)[];
        argsText = string.Join("\n", args);
        cwd = Text(config["cwd"]) ?? "";
        url = Text(config["url"]) ?? existing.Url ?? "";
        foreach (var (k, v) in config["env"] as JsonObject ?? new JsonObject()) Env.Add(McpValueRow.From(k, Text(v)));
        foreach (var (k, v) in config["headers"] as JsonObject ?? new JsonObject()) Headers.Add(McpValueRow.From(k, Text(v)));
    }

    public bool IsEdit { get; }
    public string? ProjectId { get; }
    public string? ProjectName { get; }
    public bool CanUseProject => ProjectId is not null && !IsEdit;
    public string Title => IsEdit ? "Edit " + Name : "Add MCP server";
    public string ProjectScopeLabel => "This project" + (ProjectName is { Length: > 0 } project ? " (" + project + ")" : "");
    public ObservableCollection<McpValueRow> Env { get; } = [];
    public ObservableCollection<McpValueRow> Headers { get; } = [];

    [ObservableProperty] private string name = "";
    /// <summary><c>user</c> or <c>project</c>.</summary>
    [ObservableProperty] private string scope;
    /// <summary><c>stdio</c> or <c>http</c>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsStdio), nameof(IsHttp))] private string transport = "stdio";
    [ObservableProperty] private string command = "";
    [ObservableProperty] private string argsText = "";
    [ObservableProperty] private string cwd = "";
    [ObservableProperty] private string url = "";
    [ObservableProperty] private string? error;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool busy;

    public bool IsStdio => Transport != "http";
    public bool IsHttp => Transport == "http";

    [RelayCommand] private void SetTransport(string value) => Transport = value;
    [RelayCommand] private void SetScope(string value) => Scope = value == "project" && CanUseProject ? "project" : IsEdit ? Scope : "user";
    [RelayCommand] private void AddEnv() => Env.Add(new McpValueRow());
    [RelayCommand] private void AddHeader() => Headers.Add(new McpValueRow());

    [RelayCommand]
    private void RemoveRow(McpValueRow row)
    {
        if (!Env.Remove(row)) Headers.Remove(row);
    }

    /// <summary>The arguments, one per non-empty line.</summary>
    public IReadOnlyList<string> Args() => [.. ArgsText.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];

    /// <summary>What is wrong with the form; empty when it can be saved.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (Name.Trim().Length == 0) problems.Add("Give the server a name.");
        if (IsStdio && Command.Trim().Length == 0) problems.Add("A stdio server needs a command.");
        if (IsHttp && (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            problems.Add("An HTTP server needs an http:// or https:// URL.");
        foreach (var (kind, rows) in Groups())
        {
            var keys = new HashSet<string>(kind == "header" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var key = row.Key.Trim();
                if (key.Length == 0)
                {
                    if (row.Value.Length > 0 || row.IsSecret) problems.Add($"A{(kind == "env" ? "n env variable" : " header")} needs a name.");
                    continue;
                }
                if (!keys.Add(key)) problems.Add($"{key} is listed twice.");
                if (row.IsSecret && row.Value == McpValueRow.Masked) problems.Add($"Type {key}'s value again to keep it as a secret.");
                else if (row.IsSecret && row.Value.Length == 0 && row.StoredSecret is null) problems.Add($"{key} is a secret without a value.");
            }
        }
        return problems;
    }

    private IEnumerable<(string Kind, IReadOnlyList<McpValueRow> Rows)> Groups() =>
        IsStdio ? [("env", Env)] : [("header", Headers)];

    /// <summary>The host secret key of a value: <c>mcp.&lt;user|p-project&gt;.&lt;server&gt;.&lt;env|header&gt;.&lt;key&gt;</c>, with characters outside
    /// <c>[A-Za-z0-9._-]</c> as <c>_</c>.</summary>
    public string SecretKey(string kind, string key)
    {
        var where = Scope == "project" ? "p-" + ProjectId : "user";
        return string.Join('.', new[] { "mcp", where, Name.Trim(), kind, key.Trim() }.Select(Safe));
    }

    private static string Safe(string part) => new([.. part.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')]);

    /// <summary>The config entry: secret values as <c>secret:&lt;key&gt;</c> references, the rest as typed. An edited entry keeps its other
    /// fields (<c>enabled</c>, <c>exposure</c>, <c>timeout</c>, …).</summary>
    public JsonObject Config()
    {
        var config = original?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var field in new[] { "command", "args", "env", "cwd", "url", "headers" }) config.Remove(field);
        if (IsStdio)
        {
            config["command"] = Command.Trim();
            if (Args() is { Count: > 0 } args) config["args"] = new JsonArray([.. args.Select(arg => (JsonNode)JsonValue.Create(arg)!)]);
            if (Values("env", Env) is { Count: > 0 } env) config["env"] = env;
            if (Cwd.Trim().Length > 0) config["cwd"] = Cwd.Trim();
        }
        else
        {
            config["url"] = Url.Trim();
            if (Values("header", Headers) is { Count: > 0 } headers) config["headers"] = headers;
        }
        return config;
    }

    private JsonObject Values(string kind, IEnumerable<McpValueRow> rows)
    {
        var values = new JsonObject();
        foreach (var row in rows.Where(row => row.Key.Trim().Length > 0))
            values[row.Key.Trim()] = row.IsSecret ? "secret:" + (row.Value.Length == 0 && row.StoredSecret is { } stored ? stored : StoreKey(kind, row)) : row.Value;
        return values;
    }

    private string StoreKey(string kind, McpValueRow row) => row.StoredSecret ?? SecretKey(kind, row.Key);

    /// <summary>The secrets to store before the config is sent: key and typed value.</summary>
    public IReadOnlyList<(string Key, string Value)> Secrets() =>
        [.. Groups().SelectMany(group => group.Rows.Where(row => row.Key.Trim().Length > 0 && row.IsSecret && row.Value.Length > 0)
            .Select(row => (StoreKey(group.Kind, row), row.Value)))];

    private bool CanSave() => !Busy;

    /// <summary>Stores the typed secrets, then adds (POST) or replaces (PUT) the entry.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task Save()
    {
        Error = null;
        if (Validate() is { Count: > 0 } problems)
        {
            Error = string.Join(" ", problems);
            return;
        }
        Busy = true;
        try
        {
            foreach (var (key, value) in Secrets()) await services.Host.Desk.SetMcpSecretAsync(key, value).ConfigureAwait(true);
            var config = Config();
            var server = IsEdit
                ? await services.Host.Desk.ReplaceMcpServerAsync(Name, Scope == "project" ? ProjectId : null, config).ConfigureAwait(true)
                : await services.Host.Desk.AddMcpServerAsync(Name.Trim(), Scope, Scope == "project" ? ProjectId : null, config).ConfigureAwait(true);
            owner.Replace(server);
            owner.Notice = (IsEdit ? "Saved " : "Added ") + server.Name + (server.Scope == "project" && !server.Trusted ? ". Trust it to turn it on." : ".");
            Close?.Invoke();
        }
        catch (DurableApiException failure)
        {
            Error = failure.Code == DurableErrorCodes.Conflict ? $"A server named {Name.Trim()} already exists there." : failure.Message;
        }
        finally { Busy = false; }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString();
}

/// <summary>A server an import source offers.</summary>
public sealed partial class McpImportRow : ObservableObject
{
    public McpImportRow(McpImportServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        Server = server;
        isSelected = !server.Exists;
    }

    public McpImportServer Server { get; }
    public string Name => Server.Name;
    public string Transport => Server.Transport == "http" ? "HTTP" : "stdio";
    public string Summary => Server.Summary ?? "";
    public bool Exists => Server.Exists;
    public string ExistsText => $"A server named {Name} already exists. Importing it again may fail or replace it.";
    [ObservableProperty] private bool isSelected;
}

/// <summary>One config file to import from.</summary>
public sealed class McpImportGroup
{
    public McpImportGroup(McpImportSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Source = source;
        foreach (var server in source.Servers) Servers.Add(new McpImportRow(server));
    }

    public McpImportSource Source { get; }
    public string Label => Source.Source switch
    {
        "claude-code" => "Claude Code",
        "claude-desktop" => "Claude Desktop",
        "vscode" => "VS Code",
        "cursor" => "Cursor",
        "pi" => "Pi",
        var other => other,
    };
    public string Path => Source.Path;
    public ObservableCollection<McpImportRow> Servers { get; } = [];
}

/// <summary>Import MCP servers from other apps.</summary>
public sealed partial class McpImportViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly ToolsPageViewModel owner;

    public McpImportViewModel(AppServices services, ToolsPageViewModel owner, string? projectId, string? projectName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(owner);
        this.services = services;
        this.owner = owner;
        ProjectId = projectId;
        ProjectName = projectName;
    }

    public string? ProjectId { get; }
    public string? ProjectName { get; }
    public bool CanUseProject => ProjectId is not null;
    public string ProjectScopeLabel => "This project" + (ProjectName is { Length: > 0 } project ? " (" + project + ")" : "");
    public ObservableCollection<McpImportGroup> Groups { get; } = [];

    /// <summary><c>user</c> or <c>project</c>.</summary>
    [ObservableProperty] private string scope = "user";
    [ObservableProperty] private bool loading;
    [ObservableProperty] private string? error;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ImportCommand))] private bool busy;

    public bool IsEmpty => !Loading && Groups.Count == 0;

    partial void OnLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    [RelayCommand] private void SetScope(string value) => Scope = value == "project" && CanUseProject ? "project" : "user";

    /// <summary>Reads the sources.</summary>
    public async Task LoadAsync()
    {
        Loading = true;
        Error = null;
        try
        {
            var sources = await services.Host.Desk.McpImportSourcesAsync(ProjectId).ConfigureAwait(true);
            Groups.Clear();
            foreach (var source in sources.Where(source => source.Servers.Count > 0)) Groups.Add(new McpImportGroup(source));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally
        {
            Loading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>The checked servers, by file.</summary>
    public IReadOnlyList<(McpImportGroup Group, IReadOnlyList<string> Names)> Selection()
    {
        var picks = new List<(McpImportGroup, IReadOnlyList<string>)>();
        foreach (var group in Groups)
        {
            var names = group.Servers.Where(row => row.IsSelected).Select(row => row.Name).ToList();
            if (names.Count > 0) picks.Add((group, names));
        }
        return picks;
    }

    private bool CanImport() => !Busy;

    /// <summary>One <c>POST /v1/desk/mcp/import</c> per file with checked servers.</summary>
    [RelayCommand(CanExecute = nameof(CanImport))]
    public async Task Import()
    {
        var picks = Selection();
        if (picks.Count == 0)
        {
            Error = "Check the servers to import.";
            return;
        }
        Busy = true;
        Error = null;
        var count = 0;
        try
        {
            foreach (var (group, names) in picks)
            {
                var imported = await services.Host.Desk.ImportMcpAsync(group.Source.Source, group.Source.Path, names, Scope, Scope == "project" ? ProjectId : null)
                    .ConfigureAwait(true);
                foreach (var server in imported) owner.Replace(server);
                count += imported.Count;
            }
            owner.Notice = $"Imported {count} server{(count == 1 ? "" : "s")}. Their values were copied as written: open Edit to move a key or token into a secret.";
            Close?.Invoke();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}

/// <summary>A server's log.</summary>
public sealed partial class McpLogsViewModel : OverlayViewModel
{
    private readonly AppServices services;

    public McpLogsViewModel(AppServices services, string name, string? projectId)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        Name = name;
        ProjectId = projectId;
    }

    public string Name { get; }
    public string? ProjectId { get; }
    public string Title => Name + " · log";

    [ObservableProperty] private string text = "";
    [ObservableProperty] private string? error;
    [ObservableProperty] private bool loading;

    /// <summary>The last 200 lines.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        Loading = true;
        Error = null;
        try
        {
            var lines = await services.Host.Desk.McpLogsAsync(Name, ProjectId, 200).ConfigureAwait(true);
            Text = lines.Count == 0 ? "" : string.Join("\n", lines);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Loading = false; }
    }

    [RelayCommand]
    private void Copy()
    {
        if (Text.Length > 0) services.Shell.Copy(Text);
    }
}
