using System;
using System.Windows.Input;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    public sealed class RelayCommand : ICommand
    {
        private readonly Action<object> _execute;
        private readonly Func<object, bool> _canExecute;

        public RelayCommand(Action execute, Func<bool> canExecute = null)
            : this(_ => execute(), canExecute == null ? null : _ => canExecute())
        {
        }

        public RelayCommand(Action<object> execute, Func<object, bool> canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public event EventHandler CanExecuteChanged;

        public bool CanExecute(object parameter) => _canExecute?.Invoke(parameter) ?? true;

        public void Execute(object parameter) => _execute(parameter);

        /// <summary>UI/thread-safe name used by the profile managers after state changes.</summary>
        public void NotifyCanExecuteChanged() => UiDispatcher.Invoke(() => CanExecuteChanged?.Invoke(this, EventArgs.Empty));

        /// <summary>Backwards-compatible alias for existing callers.</summary>
        public void RaiseCanExecuteChanged() => NotifyCanExecuteChanged();
    }
}
