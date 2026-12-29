// Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (MIT): coding-agent/src/modes/interactive/components/tool-execution.ts.
// ensurePngTranscoder (coding-agent/src/utils/image-convert.ts) registers PiSharp's Skia PNG conversion as the Image transcoder.
using System.Text.Json.Nodes;
using PiSharp.Extensions;
using PiSharp.Tools.Skia;
using PiSharp.Tui.Pi;
using static PiSharp.Cli.Interactive.Mode.ThemeGlobals;

namespace PiSharp.Cli.Interactive.Mode.Components;

internal sealed record ToolExecutionOptions(bool? ShowImages = null, int? ImageWidthCells = null, int? OutputPad = null);

internal sealed class ToolExecutionComponent : Container, IDisposableComponent
{
    private const int FallbackPreviewLines = 10;

    private readonly Box contentBox;
    private readonly Text contentText;
    private readonly MouseRegion contentTextRegion;
    private readonly Container selfRenderContainer;
    private int selfRenderHeight;
    private (IReadOnlyList<string> Source, IReadOnlyList<string> Lines)? selfLines;
    private IComponent? callRendererComponent;
    private IComponent? resultRendererComponent;
    private readonly Dictionary<string, object?> rendererState = new(StringComparer.Ordinal);
    private List<Image> imageComponents = [];
    /// <summary>Inputs of imageComponents, so updateDisplay can reuse images and keep their converted PNG data.</summary>
    private List<(string Data, string MimeType, int WidthCells)> imageSources = [];
    private List<Spacer> imageSpacers = [];
    private readonly string toolName;
    private readonly string toolCallId;
    private JsonNode? args;
    /// <summary><see cref="DisplayArgs"/> of <see cref="args"/> for the current display update.</summary>
    private JsonNode? shownArgs;
    private bool expanded;
    private bool showImages;
    private int imageWidthCells;
    private int outputPad;
    private bool isPartial = true;
    private readonly ToolRenderers? toolDefinition;
    private readonly ITui ui;
    private readonly string cwd;
    private bool executionStarted;
    private bool argsComplete;
    /// <summary><see cref="UpdateArgs"/> ran since the last display update; the next render applies it.</summary>
    private bool argsPending;
    /// <summary>{content, isError, details?, durationMs?}.</summary>
    private JsonObject? result;
    /// <summary>The {content, details} object handed to renderResult for the current result.</summary>
    private JsonObject? resultForRenderer;
    private bool hideComponent;
    private bool disposed;

    public ToolExecutionComponent(string toolName, string toolCallId, JsonNode? args, ToolExecutionOptions? options, ToolRenderers? toolDefinition,
        ITui ui, string cwd)
    {
        options ??= new();
        this.toolName = toolName;
        this.toolCallId = toolCallId;
        this.args = args;
        this.toolDefinition = toolDefinition;
        showImages = options.ShowImages ?? true;
        imageWidthCells = options.ImageWidthCells ?? 60;
        outputPad = options.OutputPad ?? 1;
        this.ui = ui;
        this.cwd = cwd;

        AddChild(new Spacer(1));

        // Always create all shell variants. contentBox is used for default renderer-based composition.
        // selfRenderContainer is used when the tool renders its own framing.
        // contentText is reserved for generic fallback rendering when no tool definition exists.
        contentBox = new Box(1, 1, text => theme.Bg("toolPendingBg", text));
        contentText = new Text("", 1, 1, text => theme.Bg("toolPendingBg", text));
        contentTextRegion = CreateResultRegion(contentText);
        selfRenderContainer = new Container();

        if (HasRendererDefinition()) AddChild(GetRenderShell() == ToolRenderShell.Self ? selfRenderContainer : contentBox);
        else AddChild(contentTextRegion);

        UpdateDisplay();
    }

    /// <summary>A tool drawn by extension renderers (async rows), adapted to <see cref="ToolRenderers"/>.</summary>
    public static ToolExecutionComponent FromExtensionRenderers(string toolName, string toolCallId, JsonNode? args, ToolExecutionOptions? options,
        ExtensionToolRenderers extensionRenderers, ITui ui, string cwd) =>
        new(toolName, toolCallId, args, options, ExtensionToolRendererAdapter.ToToolRenderers(extensionRenderers), ui, cwd);

    private ToolCallRenderer? GetCallRenderer() => toolDefinition?.RenderCall;
    private ToolResultRenderer? GetResultRenderer() => toolDefinition?.RenderResult;
    private bool HasRendererDefinition() => toolDefinition is not null;
    private ToolRenderShell GetRenderShell() => toolDefinition?.RenderShell ?? ToolRenderShell.Default;

    /// <summary>
    /// Security review 2026-12-17 (M10): tool-call arguments come from the model, so renderers get a copy whose strings have every
    /// terminal control and invisible direction mark written as a visible <c>\uXXXX</c> escape (<see cref="TextUtils.EscapeControlCharacters"/>):
    /// a bash command or a file path cannot move the cursor, overwrite itself or send OSC sequences. The original is returned when
    /// nothing needs escaping; <see cref="ToolRenderContext.RawArgs"/> keeps the arguments as sent for work that is not display.
    /// </summary>
    internal static JsonNode? DisplayArgs(JsonNode? args) => Cleaned(args, TextUtils.EscapeControlCharacters) ?? args;

    /// <summary>Security review 2026-12-17 (M10): tool output and details (diffs, plans) for renderers: ANSI sequences removed whole,
    /// then any other control character (C1 included) removed. Newlines and tabs are kept.</summary>
    internal static string CleanResultText(string text) => TextUtils.SanitizeUntrustedText(PiSharp.Tools.Processes.ShellAnsiText.StripAnsi(text));

    /// <summary>A copy of <paramref name="node"/> with <paramref name="clean"/> applied to every string and property name, or null when
    /// none changes.</summary>
    internal static JsonNode? Cleaned(JsonNode? node, Func<string, string> clean)
    {
        switch (node)
        {
            case JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String:
            {
                var text = value.GetValue<string>(); var cleaned = clean(text);
                return string.Equals(cleaned, text, StringComparison.Ordinal) ? null : JsonValue.Create(cleaned);
            }
            case JsonObject obj:
            {
                var changed = false; var entries = new List<(string Key, JsonNode? Value, bool Replaced)>(obj.Count);
                foreach (var (key, child) in obj)
                {
                    var cleanKey = clean(key); var replaced = Cleaned(child, clean);
                    changed |= replaced is not null || !string.Equals(cleanKey, key, StringComparison.Ordinal);
                    entries.Add((cleanKey, replaced ?? child, replaced is not null));
                }
                if (!changed) return null;
                var copy = new JsonObject();
                foreach (var (key, value, replaced) in entries) copy[key] = replaced ? value : value?.DeepClone();
                return copy;
            }
            case JsonArray array:
            {
                JsonNode?[]? items = null;
                for (var index = 0; index < array.Count; index++)
                    if (Cleaned(array[index], clean) is { } replaced) (items ??= new JsonNode?[array.Count])[index] = replaced;
                if (items is null) return null;
                var copy = new JsonArray();
                for (var index = 0; index < array.Count; index++) copy.Add(items[index] ?? array[index]?.DeepClone());
                return copy;
            }
            default: return null;
        }
    }

    private ToolRenderContext GetRenderContext(IComponent? lastComponent) => new()
    {
        Args = shownArgs,
        RawArgs = args,
        ToolCallId = toolCallId,
        ToolName = toolName,
        Invalidate = () =>
        {
            Invalidate();
            ui.RequestRender();
        },
        LastComponent = lastComponent,
        State = rendererState,
        Cwd = cwd,
        ExecutionStarted = executionStarted,
        ArgsComplete = argsComplete,
        IsPartial = isPartial,
        Expanded = expanded,
        ShowImages = showImages,
        IsError = result is not null && ToolJson.Truthy(result["isError"]),
        DurationMs = isPartial ? null : ToolJson.GetNumber(result, "durationMs"),
        OutputPad = outputPad,
    };

    private IComponent CreateCallFallback() => new Text(RenderUtils.FormatToolCallWithArgs(TextUtils.EscapeControlCharacters(toolName), shownArgs, theme, expanded), 0, 0);

    private IComponent? CreateResultFallback()
    {
        var output = GetTextOutput();
        if (output.Length == 0) return null;

        var lines = output.Split('\n');
        var displayLines = expanded ? lines : lines.Take(FallbackPreviewLines).ToArray();
        var remaining = lines.Length - displayLines.Length;
        var text = string.Join("\n", displayLines.Select(line => theme.Fg("toolOutput", line)));
        if (remaining > 0)
            text += theme.Fg("muted", $"\n... ({remaining} more lines,") + " " + KeybindingHints.KeyHint("app.tools.expand", "to expand") + theme.Fg("muted", ")");
        return new Text(text, 0, 0);
    }

    private MouseRegion CreateResultRegion(IComponent component) => new(component, mouseEvent =>
    {
        if (result is null || mouseEvent.Type != TuiMouseEventType.Click || mouseEvent.Button != TuiMouseButton.Left) return null;
        SetExpanded(!expanded);
        return new TuiMouseEventResult(Handled: true);
    });

    /// <summary>Shows new partial arguments. Applied at the next render, so a call streaming many argument deltas between two frames
    /// runs its renderer once per frame, not once per delta (#9265).</summary>
    public void UpdateArgs(JsonNode? args)
    {
        if (disposed) return;
        this.args = args;
        argsPending = true;
        ui.RequestRender();
    }

    public void MarkExecutionStarted()
    {
        executionStarted = true;
        UpdateDisplay();
        ui.RequestRender();
    }

    public void SetArgsComplete()
    {
        argsComplete = true;
        UpdateDisplay();
        ui.RequestRender();
    }

    /// <summary>
    /// <paramref name="result"/> is {content: [{type, text?, data?, mimeType?}], details?, isError, durationMs?} (durationMs is the
    /// execution time of a final result).
    /// </summary>
    public void UpdateResult(JsonObject result, bool isPartial = false)
    {
        if (disposed) return;
        this.result = result;
        // Security review 2026-12-17 (M10): renderers draw output and details (diffs, plans) without escape sequences.
        resultForRenderer = new JsonObject
        {
            ["content"] = Cleaned(result["content"], CleanResultText) ?? result["content"]?.DeepClone() ?? new JsonArray(),
            ["details"] = Cleaned(result["details"], CleanResultText) ?? result["details"]?.DeepClone(),
        };
        this.isPartial = isPartial;
        UpdateDisplay();
    }

    public void SetExpanded(bool expanded)
    {
        this.expanded = expanded;
        UpdateDisplay();
    }

    public void SetOutputPad(int outputPad)
    {
        this.outputPad = outputPad;
        UpdateDisplay();
    }

    public void SetShowImages(bool show)
    {
        showImages = show;
        UpdateDisplay();
    }

    public void SetImageWidthCells(double width)
    {
        imageWidthCells = Math.Max(1, (int)Math.Floor(width));
        UpdateDisplay();
    }

    public override void Invalidate()
    {
        if (disposed) return;
        base.Invalidate();
        UpdateDisplay();
    }

    public override IReadOnlyList<string> Render(int width)
    {
        if (disposed) return [];
        if (argsPending) UpdateDisplay();
        if (hideComponent) { selfLines = null; return []; }

        if (HasRendererDefinition() && GetRenderShell() == ToolRenderShell.Self)
        {
            var contentLines = selfRenderContainer.Render(width);
            selfRenderHeight = contentLines.Count;
            if (contentLines.Count == 0 && imageComponents.Count == 0) { selfLines = null; return []; }
            if (imageComponents.Count == 0 && selfLines is { } cached && ReferenceEquals(cached.Source, contentLines)) return cached.Lines;

            var lines = new List<string>();
            if (contentLines.Count > 0)
            {
                lines.Add("");
                // Upstream appends in a loop because spreading hundreds of thousands of wrapped lines exceeds V8's argument
                // limit (#8036); AddRange copies a list of any length.
                lines.AddRange(contentLines);
            }
            for (var i = 0; i < imageComponents.Count; i++)
            {
                if (i < imageSpacers.Count) lines.AddRange(imageSpacers[i].Render(width));
                lines.AddRange(imageComponents[i].Render(width));
            }
            selfLines = imageComponents.Count == 0 ? (contentLines, lines) : null;
            return lines;
        }

        return base.Render(width);
    }

    public override TuiMouseEventResult? HandleMouse(TuiMouseEvent mouseEvent)
    {
        if (!HasRendererDefinition() || GetRenderShell() != ToolRenderShell.Self) return base.HandleMouse(mouseEvent);
        if (mouseEvent.Y <= 0 || mouseEvent.Y > selfRenderHeight) return null;
        return selfRenderContainer.HandleMouse(mouseEvent with { Y = mouseEvent.Y - 1, Height = selfRenderHeight });
    }

    private void UpdateDisplay()
    {
        if (disposed) return;
        var previousCall = callRendererComponent;
        var previousResult = resultRendererComponent;
        argsPending = false;
        shownArgs = DisplayArgs(args);
        Func<string, string> bgFn = isPartial
            ? text => theme.Bg("toolPendingBg", text)
            : result is not null && ToolJson.Truthy(result["isError"])
                ? text => theme.Bg("toolErrorBg", text)
                : text => theme.Bg("toolSuccessBg", text);

        var hasContent = false;
        hideComponent = false;
        if (HasRendererDefinition())
        {
            var self = GetRenderShell() == ToolRenderShell.Self;
            Action<IComponent> addChild = self ? selfRenderContainer.AddChild : contentBox.AddChild;
            if (!self)
            {
                contentBox.SetBgFn(bgFn);
                contentBox.SetPaddingX(outputPad);
                contentBox.Clear();
            }
            else selfRenderContainer.Clear();

            var callRenderer = GetCallRenderer();
            if (callRenderer is null)
            {
                addChild(CreateResultRegion(CreateCallFallback()));
                hasContent = true;
            }
            else
            {
                try
                {
                    var component = callRenderer(shownArgs, theme, GetRenderContext(callRendererComponent));
                    callRendererComponent = component;
                    addChild(CreateResultRegion(component));
                    hasContent = true;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    callRendererComponent = null;
                    addChild(CreateResultRegion(CreateCallFallback()));
                    hasContent = true;
                }
            }

            if (result is not null)
            {
                var resultRenderer = GetResultRenderer();
                if (resultRenderer is null)
                {
                    var component = CreateResultFallback();
                    if (component is not null)
                    {
                        addChild(CreateResultRegion(component));
                        hasContent = true;
                    }
                }
                else
                {
                    try
                    {
                        var component = resultRenderer(resultForRenderer!, new ToolRenderResultOptions(expanded, isPartial), theme,
                            GetRenderContext(resultRendererComponent));
                        resultRendererComponent = component;
                        addChild(CreateResultRegion(component));
                        hasContent = true;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        resultRendererComponent = null;
                        var component = CreateResultFallback();
                        if (component is not null)
                        {
                            addChild(CreateResultRegion(component));
                            hasContent = true;
                        }
                    }
                }
            }
        }
        else
        {
            contentText.SetCustomBgFn(bgFn);
            contentText.SetPaddingX(outputPad);
            contentText.SetText(FormatToolExecution());
            hasContent = true;
        }

        var previousImages = imageComponents;
        var previousSources = imageSources;
        foreach (var img in imageComponents) RemoveChild(img);
        imageComponents = [];
        imageSources = [];
        foreach (var spacer in imageSpacers) RemoveChild(spacer);
        imageSpacers = [];

        if (result is not null)
        {
            var imageBlocks = (result["content"] as JsonArray ?? []).Where(c => ToolJson.GetString(c, "type") == "image");
            var caps = TerminalImage.GetCapabilities();
            foreach (var img in imageBlocks)
            {
                var data = ToolJson.GetString(img, "data");
                var mimeType = ToolJson.GetString(img, "mimeType");
                if (caps.Images != ImageProtocol.None && showImages && !string.IsNullOrEmpty(data) && !string.IsNullOrEmpty(mimeType))
                {
                    var spacer = new Spacer(1);
                    AddChild(spacer);
                    imageSpacers.Add(spacer);
                    var source = (Data: data, MimeType: mimeType, WidthCells: imageWidthCells);
                    var index = imageComponents.Count;
                    if (mimeType != "image/png")
                    {
                        EnsurePngTranscoder(() =>
                        {
                            Invalidate();
                            ui.RequestRender();
                        });
                    }
                    var imageComponent = index < previousSources.Count && previousSources[index] == source
                        ? previousImages[index]
                        : new Image(source.Data, source.MimeType, new ImageTheme(s => theme.Fg("toolOutput", s)), new ImageOptions(MaxWidthCells: source.WidthCells));
                    imageComponents.Add(imageComponent);
                    imageSources.Add(source);
                    AddChild(imageComponent);
                }
            }
        }

        if (HasRendererDefinition() && !hasContent && imageComponents.Count == 0) hideComponent = true;
        DisposeRemoved(previousCall, previousResult);
    }

    // A renderer may reuse its prior component, or transfer the same component between the call and result slots.
    // Retire old views only after both replacements are known, and dispose shared views once.
    private void DisposeRemoved(IComponent? first, IComponent? second)
    {
        List<Exception>? errors = null;
        foreach (var component in new[] { first, second }.Distinct(ReferenceEqualityComparer.Instance))
        {
            if (component is null || ReferenceEquals(component, callRendererComponent) || ReferenceEquals(component, resultRendererComponent)) continue;
            try
            {
                if (component is IDisposableComponent view) view.Dispose();
                else if (component is IDisposable resource) resource.Dispose();
            }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException("Tool renderer disposal failed.", errors);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var call = callRendererComponent; var resultView = resultRendererComponent;
        callRendererComponent = null; resultRendererComponent = null;
        args = null; shownArgs = null; result = null; resultForRenderer = null;
        Children.Clear(); rendererState.Clear(); imageComponents.Clear(); imageSources.Clear(); imageSpacers.Clear();
        DisposeRemoved(call, resultView);
    }

    private string GetTextOutput() => RenderUtils.GetTextOutput(result, showImages);

    private string FormatToolExecution()
    {
        var text = theme.Fg("toolTitle", theme.Bold(TextUtils.EscapeControlCharacters(toolName)));
        if (args is not null)
        {
            var content = ToolJson.Stringify(shownArgs, 2);
            if (content.Length > 0) text += "\n\n" + content;
        }
        var output = GetTextOutput();
        if (output.Length > 0) text += "\n" + output;
        return text;
    }

    private static bool pngTranscoderRegistered;

    /// <summary>
    /// image-convert.ts ensurePngTranscoder: Kitty displays only PNG, so other formats are converted once a transcoder is
    /// registered. PiSharp's transcoder (Skia) loads synchronously, before the new image first renders, so
    /// <paramref name="onRegistered"/> is not needed to re-render it.
    /// </summary>
    private static void EnsurePngTranscoder(Action onRegistered)
    {
        _ = onRegistered;
        if (pngTranscoderRegistered || TerminalImage.GetCapabilities().Images != ImageProtocol.Kitty) return;
        Image.Transcoder ??= static (base64, mimeType) =>
        {
            try
            {
                var png = SkiaImageCodec.Instance.ConvertToPng(Convert.FromBase64String(base64), mimeType);
                return png is null ? null : Convert.ToBase64String(png);
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException) { return null; }
        };
        pngTranscoderRegistered = true;
    }
}
