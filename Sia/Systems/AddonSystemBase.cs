namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children)
{
    private readonly AddonOwner _owner = new();

    internal void InitializeForStage(World world)
    {
        var version = world.AddonVersion;
        try {
            ((ISystem)this).Initialize(world);
        }
        catch (Exception error) {
            if (world.AddonVersion == version) throw;
            Outcome<Exception>.Failure(error)
                .Attempt((world, owner: _owner, version),
                    static (in state) => state.world.RemoveAddons(state.owner, state.version))
                .ThrowFailure();
        }
    }

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), _owner);

    public override void Uninitialize(World world)
        => world.RemoveAddons(_owner);
}
