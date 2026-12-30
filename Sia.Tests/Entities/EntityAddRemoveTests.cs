namespace Sia.Tests.Entities;

public class EntityAddRemoveTests
{
    private record struct Position(float X, float Y);
    private record struct Velocity(float X, float Y);
    private record struct Tag;

    private sealed class TrackingHost<T> : ArrayEntityHost<T> where T : struct, IHList
    {
        public int AddCalls;
        public int RemoveCalls;

        public override void Add<TComponent>(Entity entity, in TComponent value)
        {
            AddCalls++;
            base.Add(entity, value);
        }

        public override void Remove<TComponent>(Entity entity, out bool success)
        {
            RemoveCalls++;
            base.Remove<TComponent>(entity, out success);
        }
    }

    [Fact]
    public void AddRemove_PreserveDerivedHostOverrides()
    {
        using var world = new World();
        var source = new TrackingHost<HList<Position, EmptyHList>>();
        var target = new TrackingHost<HList<Velocity, HList<Position, EmptyHList>>>();
        var host = world.AddHost(owner =>
            new WorldEntityHost<HList<Position, EmptyHList>, ArrayEntityHost<HList<Position, EmptyHList>>>(owner, source));
        world.AddHost(owner =>
            new WorldEntityHost<HList<Velocity, HList<Position, EmptyHList>>, ArrayEntityHost<HList<Velocity, HList<Position, EmptyHList>>>>(owner, target));
        var entity = host.Create(HList.From(new Position(1, 2)));

        entity.Add(new Velocity(3, 4));
        Assert.Equal(1, source.AddCalls);
        Assert.Equal(new Velocity(3, 4), entity.Get<Velocity>());

        entity.Remove<Velocity>();
        Assert.Equal(1, target.RemoveCalls);
        Assert.False(entity.Contains<Velocity>());
        Assert.Equal(new Position(1, 2), entity.Get<Position>());
    }

    [Fact]
    public void Add_DispatchesSetAfterDeferredListenerRegistration()
    {
        using var world = new World();
        var entity = world.Create(HList.From(new Position(1, 2)));
        var events = new List<string>();
        world.Dispatcher.Listen<WorldEvents.Add<Velocity>>((Entity target, in WorldEvents.Add<Velocity> _) => {
            Assert.Equal(entity, target);
            Assert.Equal(new Velocity(3, 4), target.Get<Velocity>());
            events.Add("add");
            world.Dispatcher.RunAfterSend(() => world.Dispatcher.Listen<WorldEvents.Set<Velocity>>(OnSet));
            return false;
        });

        entity.Add(new Velocity(3, 4));

        Assert.Equal(["add", "set"], events);

        bool OnSet(Entity target, in WorldEvents.Set<Velocity> _)
        {
            Assert.Equal(entity, target);
            events.Add("set");
            return false;
        }
    }

    private sealed class Creator(World world) : IGenericStructHandler<IHList>
    {
        public Entity? Result;
        public void Handle<T>(in T value) where T : struct, IHList
            => Result = world.Create(value);
    }

    [Fact]
    public void Remove_PreservesNeighborsDuringMiddleAndHeadRemoval()
    {
        using var world = new World();
        var first = world.Create(HList.From(new Tag(), new Velocity(3, 4), new Position(1, 2)));

        first.Remove<Velocity>();
        Assert.False(first.Contains<Velocity>());
        Assert.True(first.Contains<Tag>());
        Assert.Equal(new Position(1, 2), first.Get<Position>());

        var creator = new Creator(world);
        new DynBundle().Add(new Position(3, 4)).Add(new Tag()).ToHList(creator);
        var middle = creator.Result
            ?? throw new InvalidOperationException("Dynamic bundle did not create an entity.");
        var last = world.Create(HList.From(new Tag(), new Position(5, 6)));
        first.Remove<Tag>();
        Assert.False(first.Contains<Tag>());
        Assert.Equal(new Position(1, 2), first.Get<Position>());
        Assert.True(middle.Contains<Tag>());
        Assert.Equal(new Position(3, 4), middle.Get<Position>());
        Assert.True(last.Contains<Tag>());
        Assert.Equal(new Position(5, 6), last.Get<Position>());

        Assert.Equal(0, last.Slot);
        Assert.Equal(1, middle.Slot);
        middle.Remove<Tag>();
        Assert.False(middle.Contains<Tag>());
        Assert.Equal(new Position(3, 4), middle.Get<Position>());
        Assert.True(last.Contains<Tag>());
        Assert.Equal(new Position(5, 6), last.Get<Position>());
    }

    [Fact]
    public void AddRemove_PreservesIdentityAndDataAcrossDifferentHostSlots()
    {
        using var world = new World();
        var entity = world.Create(HList.From(new Position(1, 2)));
        var occupant = world.Create(HList.From(new Position(3, 4)));
        var copy = entity;
        var entities = new HashSet<Entity> { entity };
        var hashCode = entity.GetHashCode();

        occupant.Add(new Velocity(9, 9));
        Assert.Equal(new Position(1, 2), entity.Get<Position>());
        Assert.False(entity.Contains<Velocity>());
        Assert.Equal(new Position(3, 4), occupant.Get<Position>());
        Assert.Equal(new Velocity(9, 9), occupant.Get<Velocity>());

        entity.Add(new Velocity(7, 7));
        Assert.Contains(copy, entities);
        Assert.Equal(new Position(1, 2), copy.Get<Position>());
        Assert.Equal(new Velocity(7, 7), copy.Get<Velocity>());
        Assert.Equal(new Position(3, 4), occupant.Get<Position>());
        Assert.Equal(new Velocity(9, 9), occupant.Get<Velocity>());

        entity.Remove<Velocity>();
        Assert.False(entity.Contains<Velocity>());
        Assert.Equal(copy, entity);
        Assert.Equal(hashCode, entity.GetHashCode());
        Assert.Contains(copy, entities);
        Assert.Equal(new Position(1, 2), entity.Get<Position>());
    }

    [Fact]
    public void Add_RejectsReboundDerivedStorageBeforeWithdrawingTheSource()
    {
        using var other = new World();
        using var world = new World();
        var entity = world.Create(HList.From(7));
        var source = entity.Host;
        var storage = new TrackingHost<HList<long, HList<int, EmptyHList>>>();
        var target = world.AddHost(owner =>
            new WorldEntityHost<HList<long, HList<int, EmptyHList>>, ArrayEntityHost<HList<long, HList<int, EmptyHList>>>>(owner, storage));
        IEntityHost inner = target.InnerHost;
        inner.OnInitialize(other);
        Assert.Throws<InvalidOperationException>(() => entity.Add(42L));
        Assert.Equal(entity, Assert.Single(source));
        Assert.Equal(0, entity.Slot);
        Assert.Equal(7, entity.Get<int>());
        Assert.Empty(target);
        Assert.Equal(1, world.Count);

        inner.OnInitialize(world);
        entity.Add(42L);
        Assert.Same(target, entity.Host);
        Assert.Equal(7, entity.Get<int>());
        Assert.Equal(42L, entity.Get<long>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_PreservesTheSourceAndAllowsRetryWhenTheDestinationChangesWorld(bool native)
    {
        using var other = new World();
        using var world = new World();
        var entity = native ? world.CreateUnmanaged(HList.From(7)) : world.Create(HList.From(7));
        var source = Assert.IsAssignableFrom<IReactiveEntityHost>(entity.Host);
        EntityMigrationHandler rebind = (_, _) => DestinationStorage().OnInitialize(other);

        // The first move creates the destination. Later moves reuse its storage.
        AssertRejectedAndRetry(duringMove: true);
        entity.Remove<long>();
        AssertRejectedAndRetry(duringMove: false);
        entity.Remove<long>();
        AssertRejectedAndRetry(duringMove: true);
        entity.Destroy();
        Assert.Equal(0, world.Count);

        IEntityHost DestinationStorage()
            => native ? world.GetUnmanagedArrayHost<HList<long, HList<int, EmptyHList>>>().InnerHost
                : world.GetArrayHost<HList<long, HList<int, EmptyHList>>>().InnerHost;

        void AssertRejectedAndRetry(bool duringMove)
        {
            if (duringMove) source.OnEntityMovedOut += rebind;
            else DestinationStorage().OnInitialize(other);

            try {
                Assert.Throws<InvalidOperationException>(() => entity.Add(42L));
                Assert.Same(source, entity.Host);
                Assert.Equal(0, entity.Slot);
                Assert.Equal(entity, Assert.Single(source));
                Assert.Equal(1, world.Count);
                Assert.Equal(7, entity.Get<int>());
                Assert.Same(other, DestinationStorage().World);
                Assert.Empty(DestinationStorage());
            }
            finally {
                if (duringMove) source.OnEntityMovedOut -= rebind;
                DestinationStorage().OnInitialize(world);
            }

            entity.Add(42L);
            Assert.Equal(42L, entity.Get<long>());
            Assert.Equal(7, entity.Get<int>());
        }
    }
}
