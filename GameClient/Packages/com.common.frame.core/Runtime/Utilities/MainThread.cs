#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    public static class MainThread
    {
        private static readonly ConcurrentQueue<Action> Queue = new();
        private static int _mainThreadId;

        public static bool IsMainThread
            => Volatile.Read(ref _mainThreadId) == Environment.CurrentManagedThreadId;

        public static void Initialize()
        {
            if (IsMainThread)
                return;
            // 只有 Unity 同步上下文才能证明调用者当前位于主线程。
            if (SynchronizationContext.Current?.GetType().FullName != "UnityEngine.UnitySynchronizationContext")
                throw new InvalidOperationException(
                    "MainThread.Initialize must be called on the Unity main thread with its synchronization context.");
            RegisterCurrentThread();
        }

        private static void RegisterCurrentThread()
        {
            var currentThreadId = Environment.CurrentManagedThreadId;
            // 运行时自动注册与显式 Initialize 必须竞争同一个可信身份。
            var mainThreadId = Interlocked.CompareExchange(ref _mainThreadId, currentThreadId, 0);
            if (mainThreadId != 0 && mainThreadId != currentThreadId)
                throw new InvalidOperationException("The Unity main thread has already been registered by another thread.");
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InitializeRuntime()
        {
            RegisterCurrentThread();
            // 每帧兜底 pump，避免 Kernel 驱动停止后队列永久积压。
            Application.onBeforeRender += Pump;
        }

        public static void Post(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            Queue.Enqueue(action);
        }

        public static Task<T> RunAsync<T>(Func<Task<T>> function)
        {
            if (function == null)
                throw new ArgumentNullException(nameof(function));

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async () =>
            {
                try
                {
                    completion.SetResult(await function());
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            return completion.Task;
        }

        public static Task<T> RunAsync<T>(Func<T> function, CancellationToken cancellationToken = default)
        {
            if (function == null)
                throw new ArgumentNullException(nameof(function));

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.IsCancellationRequested)
            {
                completion.SetCanceled();
                return completion.Task;
            }

            var registration = cancellationToken.Register(() => completion.TrySetCanceled());
            Post(() =>
            {
                if (completion.Task.IsCompleted)
                {
                    registration.Dispose();
                    return;
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    completion.TrySetResult(function());
                }
                catch (OperationCanceledException)
                {
                    completion.TrySetCanceled();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    registration.Dispose();
                }
            });
            return completion.Task;
        }

        public static void Pump()
        {
            // Pump 会执行 Unity API，禁止从后台线程调用。
            if (!IsMainThread)
                throw new InvalidOperationException("MainThread.Pump must be called on the registered Unity main thread.");
            while (Queue.TryDequeue(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
