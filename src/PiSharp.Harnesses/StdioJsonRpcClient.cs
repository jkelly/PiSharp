// Decision 0022: bidirectional newline-delimited JSON-RPC 2.0 over stdio for ACP (agy acp) and Codex (codex app-server).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Harnesses;

/// <summary>An error returned by a remote JSON-RPC 2.0 peer.</summary>
public sealed class JsonRpcRemoteException(int code, string message, JsonNode? data = null) : Exception(message)
{
    public int Code { get; } = code;
    public JsonNode? ErrorData { get; } = data;
}

/// <summary>Manages one child process communicating via newline-delimited JSON-RPC 2.0 over stdin/stdout.</summary>
public sealed class StdioJsonRpcClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private readonly Process process;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly Queue<string> stderrTail = new();
    private readonly Lock stderrGate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? onRequest;
    private readonly Action<string, JsonObject?>? onNotification;
    private readonly Action<int?, string?>? onExited;
    private readonly Task stdoutLoop;
    private readonly Task stderrLoop;
    private long nextId;
    private int disposed;

    private StdioJsonRpcClient(
        Process process,
        Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? onRequest,
        Action<string, JsonObject?>? onNotification,
        Action<int?, string?>? onExited)
    {
        this.process = process;
        this.onRequest = onRequest;
        this.onNotification = onNotification;
        this.onExited = onExited;
        stdoutLoop = Task.Run(ReadStdoutAsync);
        stderrLoop = Task.Run(ReadStderrAsync);
    }

    /// <summary>Starts <paramref name="startInfo"/> and begins reading JSON-RPC messages.</summary>
    public static StdioJsonRpcClient Start(
        ProcessStartInfo startInfo,
        Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? onRequest = null,
        Action<string, JsonObject?>? onNotification = null,
        Action<int?, string?>? onExited = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new HarnessException("unavailable", $"Could not start process \"{startInfo.FileName}\".");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            process.Dispose();
            throw new HarnessException("unavailable", $"Could not start \"{startInfo.FileName}\": {error.Message}", error);
        }
        return new StdioJsonRpcClient(process, onRequest, onNotification, onExited);
    }

    /// <summary>Recent stderr lines captured from the child process (newest last).</summary>
    public string RecentStderr
    {
        get
        {
            lock (stderrGate) return string.Join("\n", stderrTail);
        }
    }

    /// <summary>Sends a JSON-RPC request and awaits its response.</summary>
    public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null) payload["params"] = parameters.DeepClone();

        try
        {
            await WriteLineAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            pending.TryRemove(id, out _);
            throw;
        }

        using var reg = cancellationToken.Register(() =>
        {
            if (pending.TryRemove(id, out var waiter)) waiter.TrySetCanceled(cancellationToken);
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Sends a JSON-RPC notification (no id, no response expected).</summary>
    public Task NotifyAsync(string method, JsonObject? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null) payload["params"] = parameters.DeepClone();
        return WriteLineAsync(payload, cancellationToken);
    }

    private async Task WriteLineAsync(JsonObject payload, CancellationToken cancellationToken)
    {
        var line = payload.ToJsonString(CompactJson);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(StdioJsonRpcClient));
            await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task ReadStdoutAsync()
    {
        int? exitCode = null;
        string? reason = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(stop.Token).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is null) continue;

                var hasMethod = message["method"] is JsonValue mv && mv.TryGetValue<string>(out var methodName) && !string.IsNullOrEmpty(methodName);
                var hasId = message.ContainsKey("id") && message["id"] is not null;

                if (hasMethod && hasId)
                {
                    var reqId = message["id"]!.DeepClone();
                    var reqMethod = message["method"]!.GetValue<string>();
                    var reqParams = message["params"] as JsonObject;
                    _ = Task.Run(() => HandleIncomingRequestAsync(reqId, reqMethod, reqParams), stop.Token);
                }
                else if (hasMethod)
                {
                    var notifMethod = message["method"]!.GetValue<string>();
                    var notifParams = message["params"] as JsonObject;
                    try { onNotification?.Invoke(notifMethod, notifParams); }
                    catch { /* Notification listener errors must not tear down the reader loop. */ }
                }
                else if (hasId && TryReadLongId(message["id"], out var responseId))
                {
                    if (pending.TryRemove(responseId, out var waiter))
                    {
                        if (message["error"] is JsonObject err)
                        {
                            var code = err["code"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -32000;
                            var msg = err["message"] is JsonValue em && em.TryGetValue<string>(out var m) ? m : "JSON-RPC error";
                            waiter.TrySetException(new JsonRpcRemoteException(code, msg, err["data"]?.DeepClone()));
                        }
                        else
                        {
                            waiter.TrySetResult(message["result"]?.DeepClone());
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            reason = error.Message;
        }
        finally
        {
            try
            {
                if (!process.HasExited) await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                if (process.HasExited) exitCode = process.ExitCode;
            }
            catch { /* Best effort. */ }

            var stderr = RecentStderr;
            if (string.IsNullOrWhiteSpace(reason) && !string.IsNullOrWhiteSpace(stderr)) reason = stderr;
            var exitError = new HarnessException("unavailable", string.IsNullOrWhiteSpace(reason)
                ? $"Harness process exited (code {exitCode?.ToString() ?? "?"})."
                : $"Harness process exited (code {exitCode?.ToString() ?? "?"}): {reason}");
            foreach (var key in pending.Keys)
                if (pending.TryRemove(key, out var waiter)) waiter.TrySetException(exitError);
            try { onExited?.Invoke(exitCode, reason); } catch { }
        }
    }

    private async Task HandleIncomingRequestAsync(JsonNode id, string method, JsonObject? parameters)
    {
        JsonObject reply;
        if (onRequest is null)
        {
            reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
            };
        }
        else
        {
            try
            {
                var result = await onRequest(method, parameters, stop.Token).ConfigureAwait(false);
                reply = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result?.DeepClone() ?? new JsonObject(),
                };
            }
            catch (JsonRpcRemoteException rpc)
            {
                reply = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = rpc.Code, ["message"] = rpc.Message },
                };
            }
            catch (Exception error)
            {
                reply = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = error.Message },
                };
            }
        }
        try { await WriteLineAsync(reply, stop.Token).ConfigureAwait(false); }
        catch { /* Process closed before response could be sent. */ }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(stop.Token).ConfigureAwait(false);
                if (line is null) break;
                lock (stderrGate)
                {
                    stderrTail.Enqueue(line);
                    while (stderrTail.Count > 40) stderrTail.Dequeue();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (IOException) { }
    }

    private static bool TryReadLongId(JsonNode? node, out long id)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out id)) return true;
            if (val.TryGetValue<int>(out var i)) { id = i; return true; }
            if (val.TryGetValue<string>(out var s) && long.TryParse(s, out id)) return true;
        }
        id = 0;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(false);
        try { process.StandardInput.Close(); } catch { }
        try
        {
            if (!process.HasExited)
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch { }
        BinaryDiscovery.TryKillTree(process);
        try { await Task.WhenAll(stdoutLoop, stderrLoop).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        process.Dispose();
        writeGate.Dispose();
        stop.Dispose();
    }
}
