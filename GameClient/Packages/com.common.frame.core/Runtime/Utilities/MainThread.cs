#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 主线程调度器。后台线程（网络收包、异步 IO、加载回调）不能直接调用 Unity API，
    /// 统一用 <see cref="Post"/> 把委托丢回主线程执行。
    /// </summary>
    /// <remarks>
    /// 队列由两处泵驱动：内核 Tick 每帧调用 <see cref="Pump"/>，同时注册了
    /// <c>Application.onBeforeRender</c> 作为兜底，保证内核停止驱动后队列也不会永久积压。
    /// </remarks>
    public static class MainThread
    {
        /// <summary>待执行委托队列。无锁并发队列，允许任意线程入队。</summary>
        private static readonly ConcurrentQueue<Action> Queue = new();

        /// <summary>主线程托管线程 Id。0 表示尚未注册。</summary>
        private static int _mainThreadId;

        /// <summary>当前调用是否位于已注册的主线程。</summary>
        public static bool IsMainThread
            => Volatile.Read(ref _mainThreadId) == Environment.CurrentManagedThreadId;

        /// <summary>显式注册主线程。必须在 Unity 主线程调用。</summary>
        /// <exception cref="InvalidOperationException">不在 Unity 主线程（缺少 Unity 同步上下文）时抛出。</exception>
        public static void Initialize()
        {
            // 已注册过就直接返回，允许重复调用。
            if (IsMainThread)
                return;

            // 用同步上下文的类型判断身份：Unity 主线程独有 UnitySynchronizationContext。
            // 比「猜线程名」或「依赖某个 Unity API 不抛异常」可靠得多。
            if (SynchronizationContext.Current?.GetType().FullName != "UnityEngine.UnitySynchronizationContext")
                throw new InvalidOperationException(
                    "MainThread.Initialize must be called on the Unity main thread with its synchronization context.");

            RegisterCurrentThread();
        }

        /// <summary>把当前线程登记为主线程，并用 CAS 保证不会登记第二次。</summary>
        private static void RegisterCurrentThread()
        {
            var currentThreadId = Environment.CurrentManagedThreadId;

            // 只有从 0 变成目标 Id 的那一次算成功；返回非 0 说明已经被别人抢先注册。
            var mainThreadId = Interlocked.CompareExchange(ref _mainThreadId, currentThreadId, 0);

            // 已注册却不是当前线程 —— 说明有人在不同线程上重复初始化，属于严重错误。
            if (mainThreadId != 0 && mainThreadId != currentThreadId)
                throw new InvalidOperationException("The Unity main thread has already been registered by another thread.");
        }

        /// <summary>
        /// 运行时自动初始化。SubsystemRegistration 是最早的阶段，早于任何场景加载，
        /// 保证框架代码第一帧就能安全 Post。
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InitializeRuntime()
        {
            RegisterCurrentThread();

            // 兜底泵：即使内核 Tick 没跑起来（例如编辑器暂停），队列也会被定期消费。
            Application.onBeforeRender += Pump;
        }

        /// <summary>把委托排入主线程队列。可从任意线程调用，立即返回。</summary>
        public static void Post(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            Queue.Enqueue(action);
        }

        /// <summary>切回主线程执行一个异步函数，并把结果回传给调用方。</summary>
        /// <returns>代表该异步操作完成的任务。</returns>
        public static Task<T> RunAsync<T>(Func<Task<T>> function)
        {
            if (function == null)
                throw new ArgumentNullException(nameof(function));

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 真正的执行发生在 pump 时的主线程上下文中，async 委托会在主线程的同步上下文里续跑。
            Post(async () =>
            {
                try
                {
                    completion.SetResult(await function());
                }
                catch (Exception exception)
                {
                    // 异常必须转交给任务，否则会在 pumps 里被吞掉，调用方永远等不到结果。
                    completion.SetException(exception);
                }
            });
            return completion.Task;
        }

        /// <summary>切回主线程执行一个同步函数，支持取消。</summary>
        /// <param name="function">要在主线程执行的逻辑，通常是 Unity API 调用。</param>
        /// <param name="cancellationToken">取消令牌。排队期间取消则委托直接丢弃，不执行。</param>
        public static Task<T> RunAsync<T>(Func<T> function, CancellationToken cancellationToken = default)
        {
            if (function == null)
                throw new ArgumentNullException(nameof(function));

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 入队前就已取消，没必要占用队列。
            if (cancellationToken.IsCancellationRequested)
            {
                completion.SetCanceled();
                return completion.Task;
            }

            // 取消时立刻让任务进入取消态，即使委托还躺在队列里没被执行。
            var registration = cancellationToken.Register(() => completion.TrySetCanceled());
            Post(() =>
            {
                // 已经因取消而完成，直接放弃执行并解绑，避免执行无用逻辑。
                if (completion.Task.IsCompleted)
                {
                    registration.Dispose();
                    return;
                }

                try
                {
                    // 再检查一次：注册与出队之间可能刚好被取消。
                    cancellationToken.ThrowIfCancellationRequested();
                    completion.TrySetResult(function());
                }
                catch (OperationCanceledException)
                {
                    completion.TrySetCanceled();
                }
                catch (Exception exception)
                {
                    // 用 Try 系列：极端情况下取消已抢先完成，这里不应再抛「已设置结果」异常。
                    completion.TrySetException(exception);
                }
                finally
                {
                    // 无论成败都必须解绑，否则取消源会一直持有此闭包。
                    registration.Dispose();
                }
            });
            return completion.Task;
        }

        /// <summary>消费队列中所有待执行委托。必须在主线程调用。</summary>
        public static void Pump()
        {
            // 兜底泵挂在 onBeforeRender 上，理论上总在主线程；显式校验防止误用。
            if (!IsMainThread)
                throw new InvalidOperationException("MainThread.Pump must be called on the registered Unity main thread.");

            while (Queue.TryDequeue(out var action))
            {
                try
                {
                    // 执行期间可能有新委托入队，while 会顺带处理掉，减少一帧的延迟。
                    action();
                }
                catch (Exception exception)
                {
                    // 单个委托失败不阻断后续委托，否则一个异常会卡死整个队列。
                    Debug.LogException(exception);
                }
            }
        }
    }
}
