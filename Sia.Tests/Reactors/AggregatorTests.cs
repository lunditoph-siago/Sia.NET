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
    public void AttachingAggregator_ReusesExistingGroupsAndCreatesMissingOnes()
    {
        using var world = new World();
        var host = world.GetArrayHost<HList<Sid<int>, EmptyHList>>();
        var row = HList.From(Sid.From(1));
        host.CreateMany([row, row]);
        var members = host.ToArray();

        var existing = world.Create(HList.From(new Aggregation<int>()));
        var member = world.Create(HList.From(Sid.From(0)));

        var aggregator = world.AcquireAddon<Aggregator<int>>();

        Assert.Equal(2, world.Query(Matchers.Of<Aggregation<int>>()).Count);
        Assert.True(aggregator.TryGet(0, out var group));
        Assert.Equal(existing, group);
        Assert.Equal(member, aggregator[0].First);
        var created = aggregator[1];
        Assert.Equal(members[0], created.First);
        Assert.Equal(2, created.Count);
        Assert.True(created.Group.SetEquals(members));
    }

    [Fact]
    public void FailedMemberReplay_DetachesTheAggregationSubscription()
    {
        using var world = new World();
        world.Create(HList.From(Sid.From(1)));
        world.Dispatcher.Listen<Aggregation<int>.EntityAdded>(
            (Entity _, in Aggregation<int>.EntityAdded _) => throw new InvalidOperationException());

        Assert.Throws<InvalidOperationException>(() => world.AcquireAddon<Aggregator<int>>());

        var group = world.Create(HList.From(new Aggregation<int>()));
        Assert.Null(group.Get<Aggregation<int>>().Aggregator);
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
