#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    public readonly struct KernelReady
    {
        public KernelReady(double unscaledTime) => UnscaledTime = unscaledTime;
        public double UnscaledTime { get; }
    }

    public readonly struct KernelStopped
    {
        public KernelStopped(double unscaledTime) => UnscaledTime = unscaledTime;
        public double UnscaledTime { get; }
    }

    public readonly struct ApplicationStateChanged
    {
        public ApplicationStateChanged(bool isPaused, bool isFocused)
        {
            IsPaused = isPaused;
            IsFocused = isFocused;
        }

        public bool IsPaused { get; }
        public bool IsFocused { get; }
    }

    public enum KernelState
    {
        Created,
        Bootstrapping,
        Running,
        Stopping,
        Stopped
    }

    public sealed class CommonKernel
    {
        private readonly object _gate = new();
        private ServiceContainer _services = null!;
        private EventBus _events = null!;
        private TickDispatcher _ticks = null!;
        private GameClock _clock = null!;
        private IReadOnlyList<IModule> _modules = Array.Empty<IModule>();
        private readonly List<IModule> _initializedModules = new();
        private KernelState _state;
        private Task? _shutdownTask;
        private string? _lastFailedModuleId;

        private CommonKernel()
        {
            ResetCoreServices();
            Application.quitting += OnApplicationQuitting;
        }

        private void ResetCoreServices()
        {
            _services?.Dispose();
            _services = new ServiceContainer();
            _events ??= new EventBus();
            _ticks = new TickDispatcher();
            _clock = new GameClock();
            _services.RegisterFactory<IServiceRegistry>(() => _services);
            _services.RegisterFactory<IServiceResolver>(() => _services);
            _services.RegisterSharedInstance<IEventBus>(_events);
            _services.RegisterInstance<ITickable>(_ticks);
            _services.RegisterFactory<TickDispatcher>(() => _ticks);
            _services.RegisterInstance<GameClock>(_clock);
            _ticks.Register(_clock);
        }

        public static CommonKernel Instance { get; } = new();

        public KernelState State => _state;
        public bool IsRunning => _state == KernelState.Running;
        public IServiceResolver Services => _services;
        public TickDispatcher Ticks => _ticks;
        public GameClock Clock => _clock;
        public string? LastFailedModuleId => _lastFailedModuleId;
        internal IEventBus Events => _events;

        public T Resolve<T>() where T : class => _services.Resolve<T>();
        public bool TryResolve<T>(out T service) where T : class => _services.TryResolve(out service);

        public Task BootstrapAsync(ModuleCatalog catalog, CancellationToken cancellationToken = default)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));
            return BootstrapAsync(catalog.Modules, cancellationToken);
        }

        public async Task BootstrapAsync(IReadOnlyList<ModuleDescriptor> modules, CancellationToken cancellationToken = default)
        {
            if (modules == null)
                throw new ArgumentNullException(nameof(modules));
            using var marker = PerformanceMarkers.KernelBootstrap.Auto();

            lock (_gate)
            {
                if (_state == KernelState.Stopped && _shutdownTask is { IsCompleted: false })
                    throw new InvalidOperationException("Kernel shutdown is still in progress.");
                if (_state is not (KernelState.Created or KernelState.Stopped))
                    throw new InvalidOperationException($"Kernel cannot bootstrap from state '{_state}'.");
                if (_state == KernelState.Stopped)
                    ResetCoreServices();
                _shutdownTask = null;
                _lastFailedModuleId = null;
                _state = KernelState.Bootstrapping;
                try
                {
                    KernelDriver.Attach(this);
                    _modules = ModuleGraph.Resolve(modules);
                }
                catch
                {
                    _state = KernelState.Stopped;
                    _modules = Array.Empty<IModule>();
                    try
                    {
                        KernelDriver.Detach(this);
                    }
                    catch (Exception detachException)
                    {
                        Debug.LogException(detachException);
                    }
                    throw;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var module in _modules)
                {
                    _lastFailedModuleId = module.Id;
                    module.ConfigureServices(_services);
                }
                _lastFailedModuleId = null;

                foreach (var module in _modules)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _initializedModules.Add(module);
                    _lastFailedModuleId = module.Id;
                    await module.InitializeAsync(_services, cancellationToken);
                    _lastFailedModuleId = null;
                }
                cancellationToken.ThrowIfCancellationRequested();

                lock (_gate)
                    _state = KernelState.Running;
                _events.Publish(new KernelReady(_clock.UnscaledTime));
            }
            catch (Exception exception)
            {
                try
                {
                    await BeginShutdownAsync(CancellationToken.None, allowBootstrapping: true);
                }
                catch (Exception shutdownException)
                {
                    Debug.LogException(shutdownException);
                }
                Debug.LogException(exception);
                throw;
            }
        }

        public Task ShutdownAsync(CancellationToken cancellationToken = default)
            => BeginShutdownAsync(cancellationToken, allowBootstrapping: false);

        private Task BeginShutdownAsync(CancellationToken cancellationToken, bool allowBootstrapping)
        {
            TaskCompletionSource<bool> completion;
            lock (_gate)
            {
                if (_state == KernelState.Stopped && _shutdownTask is { IsCompleted: false })
                    return _shutdownTask!;
                if (_state is KernelState.Created or KernelState.Stopped)
                    return Task.CompletedTask;
                if (_state == KernelState.Bootstrapping && !allowBootstrapping)
                    return Task.FromException(new InvalidOperationException("Cancel the bootstrap token before requesting shutdown."));
                if (_shutdownTask != null)
                    return _shutdownTask;
                _state = KernelState.Stopping;
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _shutdownTask = completion.Task;
            }

            _ = RunShutdownAsync(completion, cancellationToken);
            return completion.Task;
        }

        public void Shutdown()
        {
            _ = ObserveShutdownAsync(ShutdownAsync());
        }

        private async Task ObserveShutdownAsync(Task shutdown)
        {
            try
            {
                await shutdown;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private async Task RunShutdownAsync(TaskCompletionSource<bool> completion, CancellationToken cancellationToken)
        {
            try
            {
                await ShutdownCoreAsync(cancellationToken);
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }

        public void PublishApplicationState(bool isPaused, bool isFocused)
            => _events.Publish(new ApplicationStateChanged(isPaused, isFocused));

        private async Task ShutdownCoreAsync(CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.KernelShutdown.Auto();
            lock (_gate)
            {
                if (_state == KernelState.Stopped)
                    return;
                _state = KernelState.Stopping;
            }

            var errors = new List<Exception>();
            var servicesToDispose = _services;
            var driverDetached = false;
            var stoppedAt = 0d;
            try
            {
                for (var index = _initializedModules.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        await _initializedModules[index].ShutdownAsync(cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                _initializedModules.Clear();
                _modules = Array.Empty<IModule>();
                try
                {
                    _clock.SetPaused(false);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                lock (_gate)
                {
                    _state = KernelState.Stopped;
                    _shutdownTask = null;
                    stoppedAt = _clock.UnscaledTime;
                }

                driverDetached = true;
                try
                {
                    KernelDriver.Detach(this);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                try
                {
                    _events.Publish(new KernelStopped(stoppedAt));
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                try
                {
                    servicesToDispose.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_state == KernelState.Stopping)
                    {
                        _state = KernelState.Stopped;
                        _shutdownTask = null;
                    }
                }
                if (!driverDetached)
                {
                    try
                    {
                        KernelDriver.Detach(this);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more modules failed during shutdown.", errors);
        }

        private void OnApplicationQuitting() => Shutdown();
    }
}
