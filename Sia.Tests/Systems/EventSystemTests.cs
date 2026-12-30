namespace Sia.Tests.Systems;

public class EventSystemTests
{
    private readonly record struct Score(int Value);

    private sealed class ScoreRecorder : ComponentEventSystemBase<Score>
    {
        public List<(Type Event, int Value)> Changes { get; } = [];

        protected override void HandleEvent<TEvent>(Entity entity, in Score snapshot, in TEvent e)
            => Changes.Add((typeof(TEvent), snapshot.Value));
    }

    [Fact]
    public void Execute_ResetsPreviousSnapshotAfterRemoval()
    {
        using var world = new World();
        var entity = world.Create();
        var system = new ScoreRecorder();
        using var stage = SystemChain.Empty.Add(() => system).CreateStage(world);

        entity.Add(new Score(10)).Set(new Score(20)).Remove<Score>().Add(new Score(-7));
        Assert.Empty(system.Changes);

        stage.Tick();
        Assert.Equal([
            (typeof(WorldEvents.Add<Score>), 10),
            (typeof(WorldEvents.Set<Score>), 10),
            (typeof(WorldEvents.Set<Score>), 10),
            (typeof(WorldEvents.Remove<Score>), 20),
            (typeof(WorldEvents.Add<Score>), -7),
            (typeof(WorldEvents.Set<Score>), -7)
        ], system.Changes);

        system.Changes.Clear();
        stage.Tick();
        Assert.Empty(system.Changes);
    }

    private readonly record struct Ping(int Value) : IEvent;
    private readonly record struct Pong(int Value) : IEvent;

    private sealed class PingRecorder(Exception failure) : EventSystemBase
    {
        public List<object> Calls { get; } = [];

        public override void Initialize(World world)
        {
            base.Initialize(world);
            RecordEvents<EventUnion<Ping, Pong>>();
        }

        protected override void HandleEvent<TEvent>(Entity entity, in TEvent e)
        {
            Calls.Add(e);
            if (e is Ping { Value: 1 }) {
                World.Send(entity, new Ping(3));
                throw failure;
            }
        }

        protected override void HandleException<TEvent>(Entity entity, in TEvent e, Exception exception)
            => Calls.Add(exception);
    }

    [Fact]
    public void Execute_DefersReentrantEventsAndContinuesAfterHandlerFailure()
    {
        using var world = new World();
        var entity = world.Create();
        var failure = new InvalidOperationException("handling ping");
        var system = new PingRecorder(failure);
        using var stage = SystemChain.Empty.Add(() => system).CreateStage(world);

        world.Send(entity, new Ping(1));
        world.Send(entity, new Pong(2));
        stage.Tick();
        Assert.Collection(system.Calls,
            call => Assert.Equal(new Ping(1), call),
            call => Assert.Same(failure, call),
            call => Assert.Equal(new Pong(2), call));

        system.Calls.Clear();
        stage.Tick();
        Assert.Equal(new Ping(3), Assert.Single(system.Calls));

        system.Calls.Clear();
        stage.Tick();
        Assert.Empty(system.Calls);
    }
}
