using Snapshot.Protocol.Abstractions;

namespace Snapshot.Playwright.Rendering;

internal static class BrowserOperation
{
    internal static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);

    internal static async Task WaitAsync(Task operation, CancellationToken cancellationToken)
    {
        try
        {
            await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ObserveFailure(operation);
            throw;
        }
    }

    internal static async Task<T> WaitAsync<T>(Task<T> operation, CancellationToken cancellationToken)
    {
        try
        {
            return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ObserveFailure(operation);
            throw;
        }
    }

    internal static async Task<T> WaitAsync<T>(Task<T> operation, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await operation.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ObserveFailure(operation);
            throw;
        }
    }

    internal static async Task CloseAsync(Func<Task> close, ISnapshotLogger logger, string resource)
    {
        Task? closing = null;
        try
        {
            closing = close();
            await closing.WaitAsync(CleanupTimeout).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (closing is not null) ObserveFailure(closing);
            logger.Log(new SnapshotLogEntry(SnapshotLogLevel.Warning, $"Cleanup of {resource} failed or exceeded its budget: {exception.Message}", exception));
        }
    }

    // Playwright's transport operations do not accept CancellationToken. Once a caller
    // stops waiting, a late transport failure still needs to be observed.
    internal static void ObserveFailure(Task operation) => _ = operation.ContinueWith(
        static task => _ = task.Exception,
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}
