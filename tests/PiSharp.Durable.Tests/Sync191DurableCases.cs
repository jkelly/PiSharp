// Pi 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT): v1.9.1 Durable & Env sync tests:
// - ToolRegistration.Namespace overrides extension.Namespace in CodemodeDescribe
// - Registry validates non-empty prompt section keys and applies TAG_KEY format only when Tag != false
// - IFileSystem.OpenFileSearchAsync defaults to FileErrorCode.NotSupported
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;
using PiSharp.Durable.Env.Local;
using PiSharp.Durable.Tools;
using static Program;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync191DurableCases() => Sync191DurableTests.Cases();
}

internal static class Sync191DurableTests
{
    internal static IEnumerable<(string, Func<Task>)> Cases()
    {
        const string prefix = "sync191.durable.";

        yield return Case(prefix + "tool-namespace-overrides-extension-namespace-in-codemode", () =>
        {
            var extNs = new ToolNamespace("ext_ns", "Extension namespace", "Extension instructions.");
            var toolNs = new ToolNamespace("tool_ns", "Tool namespace", "Tool instructions.");
            var inherited = CodemodeDescribeTests.Tool("inherited_tool", "Uses extension namespace.");
            var overridden = CodemodeDescribeTests.Tool("overridden_tool", "Uses tool namespace.",
                t => t with { Namespace = toolNs });
            var ext = CodemodeDescribeTests.Ext("mixed", [inherited, overridden], extNs);

            var section = CodemodeDescribe.Section([inherited, overridden], [ext], 3000)!;
            CodemodeDescribeTests.Contains(section, "- ext_ns: Extension namespace", "extension namespace rendered");
            CodemodeDescribeTests.Contains(section, "- tool_ns: Tool namespace", "tool override namespace rendered");
            Check(section.IndexOf("- ext_ns", StringComparison.Ordinal) < section.IndexOf("inherited_tool", StringComparison.Ordinal),
                "inherited_tool placed under ext_ns");
            Check(section.IndexOf("- tool_ns", StringComparison.Ordinal) < section.IndexOf("overridden_tool", StringComparison.Ordinal),
                "overridden_tool placed under tool_ns");
            var map = CodemodeDescribe.NamespacesOf([ext]);
            Equal("ext_ns", map["inherited_tool"].Name, "inherited_tool uses extension namespace");
            Equal("tool_ns", map["overridden_tool"].Name, "overridden_tool uses tool namespace");
            var declared = CodemodeDescribe.DeclaredNamespaces([ext]);
            Check(declared.Any(ns => ns.Name == "ext_ns") && declared.Any(ns => ns.Name == "tool_ns"),
                "DeclaredNamespaces includes both extension and tool-level namespaces");
        });

        yield return Case(prefix + "registry-section-key-validation-with-optional-tag", () =>
        {
            static void ExpectThrows(Action run, string fragment, string what)
            {
                var error = Throws<ArgumentException>(run, what);
                Check(error.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                    $"{what}: expected message containing '{fragment}', got '{error.Message}'");
            }
            var registry = Registry.Create();
            ExpectThrows(() => registry.Install(new Extension { Name = "empty", Sections = [Define.Section("", "x")] }),
                "empty", "empty section key rejected");
            ExpectThrows(() => registry.Install(new Extension { Name = "empty-untagged", Sections = [Define.Section("", "x", tag: false)] }),
                "empty", "empty untagged section key rejected");
            ExpectThrows(() => registry.Install(new Extension { Name = "bad-tagged", Sections = [Define.Section("Bad Key", "x")] }),
                "must match", "invalid tagged key rejected");

            // Non-empty arbitrary keys are accepted when tag == false (Tag: false skips TAG_KEY check).
            registry.Install(new Extension { Name = "untagged", Sections = [Define.Section("Custom Heading With Spaces", "body", tag: false)] });
            Check(registry.Snapshot().GetExtension("untagged") is not null, "untagged non-tag-key section accepted");
        });

        yield return Case(prefix + "local-filesystem-open-file-search-not-supported", async () =>
        {
            var dir = Temp("sync191-search-unsupported");
            IFileSystem fs = new LocalFileSystem("local");
            var result = await fs.OpenFileSearchAsync(dir, new FileSearchOptions(), DurableContext.Background);
            Check(!result.IsOk && result.Error!.Code == FileErrorCode.NotSupported, "LocalFileSystem defaults to NotSupported");
        });
    }
}
