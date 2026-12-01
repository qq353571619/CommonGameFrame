#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    public static class AsyncUtility
    {
        public static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
                return await task;

            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken)))
            {
                _ = task.ContinueWith(completed =>
                {
                    if (completed.IsCanceled)
                        completion.TrySetCanceled();
                    else if (completed.IsFaulted)
                        completion.TrySetException(completed.Exception!.InnerExceptions);
                    else
                        completion.TrySetResult(completed.Result);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return await completion.Task;
            }
        }

        public static async Task WithCancellation(Task task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
            {
                await task;
                return;
            }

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
