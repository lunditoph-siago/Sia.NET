namespace Sia.Reactive;

public readonly record struct NodeIdentity(long Value);

internal interface ISlotResource
{
    ref int Claim { get; }
}

public struct CellSlot
{
    private readonly EntityState? _state;
    private readonly uint _generation;
    internal const int Output = -1;
    internal int CleanupIndex { readonly get; init; }
    internal readonly bool IsOutput => CleanupIndex == Output;
    internal readonly bool Occupied => _state != null;

    internal CellSlot(EntityState state, int cleanupIndex)
    {
        _state = state;
        _generation = state.Generation;
        CleanupIndex = cleanupIndex;
    }

    public CellSlot(Entity entity = default)
    {
        if (!entity.IsValid) return;
        _state = entity.GetStateUnchecked();
        _generation = _state.Generation;
    }

    public readonly bool Expired => _state != null && (_state.Owner == null || _state.Generation != _generation);

    public Entity Entity {
        readonly get => _state is { Owner: not null } state && state.Generation == _generation ? new(state) : default;
        set {
            if (value == Entity) return;
            if (CleanupIndex != 0 || (_state is { IsClaimed: true } state && state.Generation == _generation)) {
                throw new InvalidOperationException("Use GraphContext.SetSlot to replace an owned entity.");
            }
            this = new(value);
        }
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
