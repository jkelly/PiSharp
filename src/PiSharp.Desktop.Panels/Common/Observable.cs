// Decision 0019 (P7): the panels' small MVVM helpers (property change notification and commands), so the library needs no MVVM package.
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace PiSharp.Desktop.Panels.Common;

/// <summary>A base class that raises <see cref="PropertyChanged"/>.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Sets <paramref name="field"/> and raises the event when the value changed.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    /// <summary>Raises the event for <paramref name="name"/>.</summary>
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A command that runs an action (sync or async) and can be disabled.</summary>
public sealed class PanelCommand : ICommand
{
    private readonly Func<object?, Task> run;
    private readonly Func<object?, bool>? can;
    private bool running;

    /// <summary>An async command.</summary>
    public PanelCommand(Func<object?, Task> run, Func<object?, bool>? can = null)
    {
        this.run = run;
        this.can = can;
    }

    /// <summary>A sync command.</summary>
    public PanelCommand(Action<object?> run, Func<object?, bool>? can = null) : this(parameter => { run(parameter); return Task.CompletedTask; }, can) { }

    /// <inheritdoc/>
    public event EventHandler? CanExecuteChanged;

    /// <inheritdoc/>
    public bool CanExecute(object? parameter) => !running && (can?.Invoke(parameter) ?? true);

    /// <inheritdoc/>
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        running = true;
        Refresh();
        try { await run(parameter); }
        finally
        {
            running = false;
            Refresh();
        }
    }

    /// <summary>Asks bound controls to check <see cref="CanExecute"/> again.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
