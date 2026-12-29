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
