namespace Sia.Tests.Entities;

public class WorldMigrationTests
{
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void Add_ReboundDestinationPreservesSource(bool native, bool existingTarget, bool duringMove)
    {
        using var other = new World();
        using var world = new World();
        var entity = native ? world.CreateUnmanaged(HList.From(7)) : world.Create(HList.From(7));
        var source = Assert.IsAssignableFrom<IReactiveEntityHost>(entity.Host);
        IEntityHost DestinationStorage()
            => native ? world.GetUnmanagedArrayHost<HList<long, HList<int, EmptyHList>>>().InnerHost
                : world.GetArrayHost<HList<long, HList<int, EmptyHList>>>().InnerHost;

        if (existingTarget) _ = DestinationStorage();
        EntityMigrationHandler rebind = (_, _) => DestinationStorage().OnInitialize(other);
        if (duringMove) source.OnEntityMovedOut += rebind;
        else DestinationStorage().OnInitialize(other);

        Assert.Throws<InvalidOperationException>(() => entity.Add(42L));
        Assert.Same(source, entity.Host);
        Assert.Equal(0, entity.Slot);
        Assert.Equal(entity, Assert.Single(source));
        Assert.Empty(DestinationStorage());
        Assert.Equal(1, world.Count);
        Assert.Equal(7, entity.Get<int>());

        source.OnEntityMovedOut -= rebind;
        DestinationStorage().OnInitialize(world);
        entity.Add(42L);
        Assert.Equal(42L, entity.Get<long>());
        entity.Destroy();
        Assert.Equal(0, world.Count);
    }
}
