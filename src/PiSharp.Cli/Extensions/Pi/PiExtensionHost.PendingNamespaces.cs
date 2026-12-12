// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): packages/coding-agent/src/core/extensions/loader.ts
using System.Text.Json;
using PiSharp.Contracts;
using PiSharp.Extensions;

namespace PiSharp.Cli.Extensions.Pi;

internal sealed partial class PiExtensionHost
{
    private sealed record PendingRegistration(string Path, ToolNamespace Namespace, TaskCompletionSource Ready);
    private readonly Dictionary<long, PendingRegistration> pendingRegistrations = [];

    internal void ActivatePending(string path, IExtensionPendingNamespaceRegistry registry)
    {
        lock (pendingRegistrations)
            foreach (var entry in pendingRegistrations.Values.Where(item => item.Path == path))
                registry.RegisterPendingNamespace(entry.Namespace, entry.Ready.Task);
    }

    private void BeginNamespace(JsonElement data)
    {
        var ns = data.GetProperty("namespace");
        var path = data.GetProperty("extensionPath").GetString()!;
        var name = ns.GetProperty("name").GetString()!;
        if (string.IsNullOrWhiteSpace(name)) return;
        var entry = new PendingRegistration(path, new(name, ns.TryGetProperty("description", out var description) ? description.GetString() : null)
        {
            Instructions = ns.TryGetProperty("instructions", out var instructions) ? instructions.GetString() : null,
            Aliases = ns.TryGetProperty("aliases", out var aliases) && aliases.ValueKind == JsonValueKind.Array
                ? [.. aliases.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)] : []
        }, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (pendingRegistrations) pendingRegistrations[data.GetProperty("id").GetInt64()] = entry;
        OwnerOf(path)?.Scope?.RegisterPendingNamespace(entry.Namespace, entry.Ready.Task);
    }

    private async Task EndNamespaceAsync(long id, string? error)
    {
        PendingRegistration? entry;
        lock (pendingRegistrations)
            if (!pendingRegistrations.Remove(id, out entry)) return;
        try
        {
            if (error is not null) throw new InvalidOperationException(error);
            // Tool registration notifications precede settlement, but publication itself is asynchronous.
            Task[] publishing;
            lock (_pendingSyncs) publishing = [.. _pendingSyncs];
            await Task.WhenAll(publishing).ConfigureAwait(false);
            entry.Ready.TrySetResult();
        }
        catch (Exception failure)
        {
            entry.Ready.TrySetException(failure);
            _ = entry.Ready.Task.Exception;
        }
    }

    private void ClearPendingNamespaces()
    {
        lock (pendingRegistrations)
        {
            foreach (var entry in pendingRegistrations.Values) entry.Ready.TrySetCanceled();
            pendingRegistrations.Clear();
        }
    }
}
