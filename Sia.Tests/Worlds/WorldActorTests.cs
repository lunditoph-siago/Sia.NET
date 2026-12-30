namespace Sia.Tests.Worlds;

public class WorldActorTests
{
    [Fact]
    public void Run_RejectsPendingMessagesAfterFailure()
    {
        using var world = new World();
        using var actor = new WorldActor(world);
        var failure = new InvalidOperationException("message failed");
        var executed = new List<string>();
        var rejected = new List<Exception>();
        actor.Post(new Message(() => executed.Add("first")));
        actor.Post(new Message(() => throw failure));
        var pending = new Message(() => executed.Add("pending"), rejected.Add);
        actor.Post(pending);
        actor.Complete();

        actor.Run();

        Assert.True(actor.IsCompleted);
        Assert.Equal(["first"], executed);
        Assert.Same(failure, Assert.Single(rejected));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(actor.ThrowIfFailed));
        Assert.Throws<ObjectDisposedException>(() => actor.Post(pending));
    }

    [Fact]
    public async Task Complete_DrainsQueuedWorkAfterAsyncResume()
    {
        using var firstWorld = new World();
        using var secondWorld = new World();
        var timeout = TimeSpan.FromSeconds(5);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailCount = 0;
        var runtime = new ActorRuntime(workerCount: 1, batchSize: 1);
        try {
            using var first = runtime.CreateActor(firstWorld);
            using var second = runtime.CreateActor(secondWorld);
            first.Post(new PausedMessage(started, resume.Task));
            await started.Task.WaitAsync(timeout);

            var tail = new Message(() => Interlocked.Increment(ref tailCount));
            first.Post(tail);
            first.Complete();
            second.Post(new Message(progressed.SetResult));
            await progressed.Task.WaitAsync(timeout);

            Assert.False(first.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref tailCount));
            Assert.Throws<ObjectDisposedException>(() => first.Post(tail));

            resume.SetResult();
            Assert.True(await BlockingTask.Run(() => first.WaitForCompletion(timeout)));
            first.ThrowIfFailed();
            Assert.Equal(1, tailCount);
        }
        finally {
            resume.TrySetResult();
            await BlockingTask.Run(runtime.Dispose);
        }
    }

    private sealed class Message(Action execute, Action<Exception>? reject = null) : IWorldMessage
    {
        public void Execute(in WorldContext context) => execute();
        public void Reject(Exception error) => reject?.Invoke(error);
    }

    private sealed class PausedMessage(TaskCompletionSource started, Task resume) : IAsyncWorldMessage
    {
        public Task ExecuteAsync(in WorldContext context)
        {
            started.SetResult();
            return resume;
        }

        public void Execute(in WorldContext context) => throw new InvalidOperationException("Expected async execution.");
    }
}
