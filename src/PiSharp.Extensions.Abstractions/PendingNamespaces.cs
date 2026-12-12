// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/coding-agent/src/core/extensions/types.ts
using System.Collections.Immutable;
using PiSharp.Contracts;

namespace PiSharp.Extensions;

/// <summary>Optional extension capability for tools being registered asynchronously.</summary>
public interface IExtensionPendingNamespaceRegistry
{
    void RegisterPendingNamespace(ToolNamespace ns, Task ready);
    ImmutableArray<PendingNamespace> GetPendingNamespaces();
}

public sealed record PendingNamespace(ToolNamespace Namespace, Task Ready);
