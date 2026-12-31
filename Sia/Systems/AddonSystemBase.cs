namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children), ISystem
{
    [ThreadStatic]
    private static (ISystem System, World World, AddonOwner Owner) s_active;

    [ThreadStatic]
    private static Stack<(ISystem System, World World, AddonOwner Owner)>? s_outer;

    private AddonOwner? _owner;
    private AddonOwner GetOwner(World world)
    {
        if (s_active.System == this && s_active.World == world) return s_active.Owner;
        if (s_outer is { Count: > 0 }) {
            foreach (var active in s_outer) {
                if (active.System == this && active.World == world) return active.Owner;
            }
        }
        return LazyInitializer.EnsureInitialized(ref _owner);
    }

    void ISystem.Initialize(World world)
    {
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        using var lifecycle = new World.LifecycleScope(world);
        if (world.HasPendingDisposals) world.RetryDisposals();
        var version = world.AddonVersion;
        try {
            Initialize(world);
        }
        catch (Exception error) {
            if (world.AddonVersion == version) throw;
            world.ReleaseStageAddons(this, GetOwner(world), Outcome<Exception>.Failure(error), version).ThrowFailure();
        }
    }

    internal readonly ref struct Scope
    {
        public Scope(ISystem system, World world, AddonOwner owner)
        {
            if (s_active.Owner != null) (s_outer ??= new()).Push(s_active);
            s_active = (system, world, owner);
        }

        public void Dispose() => s_active = s_outer is { Count: > 0 } ? s_outer.Pop() : default;
    }

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), GetOwner(world));

    public override void Uninitialize(World world)
        => world.RemoveAddons(GetOwner(world));
}
