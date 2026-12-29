namespace Sia.Tests.Worlds;

public class WorldHostTests
{
    [Fact]
    public void ClearEmptyHosts_RechecksCandidatesAndPreservesReplacementHosts()
    {
        using var world = new World();
        var first = world.GetArrayHost<HList<int, EmptyHList>>();
        var next = world.GetArrayHost<HList<long, EmptyHList>>();
        world.GetArrayHost<HList<float, EmptyHList>>();
        world.GetArrayHost<HList<double, EmptyHList>>();
        world.GetArrayHost<HList<bool, EmptyHList>>();
        var query = world.Query(Matchers.Of<int>());
        Assert.Same(first, Assert.Single(query.Hosts));

        IReactiveEntityHost? replacement = null;
        Entity survivor = default;
        world.OnEntityHostRemoved += host => {
            if (host != first || world.IsDisposed) return;
            survivor = next.Create(HList.From(7L));
            replacement = world.GetArrayHost<HList<int, EmptyHList>>();
        };

        Assert.Equal(4, world.ClearEmptyHosts());
        Assert.True(first.IsClosed);
        Assert.NotNull(replacement);
        Assert.NotSame(first, replacement);
        Assert.Same(replacement, Assert.Single(query.Hosts));
        Assert.Equal(1, world.Count);
        Assert.Equal(7L, survivor.Get<long>());

        Assert.Equal(1, world.ClearEmptyHosts());
        Assert.True(replacement.IsClosed);
        Assert.Empty(query.Hosts);
        Assert.Equal(0, world.ClearEmptyHosts());
        Assert.Same(next, Assert.Single(world.Hosts));
        Assert.Equal(7L, survivor.Get<long>());
    }
}
