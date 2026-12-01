#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Frame.Scenes
{
    public sealed class SceneService : ISceneService, IDisposable, IAsyncDisposable
    {
        private readonly IResourceService _resources;
        private readonly Dictionary<Scene, ISceneHandle> _handles = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Lazy<Task> _disposeTask;
        private int _disposed;
        private Exception? _lastError;

        public SceneService(IResourceService resources)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Scene ActiveScene
        {
            get => SceneManager.GetActiveScene();
            set
            {
                if (value.IsValid())
                    SceneManager.SetActiveScene(value);
            }
        }

        public IReadOnlyList<Scene> LoadedScenes => GetLoadedScenes();
        public Exception? LastError
        {
            get => Volatile.Read(ref _lastError);
            private set => Volatile.Write(ref _lastError, value);
        }

        public async Task<Scene> SwitchAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Single, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                var previous = GetLoadedScenes();
                var next = await LoadCoreAsync(sceneAddress, mode, cancellationToken);
                if (mode == LoadSceneMode.Single)
                {
                    var errors = new List<Exception>();
                    foreach (var scene in previous)
                    {
                        if (scene == next || !_handles.ContainsKey(scene))
                            continue;
                        try
                        {
                            await UnloadCoreAsync(scene, cancellationToken);
                        }
                        catch (OperationCanceledException exception)
                        {
                            errors.Add(exception);
                            break;
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception);
                        }
                    }
                    ActiveScene = next;
                    ThrowErrors(errors, "One or more previous scenes failed to unload.");
                }
                return next;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<Scene> LoadAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Additive, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                return await LoadCoreAsync(sceneAddress, mode, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task UnloadAsync(Scene scene, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                await UnloadCoreAsync(scene, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task UnloadAllAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                var errors = new List<Exception>();
                foreach (var scene in _handles.Keys.Reverse().ToArray())
                {
                    try
                    {
                        await UnloadCoreAsync(scene, cancellationToken);
                    }
                    catch (OperationCanceledException exception)
                    {
                        errors.Add(exception);
                        break;
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                ThrowErrors(errors, "One or more scenes failed to unload.");
            }
            finally
            {
                _gate.Release();
            }
        }

        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        public void Dispose() => _ = ObserveDisposeAsync(DisposeAsync().AsTask());

        private async Task<Scene> LoadCoreAsync(string sceneAddress, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.SceneLoad.Auto();
            ISceneHandle? handle = null;
            var tracked = false;
            try
            {
                handle = await _resources.LoadSceneAsync(sceneAddress, mode, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                var scene = handle.Scene;
                if (!scene.IsValid())
                    throw new InvalidOperationException($"Addressable scene '{sceneAddress}' produced an invalid scene.");
                if (_handles.TryGetValue(scene, out _))
                {
                    await handle.UnloadAsync();
                    return scene;
                }
                _handles.Add(scene, handle);
                tracked = true;
                return scene;
            }
            catch (Exception exception)
            {
                if (handle != null && !tracked)
                {
                    try
                    {
                        await handle.UnloadAsync();
                    }
                    catch (Exception releaseException)
                    {
                        var cleanupException = new AggregateException($"Failed to clean up scene '{sceneAddress}'.", exception, releaseException);
                        LastError = cleanupException;
                        throw cleanupException;
                    }
                }
                LastError = exception;
                throw;
            }
        }

        private async Task UnloadCoreAsync(Scene scene, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_handles.TryGetValue(scene, out var handle))
                return;
            if (!scene.IsValid() || !scene.isLoaded)
            {
                _handles.Remove(scene);
                return;
            }
            try
            {
                await handle.UnloadAsync();
            }
            catch (Exception exception)
            {
                LastError = exception;
                throw new InvalidOperationException($"Failed to unload scene '{handle.Key}' ('{scene.name}').", exception);
            }
            _handles.Remove(scene);
            cancellationToken.ThrowIfCancellationRequested();
        }

        private async Task DisposeCoreAsync()
        {
            _disposed = 1;
            await _gate.WaitAsync();
            try
            {
                var errors = new List<Exception>();
                foreach (var scene in _handles.Keys.Reverse().ToArray())
                {
                    try
                    {
                        await UnloadCoreAsync(scene, CancellationToken.None);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                ThrowErrors(errors, "One or more scenes failed during disposal.");
            }
            finally
            {
                _gate.Release();
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(SceneService));
        }

        private Scene[] GetLoadedScenes()
        {
            var count = SceneManager.sceneCount;
            var scenes = new Scene[count];
            for (var index = 0; index < count; index++)
                scenes[index] = SceneManager.GetSceneAt(index);
            return scenes;
        }

        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        private static async Task ObserveDisposeAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }
    }
}
