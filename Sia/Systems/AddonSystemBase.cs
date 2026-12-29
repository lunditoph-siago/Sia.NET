namespace Sia;

public abstract class AddonSystemBase(
    IEntityMatcher? matcher = null, IEventUnion? trigger = null, IEventUnion? filter = null,
    SystemChain? children = null)
    : SystemBase(matcher, trigger, filter, children)
{
    // Worlds retain the registration identity, never the system or its dependencies.
    internal sealed class AddonOwner
    {
        public readonly HashSet<int> Slots = [];
    }

    private readonly AddonOwner _owner = new();

    protected TAddon AddAddon<TAddon>(World world)
        where TAddon : class, IAddon, new()
        => world.AddAddon(static () => new TAddon(), _owner);

    public override void Uninitialize(World world)
        => world.RemoveAddons(_owner);
}
