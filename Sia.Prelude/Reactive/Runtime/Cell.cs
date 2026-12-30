namespace Sia.Reactive;

public readonly record struct NodeIdentity(long Value);

public struct CellSlot(Entity entity = default)
{
    private Entity _entity = entity.IsValid ? entity : default;

    internal readonly bool Expired => _entity != default && !_entity.IsValid;

    public Entity Entity {
        readonly get => _entity.IsValid ? _entity : default;
        set => _entity = value.IsValid ? value : default;
    }
}

public struct Cell
{
    private EntityReference _parent;

    public NodeIdentity Identity { get; init; }
    public Entity? Parent {
        readonly get => _parent.TryGet(out var parent) ? parent : null;
        init => _parent = value is { IsValid: true } parent ? new(parent) : default;
    }
    internal readonly Entity ParentEntity => _parent.GetOrDefault();
    public int Depth { get; init; }
    public int SlotInParent { get; init; }
    public CellSlot[] Slots { get; init; }
    public Expander Expander { get; init; }
    public ScheduleRegistry? Schedule { get; init; }
    public ContextScope? Scope { get; init; }
    internal Entity Output { get; set; }
    public StateCells? States;
    public List<ContextScope>? ContextDependencies;
    public List<ContextScope>? PendingContextDependencies;
    public bool InDirty;
    public bool IsDestroying;
    public bool Expanded;
    internal bool Rebinding;
    internal bool Invalidated;
}

public struct PrevTree<TTree>
    where TTree : struct, ITerm<TTree>
{
    public TTree Value;
    public bool Mounted;
}
