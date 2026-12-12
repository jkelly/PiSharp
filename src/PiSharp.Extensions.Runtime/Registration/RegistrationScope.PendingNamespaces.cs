// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/coding-agent/src/core/extensions/loader.ts
using System.Collections.Immutable;
using PiSharp.Contracts;

namespace PiSharp.Extensions.Runtime;

public sealed partial class RegistrationScope : IExtensionPendingNamespaceRegistry
{
    public void RegisterPendingNamespace(ToolNamespace ns, Task ready)
    {
        ArgumentNullException.ThrowIfNull(ns);
        ArgumentException.ThrowIfNullOrWhiteSpace(ns.Name);
        ArgumentNullException.ThrowIfNull(ready);
        ExtensionLifetimeCancellationToken.ThrowIfCancellationRequested();
        Registry.TrackPending(new(ns, ready.WaitAsync(ExtensionLifetimeCancellationToken)));
    }

    public ImmutableArray<PendingNamespace> GetPendingNamespaces() => Registry.GetPendingNamespaces();
}

public sealed partial class ExtensionRegistry
{
    private readonly Dictionary<string, PendingNamespace> pendingNamespaces = new(StringComparer.Ordinal);

    public ImmutableArray<PendingNamespace> GetPendingNamespaces()
    {
        lock (pendingNamespaces) return [.. pendingNamespaces.Values.Where(entry => !entry.Ready.IsCompleted)];
    }

    internal void TrackPending(PendingNamespace entry)
    {
        lock (pendingNamespaces) pendingNamespaces[entry.Namespace.Name] = entry;
        _ = RemoveWhenSettledAsync(entry);
    }

    private async Task RemoveWhenSettledAsync(PendingNamespace entry)
    {
        try { await entry.Ready.ConfigureAwait(false); }
        catch (Exception) { /* The captured task conveys the failure to waiting scripts. */ }
        lock (pendingNamespaces)
            if (ReferenceEquals(pendingNamespaces.GetValueOrDefault(entry.Namespace.Name), entry))
                pendingNamespaces.Remove(entry.Namespace.Name);
    }
}
