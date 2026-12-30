namespace Sia.Tests.Worlds;

public class HostRegistrationTests
{
    private sealed class DerivedHost : ArrayEntityHost<EmptyHList>;

    private sealed class UnboundHost : ArrayEntityHost<EmptyHList>, IReactiveEntityHost
    {
        public event EntityHandler? OnEntityCreated { add { } remove { } }
        public event EntityHandler? OnEntityReleased { add { } remove { } }
        public event EntityMigrationHandler? OnEntityMovedOut { add { } remove { } }
        public event EntityMigrationHandler? OnEntityMovedIn { add { } remove { } }
    }

    [Fact]
    public void AddHost_AllowsTheFirstWrapperOfPreinitializedStorageInItsOwnWorld()
    {
        using var owner = new World();
        using var other = new World();
        var storage = new DerivedHost();
        IEntityHost inner = storage;
        inner.OnInitialize(owner);
        Assert.Throws<ArgumentException>("innerHost", () =>
            new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(other, storage));
        var host = owner.AddHost(world =>
            new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(world, storage));

        inner.OnInitialize(other);
        Assert.Throws<ArgumentException>("innerHost", () =>
            new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(other, storage));
        inner.OnInitialize(owner);
        Assert.Same(host, host.Create().Host);
    }

    [Fact]
    public void AddHost_RejectsTheConcreteRegistrationAfterAnInterfaceRegistration()
    {
        using var world = new World();
        var host = new UnboundHost();
        Assert.Same(host, world.AddHost<IReactiveEntityHost>(_ => host));
        Assert.Throws<ArgumentException>("create", () => world.AddHost(_ => host));
        Assert.Same(host, Assert.Single(world.Hosts));
        Assert.True(world.ReleaseHost<IReactiveEntityHost>());
        Assert.True(host.IsClosed);
        Assert.NotSame(host, world.AddHost(static _ => new UnboundHost()));
    }

    [Fact]
    public void AddHost_RejectsRewrappingAnEmptyHostWithoutChangingItsOwner()
    {
        using var owner = new World();
        using var other = new World();
        var source = owner.GetArrayHost<EmptyHList>();
        var version = other.Version;
        Assert.Throws<ArgumentException>(() => other.AddHost(world =>
            new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(world, source.InnerHost)));
        Assert.Empty(other.Hosts);
        Assert.Equal(version, other.Version);
        Assert.Same(owner, source.InnerHost.World);
        Assert.Throws<ArgumentException>(() =>
            new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(owner, source.InnerHost));
        var entity = source.Create();
        other.ClearHosts();
        Assert.True(entity.IsValid);
        Assert.Same(source, entity.Host);
        Assert.Equal(1, owner.Count);
    }

    [Fact]
    public void Create_RejectsReboundStorageUntilItsOwnerIsRestored()
    {
        using var world = new World();
        using var other = new World();
        var source = world.GetArrayHost<EmptyHList>();
        IEntityHost storage = source.InnerHost;
        storage.OnInitialize(other);
        Assert.Throws<InvalidOperationException>(() => source.Create());
        Assert.Throws<InvalidOperationException>(() => source.CreateMany([default]));
        Assert.Empty(source);
        Assert.Equal(0, world.Count);
        Assert.Equal(0, other.Count);

        storage.OnInitialize(world);
        Assert.Same(source, source.Create().Host);
    }

    [Fact]
    public void AddHost_RejectsAliasAndReentrantRegistrationDuringRelease()
    {
        using var world = new World();
        var host = world.GetArrayHost<EmptyHList>();
        var version = world.Version;
        Assert.Throws<ArgumentException>("create", () => world.AddHost<IReactiveEntityHost>(_ => host));
        Assert.Equal(version, world.Version);
        Assert.Same(host, Assert.Single(world.Hosts));

        var removed = 0;
        world.OnEntityHostRemoved += detached => {
            if (!ReferenceEquals(detached, host)) return;
            removed++;
            Assert.Throws<ArgumentException>("create", () => world.AddHost(_ => host));
        };
        Assert.True(world.ReleaseHost<WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>>());
        Assert.Equal(1, removed);
        Assert.True(host.IsClosed);
        Assert.Throws<ArgumentException>("create", () => world.AddHost(_ => host));
        Assert.Empty(world.Hosts);
        Assert.NotSame(host, world.GetArrayHost<EmptyHList>());
    }

    [Fact]
    public void AddHost_RejectsAWrapperWhoseInnerStorageChangedWorld()
    {
        using var world = new World();
        using var other = new World();
        using var host = new WorldEntityHost<EmptyHList, ArrayEntityHost<EmptyHList>>(world);
        IEntityHost storage = host.InnerHost;
        storage.OnInitialize(other);
        Assert.Throws<ArgumentException>("create", () => world.AddHost(_ => host));
        Assert.Empty(world.Hosts);
        Assert.Same(other, storage.World);
        Assert.False(storage.IsClosed);
        storage.OnInitialize(world);
        Assert.Same(host, world.AddHost(_ => host));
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
