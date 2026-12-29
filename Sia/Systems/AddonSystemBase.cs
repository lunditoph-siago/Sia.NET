namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children)
{
    private readonly AddonOwner _owner = new();

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), _owner);

    public override void Uninitialize(World world)
        => world.RemoveAddons(_owner);
}
