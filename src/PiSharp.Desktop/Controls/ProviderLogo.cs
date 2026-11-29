// Decision 0019 (PiSharp Desktop): provider logos. The Lobe Icons SVGs that PiSharp.Web.Common serves (MIT, monochrome) are linked into the
// app as resources; their <path d> data becomes a WPF Geometry, drawn in the theme's ink colour as the mockups draw them. Keys follow
// PiSharp.Web.Common's ProviderLogos.Key; a provider without a logo gets none (the view shows its initial).
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace PiSharp.Desktop.Controls;

/// <summary>Provider logo geometry.</summary>
public static class ProviderLogo
{
    private static readonly ConcurrentDictionary<string, Geometry?> Cache = new(StringComparer.Ordinal);

    /// <summary>The logo file of a provider id or logo key (PiSharp.Web.Common's ProviderLogos.Key), or null.</summary>
    public static string? Key(string? provider) => provider switch
    {
        null or "" => null,
        "openai" => "openai",
        "openai-codex" or "codex" => "codex",
        "anthropic" => "anthropic",
        "google" or "google-gemini-cli" => "google",
        "google-vertex" or "vertexai" => "vertexai",
        "azure" or "azure-openai-responses" => "azure",
        "amazon-bedrock" or "bedrock" => "bedrock",
        "github-copilot" or "githubcopilot" => "githubcopilot",
        "openrouter" => "openrouter",
        "xai" => "xai",
        "mistral" => "mistral",
        "deepseek" => "deepseek",
        "ollama" => "ollama",
        "lmstudio" => "lmstudio",
        "cloudflare" or "cloudflare-workers-ai" => "cloudflare",
        "kimi" or "moonshot" or "kimi-coding" => "kimi",
        "meta" => "meta",
        _ => null,
    };

    /// <summary>The logo of <paramref name="provider"/>, or null.</summary>
    public static Geometry? Get(string? provider)
    {
        if (Key(provider) is not { } key) return null;
        return Cache.GetOrAdd(key, Load);
    }

    private static Geometry? Load(string key)
    {
        try
        {
            var info = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Providers/{key}.svg", UriKind.Absolute));
            if (info is null) return null;
            using var stream = info.Stream;
            return Parse(XDocument.Load(stream));
        }
        catch (Exception failure) when (failure is IOException or System.Xml.XmlException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Every <c>path</c> of an SVG document as one geometry (the evenodd rule when the SVG asks for it).</summary>
    public static Geometry? Parse(XDocument svg)
    {
        ArgumentNullException.ThrowIfNull(svg);
        var root = svg.Root;
        if (root is null) return null;
        var evenOdd = (string?)root.Attribute("fill-rule") == "evenodd";
        var group = new GeometryGroup { FillRule = evenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
        foreach (var path in root.Descendants().Where(element => element.Name.LocalName == "path"))
        {
            if ((string?)path.Attribute("d") is not { Length: > 0 } data) continue;
            var rule = (string?)path.Attribute("fill-rule") ?? (string?)path.Attribute("clip-rule");
            var geometry = Geometry.Parse((rule == "evenodd" || evenOdd ? "F0 " : "F1 ") + data);
            group.Children.Add(geometry);
        }
        if (group.Children.Count == 0) return null;
        group.Freeze();
        return group;
    }
}
