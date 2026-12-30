namespace Sia.Tests.Worlds;

public class AddonOwnerTests
{
    private sealed class First : IAddon;
    private sealed class Second : IAddon;
    private sealed class Third : IAddon;
    private sealed class Unrelated : IAddon;

    [Fact]
    public void RemoveAddons_UsesRegistrationOrderAfterRemovalAndReregistration()
    {
        using var world = new World();
        var owner = new AddonOwner();
        var other = new AddonOwner();
        world.AddAddon(static () => new Unrelated(), other);
        var first = world.AddAddon(static () => new First(), owner);
        var second = world.AddAddon(static () => new Second(), owner);
        var third = world.AddAddon(static () => new Third(), owner);

        Assert.True(world.RemoveAddon<Second>());
        world.AddAddon(() => second, owner);
        Assert.True(world.RemoveAddon<First>());
        world.AddAddon(() => first, owner);
        world.RemoveAddons(other);

        var removed = new List<IAddon>();
        world.OnAddonRemoved += removed.Add;
        world.RemoveAddons(owner);

        Assert.Equal([third, second, first], removed);
        Assert.Empty(world.Addons);
    }

    [Fact]
    public void RemoveAddons_RetriesARejectedRemovalWithoutRepeatingCleanup()
    {
        using var world = new World();
        var owner = new AddonOwner();
        var scheduler = world.AddAddon(static () => new Scheduler(), owner);
        var sibling = world.AddAddon(static () => new First(), owner);
        var removed = new List<IAddon>();
        world.OnAddonRemoved += removed.Add;

        Assert.Throws<InvalidOperationException>(() => scheduler.ConfigureSchedule(
            new ScheduleLabel("guard"), schedule => {
                world.RemoveAddons(owner);
                return schedule;
            }));

        Assert.Same(scheduler, world.GetAddon<Scheduler>());
        Assert.False(scheduler.IsDisposed);
        Assert.Equal([sibling], removed);
        world.RemoveAddons(owner);
        Assert.True(scheduler.IsDisposed);
        Assert.Equal([sibling, scheduler], removed);
        Assert.Empty(world.Addons);
    }

    [Fact]
    public void RemoveAddons_PreservesRegistrationsMadeDuringRemoval()
    {
        using var world = new World();
        using var other = new World();
        var owner = new AddonOwner();
        var first = world.AddAddon(static () => new First(), owner);
        var second = world.AddAddon(static () => new Second(), owner);
        var unrelated = world.AddAddon(static () => new Third());
        var external = other.AddAddon(static () => new Second(), owner);
        var removed = new List<IAddon>();
        world.OnAddonRemoved += ReplaceRemaining;

        world.RemoveAddons(owner);
        world.OnAddonRemoved -= ReplaceRemaining;

        Assert.Equal([first, second], removed);
        Assert.Same(second, Assert.Single(world.Addons, addon => addon != unrelated));
        Assert.Same(unrelated, world.GetAddon<Third>());
        Assert.Same(external, other.GetAddon<Second>());
        world.RemoveAddons(owner);
        Assert.Same(unrelated, Assert.Single(world.Addons));
        other.RemoveAddons(owner);
        Assert.Empty(other.Addons);

        void ReplaceRemaining(IAddon addon)
        {
            removed.Add(addon);
            if (addon == first) {
                Assert.True(world.RemoveAddon<Second>());
                world.AddAddon(() => second, owner);
                return;
            }

            Assert.Same(second, addon);
            Assert.Throws<InvalidOperationException>(() => world.AddAddon(() => first, owner));
            Assert.Throws<InvalidOperationException>(() => world.AddAddon(() => second, owner));
            Assert.Throws<InvalidOperationException>(world.ClearAddons);
            Assert.Throws<InvalidOperationException>(world.Dispose);
        }
    }

    [Fact]
    public void RemoveAddons_ReportsFailuresAfterCleaningEveryOwnedRegistration()
    {
        using var world = new World();
        var owner = new AddonOwner();
        var other = new AddonOwner();
        var failure = new InvalidOperationException("removal observer");
        world.AddAddon(static () => new First(), owner);
        world.AddAddon(static () => new Second(), owner);
        var unrelated = world.AddAddon(static () => new Third(), other);
        world.OnAddonRemoved += FailOnce;

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => world.RemoveAddons(owner)));
        Assert.Same(unrelated, Assert.Single(world.Addons));
        world.RemoveAddons(owner);
        world.RemoveAddons(other);
        Assert.Empty(world.Addons);

        void FailOnce(IAddon _)
        {
            world.OnAddonRemoved -= FailOnce;
            throw failure;
        }
    }
}
