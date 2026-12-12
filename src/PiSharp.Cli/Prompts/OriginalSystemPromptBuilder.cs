// Pi 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT): packages/coding-agent/src/core/system-prompt.ts and packages/coding-agent/src/core/skills.ts:formatSkillsForPrompt.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using PiSharp.Contracts;

namespace PiSharp.Cli.Prompts;

internal static class OriginalSystemPromptBuilder
{
    private static readonly Regex SectionName = new("^[a-z][a-z0-9_-]*$", RegexOptions.CultureInvariant);
    internal static OriginalSystemPromptSnapshot Capture(OriginalSystemPromptAdmission input, string cwd,
        ImmutableArray<string> selected, bool literal = false)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentException.ThrowIfNullOrEmpty(cwd);
        if (!System.IO.Path.IsPathFullyQualified(cwd) || selected.IsDefault)
            throw new ArgumentException("Prompt construction requires actual absolute cwd and admitted tool names.");
        static ImmutableArray<T> Copy<T>(ImmutableArray<T> values) => values.IsDefault ? [] : values.ToArray().ToImmutableArray();
        var frozen = input with
        {
            SelectedTools = Copy(selected), HiddenTools = Copy(input.HiddenTools), ToolSnippets = Copy(input.ToolSnippets),
            ToolGuidelines = Copy(input.ToolGuidelines).Select(row => KeyValuePair.Create(row.Key, Copy(row.Value))).ToImmutableArray(),
            PromptGuidelines = Copy(input.PromptGuidelines), Sections = Copy(input.Sections),
            Model = input.Model is { } model ? model with { } : null,
            ContextFiles = Copy(input.ContextFiles).Select(row => row with { }).ToImmutableArray(),
            Skills = Copy(input.Skills).Select(row => row with { SourceInfo = JsonData.FromElement(row.SourceInfo.Value) }).ToImmutableArray()
        };
        static void Unique(IEnumerable<string> names)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in names) if (name is null || !seen.Add(name)) throw new ArgumentException("Duplicate or null prompt map key.");
        }
        Unique(frozen.ToolSnippets.Select(row => row.Key)); Unique(frozen.ToolGuidelines.Select(row => row.Key));
        Unique(frozen.Sections.Select(row => row.Key));
        foreach (var row in frozen.Sections)
            if (!SectionName.IsMatch(row.Key) || row.Key == "preamble" || row.Value is null)
                throw new ArgumentException("Invalid system prompt section name or content.");
        if (frozen.AppendSystemPrompt is null || frozen.PromptGuidelines.Any(value => value is null) || frozen.HiddenTools.Any(value => value is null) ||
            frozen.ToolSnippets.Any(row => row.Value is null) || frozen.ToolGuidelines.Any(row => row.Value.Any(value => value is null)) ||
            frozen.Model is { } m && (m.Id is null || m.Name is null || m.Provider is null) ||
            frozen.ContextFiles.Any(row => row.Path is null || row.Content is null) ||
            frozen.Skills.Any(row => row.Name is null || row.Description is null || row.FilePath is null || row.BaseDir is null))
            throw new ArgumentException("Invalid admitted prompt value.");
        if (!literal && string.IsNullOrEmpty(frozen.CustomPrompt) && frozen.Documentation is null)
            throw new ArgumentException("Original default documentation paths must be explicitly admitted.");
        return new(frozen, cwd, Copy(selected), literal);
    }

    /// <summary>A prompt-start contribution, like a before_agent_start handler editing `systemPromptOptions.sections`:
    /// sets section <paramref name="name"/> to <paramref name="content"/> (in place when present, else last), or deletes it when null.</summary>
    internal static OriginalSystemPromptSnapshot WithSection(OriginalSystemPromptSnapshot snapshot, string name, string? content)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (name is null || !SectionName.IsMatch(name) || name == "preamble") throw new ArgumentException("Invalid system prompt section name.", nameof(name));
        var sections = snapshot.Input.Sections; var index = sections.Select(row => row.Key).ToList().IndexOf(name);
        var next = content is null ? index < 0 ? sections : sections.RemoveAt(index)
            : index < 0 ? sections.Add(KeyValuePair.Create(name, content)) : sections.SetItem(index, KeyValuePair.Create(name, content));
        return next == sections ? snapshot : snapshot with { Input = snapshot.Input with { Sections = next } };
    }

    internal static JsonData Options(OriginalSystemPromptSnapshot snapshot)
    {
        var input = snapshot.Input;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["selectedTools"] = snapshot.SelectedTools, ["hiddenTools"] = input.HiddenTools, ["toolSnippets"] = input.ToolSnippets.ToDictionary(row => row.Key, row => row.Value),
            ["toolGuidelines"] = input.ToolGuidelines.ToDictionary(row => row.Key, row => row.Value),
            ["promptGuidelines"] = input.PromptGuidelines, ["appendSystemPrompt"] = input.AppendSystemPrompt,
            ["sections"] = input.Sections.ToDictionary(row => row.Key, row => row.Value), ["cwd"] = snapshot.Cwd,
            ["contextFiles"] = input.ContextFiles.Select(row => new { path = row.Path, content = row.Content }),
            ["skills"] = input.Skills.Select(row => new { name = row.Name, description = row.Description, filePath = row.FilePath,
                baseDir = row.BaseDir, sourceInfo = row.SourceInfo.Value, disableModelInvocation = row.DisableModelInvocation })
        };
        if (input.Model is not null) values["model"] = new { id = input.Model.Id, name = input.Model.Name, provider = input.Model.Provider };
        if (input.CustomPrompt is not null) values["customPrompt"] = input.CustomPrompt;
        if (input.ForceSystemPrompt is not null) values["forceSystemPrompt"] = input.ForceSystemPrompt;
        return JsonData.Parse(JsonSerializer.Serialize(values));
    }

    internal static ImmutableArray<KeyValuePair<string, string>> Sections(OriginalSystemPromptSnapshot snapshot)
    {
        var input = snapshot.Input; var sections = new List<KeyValuePair<string, string>>();
        void Put(string name, string value)
        {
            var index = sections.FindIndex(row => row.Key == name);
            if (index < 0) sections.Add(KeyValuePair.Create(name, value)); else sections[index] = KeyValuePair.Create(name, value);
        }
        // Hidden tools are reachable only through another tool: the tool list and rules match the request's declarations.
        var declared = snapshot.SelectedTools.Where(name => !input.HiddenTools.Contains(name, StringComparer.Ordinal)).ToArray();
        if (!string.IsNullOrEmpty(input.CustomPrompt)) Put("preamble", input.CustomPrompt);
        else
        {
            Put("preamble", "You are a coding assistant running inside pi, a coding agent harness. Help users inspect files, run commands, and modify code.");
            var snippets = input.ToolSnippets.ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
            var visible = declared.Where(name => snippets.TryGetValue(name, out var text) && text.Length != 0).ToArray();
            Put("tools", (visible.Length == 0 ? "(none)" : string.Join("\n", visible.Select(name => $"- {name}: {snippets[name]}"))) +
                "\n\nAdditional tools may be available.");
            var rules = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            void Rule(string value) { var trimmed = value.Trim(); if (trimmed.Length != 0 && seen.Add(trimmed)) rules.Add(trimmed); }
            var bash = declared.Contains("bash"); var ps = declared.Contains("powershell");
            if ((bash || ps) && !declared.Any(name => name is "grep" or "find" or "ls"))
                Rule(bash && ps ? "Use bash or PowerShell for file operations like listing, searching, and finding files" :
                    ps ? "Use PowerShell for file operations like listing, searching, and finding files" : "Use bash for file operations like ls, rg, find");
            var guidelines = input.ToolGuidelines.ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
            foreach (var name in declared) if (guidelines.TryGetValue(name, out var list)) foreach (var rule in list) Rule(rule);
            foreach (var rule in input.PromptGuidelines) Rule(rule);
            Rule("Be concise in your responses"); Rule("Show file paths clearly when working with files");
            Put("rules", string.Join("\n", rules.Select(value => "- " + value)));
            var docs = input.Documentation ?? throw new InvalidOperationException("Admitted documentation paths absent.");
            Put("docs", $"Pi documentation (read only when the user asks about the harness itself, its SDK, extensions, themes, skills, or TUI):\n- Main documentation: {docs.Readme}\n- Additional docs: {docs.Docs}\n- Examples: {docs.Examples} (extensions, custom tools, SDK)\n- When reading pi docs or examples, resolve docs/... under Additional docs and examples/... under Examples, not the current working directory\n- When asked about: extensions (docs/extensions.md, examples/extensions/), themes (docs/themes.md), skills (docs/skills.md), prompt templates (docs/prompt-templates.md), TUI components (docs/tui.md), keybindings (docs/keybindings.md), SDK integrations (docs/sdk.md), custom providers (docs/custom-provider.md), adding models (docs/models.md), packages (docs/packages.md), environment variables (docs/environment-variables.md), MCP servers (docs/mcp.md), codemode scripts and non-LLM models such as classifiers and image models (docs/codemode.md)\n- Before implementing harness changes, read the relevant docs and examples in full, following related cross-references.");
        }
        if (input.AppendSystemPrompt.Length != 0) Put("addendum", input.AppendSystemPrompt);
        if (input.ContextFiles.Length != 0) Put("project_context", "Project-specific instructions and guidelines:\n\n" +
            string.Join("\n\n", input.ContextFiles.Select(row => $"<project_instructions path=\"{row.Path}\">\n{row.Content}\n</project_instructions>")));
        // A hidden reader is still reachable through another tool, so skills stay but the hint names no tool.
        string[] readers = ["read", "bash"];
        var read = readers.FirstOrDefault(name => declared.Contains(name)) ??
            (readers.Any(name => snapshot.SelectedTools.Contains(name)) ? "indirect" : null);
        if (read is not null)
        {
            var skills = FormatSkills(input.Skills, read).Trim(); if (skills.Length != 0) Put("skills", skills);
        }
        // Some models (Qwen4) reason far less on agent turns when the prompt does not name them.
        if (input.Model is { } activeModel) Put("model", RenderModel(activeModel));
        Put("cwd", snapshot.Cwd.Replace('\\', '/'));
        foreach (var row in input.Sections) if (row.Value.Length != 0) Put(row.Key, row.Value);
        return sections.Select(row => KeyValuePair.Create(row.Key, row.Key == "preamble" ? row.Value : $"<{row.Key}>\n{row.Value}\n</{row.Key}>")).ToImmutableArray();
    }

    private static string FormatSkills(ImmutableArray<OriginalPromptSkill> input, string read)
    {
        var visible = input.Where(row => !row.DisableModelInvocation).ToArray(); if (visible.Length == 0) return "";
        // Exact source wording is kept separate from metadata; no skill file is read here.
        var lines = new List<string>
        {
            "The following skills provide specialized instructions for specific tasks.",
            read == "read" ? "Use the read tool to load a skill's file when the task matches its description." :
                read == "bash" ? "Use bash to load a skill's file when the task matches its description." :
                "Load a skill's file when the task matches its description.",
            "Resolve relative paths against the skill's directory (parent of SKILL.md). Use absolute paths in tool calls.",
            "", "<available_skills>"
        };
        foreach (var skill in visible) lines.Add($"  <skill>\n    <name>{Xml(skill.Name)}</name>\n    <description>{Xml(skill.Description)}</description>\n    <location>{Xml(skill.FilePath)}</location>\n  </skill>");
        lines.Add("</available_skills>"); return string.Join("\n", lines);
    }
    private static string RenderModel(OriginalPromptModel model)
    {
        var details = model.Name == model.Id ? $"provider: {model.Provider}" : $"id: {model.Id}, provider: {model.Provider}";
        return $"You are powered by the model {model.Name} ({details}).";
    }

    private static string Xml(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
    internal static JsonData Message(OriginalSystemPromptSnapshot snapshot, long timestamp, bool allowForce = true)
    {
        if (snapshot.NativeLiteralBaseline || allowForce && snapshot.Input.ForceSystemPrompt is not null)
            return JsonData.Parse(JsonSerializer.Serialize(new { role = "system", content = snapshot.NativeLiteralBaseline ? snapshot.Input.CustomPrompt : snapshot.Input.ForceSystemPrompt, timestamp }));
        return JsonData.Parse(JsonSerializer.Serialize(new { role = "system", content = "", timestamp,
            sections = Sections(snapshot).ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal) }));
    }
}
