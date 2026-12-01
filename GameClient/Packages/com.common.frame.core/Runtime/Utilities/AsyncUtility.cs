#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    /// <summary>
    /// 异步工具。核心解决一个问题：让「不可取消的三方异步操作」也能响应取消令牌。
    /// </summary>
    /// <remarks>
    /// .NET 的 <see cref="Task"/> 一旦启动就无法从外部终止，常见的 <c>Task.WhenAny(task, Task.Delay(..., token))</c>
    /// 写法会让被放弃的任务继续在后台跑。这里的做法是另起一个 <see cref="TaskCompletionSource{TResult}"/>，
    /// 由取消令牌直接把结果通道「掐断」，调用方立刻拿到取消异常，原任务自然结束即可。
    /// </remarks>
    public static class AsyncUtility
    {
        /// <summary>把任务包装成可取消版本，返回结果。</summary>
        /// <typeparam name="T">结果类型。</typeparam>
        /// <param name="task">原始任务。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>原任务的结果；若期间被取消，则抛出 <see cref="OperationCanceledException"/>。</returns>
        public static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
        {
            // 已经完成的任务无需包装：直接 await 拿到结果或异常，省一次分配。
            if (task.IsCompleted)
                return await task;

            // RunContinuationsAsynchronously：让后续代码走线程池而不是在 SetResult 的调用栈上同步执行，
            // 避免原任务的完成线程被我们的续体长时间占用（经典死锁来源）。
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            // using 保证无论从哪条路径退出，注册都会被解除，防止取消源长期持有回调造成泄漏。
            using (cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken)))
            {
                // ExecuteSynchronously：原任务完成的瞬间就地转移结果，少一次线程调度。
                // 忽略返回的 Task：结果已经通过 completion 传递，这个续体不会抛异常。
                _ = task.ContinueWith(completed =>
                {
                    // 三种终态分别转译到 completion 上。
                    if (completed.IsCanceled)
                        completion.TrySetCanceled();
                    else if (completed.IsFaulted)
                        completion.TrySetException(completed.Exception!.InnerExceptions);
                    else
                        completion.TrySetResult(completed.Result);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                // 这里 await 的是 completion 而非原 task —— 所以取消能立刻生效。
                return await completion.Task;
            }
        }

        /// <summary>把无返回值的任务包装成可取消版本。</summary>
        /// <param name="task">原始任务。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        public static async Task WithCancellation(Task task, CancellationToken cancellationToken)
        {
            // 同上，已完成的任务走快速路径。
            if (task.IsCompleted)
            {
                await task;
                return;
            }

            // 无返回值版本用 bool 占位，仅为复用 TaskCompletionSource 的完成/取消/异常语义。
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken)))
            {
                _ = task.ContinueWith(completed =>
                {
                    if (completed.IsCanceled)
                        completion.TrySetCanceled();
                    else if (completed.IsFaulted)
                        completion.TrySetException(completed.Exception!.InnerExceptions);
                    else
                        completion.TrySetResult(true);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                await completion.Task;
            }
        }
    }
}
