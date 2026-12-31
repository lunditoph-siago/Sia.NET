namespace Sia.Reactive;

public readonly struct MountHandle<TProps>
    where TProps : struct
{
    private readonly Reconciler? _owner;
    private readonly EntityReference _cell;
    private readonly NodeIdentity _identity;

    public MountHandle(Reconciler owner, Entity cell, NodeIdentity identity)
        : this(owner, owner.GetRootReference<TProps>(cell, identity), identity) {}

    internal MountHandle(Reconciler owner, EntityReference cell, NodeIdentity identity)
    {
        _owner = owner;
        _cell = cell;
        _identity = identity;
    }

    public NodeIdentity Identity => _identity;
    public Entity Cell => GetCell(out _);
    public Reconciler Owner => _owner ?? throw new ObjectDisposedException(nameof(MountHandle<TProps>));

    public bool IsMounted
        => _owner != null
            && _owner.IsCell(_cell, _identity);

    public TProps Props => Cell.GetUnchecked<TProps>();

    public void Update(in TProps props)
    {
        var cell = GetCell(out var owner);
        owner.UpdateMount(cell, props);
    }

    public void Invalidate()
    {
        var cell = GetCell(out var owner);
        cell.GetUnchecked<Cell>().Invalidated = true;
        owner.EnqueueDirty(cell);
    }

    public void Unmount()
    {
        var cell = GetCell(out var owner);
        owner.Unmount(cell, _identity);
    }

    private Entity GetCell(out Reconciler owner)
    {
        owner = Owner;
        if (!owner.World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        return owner.IsCell(_cell, _identity)
            ? _cell.GetUnchecked()
            : throw new ObjectDisposedException(nameof(MountHandle<TProps>));
    }
}
