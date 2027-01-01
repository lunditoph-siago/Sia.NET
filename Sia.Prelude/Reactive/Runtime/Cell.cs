namespace Sia.Reactive;

public readonly record struct NodeIdentity(long Value);

public struct CellSlot
{
    private readonly EntityState? _state;
    private readonly uint _generation;
    internal bool IsOutput { readonly get; init; }

    public CellSlot(Entity entity = default)
    {
        if (!entity.IsValid) return;
        _state = entity.GetStateUnchecked();
        _generation = _state.Generation;
    }

    public readonly bool Expired => _state != null && (_state.Owner == null || _state.Generation != _generation);

    public Entity Entity {
        readonly get => _state is { Owner: not null } state && state.Generation == _generation ? new(state) : default;
        set => this = new(value) { IsOutput = IsOutput };
    }
}

public struct Cell
{
    private EntityReference _parent;
    private IEntityHost? _host;
    private ulong _token;

    internal void Bind(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        _host = state.Host;
        _token = state.Token;
    }

    internal readonly bool Matches(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        return state.Token == _token && state.Host == _host;
    }

    public NodeIdentity Identity { get; init; }
    public Entity? Parent {
        readonly get => _parent.TryGet(out var parent) ? parent : null;
        init => _parent = value is { IsValid: true } parent ? new(parent) : default;
    }
    internal readonly Entity ParentEntity => _parent.GetOrDefault();
    public int Depth { get; init; }
    public int SlotInParent { get; init; }
    public CellSlot[] Slots { get; init; }
    internal Expander Expander { get; init; }
    public ScheduleRegistry? Schedule { get; init; }
    public ContextScope? Scope { get; init; }
    internal Entity Output { get; set; }
    internal StateCells? States;
    public List<ContextScope>? ContextDependencies;
    public List<ContextScope>? PendingContextDependencies;
    public bool InDirty;
    public bool IsDestroying;
    public bool Expanded;
    public bool Rebinding;
    public bool Invalidated;
}

public struct PrevTree<TTree>
    where TTree : struct, ITerm<TTree>
{
    public TTree Value;
    public bool Mounted;
}
