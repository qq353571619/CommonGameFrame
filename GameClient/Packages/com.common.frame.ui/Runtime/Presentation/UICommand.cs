#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using UnityEngine;

namespace Frame.UI
{
    public sealed class UICommand : ICommand
    {
        private readonly Func<Task> _execute;
        private readonly Func<bool>? _canExecute;
        private int _isRunning;

        public UICommand(Func<Task> execute, Func<bool>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter)
            => Volatile.Read(ref _isRunning) == 0 && (_canExecute?.Invoke() ?? true);

        public void Execute(object? parameter) => _ = ExecuteAsync();

        public async Task ExecuteAsync()
        {
            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return;

            try
            {
                if (!(_canExecute?.Invoke() ?? true))
                    return;
                RaiseCanExecuteChanged();
                await _execute();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                Volatile.Write(ref _isRunning, 0);
                RaiseCanExecuteChanged();
            }
        }

        private void RaiseCanExecuteChanged()
        {
            var handlers = CanExecuteChanged;
            if (handlers == null)
                return;
            foreach (EventHandler handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
