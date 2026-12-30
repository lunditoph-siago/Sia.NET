namespace Sia.Tests.Systems;

public class AddonSystemTests
{
    private sealed class Lease : IAddon;
    private sealed class Other : IAddon;
    private sealed class EmptyOwner : AddonSystemBase;

    private sealed class Owner : AddonSystemBase
    {
        public Lease Install(World world) => AddAddon<Lease>(world);
        public override void Initialize(World world) => Install(world);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteAndDispose_CleansUpStagesAfterTheActorThreadExits(bool install)
    {
        using var world = new World();
        var scheduler = world.AcquireAddon<Scheduler>();
        scheduler.ConfigureSchedule(CoreSchedules.Update,
            schedule => install ? schedule.Add<Owner>() : schedule.Add<EmptyOwner>());
        scheduler.Tick();
        var removed = 0;
        world.OnAddonRemoved += addon => {
            if (addon is Lease) removed++;
        };
        using var actor = new WorldActor(world);
        Assert.Throws<InvalidOperationException>(() => world.RemoveAddons(new AddonOwner()));
        Assert.Throws<InvalidOperationException>(() => SystemChain.Empty.Add<Owner>().CreateStage(world));
        actor.Complete();
        var thread = new Thread(() => actor.Run()) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        actor.CompleteAndDispose(TimeSpan.FromSeconds(5));

        Assert.True(scheduler.IsDisposed);
        Assert.Equal(install ? 1 : 0, removed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateStage_RollsBackOnlyOwnedAddonsOnObserverFailureAndAllowsRetry(bool replace)
    {
        using var world = new World();
        var chain = SystemChain.Empty.Add<Owner>();
        var error = new InvalidOperationException("creation observer");
        var replacement = new Lease();
        world.OnAddonCreated += Fail;
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => chain.CreateStage(world)));
        if (replace) {
            Assert.Same(replacement, world.GetAddon<Lease>());
            Assert.True(world.RemoveAddon<Lease>());
        }
        Assert.False(world.TryGetAddon<Lease>(out _));

        using var stage = chain.CreateStage(world);
        Assert.True(world.TryGetAddon<Lease>(out _));

        void Fail(IAddon addon)
        {
            world.OnAddonCreated -= Fail;
            if (replace) {
                Assert.True(world.RemoveAddon<Lease>());
                world.AddAddon(() => replacement);
            }
            throw error;
        }
    }

    private sealed class FailingOwner(Exception error) : AddonSystemBase
    {
        public Other Install(World world) => AddAddon<Other>(world);

        public override void Initialize(World world)
        {
            AddAddon<Lease>(world);
            throw error;
        }

        public override void Uninitialize(World world)
            => throw new InvalidOperationException("initialization did not complete");
    }

    [Fact]
    public void CreateStage_PreservesEarlierRegistrationsAndReportsRollbackFailure()
    {
        using var world = new World();
        var first = new InvalidOperationException("initialize");
        var second = new InvalidOperationException("remove");
        var owner = new FailingOwner(first);
        var earlier = owner.Install(world);
        world.OnAddonRemoved += addon => {
            if (addon is Lease && !world.IsDisposed) throw second;
        };
        var chain = SystemChain.Empty.Add(() => owner);

        var failure = Assert.Throws<AggregateException>(() => chain.CreateStage(world));
        Assert.Equal([first, second], failure.InnerExceptions);
        Assert.Same(earlier, Assert.Single(world.Addons));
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
