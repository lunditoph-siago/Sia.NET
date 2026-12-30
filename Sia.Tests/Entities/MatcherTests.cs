namespace Sia.Tests.Entities;

public class MatcherTests
{
    [Fact]
    public void Matcher_EqualityDependsOnRequiredTypesAcrossRepresentations()
    {
        var single = Matchers.Of<int>();
        Assert.Equal(single, new TypeUnion<int>().ToMatcher());
        Assert.NotEqual(single, new TypeUnion<long>().ToMatcher());

        var combined = Matchers.Of<int, float>().With(new TypeUnion<long>());
        Assert.Equal(combined, new TypeUnion<int, float, long>().ToMatcher());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Query_WithoutCacheOwnsItsHostSubscription(bool matchAny)
    {
        using var world = new World();
        var matcher = matchAny ? Matchers.Any : Matchers.Of<int>();
        using var shared = world.Query(matcher);
        using var owned = Assert.IsType<World.EntityQuery>(world.Query(matcher, cache: false));
        using var other = world.Query(matcher, cache: false);

        Assert.Same(shared, world.Query(matcher, cache: true));
        Assert.NotSame(owned, other);
        Assert.DoesNotContain(owned, world.Queries.Values);
        world.Create(HList.From(1));
        Assert.Equal(1, owned.Count);

        owned.Dispose();
        world.Create(HList.From(2, true));
        Assert.Empty(owned.Hosts);
        Assert.Equal(2, other.Count);
        Assert.Equal(2, shared.Count);
    }
}
