// Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (MIT): packages/env/src/remote-env.ts.
using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;

namespace PiSharp.Env;

public sealed partial class RemoteExecutionEnv
{
    public Task<Result<IDirReader, FileError>> OpenDirReaderAsync(string path, DurableContext context) => FileOp<IDirReader>(path, context, async resolved =>
    {
        var reply = await Connection.RequestAsync("opendir", new() { ["path"] = resolved }).ConfigureAwait(false);
        var handle = Handle(reply, resolved);
        try { CheckCancellation(context, resolved); return new RemoteDirReader(handle, await Connection.InfoAsync(context.CancellationToken).ConfigureAwait(false)); }
        catch { await handle.CloseAsync().ConfigureAwait(false); throw; }
    });
    public Task<Result<ImmutableArray<FileMetadata>, FileError>> ListDirAsync(string path, DurableContext context) => FileOp(path, context, async resolved =>
    {
        var info = await Connection.InfoAsync(context.CancellationToken).ConfigureAwait(false);
        var handle = Handle(await Connection.RequestAsync("opendir", new() { ["path"] = resolved }).ConfigureAwait(false), resolved);
        var entries = new List<(byte[] Sort, JsonObject Entry)>();
        try
        {
            bool done;
            do
            {
                CheckCancellation(context, resolved);
                var reply = await handle.RequestAsync("readdir", new() { ["max"] = 1000 }).ConfigureAwait(false);
                foreach (var node in reply.Json["entries"]!.AsArray())
                {
                    var entry = node!.AsObject();
                    var key = entry["raw"] is JsonArray raw ? raw.Select(n => n!.GetValue<byte>()).ToArray() : Encoding.UTF8.GetBytes(entry["name"]!.GetValue<string>());
                    entries.Add((key, entry));
                }
                done = reply.Json["done"]!.GetValue<bool>();
            } while (!done);
        }
        finally { await handle.CloseAsync().ConfigureAwait(false); }
        if (!RemotePaths.IsWindows(info)) entries.Sort((a, b) => a.Sort.AsSpan().SequenceCompareTo(b.Sort));
        var result = ImmutableArray.CreateBuilder<FileMetadata>();
        foreach (var (_, entry) in entries)
        {
            CheckCancellation(context, resolved);
            var entryPath = RemotePaths.Resolve(info, resolved, entry["name"]!.GetValue<string>());
            if (entry["error"] is JsonObject error)
            {
                // Like the directory reader, leave out entries removed between enumeration and lstat; any other entry error fails
                // the listing. The daemon's lstat also reports a name that is not valid UTF-8 as missing (it looks the
                // replacement-decoded name up), so such names are left out the same way (#11994).
                if (error["code"]?.GetValue<string>() == "ENOENT") continue;
                throw FileFailure(new RemoteError(error), entryPath);
            }
            var metadata = entry["info"]!.AsObject();
            if (metadata["kind"]?.GetValue<string>() != "other") result.Add(Metadata(entryPath, metadata));
        }
        return result.ToImmutable();
    });
    public Task<Result<FileListing, FileError>> ListFilesAsync(string path, ListFilesOptions? options, DurableContext context) => FileOp(path, context, async resolved =>
    {
        var info = await Connection.InfoAsync(context.CancellationToken).ConfigureAwait(false);
        if (!info.Features.Contains("listFiles")) throw new FileError(FileErrorCode.NotSupported, "The remote environment does not list files", resolved);
        foreach (var bound in new[] { options?.MaxBytes, options?.MaxEntries, options?.TimeoutMs })
            if (bound is { } value && (!double.IsFinite(value) || value < 0 || value > 9007199254740991d || value != Math.Truncate(value)))
                throw new FileError(FileErrorCode.Invalid, "Listing bounds must be non-negative safe integers", resolved);
        if (options?.MaxBytes > 16 * 1024 * 1024 - 64 * 1024) throw new FileError(FileErrorCode.Invalid, "Listing byte limit exceeds frame limit", resolved);
        var json = options is null ? new JsonObject() : Json(options)!.AsObject(); json["path"] = resolved;
        var reply = await Connection.RequestAsync("listFiles", json, cancellationToken: context.CancellationToken).ConfigureAwait(false);
        CheckCancellation(context, resolved);
        var entries = ImmutableArray.CreateBuilder<FileListEntry>();
        for (var offset = 0; offset < reply.Payload.Length;)
        {
            var kind = reply.Payload[offset++] switch { (byte)'f' => FileKind.File, (byte)'d' => FileKind.Directory, (byte)'l' => FileKind.Symlink, _ => throw new InvalidDataException("Invalid listing kind") };
            var end = Array.IndexOf(reply.Payload, (byte)0, offset);
            if (end < 0) throw new InvalidDataException("Unterminated listing record");
            entries.Add(new(Encoding.UTF8.GetString(reply.Payload, offset, end - offset), kind)); offset = end + 1;
        }
        if (reply.Json["count"]!.GetValue<int>() != entries.Count) throw new InvalidDataException("Listing count mismatch");
        return new FileListing(entries.ToImmutable(), reply.Json["truncated"]!.GetValue<bool>());
    });
    public Task<Result<IFileSearch, FileError>> OpenFileSearchAsync(string path, FileSearchOptions? options, DurableContext context) => FileOp<IFileSearch>(path, context, async resolved =>
    {
        if (options?.MaxEntries is { } max && (!double.IsFinite(max) || max < 1 || max > 9007199254740991d || max != Math.Truncate(max)))
            throw new FileError(FileErrorCode.Invalid, "maxEntries must be a positive safe integer", resolved);
        var info = await Connection.InfoAsync(context.CancellationToken).ConfigureAwait(false);
        if (!info.Features.Contains("search")) throw new FileError(FileErrorCode.NotSupported, "The pi-env daemon cannot search files; update it", resolved);
        var json = new JsonObject { ["path"] = resolved };
        if (options is not null)
        {
            json["gitignore"] = options.Gitignore;
            if (!options.Exclude.IsDefaultOrEmpty) json["exclude"] = new JsonArray([.. options.Exclude.Select(name => (JsonNode?)System.Text.Json.Nodes.JsonValue.Create(name))]);
            if (!options.Defer.IsDefaultOrEmpty) json["defer"] = new JsonArray([.. options.Defer.Select(name => (JsonNode?)System.Text.Json.Nodes.JsonValue.Create(name))]);
            if (options.MaxEntries is { } maxEntries) json["maxEntries"] = (long)maxEntries;
        }
        var reply = await Connection.RequestAsync("searchOpen", json, cancellationToken: context.CancellationToken).ConfigureAwait(false);
        var handle = Handle(reply, resolved);
        if (context.IsCancellationRequested) { await handle.CloseAsync().ConfigureAwait(false); CheckCancellation(context, resolved); }
        return new RemoteFileSearch(handle);
    });
    private sealed class RemoteFileSearch(RemoteHandle handle) : IFileSearch
    {
        public async Task<Result<FileSearchResult, FileError>> QueryAsync(string text, FileSearchQueryOptions? options, DurableContext context)
        {
            try
            {
                if (context.IsCancellationRequested) return new FileError(FileErrorCode.Aborted, "aborted", handle.Path);
                var json = new JsonObject { ["query"] = text };
                if (options?.Limit is { } limit) json["limit"] = limit;
                var reply = await handle.RequestAsync("searchQuery", json, cancellationToken: context.CancellationToken).ConfigureAwait(false);
                if (context.IsCancellationRequested) return new FileError(FileErrorCode.Aborted, "aborted", handle.Path);
                var matches = ImmutableArray.CreateBuilder<FileSearchMatch>();
                if (reply.Json["matches"] is JsonArray items)
                {
                    foreach (var node in items)
                    {
                        var item = node!.AsObject();
                        ImmutableArray<int>? marks = item["marks"] is JsonArray indices
                            ? [.. indices.Select(index => index!.GetValue<int>())] : null;
                        matches.Add(new(item["path"]!.GetValue<string>(), item["dir"]!.GetValue<bool>(), marks));
                    }
                }
                return new FileSearchResult(matches.ToImmutable(), reply.Json["scanned"]!.GetValue<long>(),
                    reply.Json["complete"]?.GetValue<bool>() == true, reply.Json["truncated"]?.GetValue<bool>() == true);
            }
            catch (Exception error) { return FileFailure(error, handle.Path); }
        }
        public Task CloseAsync(DurableContext context) => handle.CloseAsync();
    }
    public async Task<Result<IFileWatcher, FileError>> WatchAsync(IReadOnlyList<WatchTarget> targets, Action<FileChange> onChange, DurableContext context)
    {
        try
        {
            CheckCancellation(context);
            var resolved = new List<WatchTarget>();
            foreach (var target in targets) resolved.Add(target with { Path = await ResolveAsync(target.Path, context.CancellationToken).ConfigureAwait(false) });
            var watcher = await RemoteWatcher.OpenAsync(Connection, resolved, onChange, options.Watch, context.CancellationToken).ConfigureAwait(false);
            if (context.IsCancellationRequested)
            {
                await watcher.StopAsync(context).ConfigureAwait(false);
                CheckCancellation(context);
            }
            watchers.TryAdd(watcher, 0);
            return new OwnedWatcher(watcher, () => watchers.TryRemove(watcher, out _));
        }
        catch (Exception error) { return FileFailure(error); }
    }
    private sealed class OwnedWatcher(RemoteWatcher watcher, Action released) : IFileWatcher
    {
        public WatchMode Mode => watcher.Mode;
        public async Task StopAsync(DurableContext context)
        {
            try { await watcher.StopAsync(context).ConfigureAwait(false); }
            finally { released(); }
        }
    }
}
