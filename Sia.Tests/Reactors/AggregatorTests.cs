using Sia.Reactors;

namespace Sia.Tests.Reactors;

public class AggregatorTests
{
    private readonly record struct ObjectId(int Value);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EntitiesSharingASid_MergeIntoOneAggregation(bool createFirst, bool batch)
    {
        using var world = new World();
        var aggregator = createFirst ? null : world.AcquireAddon<Aggregator<ObjectId>>();
        var host = world.GetArrayHost<HList<Sid<ObjectId>, EmptyHList>>();
        var id = new ObjectId(0);
        var row = HList.From(Sid.From(id));
        if (batch) {
            host.CreateMany([row, row]);
        }
        else {
            host.Create(row);
            host.Create(row);
        }
        aggregator ??= world.AcquireAddon<Aggregator<ObjectId>>();

        Assert.Equal(1, world.Query(Matchers.Of<Aggregation<ObjectId>>()).Count);
        var members = host.UnsafeGetEntitySpan();
        var group = aggregator[id];
        Assert.Equal(members[0], group.First);
        Assert.Equal(2, group.Count);
        Assert.Contains(members[0], group.Group);
        Assert.Contains(members[1], group.Group);
    }

    [Fact]
    public void ExistingEmptyAggregation_ReceivesItsFirstMemberDuringReplay()
    {
        using var world = new World();
        var existing = world.Create(HList.From(new Aggregation<int>()));
        var member = world.Create(HList.From(Sid.From(0)));

        var aggregator = world.AcquireAddon<Aggregator<int>>();

        Assert.True(aggregator.TryGet(0, out var group));
        Assert.Equal(existing, group);
        Assert.Equal(member, aggregator[0].First);
    }

    private sealed class FailingAggregator : AggregatorBase<int>
    {
        protected override Entity CreateAggregationEntity(in int id)
            => throw new InvalidOperationException();
    }

    [Fact]
    public void FailedMemberReplay_DetachesTheAggregationSubscription()
    {
        using var world = new World();
        world.Create(HList.From(Sid.From(0)));

        Assert.Throws<InvalidOperationException>(() => world.AcquireAddon<FailingAggregator>());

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
