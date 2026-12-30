namespace Sia.Tests;

// Keep synchronous waits off the pool that runs the producer and async continuations.
internal static class BlockingTask
{
    private static readonly TaskFactory s_factory = new(
        CancellationToken.None, TaskCreationOptions.LongRunning, TaskContinuationOptions.None, TaskScheduler.Default);

    public static Task Run(Action action) => s_factory.StartNew(action);

    public static Task<T> Run<T>(Func<T> action) => s_factory.StartNew(action);
}
