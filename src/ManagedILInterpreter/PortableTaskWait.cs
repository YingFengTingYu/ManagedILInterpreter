using System.Threading;
using System.Threading.Tasks;

namespace ManagedILInterpreter;

internal static class PortableTaskWait
{
    internal static Task WaitAsync(Task task, CancellationToken token)
    {
        if (task.IsCompleted || !token.CanBeCanceled) return task;
        return token.IsCancellationRequested ? Task.FromCanceled(token) : WithCancellation(task, token);
    }

    private static async Task WithCancellation(Task task, CancellationToken token)
    {
        var canceled = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (token.Register(() => canceled.TrySetResult(null)))
        {
            if (await Task.WhenAny(task, canceled.Task).ConfigureAwait(false) != task)
                token.ThrowIfCancellationRequested();
            await task.ConfigureAwait(false);
        }
    }
}
