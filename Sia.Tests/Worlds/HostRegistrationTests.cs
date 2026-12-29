namespace Sia.Tests.Worlds;

public class HostRegistrationTests
{
    private sealed class UnboundHost : ArrayEntityHost<EmptyHList>, IReactiveEntityHost
    {
        public event EntityHandler? OnEntityCreated { add { } remove { } }
        public event EntityHandler? OnEntityReleased { add { } remove { } }
        public event EntityMigrationHandler? OnEntityMovedOut { add { } remove { } }
        public event EntityMigrationHandler? OnEntityMovedIn { add { } remove { } }
    }

    [Fact]
    public void AddHost_RejectsForeignHostsWithoutTakingOwnership()
    {
        using var owner = new World();
        using var world = new World();
        var foreign = owner.GetArrayHost<HList<int, EmptyHList>>();
        var entity = foreign.Create(HList.From(7));
        var added = new List<IReactiveEntityHost>();
        world.OnEntityHostAdded += added.Add;
        var version = world.Version;

        Assert.Throws<ArgumentException>("create", () => world.AddHost(_ => foreign));
        Assert.Empty(world.Hosts);
        Assert.Empty(added);
        Assert.Equal(version, world.Version);

        var local = world.GetArrayHost<HList<int, EmptyHList>>();
        Assert.Same(local, Assert.Single(added));
        Assert.Same(world, local.World);
        var unbound = world.AddHost(static _ => new UnboundHost());
        Assert.Null(unbound.World);

        world.ClearHosts();
        Assert.True(local.IsClosed);
        Assert.True(unbound.IsClosed);
        Assert.False(foreign.IsClosed);
        Assert.Same(foreign, entity.Host);
        Assert.Equal(7, entity.Get<int>());
        Assert.Equal(1, owner.Count);
    }
}
