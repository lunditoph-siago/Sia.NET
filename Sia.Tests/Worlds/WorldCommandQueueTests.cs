namespace Sia.Tests.Worlds;

public class WorldCommandQueueTests
{
    private readonly record struct Command(Action<Entity> Run) : ICommand
    {
        public void Execute(World world, Entity target) => Run(target);
    }

    private static CommandRequest Increment(Entity target)
        => CommandRequest.Create(target, new Command(static entity => entity.Get<int>()++));

    private sealed class CommandRecorder : IEventListener<Entity>
    {
        public List<int> Values { get; } = [];

        public bool OnEvent<TEvent>(Entity target, in TEvent e)
            where TEvent : IEvent
        {
            if (e is Command) Values.Add(target.Get<int>());
            return false;
        }
    }

    [Fact]
    public void Apply_LeavesLaterCommandsQueuedAfterFailure()
    {
        using var world = new World();
        var target = world.Create(HList.From(7));
        var recorder = new CommandRecorder();
        world.Dispatcher.Listen(recorder);
        var failure = new InvalidOperationException("command failed");
        var queue = world.Commands;
        queue.Enqueue(Increment(target));
        queue.Enqueue(new CommandRequest(target, new Command(_ => throw failure)));
        queue.Enqueue(CommandRequest.Create(target, new Command(static entity => entity.Destroy())));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => queue.Apply(world)));
        Assert.Equal(8, target.Get<int>());
        Assert.Equal([8], recorder.Values);
        Assert.Equal(1, queue.Count);

        Assert.Equal(1, queue.Apply(world));
        Assert.False(target.IsValid);
        Assert.Equal([8], recorder.Values);
        Assert.Equal(0, queue.Count);
        Assert.Equal(0, queue.Apply(world));
    }

    [Fact]
    public void Apply_RejectsOutsideExecutionAndDrainsOnTheActorThread()
    {
        using var world = new World();
        using var stage = SystemChain.Empty.CreateStage(world);
        var target = world.Create(HList.From(0));
        var recorder = new CommandRecorder();
        world.Dispatcher.Listen(recorder);
        var queue = world.Commands;
        using var actor = new WorldActor(world);
        try {
            Assert.Throws<InvalidOperationException>(() => stage.Tick());
            Assert.Equal(0, queue.Apply(world));
            queue.Enqueue(Increment(target));
            Assert.Throws<InvalidOperationException>(() => queue.Apply(world));
            Assert.Equal(1, queue.Count);
            Assert.Empty(recorder.Values);
            actor.PostTick(stage);
        }
        finally {
            actor.Complete();
            actor.Run();
        }

        actor.ThrowIfFailed();
        Assert.Equal([1], recorder.Values);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Apply_RejectsPendingWorkAfterDisposalWithoutConsumingIt()
    {
        var world = new World();
        var target = world.Create(HList.From(0));
        var queue = world.Commands;
        world.Dispose();

        Assert.Equal(0, queue.Apply(world));
        queue.Enqueue(Increment(target));
        Assert.Throws<ObjectDisposedException>(() => queue.Apply(world));
        Assert.Equal(1, queue.Count);
    }
}
