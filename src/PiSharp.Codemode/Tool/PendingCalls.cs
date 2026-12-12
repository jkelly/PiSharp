// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/coding-agent/src/extensions/codemode/execute.ts
using System.Collections.Immutable;
using System.Text.Json;

namespace PiSharp.Codemode;

/// <summary>A script can see late tools only in namespaces announced when it started.</summary>
internal sealed class PendingCalls(ICodemodeHost? host)
{
    private readonly ImmutableArray<CodemodePendingNamespace> entries = host?.PendingNamespaces ?? [];
    private readonly object gate = new();
    private CodemodeDiscoveryCatalog? catalog;
    private int settled = -1;

    internal ImmutableArray<string> Names => [.. entries.Select(entry => entry.Namespace.Name)];

    private static async Task WaitAsync(CodemodePendingNamespace entry, CancellationToken token)
    {
        try { await entry.Ready.WaitAsync(TimeSpan.FromMinutes(1), token).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch (Exception) when (entry.Ready.IsCompleted && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
    }

    private static string? Failure(CodemodePendingNamespace entry) =>
        entry.Ready.Exception?.GetBaseException().Message ?? (entry.Ready.IsCanceled ? "cancelled" : entry.Failure?.Invoke());

    private IEnumerable<CodemodeNestedTool> Under(string ns) =>
        CodemodeToolDefinition.Callable(host!.Tools).Where(tool => tool.Namespace?.Name == ns && tool.Name.StartsWith(ns + "__", StringComparison.Ordinal));

    internal async ValueTask<CodemodeNestedTool> ResolveAsync(string name, CancellationToken token)
    {
        var ns = CodemodeDiscovery.PendingNamespaceOf(name, Names)!;
        var entry = entries.First(item => item.Namespace.Name == ns);
        await WaitAsync(entry, token).ConfigureAwait(false);
        InvalidOperationException Missing(string reason) => new($"Tool \"{name}\" is not available: {ns} {reason}");
        if (!entry.Ready.IsCompleted) throw Missing("is still connecting after a minute");
        if (Failure(entry) is { } reason) throw Missing("failed to connect: " + reason);
        var tools = Under(ns).ToArray();
        if (tools.Length == 0) throw Missing("has no tools");
        var resolved = PiSharp.Contracts.ToolNameMatching.ResolveName(name, tools.Select(tool => tool.Name));
        return tools.FirstOrDefault(tool => tool.Name == resolved) ??
            throw Missing("has no such tool. Its tools: " + string.Join(", ", tools.Take(20).Select(tool => tool.Name)));
    }

    private CodemodeDiscoveryCatalog Catalog(ImmutableArray<CodemodeNestedTool> tools)
    {
        lock (gate)
        {
            // Take one readiness snapshot so a completion cannot disappear between the two lists.
            var ready = entries.Where(entry => entry.Ready.IsCompleted).ToArray();
            var count = ready.Length;
            if (settled == count && catalog is not null) return catalog;
            var arrived = ready.Where(entry => entry.Ready.IsCompletedSuccessfully && Failure(entry) is null)
                .SelectMany(entry => Under(entry.Namespace.Name));
            var built = CodemodeToolDefinition.BuildDiscoveryCatalog(tools.Concat(arrived).DistinctBy(tool => tool.Name), null);
            var namespaces = built.Namespaces.ToDictionary(ns => ns.Name, StringComparer.Ordinal);
            foreach (var entry in entries.Except(ready))
            {
                var ns = entry.Namespace;
                namespaces.TryAdd(ns.Name, new(ns.Name, ns.Description, ns.Instructions) { Aliases = ns.Aliases, Pending = true });
            }
            settled = count;
            return catalog = built with { Namespaces = [.. namespaces.Values] };
        }
    }

    internal async ValueTask<CodemodeDiscoveryCatalog> DiscoverAsync(ImmutableArray<CodemodeNestedTool> tools, string global, JsonElement[] args, CancellationToken token)
    {
        var current = Catalog(tools);
        if (entries.IsEmpty) return current;
        var wanted = CodemodeDiscovery.NamedNamespaces(current.Namespaces, global, args).ToHashSet(StringComparer.Ordinal);
        await Task.WhenAll(entries.Where(entry => wanted.Contains(entry.Namespace.Name)).Select(entry => WaitAsync(entry, token))).ConfigureAwait(false);
        return Catalog(tools);
    }
}
