namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children), ISystem
{
    [ThreadStatic]
    private static (ISystem System, World World, AddonOwner Owner) s_active;

    private AddonOwner? _owner;
    private AddonOwner GetOwner(World world) => s_active.System == this && s_active.World == world
        ? s_active.Owner : LazyInitializer.EnsureInitialized(ref _owner);

    void ISystem.Initialize(World world)
    {
        world.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        using var lifecycle = new World.LifecycleScope(world);
        var version = world.AddonVersion;
        try {
            Initialize(world);
        }
        catch (Exception error) {
            if (world.AddonVersion == version) throw;
            Outcome<Exception>.Failure(error)
                .Attempt((world, owner: GetOwner(world), version),
                    static (in state) => state.world.RemoveAddons(state.owner, state.version))
                .ThrowFailure();
        }
    }

    internal readonly ref struct Scope
    {
        private readonly (ISystem System, World World, AddonOwner Owner) _previous;

        public Scope(ISystem system, World world, AddonOwner owner)
        {
            _previous = s_active;
            s_active = (system, world, owner);
        }

        public void Dispose() => s_active = _previous;
    }

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), GetOwner(world));

    public override void Uninitialize(World world)
        => world.RemoveAddons(GetOwner(world));
}
