// Decision 0019 (P7): tells the diff and git panels that the working tree changed, once the changes stop for a moment. A FileSystemWatcher
// over the folder (and its sub-folders) restarts a timer on every event that matters; the timer's end raises Changed once, on a thread-pool
// thread. Inside .git only what changes the panels' answer counts: the index, HEAD, refs and packed-refs (a commit, checkout, stage or
// fetch). Objects, logs and lock files are ignored, so the panels' own reads (which write objects for their private index) never
// trigger a refresh loop. A watcher error (the buffer overflowed, the folder went away) is reported as one change.
namespace PiSharp.Desktop.Panels.Common;

/// <summary>A debounced file-system watcher.</summary>
public sealed class DebouncedWatcher : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly Timer timer;
    private readonly TimeSpan delay;
    private int disposed;

    /// <summary>Watches <paramref name="directory"/> and its sub-folders.</summary>
    /// <param name="directory">An existing folder.</param>
    /// <param name="delay">The quiet time before <see cref="Changed"/> is raised.</param>
    public DebouncedWatcher(string directory, TimeSpan delay)
    {
        this.delay = delay;
        timer = new Timer(_ => { if (Volatile.Read(ref disposed) == 0) Changed?.Invoke(this, EventArgs.Empty); });
        watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Changed += OnEvent;
        watcher.Created += OnEvent;
        watcher.Deleted += OnEvent;
        watcher.Renamed += (_, e) => { if (Matters(e.OldName) || Matters(e.Name)) Kick(); };
        watcher.Error += (_, _) => Kick();
        watcher.EnableRaisingEvents = true;
    }

    /// <summary>Raised once after a burst of changes, on a thread-pool thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether a change to <paramref name="relativePath"/> (relative to the watched folder) should refresh the panels.</summary>
    public static bool Matters(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return true;
        var path = relativePath.Replace('\\', '/');
        if (path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) return false;
        var inGit = path.Equals(".git", StringComparison.OrdinalIgnoreCase) || path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
        if (!inGit) return true;
        var at = path.LastIndexOf(".git", StringComparison.OrdinalIgnoreCase);
        var rest = path[(at + 4)..].TrimStart('/');
        return rest.Equals("index", StringComparison.OrdinalIgnoreCase) || rest.Equals("HEAD", StringComparison.Ordinal) ||
            rest.Equals("packed-refs", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("refs/", StringComparison.OrdinalIgnoreCase) ||
            rest.Equals("refs", StringComparison.OrdinalIgnoreCase);
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        if (Matters(e.Name)) Kick();
    }

    private void Kick()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        try { timer.Change(delay, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        watcher.EnableRaisingEvents = false;
        watcher.Dispose();
        timer.Dispose();
    }
}
