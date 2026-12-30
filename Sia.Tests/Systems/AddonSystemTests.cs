namespace Sia.Tests.Systems;

public class AddonSystemTests
{
    private sealed class Lease : IAddon;

    private sealed class Owner : AddonSystemBase
    {
        public Lease Install(World world) => AddAddon<Lease>(world);
        public override void Initialize(World world) => Install(world);
    }

    [Fact]
    public void Dispose_PreservesTheReplacementInstalledByACreationObserver()
    {
        using var world = new World();
        var replacement = new Lease();
        world.OnAddonCreated += Replace;
        using var stage = SystemChain.Empty.Add<Owner>().CreateStage(world);
        Assert.Same(replacement, world.GetAddon<Lease>());

        stage.Dispose();
        Assert.Same(replacement, world.GetAddon<Lease>());

        void Replace(IAddon original)
        {
            world.OnAddonCreated -= Replace;
            Assert.True(world.RemoveAddon<Lease>());
            world.AddAddon(() => replacement);
        }
    }

    [Fact]
    public void Uninitialize_PreservesTheSameInstanceRegisteredAgainAfterRemovalOrClear()
    {
        using var world = new World();
        var owner = new Owner();
        var removed = owner.Install(world);
        Assert.True(world.RemoveAddon<Lease>());
        world.AddAddon(() => removed);
        owner.Uninitialize(world);
        Assert.Same(removed, world.GetAddon<Lease>());

        world.ClearAddons();
        var cleared = owner.Install(world);
        world.ClearAddons();
        world.AddAddon(() => cleared);
        owner.Uninitialize(world);
        Assert.Same(cleared, world.GetAddon<Lease>());
    }

    [Fact]
    public void AddAddon_TracksOnlyPublishedRegistrationsInTheirOwnWorld()
    {
        using var first = new World();
        using var second = new World();
        var owner = new Owner();
        var other = new Owner();
        var existing = other.Install(second);
        var error = new InvalidOperationException("creation observer");
        first.OnAddonCreated += _ => throw error;

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => owner.Install(first)));
        var published = first.GetAddon<Lease>();
        Assert.Throws<Exception>(() => owner.Install(second));

        owner.Uninitialize(second);
        Assert.Same(existing, second.GetAddon<Lease>());
        Assert.Same(published, first.GetAddon<Lease>());
        owner.Uninitialize(first);
        Assert.False(first.TryGetAddon<Lease>(out _));
        other.Uninitialize(second);
        Assert.False(second.TryGetAddon<Lease>(out _));
    }
}
