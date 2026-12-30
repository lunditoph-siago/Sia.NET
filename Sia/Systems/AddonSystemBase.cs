namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children), ISystem
{
    [ThreadStatic]
    private static (ISystem System, AddonOwner Owner) s_active;

    private AddonOwner? _owner;
    private AddonOwner Owner => s_active.System == this
        ? s_active.Owner : LazyInitializer.EnsureInitialized(ref _owner);

    void ISystem.Initialize(World world)
    {
        world.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        var version = world.AddonVersion;
        try {
            Initialize(world);
        }
        catch (Exception error) {
            if (world.AddonVersion == version) throw;
            Outcome<Exception>.Failure(error)
                .Attempt((world, owner: Owner, version),
                    static (in state) => state.world.RemoveAddons(state.owner, state.version))
                .ThrowFailure();
        }
    }

    internal readonly ref struct Scope
    {
        private readonly (ISystem System, AddonOwner Owner) _previous;

        public Scope(ISystem system, AddonOwner owner)
        {
            _previous = s_active;
            s_active = (system, owner);
        }

        public void Dispose() => s_active = _previous;
    }

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), Owner);

    public override void Uninitialize(World world)
        => world.RemoveAddons(Owner);
}
