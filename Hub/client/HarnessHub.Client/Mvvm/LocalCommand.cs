using System.Windows.Input;

namespace HarnessHub.Client.Mvvm;

/// <summary>
/// A command whose <see cref="CanExecuteChanged"/> is raised explicitly instead of riding the global
/// <see cref="CommandManager.RequerySuggested"/>. Use it for commands that depend on fast-changing
/// state such as the composer draft: a keystroke must not ask every button in the window to re-evaluate
/// (P7, 2026-11-11).
/// </summary>
public sealed class LocalCommand : ICommand
{
    private readonly Action<object?> execute;
    private readonly Func<object?, bool>? canExecute;

    public LocalCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public LocalCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        this.execute = execute;
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => execute(parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
