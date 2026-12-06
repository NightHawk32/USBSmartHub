using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace UsbSmartHub.App.ViewModels;

/// <summary>Minimal INotifyPropertyChanged base, so the app needs no MVVM package.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>Assigns and raises a change notification only when the value differs.</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

/// <summary>
/// A command backed by a delegate.
///
/// WPF re-asked every command whether it could run after any input; Avalonia
/// does not, so a view model whose state feeds a CanExecute calls
/// <see cref="RequeryAll"/> when that state changes. Only commands with a
/// predicate are tracked, weakly, so the list stays short and never keeps a
/// view model alive.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private static readonly List<System.WeakReference<RelayCommand>> Conditional = [];

    private readonly System.Action<object?> _execute;
    private readonly System.Predicate<object?>? _canExecute;

    public RelayCommand(System.Action<object?> execute, System.Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;

        if (canExecute is not null)
        {
            lock (Conditional)
            {
                Conditional.RemoveAll(r => !r.TryGetTarget(out _));
                Conditional.Add(new System.WeakReference<RelayCommand>(this));
            }
        }
    }

    public RelayCommand(System.Action execute)
        : this(_ => execute())
    {
    }

    public event System.EventHandler? CanExecuteChanged;

    /// <summary>Re-evaluates every conditional command. Call on the UI thread.</summary>
    public static void RequeryAll()
    {
        List<RelayCommand> live = [];
        lock (Conditional)
        {
            foreach (var reference in Conditional)
            {
                if (reference.TryGetTarget(out var command))
                {
                    live.Add(command);
                }
            }
        }

        foreach (var command in live)
        {
            command.CanExecuteChanged?.Invoke(command, System.EventArgs.Empty);
        }
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);
}
