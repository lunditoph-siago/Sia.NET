namespace Sia.Tests.Events;

public sealed class OwnedEventTests
{
    private readonly record struct Ping : IEvent;
    private readonly record struct Pong : IEvent;

    private sealed class PairSink(Action ping, Action pong) : IEventSink<Entity, Ping>, IEventSink<Entity, Pong>
    {
        public void OnEvent(Entity target, in Ping e) => ping();
        public void OnEvent(Entity target, in Pong e) => pong();
    }

    private sealed class Sink(Action<Entity> action) : IEventSink<Entity, Ping>
    {
        public void OnEvent(Entity target, in Ping e) => action(target);
    }

    private sealed class Observer(Action<Entity> action) : IEventListener<Entity>
    {
        public bool OnEvent<TEvent>(Entity target, in TEvent e) where TEvent : IEvent
        {
            if (typeof(TEvent) == typeof(Ping))
                action(target);
            return false;
        }
    }

    private sealed class VersionCallbacksHost : ArrayEntityHost<HList<int, EmptyHList>>, IEntityHost
    {
        public Action? ReadingVersion { get; set; }
        public int SlotReads { get; private set; }

        int IEntityHost.Version
        {
            get
            {
                var version = Version;
                ReadingVersion?.Invoke();
                return version;
            }
        }

        Entity IEntityHost.GetEntity(int slot)
        {
            SlotReads++;
            return GetEntity(slot);
        }
    }

    [Fact]
    public void Dispatch_RoutesDeclaredTypesToTheOwnerInObserverOrder()
    {
        using var world = new World();
        var entity = world.Create(HList.From(1));
        var trace = new List<string>();
        world.Dispatcher.Listen<WorldEvents.Set<int>>((Entity _, in WorldEvents.Set<int> _) => {
            trace.Add("set");
            return false;
        });
        world.Dispatcher.AttachEventSink(entity, new PairSink(() => {
            trace.Add("ping");
            Assert.True(world.Dispatcher.IsSending);
            Assert.Throws<InvalidOperationException>(() => world.Dispatcher.UnlistenAll(entity));
            world.Dispatcher.RunAfterSend(() => trace.Add("after"));
        }, () => trace.Add("pong")));

        world.Send(entity, new Pong());
        world.Send(entity, WorldEvents.Set<int>.Instance);
        world.Send(entity, new Ping());
        Assert.Equal(["pong", "set", "ping", "after"], trace);

        trace.Clear();
        world.Dispatcher.Listen(new Observer(_ => trace.Add("global")));
        world.Dispatcher.Listen<Ping>((Entity _, in Ping _) => {
            trace.Add("type");
            return false;
        });
        world.Dispatcher.Listen(entity, new Observer(_ => trace.Add("target")));
        IEventSender<Entity, IEvent> sender = world.Dispatcher;
        sender.Send(entity, new Ping());
        Assert.Equal(["global", "type", "ping", "target", "after"], trace);
    }

    [Fact]
    public void EventSink_FollowsOnlyTheLiveEntityInItsOwnWorld()
    {
        using var world = new World();
        using var other = new World();
        var first = world.Create(HList.From(0));
        var entity = world.Create(HList.From(1));
        var calls = 0;
        var sink = new Sink(_ => calls++);
        Assert.Throws<ArgumentException>(() => other.Dispatcher.AttachEventSink(entity, sink));
        Assert.Throws<ArgumentException>("target", () => other.Send(entity, new Ping()));
        world.Dispatcher.AttachEventSink(entity, sink);
        Assert.Throws<ArgumentException>("target", () => other.Dispatcher.Send(entity, new Ping()));
        Assert.Equal(0, calls);

        first.Destroy();
        world.Send(entity, new Ping());
        Assert.Equal(1, calls);

        entity.Destroy();
        var recycled = world.Create(HList.From(2));
        world.Send(recycled, new Ping());
        world.Dispatcher.Send(entity, new Ping());
        Assert.Equal(1, calls);
        Assert.Throws<ObjectDisposedException>(() => world.Dispatcher.AttachEventSink(entity, sink));

        var targets = new List<Entity>();
        world.Dispatcher.AttachEventSink(recycled, new Sink(targets.Add));
        world.Dispatcher.UnlistenAll(entity);
        world.Send(recycled, new Ping());
        Assert.Equal(recycled, Assert.Single(targets));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void UnlistenAllAndClear_DetachEventSinks()
    {
        using var world = new World();
        var a = world.Create(HList.From(1));
        var b = world.Create(HList.From(2));
        var targets = new List<Entity>();
        var sink = new Sink(targets.Add);
        world.Dispatcher.AttachEventSink(a, sink);
        world.Dispatcher.AttachEventSink(b, sink);
        Assert.Throws<InvalidOperationException>(() => world.Dispatcher.AttachEventSink(a, sink));

        world.Dispatcher.UnlistenAll(a);
        world.Send(a, new Ping());
        world.Send(b, new Ping());
        Assert.Equal(b, Assert.Single(targets));

        world.Dispatcher.Clear();
        world.Send(b, new Ping());
        Assert.Equal(b, Assert.Single(targets));

        world.Dispatcher.AttachEventSink(b, sink);
        world.Send(b, new Ping());
        Assert.Equal([b, b], targets);
    }

    [Fact]
    public void EventSinkFailure_UnwindsDispatchAndRunsDeferredWork()
    {
        using var world = new World();
        var entity = world.Create(HList.From(1));
        var deferred = false;
        world.Dispatcher.AttachEventSink(entity, new Sink(_ => {
            world.Dispatcher.RunAfterSend(() => deferred = true);
            throw new InvalidOperationException("owner failed");
        }));
        Assert.Throws<InvalidOperationException>(() => world.Send(entity, new Ping()));
        Assert.True(deferred);
        Assert.False(world.Dispatcher.IsSending);
        world.Dispatcher.UnlistenAll(entity);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ClosingHost_PreservesSubscriptionsWhenVersionReadMigratesEntity(int migrationRead)
    {
        using var world = new World();
        var source = world.AcquireHost<HList<int, EmptyHList>, VersionCallbacksHost>();
        var destination = world.GetArrayHost<HList<int, EmptyHList>>();
        var data = HList.From(17);
        var entity = source.Create(data);
        var trace = new List<string>();
        world.Dispatcher.AttachEventSink(entity, new Sink(_ => trace.Add("owner")));
        world.Dispatcher.Listen(entity, new Observer(_ => trace.Add("target")));

        var versionReads = 0;
        source.InnerHost.ReadingVersion = () => {
            if (++versionReads != migrationRead) return;
            source.MoveOut(entity, destination);
            destination.MoveIn(entity, data, source);
        };

        source.Dispose();

        Assert.Same(destination, entity.Host);
        Assert.Equal(0, entity.Slot);
        Assert.Equal(17, entity.Get<int>());
        Assert.Equal(1, world.Count);
        world.Send(entity, new Ping());
        Assert.Equal(["owner", "target"], trace);
        Assert.Equal(migrationRead - 1, source.InnerHost.SlotReads);
    }
}
