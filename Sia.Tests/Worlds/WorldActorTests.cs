namespace Sia.Tests.Worlds;

public class WorldActorTests
{
    private sealed class Cleanup(Action<World> cleanup) : IAddon
    {
        public void OnUninitialize(World world) => cleanup(world);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteAndDispose_RunsCleanupAsTheCompletedActorAndRestoresTheCaller(bool pooled)
    {
        using var parent = new World();
        using var child = new World();
        using var runtime = pooled ? new ActorRuntime(workerCount: 1) : null;
        var cleaned = 0;
        var failure = new InvalidOperationException("cleanup");
        child.AddAddon(() => new Cleanup(world => {
            world.EnsureOwnerThread();
            Assert.False(world.RemoveAddon<Cleanup>());
            Assert.Throws<ObjectDisposedException>(() => world.AddAddon(() => new Cleanup(_ => {})));
            cleaned++;
            throw failure;
        }));
        using var actor = runtime?.CreateActor(child) ?? new WorldActor(child);
        actor.Complete();
        if (!pooled) {
            var thread = new Thread(() => actor.Run()) { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.True(actor.WaitForCompletion(TimeSpan.FromSeconds(5)));
        Assert.Throws<InvalidOperationException>(child.EnsureOwnerThread);

        using var caller = new WorldActor(parent);
        caller.Post(new Message(() => {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(
                () => actor.CompleteAndDispose(TimeSpan.FromSeconds(5))));
            Assert.True(caller.IsOwnerThread);
            Assert.False(actor.IsOwnerThread);
            Assert.True(child.IsDisposed);
            Assert.Throws<InvalidOperationException>(child.EnsureOwnerThread);
            child.Dispose();
        }));
        caller.Complete();
        caller.Run();
        caller.ThrowIfFailed();
        Assert.False(caller.IsOwnerThread);
        Assert.Throws<InvalidOperationException>(parent.EnsureOwnerThread);
        Assert.Equal(1, cleaned);
    }

    [Fact]
    public void CompleteAndDispose_RejectsConcurrentCleanupFromAnotherThread()
    {
        using var world = new World();
        var host = world.GetArrayHost<EmptyHList>();
        var entity = host.Create();
        var cleanups = 0;
        world.AddAddon(() => new Cleanup(w => {
            w.EnsureOwnerThread();
            cleanups++;
        }));
        world.OnEntityHostRemoved += _ => {
            Exception? clear = null, release = null, detach = null;
            var other = new Thread(() => {
                clear = Record.Exception(world.ClearAddons);
                release = Record.Exception(host.Dispose);
                detach = Record.Exception(() => world.Dispatcher.UnlistenAll(entity));
            }) { IsBackground = true };
            other.Start();
            Assert.True(other.Join(TimeSpan.FromSeconds(5)));
            Assert.IsType<InvalidOperationException>(clear);
            Assert.IsType<InvalidOperationException>(release);
            Assert.IsType<InvalidOperationException>(detach);
            Assert.Equal(0, cleanups);
        };
        using var actor = new WorldActor(world);
        actor.Complete();
        actor.Run();
        actor.CompleteAndDispose(TimeSpan.FromSeconds(5));
        Assert.False(entity.IsValid);
        Assert.Equal(1, cleanups);
    }

    [Fact]
    public void CompleteAndDispose_CleanupDoesNotOccupyAnActorWorker()
    {
        using var world = new World();
        using var runtime = new ActorRuntime(workerCount: 1);
        world.AddAddon(() => new Cleanup(w => {
            w.EnsureOwnerThread();
            runtime.Dispose();
        }));
        using var actor = runtime.CreateActor(world);

        actor.CompleteAndDispose(TimeSpan.FromSeconds(5));

        Assert.True(world.IsDisposed);
        Assert.False(actor.IsOwnerThread);
    }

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
