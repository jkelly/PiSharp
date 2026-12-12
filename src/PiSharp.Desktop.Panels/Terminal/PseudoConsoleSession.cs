// Decision 0019 (P7): one shell on a Windows pseudo console (ConPTY). Two anonymous pipes carry the shell's input and its VT output; the
// process is made with CreateProcessW and a PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE attribute (System.Diagnostics.Process cannot attach one),
// with STARTF_USESTDHANDLES and null handles so a parent whose own output is redirected (a test runner, a service) does not leak its
// handles into the shell, and without handle inheritance. Output is read on a dedicated thread (anonymous pipes have no overlapped I/O) and
// raised as raw bytes; the caller decodes them (the terminal panel keeps a UTF-8 decoder per tab, since a character can span two reads).
// The process handle's wait raises Exited once. Dispose closes the pseudo console (which ends the shell and its children attached to it)
// on a worker thread: ClosePseudoConsole can wait for the output pipe to drain, which the reader thread keeps doing.
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PiSharp.Desktop.Panels.Terminal;

/// <summary>What to start on a pseudo console.</summary>
public sealed record PseudoConsoleStartInfo
{
    /// <summary>The command line (the program, quoted when it has spaces, and its arguments).</summary>
    public required string CommandLine { get; init; }

    /// <summary>The shell's starting folder; null keeps the current one.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Columns (at least 1).</summary>
    public int Columns { get; init; } = 120;

    /// <summary>Rows (at least 1).</summary>
    public int Rows { get; init; } = 30;

    /// <summary>Variables to set (a null value removes one) on top of this process's environment.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }
}

/// <summary>A shell on a pseudo console.</summary>
public sealed class PseudoConsoleSession : IDisposable
{
    private readonly PseudoConsoleStartInfo info;
    private readonly object gate = new();
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IntPtr console;
    private SafeFileHandle? inputWrite;
    private SafeFileHandle? outputRead;
    private FileStream? input;
    private SafeProcessHandle? process;
    private RegisteredWaitHandle? wait;
    private Thread? reader;
    private int disposed;

    /// <summary>A session that <see cref="Start"/> starts.</summary>
    public PseudoConsoleSession(PseudoConsoleStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentException.ThrowIfNullOrWhiteSpace(info.CommandLine);
        this.info = info;
        Columns = Math.Max(1, info.Columns);
        Rows = Math.Max(1, info.Rows);
    }

    /// <summary>The shell wrote output (raw VT bytes, possibly ending mid-character). Raised on the reader thread.</summary>
    public event Action<PseudoConsoleSession, ReadOnlyMemory<byte>>? Output;

    /// <summary>The shell exited (with its exit code). Raised once, on a worker thread.</summary>
    public event Action<PseudoConsoleSession, int>? Exited;

    /// <summary>The process id, once started.</summary>
    public int ProcessId { get; private set; }

    /// <summary>The current width.</summary>
    public int Columns { get; private set; }

    /// <summary>The current height.</summary>
    public int Rows { get; private set; }

    /// <summary>Completes with the exit code when the shell exits.</summary>
    public Task<int> Completion => exited.Task;

    /// <summary>Whether the shell has exited.</summary>
    public bool HasExited => exited.Task.IsCompleted;

    /// <summary>Starts the shell. Subscribe to <see cref="Output"/> and <see cref="Exited"/> first.</summary>
    /// <exception cref="Win32Exception">The pseudo console or the process could not be made.</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (process is not null) throw new InvalidOperationException("The session has started.");
        if (!Native.CreatePipe(out var inputRead, out var inputWriteEnd, IntPtr.Zero, 0)) throw new Win32Exception();
        if (!Native.CreatePipe(out var outputReadEnd, out var outputWrite, IntPtr.Zero, 0))
        {
            var error = new Win32Exception();
            inputRead.Dispose();
            inputWriteEnd.Dispose();
            throw error;
        }
        inputWrite = inputWriteEnd;
        outputRead = outputReadEnd;
        try
        {
            var result = Native.CreatePseudoConsole(Size(Columns, Rows), inputRead, outputWrite, 0, out console);
            if (result != 0) throw new Win32Exception(result);
            StartProcess();
        }
        catch
        {
            Release();
            throw;
        }
        finally
        {
            // The pseudo console holds its own copies; ours would keep the pipes open after it closes.
            inputRead.Dispose();
            outputWrite.Dispose();
        }
        input = new FileStream(inputWrite, FileAccess.Write, 1);
        reader = new Thread(ReadLoop) { IsBackground = true, Name = "PiSharp terminal output " + ProcessId };
        reader.Start();
    }

    /// <summary>Writes text (UTF-8) to the shell, as if typed. A newline is <c>\r</c>.</summary>
    public void Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Write(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Writes bytes to the shell.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (input is null || Volatile.Read(ref disposed) != 0) return;
            try
            {
                input.Write(bytes);
                input.Flush();
            }
            catch (IOException) { } // the shell is gone; Exited says so
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Changes the pseudo console's size (the shell sees a resize).</summary>
    public void Resize(int columns, int rows)
    {
        columns = Math.Clamp(columns, 1, short.MaxValue);
        rows = Math.Clamp(rows, 1, short.MaxValue);
        lock (gate)
        {
            if (console == IntPtr.Zero || Volatile.Read(ref disposed) != 0) return;
            if (columns == Columns && rows == Rows) return;
            var result = Native.ResizePseudoConsole(console, Size(columns, rows));
            if (result != 0) throw new Win32Exception(result);
            Columns = columns;
            Rows = rows;
        }
    }

    /// <summary>Ends the shell and frees the pseudo console.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (gate)
        {
            try { input?.Dispose(); } catch (IOException) { }
            input = null;
        }
        var closing = Task.Run(Release);
        // ClosePseudoConsole ends the shell; wait a little so a caller that disposes and exits does not leave it running.
        closing.Wait(TimeSpan.FromSeconds(3));
    }

    /// <summary>The command line of the default shell: <c>pwsh.exe</c> when it is installed, else Windows PowerShell, else <c>cmd.exe</c>.</summary>
    public static (string CommandLine, string Name) DefaultShell()
    {
        var pwsh = Git.PanelGit.FindOnPath("pwsh.exe") ??
            Existing(Path.Join(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"));
        if (pwsh is not null) return (Quote(pwsh) + " -NoLogo", "pwsh");
        var windows = Existing(Path.Join(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        if (windows is not null) return (Quote(windows) + " -NoLogo", "powershell");
        var cmd = System.Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comspec && File.Exists(comspec) ? comspec : Path.Join(System.Environment.SystemDirectory, "cmd.exe");
        return (Quote(cmd), "cmd");

        static string? Existing(string path) => File.Exists(path) ? path : null;
    }

    /// <summary><paramref name="path"/> in double quotes when it has a space.</summary>
    public static string Quote(string path) => path.Contains(' ') && !path.StartsWith('"') ? "\"" + path + "\"" : path;

    private void StartProcess()
    {
        var size = IntPtr.Zero;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var environment = IntPtr.Zero;
        try
        {
            if (!Native.InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!Native.UpdateProcThreadAttribute(list, 0, Native.ProcThreadAttributePseudoConsole, console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                var startup = new Native.StartupInfoEx { lpAttributeList = list };
                startup.StartupInfo.cb = Marshal.SizeOf<Native.StartupInfoEx>();
                startup.StartupInfo.dwFlags = Native.StartfUseStdHandles;
                var flags = Native.ExtendedStartupInfoPresent;
                if (info.Environment is { Count: > 0 })
                {
                    environment = Marshal.StringToHGlobalUni(EnvironmentBlock(info.Environment));
                    flags |= Native.CreateUnicodeEnvironment;
                }
                var directory = info.WorkingDirectory is { Length: > 0 } folder && Directory.Exists(folder) ? Path.GetFullPath(folder) : null;
                var commandLine = (info.CommandLine + "\0").ToCharArray();
                if (!Native.CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, environment, directory, ref startup, out var created))
                    throw new Win32Exception();
                Native.CloseHandle(created.hThread);
                process = new SafeProcessHandle(created.hProcess, ownsHandle: true);
                ProcessId = created.dwProcessId;
                wait = ThreadPool.RegisterWaitForSingleObject(new ProcessWaitHandle(process), (_, _) => OnExited(), null, Timeout.Infinite, executeOnlyOnce: true);
            }
            finally
            {
                Native.DeleteProcThreadAttributeList(list);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(list);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }
    }

    private static string EnvironmentBlock(IReadOnlyDictionary<string, string?> changes)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            variables[(string)entry.Key] = (string?)entry.Value ?? "";
        foreach (var (name, value) in changes)
        {
            if (value is null) variables.Remove(name);
            else variables[name] = value;
        }
        var block = new StringBuilder();
        foreach (var (name, value) in variables) block.Append(name).Append('=').Append(value).Append('\0');
        return block.Append('\0').ToString();
    }

    private void ReadLoop()
    {
        var buffer = new byte[16 * 1024];
        try
        {
            using var stream = new FileStream(outputRead!, FileAccess.Read, 1);
            while (true)
            {
                var count = stream.Read(buffer, 0, buffer.Length);
                if (count <= 0) break;
                Output?.Invoke(this, buffer.AsMemory(0, count).ToArray());
            }
        }
        catch (IOException) { } // the pipe broke: the pseudo console closed
        catch (ObjectDisposedException) { }
    }

    private void OnExited()
    {
        int code;
        // Unregister does not drain an already queued callback. Release completes the exit task during disposal.
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0 || exited.Task.IsCompleted) return;
            code = process is { IsInvalid: false } handle && Native.GetExitCodeProcess(handle, out var value) ? unchecked((int)value) : -1;
        }
        if (!exited.TrySetResult(code)) return;
        Exited?.Invoke(this, code);
        // The shell is gone; closing the pseudo console ends the reader (its pipe breaks).
        if (Volatile.Read(ref disposed) == 0) _ = Task.Run(CloseConsole);
    }

    private void CloseConsole()
    {
        IntPtr handle;
        lock (gate)
        {
            handle = console;
            console = IntPtr.Zero;
        }
        if (handle != IntPtr.Zero) Native.ClosePseudoConsole(handle);
    }

    private void Release()
    {
        CloseConsole();
        reader?.Join(TimeSpan.FromSeconds(2));
        wait?.Unregister(null);
        if (process is { IsInvalid: false } handle && !exited.Task.IsCompleted &&
            Native.GetExitCodeProcess(handle, out var code) && code == Native.StillActive)
            Native.TerminateProcess(handle, 1);
        if (process is not null && !exited.Task.IsCompleted)
            exited.TrySetResult(Native.GetExitCodeProcess(process, out var last) ? unchecked((int)last) : -1);
        lock (gate) process?.Dispose();
        inputWrite?.Dispose();
        outputRead?.Dispose();
    }

    private static Native.Coord Size(int columns, int rows) => new() { X = (short)Math.Clamp(columns, 1, short.MaxValue), Y = (short)Math.Clamp(rows, 1, short.MaxValue) };

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process) => SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }
}
