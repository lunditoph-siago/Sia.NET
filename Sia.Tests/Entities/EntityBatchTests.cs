namespace Sia.Tests.Entities;

public class EntityBatchTests
{
    [Fact]
    public void AddComponentToAll_PreservesIdentityAndRowValuesOnRoundTrip()
    {
        using var world = new World();
        var source = world.GetArrayHost<HList<int, EmptyHList>>();
        var target = world.GetArrayHost<HList<long, HList<int, EmptyHList>>>();
        Entity[] rows = [
            source.Create(HList.From(10)),
            source.Create(HList.From(20)),
            source.Create(HList.From(30))
        ];
        var occupant = target.Create(HList.From(99L, -1));
        Entity[] all = [occupant, .. rows];
        var ids = all.Select(entity => entity.Id).ToArray();
        long[] values = [long.MinValue, 0, long.MaxValue];

        Assert.Throws<ArgumentException>("values", () => source.AddComponentToAll(values.AsSpan(0, 2)));
        Assert.Equal(rows, source);
        Assert.Equal(occupant, Assert.Single(target));
        Assert.All(rows, entity => Assert.Same(source, entity.Host));
        Assert.Same(target, occupant.Host);

        source.AddComponentToAll(values);
        Assert.Empty(source);
        Assert.Equal(all, target);
        Assert.Equal(values, rows.Select(entity => entity.Get<long>()));
        Assert.Equal((99L, -1), (occupant.Get<long>(), occupant.Get<int>()));

        target.RemoveHeadComponentFromAll();
        Assert.Empty(target);
        Assert.Equal(4, world.Count);
        Assert.Equal(ids, source.Select(entity => entity.Id));
        Assert.Equal([-1, 10, 20, 30], all.Select(entity => entity.Get<int>()));
        Assert.All(all, entity => {
            Assert.Same(source, entity.Host);
            Assert.False(entity.Contains<long>());
        });
    }

    [Fact]
    public void TryAddAll_RejectsStaleSnapshotsBeforeMovingCurrentRows()
    {
        using var world = new World();
        using var other = new World();
        var source = world.GetArrayHost<HList<int, EmptyHList>>();
        var target = world.GetArrayHost<HList<long, HList<int, EmptyHList>>>();
        var first = source.Create(HList.From(10));
        var removed = source.Create(HList.From(20));
        var removedSlot = removed.Slot;
        Entity[] stale = [first, removed];
        removed.Destroy();
        var replacement = source.Create(HList.From(30));
        Entity[] current = [first, replacement];
        other.Create(HList.From(0));
        var foreign = other.Create(HList.From(40));

        Assert.Equal(removedSlot, replacement.Slot);
        Assert.Equal(removedSlot, foreign.Slot);
        Assert.False(source.TryAddAll(stale, 42L));
        Assert.False(source.TryAddAll([first, foreign], 42L));
        Assert.False(source.TryAddAll([replacement, first], 42L));
        Assert.Equal(current, source);
        Assert.Empty(target);
        Assert.Equal([10, 30], current.Select(entity => entity.Get<int>()));

        Assert.True(source.TryAddAll(current, 42L));
        Assert.All(current, entity => Assert.Equal(42L, entity.Get<long>()));
        Assert.False(target.TryRemoveAll<long>(stale));
        Assert.Equal(current, target);
        Assert.All(current, entity => Assert.Equal(42L, entity.Get<long>()));
        Assert.Empty(source);

        Assert.True(target.TryRemoveAll<long>(current));
        Assert.Equal(current, source);
        Assert.Empty(target);
        Assert.False(removed.IsValid);
        Assert.Equal([10, 30], current.Select(entity => entity.Get<int>()));
        Assert.Equal(40, foreign.Get<int>());
        Assert.Same(other, foreign.Host.World);
    }

    [Fact]
    public void CreateMany_SnapshotsOverlappingNativeRowsBeforeCallbacks()
    {
        using var world = new World();
        var host = world.GetUnmanagedArrayHost<HList<int, EmptyHList>>();
        for (var i = 1; i <= 8; ++i) {
            host.Create(HList.From(i));
        }
        var third = host.GetEntity(2);
        var created = new List<int>();
        host.OnEntityCreated += entity => {
            created.Add(entity.Get<int>());
            if (created.Count == 1) third.Get<int>() = -3;
        };

        host.CreateMany(host.InnerHost.Buffer.AsSpan().Slice(1, 2));

        Assert.Equal([2, 3], created);
        Assert.Equal(-3, third.Get<int>());
        Assert.Equal(2, host.GetEntity(8).Get<int>());
        Assert.Equal(3, host.GetEntity(9).Get<int>());
        Assert.Equal(10, host.Count);
        Assert.Equal(10, world.Count);
    }

    [Fact]
    public void Add_ExcludesMatchesCreatedDuringDispatch()
    {
        using var world = new World();
        var first = world.Create(HList.From(1));
        var second = world.Create(HList.From(2, true));
        world.GetArrayHost<HList<int, HList<float, EmptyHList>>>();
        world.GetArrayHost<HList<int, HList<double, EmptyHList>>>();
        world.GetArrayHost<HList<int, HList<string, EmptyHList>>>();
        var query = world.Query(Matchers.Of<int>());
        Assert.Equal(5, query.Hosts.Count);

        Entity late = default;
        var events = new List<(Entity Target, string Operation)>();
        world.Dispatcher.Listen((Entity entity, in WorldEvents.Add<long> _) => {
            events.Add((entity, "add"));
            if (entity == first) {
                world.Dispatcher.RunAfterSend(() => late = world.Create(HList.From(3, false)));
            }
            return false;
        });
        world.Dispatcher.Listen((Entity entity, in WorldEvents.Set<long> _) => {
            events.Add((entity, "set"));
            return false;
        });
        world.Dispatcher.Listen((Entity entity, in WorldEvents.Remove<long> _) => {
            events.Add((entity, "remove"));
            return false;
        });

        query.Add(17L);
        Assert.Equal([(first, "add"), (first, "set"), (second, "add"), (second, "set")], events);
        Assert.Equal(17L, first.Get<long>());
        Assert.Equal(17L, second.Get<long>());
        Assert.Equal(3, late.Get<int>());
        Assert.False(late.Contains<long>());
        Assert.Equal(3, query.Count);

        events.Clear();
        query.Remove<long>();
        Assert.Equal([(first, "remove"), (second, "remove")], events);
        Assert.False(first.Contains<long>());
        Assert.False(second.Contains<long>());
        Assert.False(late.Contains<long>());
        Assert.Equal(3, query.Count);
    }
}
