#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Data;
using Frame.Gameplay;
using Frame.Input;
using Frame.Localization;

namespace Game.Client
{
    public sealed class SampleGameSession : Tickable, IDisposable
    {
        public const string Currency = "coin";
        public const string SaveSlot = "sample-profile";
        public const int SchemaVersion = 1;
        public const long EarnAmount = 10;

        private readonly TickDispatcher _ticks;
        private readonly ISaveService _saves;
        private readonly IEconomyService _economy;
        private readonly IInputService _input;
        private readonly ILocalizationService _localization;
        private readonly object _operationGate = new();
        private TaskCompletionSource<bool>? _pendingCompletion;
        private Task? _pendingOperation;
        private long _totalEarned;
        private bool _hasUnsavedChanges;
        private bool _hasValidSaveState;
        private volatile bool _disposed;

        public SampleGameSession(
            TickDispatcher ticks,
            ISaveService saves,
            IEconomyService economy,
            IInputService input,
            ILocalizationService localization)
        {
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));
            _saves = saves ?? throw new ArgumentNullException(nameof(saves));
            _economy = economy ?? throw new ArgumentNullException(nameof(economy));
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _localization = localization ?? throw new ArgumentNullException(nameof(localization));
            _ticks.Register(this);
        }

        public override int TickOrder => 10;
        public long Coins => _economy.GetBalance(Currency);
        public long TotalEarned => _totalEarned;
        public bool IsBusy
        {
            get
            {
                lock (_operationGate)
                    return _pendingOperation is { IsCompleted: false };
            }
        }
        public bool HasUnsavedChanges => _hasUnsavedChanges;
        public bool HasValidSaveState => _hasValidSaveState;
        internal Task? PendingOperation
        {
            get
            {
                lock (_operationGate)
                    return _pendingOperation;
            }
        }
        public string StatusKey { get; private set; } = "status.new_game";
        public event Action? Changed;

        public void Earn()
        {
            ThrowIfDisposed();
            if (IsBusy)
                return;

            try
            {
                var totalEarned = checked(_totalEarned + EarnAmount);
                _economy.Grant(Currency, EarnAmount);
                _totalEarned = totalEarned;
                _hasUnsavedChanges = true;
                StatusKey = "status.earned";
                NotifyChanged();
            }
            catch (OverflowException)
            {
                StatusKey = "status.earn_failed";
                NotifyChanged();
                throw;
            }
        }

        public Task SaveAsync(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<bool> completion;
            Task operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();
                if (_pendingOperation is { IsCompleted: false })
                    return _pendingOperation;
                cancellationToken.ThrowIfCancellationRequested();
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCompletion = completion;
                operation = completion.Task;
                _pendingOperation = operation;
            }

            NotifyChanged();
            _ = RunOperationAsync(() => SaveCoreAsync(cancellationToken), completion, cancellationToken);
            return operation;
        }

        public Task LoadAsync(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<bool> completion;
            Task operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();
                if (_pendingOperation is { IsCompleted: false })
                    return _pendingOperation;
                cancellationToken.ThrowIfCancellationRequested();
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCompletion = completion;
                operation = completion.Task;
                _pendingOperation = operation;
            }

            NotifyChanged();
            _ = RunOperationAsync(() => LoadCoreAsync(cancellationToken), completion, cancellationToken);
            return operation;
        }

        private async Task SaveCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                ThrowIfDisposed();
                var profile = new SampleProfile
                {
                    Coins = Coins,
                    TotalEarned = _totalEarned
                };
                profile.Validate();
                await _saves.SaveAsync(SaveSlot, profile, SchemaVersion, cancellationToken);
                ThrowIfDisposed();
                _hasValidSaveState = true;
                _hasUnsavedChanges = false;
                StatusKey = "status.saved";
            }
            catch
            {
                if (!_disposed)
                    StatusKey = "status.save_failed";
                throw;
            }
        }

        private async Task LoadCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                ThrowIfDisposed();
                SampleProfile? profile;
                try
                {
                    profile = await _saves.LoadAsync<SampleProfile>(SaveSlot, SchemaVersion, cancellationToken);
                }
                catch (FileNotFoundException)
                {
                    ThrowIfDisposed();
                    _hasValidSaveState = true;
                    StatusKey = "status.new_game";
                    return;
                }

                ThrowIfDisposed();
                if (profile == null)
                    throw new InvalidDataException("The sample profile is empty.");
                profile.Validate();
                _economy.SetBalance(Currency, profile.Coins);
                _totalEarned = profile.TotalEarned;
                _hasValidSaveState = true;
                _hasUnsavedChanges = false;
                StatusKey = "status.loaded";
            }
            catch
            {
                if (!_disposed)
                    StatusKey = "status.load_failed";
                throw;
            }
        }

        private async Task RunOperationAsync(
            Func<Task> operation,
            TaskCompletionSource<bool> completion,
            CancellationToken cancellationToken)
        {
            try
            {
                await operation();
                completion.SetResult(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.SetCanceled();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                lock (_operationGate)
                {
                    if (ReferenceEquals(_pendingCompletion, completion))
                    {
                        _pendingCompletion = null;
                        _pendingOperation = null;
                    }
                }
                NotifyChanged();
            }
        }

        internal async Task WaitForPendingOperationAsync(CancellationToken cancellationToken = default)
        {
            Task? operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();
                operation = _pendingOperation;
            }
            if (operation != null)
                await operation;
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
        }

        public void ToggleLocale()
        {
            ThrowIfDisposed();
            var nextLocale = string.Equals(_localization.CurrentLocale, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                ? "en"
                : "zh-Hans";
            _localization.SetLocale(nextLocale);
            StatusKey = "status.locale_changed";
            NotifyChanged();
        }

        public override void OnUpdate(float deltaTime)
        {
            if (_disposed || IsBusy)
                return;
            using var marker = PerformanceMarkers.GameplayUpdate.Auto();
            if (_input.WasPressedThisFrame("Cancel"))
                ToggleLocale();
        }

        public void Dispose()
        {
            lock (_operationGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _pendingCompletion = null;
                _pendingOperation = null;
            }
            _ticks.Unregister(this);
            Changed = null;
        }

        private void NotifyChanged() => Changed?.Invoke();

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SampleGameSession));
        }
    }
}
