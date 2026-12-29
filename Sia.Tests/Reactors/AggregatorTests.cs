using Sia.Reactors;

namespace Sia.Tests.Reactors;

public class AggregatorTests
{
    private readonly record struct ObjectId(int Value);

    [Fact]
    public void InitialAndNewMembers_ShareOnlyGroupsWithTheSameSid()
    {
        using var world = new World();
        var id = new ObjectId(0);
        var row = HList.From(Sid.From(id));
        var first = world.Create(row);
        world.Create(row);

        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        world.Create(row);
        var groups = world.Query(Matchers.Of<Aggregation<ObjectId>>());
        Assert.Equal(1, groups.Count);
        Assert.Equal(first, aggregator[id].First);
        Assert.Equal(3, aggregator[id].Count);

        var otherId = new ObjectId(1);
        var other = world.Create(HList.From(Sid.From(otherId)));
        Assert.Equal(2, groups.Count);
        Assert.Equal(other, Assert.Single(aggregator[otherId].Group));
    }

    [Fact]
    public void ChangingSid_ReassignsTheFirstMemberAndRetiresOnlyEmptyGroups()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        var original = new ObjectId(0);
        var destination = new ObjectId(2);
        var first = world.Create(HList.From(Sid.From(original)));
        var last = world.Create(HList.From(Sid.From(original)));

        first.SetSid(destination);
        Assert.True(aggregator.TryGet(destination, out var group));
        Assert.Equal(first, group.Get<Aggregation<ObjectId>>().First);
        Assert.Equal(last, aggregator[original].First);
        Assert.Equal(last, Assert.Single(aggregator[original].Group));

        var final = new ObjectId(-1);
        last.SetSid(final);
        Assert.False(aggregator.TryGet(original, out _));
        Assert.True(aggregator.TryGet(final, out var newGroup));
        Assert.Equal(last, newGroup.Get<Aggregation<ObjectId>>().First);

        first.SetSid(final);
        Assert.False(aggregator.TryGet(destination, out _));
        Assert.Equal(1, world.Query(Matchers.Of<Aggregation<ObjectId>>()).Count);
        Assert.Equal(last, aggregator[final].First);
        Assert.True(aggregator[final].Group.SetEquals([first, last]));
    }

    [Fact]
    public void DestroyingTheAggregationEntity_DoesNotDestroyItsMembers()
    {
        using var world = new World();
        var aggregator = world.AcquireAddon<Aggregator<ObjectId>>();
        var id = new ObjectId(1);
        var member = world.Create(HList.From(Sid.From(id)));

        Assert.True(aggregator.TryGet(id, out var group));
        group.Destroy();

        Assert.True(member.IsValid);
        Assert.False(aggregator.TryGet(id, out _));
    }
}
