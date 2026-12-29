namespace Sia.Tests.Worlds;

public class WorldCommandQueueTests
{
    private readonly record struct Command(Action<Entity> Run) : ICommand
    {
        public void Execute(World world, Entity target) => Run(target);
    }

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
        queue.Enqueue(CommandRequest.Create(target, new Command(static entity => entity.Get<int>()++)));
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
}
