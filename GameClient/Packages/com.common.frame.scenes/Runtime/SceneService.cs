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
    /// <summary>
    /// 场景服务默认实现。把资源层的场景句柄包装成「加载、切换、卸载」三个原子操作，
    /// 并用单一闸门保证同一时刻只有一个场景变更在进行。
    /// </summary>
    /// <remarks>
    /// 核心取舍是「先加载新的，再卸载旧的」：切换场景时如果先卸后载，中间会出现一帧空场景（黑屏）。
    /// 代价是峰值内存需要同时容纳两个场景，因此适合中小型场景；超大场景应改用流式加载。
    /// <para>
    /// 卸载必须等到句柄的 <c>UnloadAsync</c> 完成再移除登记：Addressables 的引用计数只有在
    /// 句柄释放后才会归零，提前移除会让「谁还持有这份资源」变得不可追踪，甚至导致资源泄漏。
    /// </para>
    /// <para>
    /// 释放采用 <see cref="Lazy{T}"/> 包裹的单次任务：无论多少调用方并发 Dispose，
    /// 实际清理只执行一次，其余调用方共享同一个结果。
    /// </para>
    /// </remarks>
    public sealed class SceneService : ISceneService, IDisposable, IAsyncDisposable
    {
        /// <summary>资源服务。场景的加载与释放都经由它完成。</summary>
        private readonly IResourceService _resources;

        /// <summary>场景 → 资源句柄。只有通过本服务加载的场景才会登记在此。</summary>
        private readonly Dictionary<Scene, ISceneHandle> _handles = new();

        /// <summary>串行化闸门。所有会改动场景集合的操作都必须先取得它。</summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>延迟创建的释放任务，保证释放逻辑全局只跑一次。</summary>
        private readonly Lazy<Task> _disposeTask;

        /// <summary>释放标记。用 int 配合 <see cref="Volatile"/> 实现跨线程可见的幂等判断。</summary>
        private int _disposed;

        /// <summary>最近一次失败原因。用 <see cref="Volatile"/> 读写，避免工作线程读到撕裂引用。</summary>
        private Exception? _lastError;

        /// <summary>创建场景服务。</summary>
        /// <param name="resources">资源服务，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="resources"/> 为 null。</exception>
        public SceneService(IResourceService resources)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));

            // ExecutionAndPublication：并发首次访问时只允许一个线程执行清理，其余等待同一个 Task。
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>当前活动场景。写入时忽略无效场景，避免把引擎活动场景置空。</summary>
        public Scene ActiveScene
        {
            get => SceneManager.GetActiveScene();
            set
            {
                if (value.IsValid())
                    SceneManager.SetActiveScene(value);
            }
        }

        /// <summary>当前已加载场景。直接读引擎状态，因此也包含非本服务加载的场景。</summary>
        public IReadOnlyList<Scene> LoadedScenes => GetLoadedScenes();

        /// <summary>最近一次失败原因；成功操作不会清空它。</summary>
        public Exception? LastError
        {
            get => Volatile.Read(ref _lastError);
            private set => Volatile.Write(ref _lastError, value);
        }

        /// <summary>切换场景：先加载新场景，再按需卸载旧场景，最后设为活动场景。</summary>
        /// <param name="sceneAddress">场景地址。</param>
        /// <param name="mode">加载模式，默认单场景。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>新场景。</returns>
        public async Task<Scene> SwitchAsync(string sceneAddress, LoadSceneMode mode = LoadSceneMode.Single, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();

                // 先记下切换前的场景快照：加载完成后集合会变化，届时就分不清「哪些是旧的」。
                var previous = GetLoadedScenes();
                var next = await LoadCoreAsync(sceneAddress, mode, cancellationToken);
                if (mode == LoadSceneMode.Single)
                {
                    var errors = new List<Exception>();
                    foreach (var scene in previous)
                    {
                        // 跳过新场景自身，以及不是本服务加载的（没有句柄的）场景。
                        if (scene == next || !_handles.ContainsKey(scene))
                            continue;
                        try
                        {
                            await UnloadCoreAsync(scene, cancellationToken);
                        }
                        catch (OperationCanceledException exception)
                        {
                            // 取消属于「必须停止」的信号：记下后立即跳出，不再继续卸载剩余场景。
                            errors.Add(exception);
                            break;
                        }
                        catch (Exception exception)
                        {
                            // 普通卸载失败不阻断其他场景：尽可能把能释放的都释放掉。
                            errors.Add(exception);
                        }
                    }

                    // 即使旧场景卸载有失败，新场景已经加载成功，仍应把它设为活动场景，避免停留在旧场景。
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

        /// <summary>追加加载场景，默认叠加模式。</summary>
        /// <param name="sceneAddress">场景地址。</param>
        /// <param name="mode">加载模式，默认叠加。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>加载完成的场景。</returns>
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

        /// <summary>卸载指定场景。</summary>
        /// <param name="scene">要卸载的场景。</param>
        /// <param name="cancellationToken">取消令牌。</param>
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

        /// <summary>按登记逆序卸载全部场景。</summary>
        /// <remarks>逆序是为了先拆「后加载、可能依赖先加载场景」的那一层，符合依赖的后进先出。</remarks>
        /// <param name="cancellationToken">取消令牌。</param>
        public async Task UnloadAllAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                var errors = new List<Exception>();

                // ToArray 快照键集合：卸载过程中会修改字典，不能直接遍历 Keys。
                foreach (var scene in _handles.Keys.Reverse().ToArray())
                {
                    try
                    {
                        await UnloadCoreAsync(scene, cancellationToken);
                    }
                    catch (OperationCanceledException exception)
                    {
                        // 取消后立即停止，剩余场景留给释放流程处理。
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

        /// <summary>异步释放。多次调用共享同一个清理任务。</summary>
        /// <returns>表示清理完成的值任务。</returns>
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>同步释放。内部异步执行，异常只记录日志。</summary>
        public void Dispose() => _ = ObserveDisposeAsync(DisposeAsync().AsTask());

        /// <summary>加载核心逻辑：取句柄、校验场景、去重登记，失败时确保句柄被释放。</summary>
        /// <param name="sceneAddress">场景地址。</param>
        /// <param name="mode">加载模式。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>加载完成的场景。</returns>
        private async Task<Scene> LoadCoreAsync(string sceneAddress, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.SceneLoad.Auto();
            ISceneHandle? handle = null;
            var tracked = false;
            try
            {
                handle = await _resources.LoadSceneAsync(sceneAddress, mode, cancellationToken);

                // 加载期间可能已被取消或服务已释放，先检查再触碰 scene 数据。
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                var scene = handle.Scene;
                if (!scene.IsValid())
                    throw new InvalidOperationException($"Addressable scene '{sceneAddress}' produced an invalid scene.");

                // 同一场景重复加载：丢弃新句柄，返回既有场景。否则会出现两个句柄指向同一场景，卸载时互相踩。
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
                // 失败路径：只要句柄已创建且尚未登记，就必须归还，否则资源引用计数会泄漏。
                if (handle != null && !tracked)
                {
                    try
                    {
                        await handle.UnloadAsync();
                    }
                    catch (Exception releaseException)
                    {
                        // 原始异常与清理异常都保留：前者是根因，后者说明还漏了资源。
                        var cleanupException = new AggregateException($"Failed to clean up scene '{sceneAddress}'.", exception, releaseException);
                        LastError = cleanupException;
                        throw cleanupException;
                    }
                }
                LastError = exception;
                throw;
            }
        }

        /// <summary>卸载核心逻辑：等待句柄释放完成后才移除登记。</summary>
        /// <param name="scene">要卸载的场景。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        private async Task UnloadCoreAsync(Scene scene, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_handles.TryGetValue(scene, out var handle))
                return;

            // 场景已被外部销毁或本就未加载：句柄已无实际意义，直接丢弃登记即可。
            if (!scene.IsValid() || !scene.isLoaded)
            {
                _handles.Remove(scene);
                return;
            }

            try
            {
                // 必须等句柄真正释放：它负责把 Addressables 的引用计数减到零。
                await handle.UnloadAsync();
            }
            catch (Exception exception)
            {
                LastError = exception;
                throw new InvalidOperationException($"Failed to unload scene '{handle.Key}' ('{scene.name}').", exception);
            }

            // 只有成功释放后才移除登记；失败时保留，便于上层重试或排查泄漏。
            _handles.Remove(scene);
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>释放核心：先置释放标记拒绝新请求，再等闸门，最后逆序卸载。</summary>
        /// <returns>清理完成的任务。</returns>
        private async Task DisposeCoreAsync()
        {
            // 先置标记：已在途的操作可以继续，但新的调用会立即被 ThrowIfDisposed 拒绝。
            _disposed = 1;
            await _gate.WaitAsync();
            try
            {
                var errors = new List<Exception>();
                foreach (var scene in _handles.Keys.Reverse().ToArray())
                {
                    try
                    {
                        // 释放不响应外部取消：半途而废会留下比不释放更麻烦的残留。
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

        /// <summary>已释放时抛出异常。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(SceneService));
        }

        /// <summary>快照当前所有已加载场景。</summary>
        /// <returns>场景数组。</returns>
        private Scene[] GetLoadedScenes()
        {
            var count = SceneManager.sceneCount;
            var scenes = new Scene[count];
            for (var index = 0; index < count; index++)
                scenes[index] = SceneManager.GetSceneAt(index);
            return scenes;
        }

        /// <summary>按数量抛出收集到的异常。</summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">多个异常时的聚合消息。</param>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>等待释放任务并吞掉异常，供同步 Dispose 使用。</summary>
        /// <param name="task">释放任务。</param>
        /// <returns>观察完成的任务。</returns>
        private static async Task ObserveDisposeAsync(Task task)
        {
            try
            {
                // 同步释放没有调用方接收异常，只能落日志；ConfigureAwait(false) 避免不必要地回到主线程。
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }
    }
}
