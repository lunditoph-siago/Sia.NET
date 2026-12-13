using Sia.Reactors;

namespace Sia.Tests.Reactors;

public class AggregatorTests
{
    private readonly record struct ObjectId(int Value);

    [Fact]
    public void EntitiesSharingASid_MergeIntoOneAggregation()
    {
        using var world = new World();
        world.AcquireAddon<Aggregator<ObjectId>>();

        world.Create(HList.From(Sid.From(new ObjectId(0))));
        world.Create(HList.From(Sid.From(new ObjectId(0))));

        Assert.Equal(1, world.Query(Matchers.Of<Aggregation<ObjectId>>()).Count);
    }

    [Fact]
    public void EntitiesWithDistinctSids_EachGetTheirOwnAggregation()
    {
        using var world = new World();
        world.AcquireAddon<Aggregator<ObjectId>>();

        world.Create(HList.From(Sid.From(new ObjectId(0))));
        world.Create(HList.From(Sid.From(new ObjectId(1))));

        Assert.Equal(2, world.Query(Matchers.Of<Aggregation<ObjectId>>()).Count);
    }

    [Fact]
    public void SettingSid_MovesTheEntityIntoTheNewAggregation()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        var entity = world.Create(HList.From(Sid.From(new ObjectId(0))));
        world.Create(HList.From(Sid.From(new ObjectId(0))));

        var newId = new ObjectId(2);
        entity.SetSid(newId);

        Assert.True(aggregator.TryGet(newId, out var aggregationEntity));
        Assert.Equal(entity, aggregationEntity.Get<Aggregation<ObjectId>>().First);
    }

    [Fact]
    public void SettingSidOnTheSoleAggregationMember_MovesItIntoTheNewAggregation()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        var entity = world.Create(HList.From(Sid.From(new ObjectId(0))));

        entity.SetSid(new ObjectId(2));

        Assert.True(aggregator.TryGet(new ObjectId(2), out var aggregationEntity));
        Assert.Equal(entity, aggregationEntity.Get<Aggregation<ObjectId>>().First);
        Assert.False(aggregator.TryGet(new ObjectId(0), out _));
        Assert.Equal(1, world.Query(Matchers.Of<Aggregation<ObjectId>>()).Count);
    }

    [Fact]
    public void MovingTheGroupDuringRemoval_UpdatesFirstInTheNewHost()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<int>>();
        var first = world.Create(HList.From(Sid.From(1)));
        var second = world.Create(HList.From(Sid.From(1)));
        world.Dispatcher.Listen<Aggregation<int>.EntityRemoved>(
            (Entity group, in Aggregation<int>.EntityRemoved _) => {
                group.Add(42);
                return true;
            });

        first.Destroy();

        Assert.True(aggregator.TryGet(1, out var group));
        Assert.Equal(42, group.Get<int>());
        Assert.Equal(second, aggregator[1].First);
    }

    [Fact]
    public void RemovingSuccessiveFirstMembers_PreservesGroupOrderAcrossInsertsAndReuse()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<int>>();
        for (var id = 0; id < 2; id++) {
            for (var i = 0; i < 8; i++) {
                world.Create(HList.From(Sid.From(id)));
            }
            aggregator[id].First.Destroy();
            aggregator[id].First.Destroy();
            aggregator[id].Group.Skip(1).First().Destroy();
            aggregator[id].First.Destroy();
            var first = aggregator[id].Group.First();
            Assert.Equal(first, aggregator[id].First);

            var added = world.Create(HList.From(Sid.From(id)));
            Assert.Equal(first, aggregator[id].First);
            first.Destroy();
            for (var remaining = 4; remaining > 0; remaining--) {
                var group = aggregator[id];
                Assert.Equal(remaining, group.Count);
                Assert.Equal(group.Group.First(), group.First);
                group.First.Destroy();
            }
            Assert.False(aggregator.TryGet(id, out _));
            Assert.False(added.IsValid);
        }
    }

    [Fact]
    public void DestroyingTheAggregationEntity_DoesNotDestroyItsMembers()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        var member = world.Create(HList.From(Sid.From(new ObjectId(1))));

        Assert.True(aggregator.TryGet(new ObjectId(1), out var aggregationEntity));
        aggregationEntity.Destroy();

        Assert.True(member.IsValid);
    }
}
