using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sia.Reactors;

namespace Sia.Reactive;

public sealed partial class Reconciler : ReactorBase, IScheduleSource
{
    private readonly record struct CellEntry(EntityReference Cell, NodeIdentity Identity);

    public int MaxFlushPasses {
        get;
        set {
            if (_scheduler != null && !World.IsOwnerThread) World.ThrowNotOwner();
            field = value;
        }
    } = 100;

    internal ExpansionChanges Changes => _changes ??= new(this);

    private ExpansionChanges? _changes;
    private readonly Dictionary<int, Queue<CellEntry>> _dirtyByDepth = [];
    private readonly PriorityQueue<Queue<CellEntry>, int> _dirtyDepths = new();
    private readonly List<CellEntry> _pendingWork = [];
    private readonly Dictionary<long, (EntityReference Cell, long ReleaseVersion)> _roots = [];
    private HashSet<Entity>? _nestedMounts;
    private readonly SparseSet<IEntityHost> _graphHosts = [];
    private Entity _expandingCell;
    private Entity _reconcilingCell;
    internal enum Expansion : byte { None, Mount, Update }
    internal Expansion Applying;
    private bool _flushing;
    private long _nextIdentity;

    private readonly Dictionary<Type, List<ScheduleRegistry>> _schedules = [];
    private readonly List<ScheduleRegistry> _rebuildQueue = [];
    private ScheduleRegistry? _rebuilding;
    private readonly Dictionary<int, Stack<CellSlot[]>> _cellSlotPools = [];
    private readonly Dictionary<Type, Stack<IRecyclableForEachCleanup>> _eachIndexPools = [];
    private readonly Stack<List<DestroyFrame>> _destroyWorklistPool = [];
    private readonly Stack<List<Entity>> _destroyChildrenPool = [];
    private SlotCleanup[] _slotCleanups = [];
    private int _cleanupCount;
    private Stack<int>? _freeCleanups;
    private IEffectCleanup? _sharedEffect;
    private int _sharedUsers;
    private Dictionary<int, EachCleanup>? _eachCleanups;
    private Dictionary<World, int>? _externalEach;
    private Scheduler? _scheduler;
    private ScheduleRegistration? _sourceRegistration;
    private enum Retirement { None, Pending, Complete }
    private Retirement _retirement;
    private int _destroyDepth;

    internal bool IsRetired => _retirement != Retirement.None;

    internal override bool IsInitializing => base.IsInitializing || (_scheduler == null && _retirement == Retirement.None);

    public override void OnInitialize(World world)
    {
        if (_retirement != Retirement.None) {
            throw new InvalidOperationException("The reconciler has already been attached or disposed.");
        }
        base.OnInitialize(world);
        using var lifecycle = new World.LifecycleScope(world);
        try {
            BindScheduler(world.AcquireAddon<Scheduler>());
            world.OnAddonCreated += OnAddonCreated;
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt(() => base.OnUninitialize(world))
                .ThrowFailure();
        }
    }

    private void OnAddonCreated(IAddon addon)
    {
        if (addon is Scheduler { IsDisposed: false } scheduler && _scheduler is { IsDisposed: true }) {
            BindScheduler(scheduler);
        }
    }

    private void BindScheduler(Scheduler scheduler)
    {
        var source = scheduler.RegisterSource(this);
        try {
            foreach (var registries in _schedules.Values) {
                foreach (var registry in registries) {
                    registry.Registration = scheduler.RegisterEntry(registry.Label, registry.Entry);
                }
            }
        }
        catch (Exception error) {
            var result = Outcome<Exception>.Failure(error);
            foreach (var registries in _schedules.Values) {
                foreach (var registry in registries) {
                    if (registry.Registration is { } registration) {
                        registry.Registration = null;
                        result = result.Attempt(registration, static (in item) => item.Dispose());
                    }
                }
            }
            result.Attempt(source, static (in item) => item.Dispose()).ThrowFailure();
        }
        _sourceRegistration = source;
        _scheduler = scheduler;
    }

    public override void OnUninitialize(World world)
    {
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        if (!ReferenceEquals(world, World)) {
            throw new InvalidOperationException("The reconciler belongs to another world.");
        }
        if (_scheduler == null) return;
        using var lifecycle = new World.LifecycleScope(world);
        _retirement = Retirement.Pending;
        world.OnAddonCreated -= OnAddonCreated;
        if (_eachCleanups != null) world.OnClearingHosts -= OnClearingHosts;
        _scheduler = null;
        var source = _sourceRegistration;
        _sourceRegistration = null;
        var result = Outcome<Exception>.Success.Attempt(() => source?.Dispose());
        FinishRetirement(result).Attempt(() => base.OnUninitialize(world)).ThrowIfFailed();
    }

    private Outcome<Exception> FinishRetirement(Outcome<Exception> result)
    {
        if (_retirement != Retirement.Pending || _reconcilingCell != default || _destroyDepth != 0) return result;
        _retirement = Retirement.Complete;
        foreach (var (identity, root) in _roots.ToArray()) {
            if (root.Cell.TryGet(out var cell)) {
                result = result.Attempt(() => DestroyCell(cell, new(identity)));
            }
        }
        _roots.Clear();
        _nestedMounts?.Clear();
        _pendingWork.Clear();
        _effects.Clear();
        result = DrainEffectCleanups(result);

        foreach (var registries in _schedules.Values) {
            foreach (var registry in registries) {
                result = result.Attempt(() => DisposeRegistry(registry));
            }
        }
        _schedules.Clear();
        _rebuildQueue.Clear();
        result = DisposeGraphHosts(result);
        _dirtyByDepth.Clear();
        _dirtyDepths.Clear();
        _cellSlotPools.Clear();
        _eachIndexPools.Clear();
        _destroyWorklistPool.Clear();
        _destroyChildrenPool.Clear();
        if (_slotCleanups.Length != 0) {
            ArrayPool<SlotCleanup>.Shared.Return(_slotCleanups, clearArray: true);
            _slotCleanups = [];
        }
        _cleanupCount = 0;
        _freeCleanups = null;
        _eachCleanups = null;
        _sharedEffect = null;
        _sharedUsers = 0;
        _expandingCell = default;
        return result;
    }

    void IScheduleSource.OnAttached(Scheduler scheduler)
    {
        if (scheduler.World != World || scheduler.World == null || _retirement != Retirement.None) {
            throw new InvalidOperationException("The schedule source does not belong to this scheduler's world.");
        }
    }

    void IScheduleSource.OnBeginTick() => Flush();
    void IScheduleSource.OnBeforeSchedule(ScheduleLabel label) => Flush();

    private void EnsureActive()
    {
        if (_scheduler == null) throw new InvalidOperationException("The reconciler is not initialized.");
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        if (!_scheduler.IsDisposed) return;
        if (!World.TryGetAddon<Scheduler>(out var replacement) || replacement.IsDisposed) return;
        BindScheduler(replacement);
    }

    public MountHandle<TSpec> Mount<TSpec>(in TSpec props)
        where TSpec : struct, ISpec
    {
        EnsureActive();
        using var lifecycle = new World.LifecycleScope(World);
        var cell = MountSub(
            props,
            parent: default,
            depth: 0,
            slotInParent: -1,
            schedule: null,
            scope: null,
            output: default);
        var identity = cell.GetUnchecked<Cell>().Identity;
        var reference = new EntityReference(cell);
        _roots.Add(identity.Value, (reference, World.EntityStates.ReleaseVersion));
        if (_flushing) {
            (_nestedMounts ??= []).Add(cell);
            return new(this, reference, identity);
        }
        try {
            FlushCore();
            if (!IsCell(reference, identity)) throw new ObjectDisposedException(nameof(Reconciler));
            return new(this, reference, identity);
        }
        catch (Exception error) {
            _roots.Remove(identity.Value);
            var operation = (Owner: this, Cell: cell, Identity: identity);
            var result = Outcome<Exception>.Failure(error)
                .Attempt(operation,
                    static (in (Reconciler Owner, Entity Cell, NodeIdentity Identity) value)
                        => value.Owner.DestroyCell(value.Cell, value.Identity));
            // Pending setups for other roots must wait for the next flush.
            return DrainEffectCleanups(result).ThrowFailure<MountHandle<TSpec>>();
        }
    }

    internal EntityReference GetRootReference<TProps>(Entity cell, NodeIdentity identity)
        where TProps : struct
    {
        EnsureActive();
        if (!_roots.TryGetValue(identity.Value, out var root) || !root.Cell.Matches(cell)
            || !IsCell(root.Cell, identity) || cell.Descriptor.Components[0].Type != typeof(TProps)) {
            throw new ArgumentException("The cell is not a matching root of this reconciler.", nameof(cell));
        }
        return root.Cell;
    }

    internal void Unmount(Entity cell, NodeIdentity identity)
    {
        using var lifecycle = new World.LifecycleScope(World);
        if (_reconcilingCell != default
            || (_rebuilding is { } rebuilding && FindRoot(ScheduleOwner(rebuilding)) == cell)) {
            throw new InvalidOperationException(
                "Reactive mounts cannot be unmounted while a spec is expanding "
                + "or its tree is reconciling.");
        }
        if (World.AddonVersion != 0 && _schedules.Count != 0) {
            foreach (var registries in _schedules.Values) {
                foreach (var registry in registries) {
                    if (FindRoot(ScheduleOwner(registry)) != cell) continue;
                    foreach (var slot in registry.Slots) {
                        if (slot.Runtime is { } runtime) World.EnsureCanDisposeStage(runtime);
                    }
                }
            }
        }
        var operation = (Owner: this, Cell: cell, Identity: identity);
        var result = Outcome<Exception>.Success
            .Attempt(operation,
                static (in (Reconciler Owner, Entity Cell, NodeIdentity Identity) value)
                    => value.Owner.DestroyCell(value.Cell, value.Identity));
        DrainEffectCleanups(result).ThrowIfFailed();
    }

    internal void UpdateMount<TProps>(Entity cell, in TProps props)
        where TProps : struct
    {
        var location = cell.GetState();
        var host = location.Host!;
        ref var row = ref host.GetByteRef(location.Slot);
        var layout = host.Descriptor;
        layout.GetOffsetUnchecked<TProps>().Get(ref row) = props;
        if (layout.TryGetOffset<Cell>(out var offset)) {
            EnqueueDirty(cell, ref offset.Get(ref row));
        }
    }

    private static Entity FindRoot(Entity cell)
    {
        while (cell.IsValid) {
            ref var data = ref cell.GetUnchecked<Cell>();
            if (data.Depth == 0) return cell;
            cell = data.ParentEntity;
        }
        return default;
    }

    private Outcome<Exception> RollbackNestedMount(Entity cell, Outcome<Exception> result)
    {
        if (_nestedMounts is not { Count: > 0 } nested) return result;
        var root = FindRoot(cell);
        if (!nested.Remove(root)) return result;
        return result.Attempt((Owner: this, Root: root),
            static (in item) => item.Owner.DestroyCell(item.Root, item.Root.GetUnchecked<Cell>().Identity));
    }

    private static Entity ScheduleOwner(ScheduleRegistry registry)
        => registry.Slots.Count == 0 ? default : registry.Slots[0].OwnerCell;

    private IEnumerable<Entity> PendingRoots()
    {
        foreach (var cell in PendingCells()) yield return FindRoot(cell);
        foreach (var registry in _rebuildQueue) yield return FindRoot(ScheduleOwner(registry));
        foreach (var entry in _effects) yield return FindRoot(entry.Cell);
    }

    private IEnumerable<Entity> PendingCells()
    {
        foreach (var entry in _pendingWork) {
            if (IsCell(entry.Cell, entry.Identity)) yield return entry.Cell.GetUnchecked();
        }
        foreach (var (queue, _) in _dirtyDepths.UnorderedItems) {
            foreach (var entry in queue) {
                if (IsCell(entry.Cell, entry.Identity) && entry.Cell.GetUnchecked<Cell>().InDirty) {
                    yield return entry.Cell.GetUnchecked();
                }
            }
        }
    }

    private void ExpandCell(Entity cell, Expander expander)
    {
        _reconcilingCell = cell;
        var workStart = _pendingWork.Count;
        var effectStart = _effects.Count;
        var rendered = false;
        try {
            expander.Expand(this, cell);
            rendered = true;
            if (_changes is { Count: > 0 }) _changes.Finish(Outcome<Exception>.Success).ThrowIfFailed();
            ref var data = ref ResolveCell(cell);
            if (Unsafe.IsNullRef(ref data)) throw new ObjectDisposedException(nameof(Cell));
            data.Expanded = true;
            data.Rebinding = false;
        }
        catch (Exception error) {
            _reconcilingCell = default;
            var result = Outcome<Exception>.Failure(error);
            if (!rendered) {
                if (_changes is { Count: > 0 }) result = _changes.Finish(result);
                RollbackEffects(cell, effectStart);
            }
            ref var data = ref ResolveCell(cell);
            if (!Unsafe.IsNullRef(ref data)) {
                if (!rendered && !data.Expanded && data.PendingContextDependencies is { Count: > 0 }) {
                    CommitDependencies(cell);
                }
                else data.PendingContextDependencies?.Clear();
                InvalidateEffect(cell);
                if (data.Rebinding) EnqueueDirty(cell, ref data);
            }
            result = RollbackNestedMount(cell, result);
            FinishRetirement(result).ThrowFailure();
        }
        finally {
            _reconcilingCell = default;
            if (_pendingWork.Count > workStart) {
                _pendingWork.Reverse(workStart, _pendingWork.Count - workStart);
            }
        }
        if (_retirement == Retirement.Pending) {
            FinishRetirement(Outcome<Exception>.Failure(new ObjectDisposedException(nameof(Reconciler)))).ThrowFailure();
        }
    }

    internal bool IsApplying(Entity cell, CellSlot[] slots)
        => Applying != Expansion.None && !IsRetired && _reconcilingCell == cell && cell.GetUnchecked<Cell>().Slots == slots;

    private void BeginExpansion(Entity cell, scoped in Cell data)
    {
        if (_expandingCell.IsValid) {
            throw new InvalidOperationException("Reactive expansions cannot be nested.");
        }
        _expandingCell = cell;
        data.States?.BeginExpansion();
    }

    private static void CommitDependencies(Entity cell)
    {
        ref var data = ref cell.GetUnchecked<Cell>();
        var previous = data.ContextDependencies;
        var current = data.PendingContextDependencies;
        var identity = data.Identity.Value;
        if (previous != null) {
            foreach (var scope in previous) {
                if (current == null || !current.Contains(scope)) {
                    scope.RemoveConsumer(identity);
                }
            }
        }
        if (current != null) {
            foreach (var scope in current) {
                if (previous == null || !previous.Contains(scope)) {
                    scope.AddConsumer(identity, cell);
                }
            }
        }
        previous?.Clear();
        (data.ContextDependencies, data.PendingContextDependencies) = (current, previous);
    }

    internal void GuardStateMutation(Entity owner)
    {
        if (_expandingCell == owner) {
            throw new InvalidOperationException(
                "State cannot be mutated while its spec is expanding.");
        }
    }

    internal void RecordContextDependency(Entity cell, ContextScope scope)
    {
        var pending = cell.GetUnchecked<Cell>().PendingContextDependencies ??= [];
        if (!pending.Contains(scope)) {
            pending.Add(scope);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Cell ResolveCell(EntityReference cell, NodeIdentity identity)
    {
        if (cell.TryGet(out var entity)) {
            ref var data = ref ResolveCellUnchecked(entity);
            if (!Unsafe.IsNullRef(ref data) && data.Identity == identity) return ref data;
        }
        return ref Unsafe.NullRef<Cell>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref Cell ResolveCell(Entity entity)
        => ref (entity.IsValid ? ref ResolveCellUnchecked(entity) : ref Unsafe.NullRef<Cell>());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref Cell ResolveCellUnchecked(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        var host = state.Owner!.Host;
        if (state.Slot >= 0 && host.Descriptor.TryGetOffset<Cell>(out var offset)) {
            ref var data = ref offset.Get(ref host.GetByteRef(state.Slot));
            if (!data.IsDestroying && data.Matches(entity)) return ref data;
        }
        return ref Unsafe.NullRef<Cell>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsCell(EntityReference cell, NodeIdentity identity)
        => !Unsafe.IsNullRef(ref ResolveCell(cell, identity));

    private CellSlot[] RentCellSlots(int length)
    {
        if (length == 0) {
            return [];
        }
        return _cellSlotPools.TryGetValue(length, out var pool)
            && pool.TryPop(out var slots)
                ? slots
                : new CellSlot[length];
    }

    private void ReturnCellSlots(CellSlot[] slots)
    {
        if (slots.Length == 0) {
            return;
        }
        if (!_cellSlotPools.TryGetValue(slots.Length, out var pool)) {
            pool = [];
            _cellSlotPools.Add(slots.Length, pool);
        }
        pool.Push(slots);
    }

    internal EachIndex<TKey> RentEachIndex<TKey>()
        where TKey : notnull
    {
        var type = typeof(EachIndex<TKey>);
        if (_eachIndexPools.TryGetValue(type, out var pool) && pool.TryPop(out var index)) {
            return (EachIndex<TKey>)index;
        }
        var created = new EachIndex<TKey>();
        ((ISlotResource)created).Claim = 1;
        return created;
    }

    private void ReturnEachIndex(IRecyclableForEachCleanup index)
    {
        index.Reset();
        var type = index.GetType();
        if (!_eachIndexPools.TryGetValue(type, out var pool)) {
            pool = [];
            _eachIndexPools.Add(type, pool);
        }
        pool.Push(index);
    }

    internal Entity CreateOutput<TList>(in TList components)
        where TList : struct, IHList
    {
        var host = World.GetArrayHost<TList>();
        ObjectDisposedException.ThrowIf(IsRetired, this);
        Entity output = default;
        try {
            var created = host.CreateClaimed(components, out output);
            ObjectDisposedException.ThrowIf(IsRetired, this);
            return created;
        }
        catch (Exception error) {
            return ReleaseSlot(output, Outcome<Exception>.Failure(error)).ThrowFailure<Entity>();
        }
    }

    internal Entity CreateNode<T>(in T component)
        => CreateGraphEntity(HList.From(component));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity CreateGraphEntity<TEntity>(in TEntity initial)
        where TEntity : struct, IHList
    {
        if (_scheduler == null) {
            throw new InvalidOperationException("The reconciler is not initialized.");
        }

        ref var rawHost = ref _graphHosts.GetOrAddValueRef(
            TypeIndexer<TEntity>.Index,
            out var exists);
        if (!exists) {
            rawHost = new ArrayEntityHost<TEntity>();
            WorldHostUtils.Claim(rawHost, this, nameof(rawHost));
        }
        var entity = ((ArrayEntityHost<TEntity>)rawHost).Create(initial);
        entity.GetStateUnchecked().IsClaimed = true;
        return entity;
    }

    private Outcome<Exception> DisposeGraphHosts(Outcome<Exception> result)
    {
        var hosts = _graphHosts.UnsafeRawValues;
        for (var i = 0; i < hosts.Count; i++) {
            result = result.Attempt(hosts[i], static (in IEntityHost host) => {
                try {
                    host.Dispose();
                }
                finally {
                    WorldHostUtils.Relinquish(host);
                }
            });
        }
        _graphHosts.Clear();
        return result;
    }

    internal Entity MountSub<TSpec>(
        in TSpec props, Entity parent, int depth, int slotInParent,
        ScheduleRegistry? schedule, ContextScope? scope, Entity output)
        where TSpec : struct, ISpec
    {
        var value = props;
        var reference = parent.IsValid ? new EntityReference(parent) : default;
        var signature = new CellSignature<TSpec>();
        ObjectDisposedException.ThrowIf(IsRetired, this);
        TSpec.HandleSignature(ref signature);
        var factory = signature.Factory
            ?? throw new InvalidOperationException("The mounted spec did not provide a reactive signature.");
        if (_scheduler == null) throw new InvalidOperationException("The reconciler is not initialized.");
        return factory.Create(this, value, reference, depth, slotInParent, schedule, scope, output);
    }

    private void CheckOutputs(Entity root, long identity)
    {
        var version = World.EntityStates.ReleaseVersion;
        if (!_roots.TryGetValue(identity, out var entry) || entry.ReleaseVersion == version) return;
        var pending = _destroyChildrenPool.TryPop(out var pooled) ? pooled : [];
        try {
            pending.Add(root);
            while (pending.Count != 0) {
                var cell = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                var start = pending.Count;
                ref var data = ref cell.GetUnchecked<Cell>();
                foreach (ref readonly var slot in data.Slots.AsSpan()) {
                    if (slot.Expired) {
                        data.Rebinding = true;
                        EnqueueDirty(cell, ref data);
                        continue;
                    }
                    var child = slot.Entity;
                    if (slot.CleanupIndex != 0 || !child.IsValid) continue;
                    if (IsGraphCell(child)) {
                        pending.Add(child);
                    }
                    else if (child.ContainsUnchecked<EachNode>()
                        && child.GetUnchecked<EachNode>().Cleanup is IRecyclableForEachCleanup index) {
                        index.CopyChildren(pending);
                    }
                }
                if (pending.Count > start + 1) pending.Reverse(start, pending.Count - start);
            }
            _roots[identity] = (entry.Cell, version);
        }
        finally {
            pending.Clear();
            _destroyChildrenPool.Push(pending);
        }
    }

    internal void EnqueueDirty(Entity cell)
        => EnqueueDirty(cell, ref cell.GetUnchecked<Cell>());

    internal void EnqueueDirty(Entity cell, scoped ref Cell cellData)
    {
        _effectWrites?.Record(cell);
        if (cellData.InDirty) {
            return;
        }
        cellData.InDirty = true;
        var entry = new CellEntry(new(cell), cellData.Identity);
        var depth = cellData.Depth;
        if (!_dirtyByDepth.TryGetValue(depth, out var queue)) {
            queue = new();
            _dirtyByDepth.Add(depth, queue);
        }
        if (queue.Count == 0) {
            _dirtyDepths.Enqueue(queue, depth);
        }
        queue.Enqueue(entry);
    }

    public void Flush()
    {
        EnsureActive();
        using var lifecycle = new World.LifecycleScope(World);
        FlushCore();
    }

    private bool HasPendingWork => _pendingWork.Count != 0
        || _dirtyDepths.Count != 0
        || _rebuildQueue.Count != 0
        || _effects.Count != 0
        || _effectCleanups.Count != 0;

    private void FlushCore()
    {
        if (_flushing) return;
        var retry = World.HasPendingDisposals && _scheduler?.DisposalErrorMessage == null;
        if (!retry && !HasPendingWork && _nestedMounts is not { Count: > 0 }) return;
        _flushing = true;
        try {
            if (retry) World.RetryDisposals();
            for (var pass = 0; ; pass++) {
                try {
                    while (true) {
                        if (_pendingWork.Count > 0) {
                            var entry = _pendingWork[^1];
                            _pendingWork.RemoveAt(_pendingWork.Count - 1);

                            ref var data = ref ResolveCell(entry.Cell, entry.Identity);
                            if (!Unsafe.IsNullRef(ref data)) {
                                ExpandCell(entry.Cell.GetUnchecked(), data.Expander);
                            }
                            continue;
                        }
                        if (TryDequeueDirty(out var dirtyEntry)) {
                            ref var data = ref ResolveCell(dirtyEntry.Cell, dirtyEntry.Identity);
                            if (Unsafe.IsNullRef(ref data) || !data.InDirty) {
                                continue;
                            }
                            if (data.Invalidated) {
                                data.Invalidated = false;
                                CheckOutputs(dirtyEntry.Cell.GetUnchecked(), data.Identity.Value);
                            }
                            data.InDirty = false;
                            ExpandCell(dirtyEntry.Cell.GetUnchecked(), data.Expander);
                            continue;
                        }
                        if (_rebuildQueue.Count > 0) {
                            var registry = _rebuildQueue[^1];
                            _rebuildQueue.RemoveAt(_rebuildQueue.Count - 1);
                            registry.RebuildQueued = false;
                            try {
                                _rebuilding = registry;
                                RebuildStage(registry);
                            }
                            catch (Exception error) {
                                _rebuilding = null;
                                var result = RollbackNestedMount(ScheduleOwner(registry),
                                    Outcome<Exception>.Failure(error));
                                if (registry.ScopeCount > 0) QueueRebuild(registry);
                                result.ThrowFailure();
                            }
                            _rebuilding = null;
                            continue;
                        }
                        break;
                    }
                }
                catch (Exception error) {
                    FinishInterruptedExpansion(error);
                }

                if (_effects.Count != 0) CommitEffects();
                if (_nestedMounts is { Count: > 0 } mounts && (_effects.Count != 0 || _effectCleanups.Count != 0)) {
                    (_effectWrites ??= new()).Nested.UnionWith(mounts);
                }
                if (_effectWrites != null) _effectWrites.Pass = pass;
                DrainEffects();

                if (!HasPendingWork) break;
                if (pass + 1 >= MaxFlushPasses) {
                    var result = Outcome<Exception>.Failure(new InvalidOperationException(
                        $"Reactive flush did not settle after {MaxFlushPasses} "
                        + "passes. Effects or the state changes they trigger may "
                        + "be retriggering each other indefinitely; increase "
                        + "Reconciler.MaxFlushPasses if this many settle passes "
                        + "is expected."));
                    if (_effectWrites is { } writes) {
                        _effectWrites = null;
                        foreach (var root in writes.CyclicMounts()) {
                            if (!root.IsValid) continue;
                            _nestedMounts!.Add(root);
                            result = RollbackNestedMount(root, result);
                        }
                    }
                    if (_nestedMounts is { Count: > 0 }) {
                        HashSet<Entity> producers = [];
                        foreach (var entry in _pendingWork) {
                            if (IsCell(entry.Cell, entry.Identity)) producers.Add(entry.Cell.GetUnchecked());
                        }
                        foreach (var root in producers) {
                            result = RollbackNestedMount(root, result);
                        }
                    }
                    DrainEffectCleanups(result).ThrowFailure();
                }
                if (_nestedMounts is { Count: > 0 } pending) pending.IntersectWith(PendingRoots());
            }
        }
        finally {
            _effectWrites = null;
            _flushing = false;
            if (_nestedMounts is { Count: > 0 } nested) {
                if (_pendingWork.Count == 0 && _rebuildQueue.Count == 0
                    && _effects.Count == 0 && _dirtyDepths.Count == 0) {
                    nested.Clear();
                }
                else {
                    nested.IntersectWith(PendingRoots());
                }
            }
        }
    }

    public IReadOnlyList<ScheduleRegistry> GetSchedules<TLabel>()
        where TLabel : struct
        => _schedules.TryGetValue(typeof(TLabel), out var registries) ? registries : [];

    internal (ScheduleRegistry Registry, Entity Node) CreateSchedule(
        Type labelType,
        ScheduleRegistry? parent)
    {
        var label = ScheduleLabel.ForType(labelType);
        if (parent is { } inherited && inherited.Label == label) {
            inherited.ScopeCount++;
            try {
                return (inherited, CreateNode(new ScheduleNode(inherited)));
            }
            catch {
                inherited.ScopeCount--;
                throw;
            }
        }
        if (_scheduler is { IsDisposed: true }) {
            var replacement = World.AcquireAddon<Scheduler>();
            if (_scheduler is { IsDisposed: true }) BindScheduler(replacement);
        }
        var registry = new ScheduleRegistry(label);
        if (!_schedules.TryGetValue(labelType, out var registries)) {
            registries = [];
            _schedules.Add(labelType, registries);
        }
        registries.Add(registry);
        try {
            registry.Registration = (_scheduler
                ?? throw new InvalidOperationException("The reconciler is not initialized."))
                .RegisterEntry(label, registry.Entry);
        }
        catch {
            registries.Remove(registry);
            if (registries.Count == 0) {
                _schedules.Remove(labelType);
            }
            throw;
        }
        registry.ScopeCount = 1;
        try {
            return (registry, CreateNode(new ScheduleNode(registry)));
        }
        catch (Exception error) {
            return Outcome<Exception>.Failure(error)
                .Attempt(() => RemoveSchedule(registry))
                .ThrowFailure<(ScheduleRegistry, Entity)>();
        }
    }

    internal Entity RegisterSystem<TSystem>(
        ScheduleRegistry? registry, Entity ownerCell, int slotIndex)
        where TSystem : ISystem, new()
    {
        if (registry == null) {
            throw new InvalidOperationException(
                "Term.System must be declared inside a Term.Schedule subtree.");
        }
        var entry = new SystemChain.Entry(
            SystemId.For<TSystem>(),
            static () => new TSystem(),
            SystemDescriptorProvider.GetOrDefault(typeof(TSystem)));
        var slotEntity = CreateNode(new SystemNode(registry));
        registry.Slots.Add(new(slotEntity, ownerCell, slotIndex, entry));
        QueueRebuild(registry);
        return slotEntity;
    }

    private static bool IsGraphCell(Entity entity)
        => entity.ContainsUnchecked<Cell>() && entity.GetUnchecked<Cell>().Matches(entity);

    private const int SharedEffect = int.MaxValue;
    private readonly record struct SlotCleanup(IEffectCleanup? Effect);
    private readonly record struct EachCleanup(World? Source, IForEachCleanup Cleanup);

    internal readonly struct SlotLayout
    {
        public readonly EntityOwner? Owner;
        public readonly ComponentOffset<EachNode> Each;
        public readonly ComponentOffset<EffectNode> Effect;
        public readonly World? Source;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public SlotLayout(EntityOwner owner, World world)
        {
            Source = owner.Host.World;
            if (Source != world && Source is { IsOwnerThread: false }) World.ThrowNotOwner();
            if (Source == world && owner.Host is IEntityRowSource { FixedRows: not null }) Owner = owner;
            var descriptor = owner.Descriptor;
            if (descriptor.TryGetOffset(out Each)) Effect = -1;
            else descriptor.TryGetOffset(out Effect);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryClaimSlot(scoped in Entity entity, ref SlotLayout layout, out CellSlot slot)
    {
        var state = entity.GetStateUnchecked();
        var owner = state.Owner!;
        if (layout.Owner != owner) {
            layout = new SlotLayout(owner, World);
            if (layout.Owner == null && entity.Owner != owner) {
                slot = default;
                return false;
            }
        }
        if (state.IsClaimed || state.Slot < 0 || (state.IsLeaving && !state.NotifyingMigration)) {
            slot = default;
            return false;
        }

        ref var row = ref Unsafe.NullRef<byte>();
        if (layout.Effect.Value >= 0 || layout.Each.Value >= 0) {
            row = ref owner.GetByteRef(in entity);
            if (layout.Owner == null && (entity.Owner != owner || state.IsClaimed)) {
                slot = default;
                return false;
            }
        }
        if (layout.Owner == null && layout.Source is { } source && source != World) source.ClaimExternally(state, World);
        else state.IsClaimed = true;

        slot = new CellSlot(state, RegisterRow(layout, in row));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int RegisterRow<T>(in SlotLayout layout, scoped in T value)
    {
        ref var row = ref Unsafe.AsRef(in value);
        if (layout.Effect.Value >= 0) return RegisterEffect(layout.Effect.Get(ref row).Cleanup);
        if (layout.Each.Value >= 0) return RegisterEach(layout.Each.Get(ref row).Cleanup, layout.Source);
        return CellSlot.Output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RegisterEffect(IEffectCleanup effect)
    {
        if (effect == null) return CellSlot.Output;
        if (ReferenceEquals(effect, _sharedEffect)) {
            _sharedUsers++;
            return SharedEffect;
        }
        if (effect is ISlotResource resource) {
            if (Interlocked.CompareExchange(ref resource.Claim, 1, 0) != 0) return CellSlot.Output;
        }
        else if (_sharedEffect == null) {
            _sharedEffect = effect;
            _sharedUsers = 1;
            return SharedEffect;
        }
        return RegisterCleanup(effect);
    }

    private int RegisterEach(IForEachCleanup each, World? source)
    {
        if (each == null) return CellSlot.Output;
        if (each is ISlotResource resource && Interlocked.CompareExchange(ref resource.Claim, 1, 0) != 0) {
            return CellSlot.Output;
        }
        if (_eachCleanups == null) {
            _eachCleanups = [];
            if (!IsRetired) World.OnClearingHosts += OnClearingHosts;
        }
        if (source != null && source != World) {
            ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(_externalEach ??= [], source, out _);
            if (count++ == 0) {
                source.OnClearingHosts += OnClearingHosts;
                source.ExternalHostLinks++;
                World.ExternalHostLinks++;
            }
        }
        var index = RegisterCleanup(null);
        _eachCleanups.Add(index, new(source, each));
        return index;
    }

    private IForEachCleanup DetachEach(EachCleanup entry)
    {
        if (entry.Source is { } source && source != World && --_externalEach![source] == 0) {
            source.OnClearingHosts -= OnClearingHosts;
            source.ExternalHostLinks--;
            World.ExternalHostLinks--;
            _externalEach.Remove(source);
        }
        return entry.Cleanup;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RegisterCleanup(IEffectCleanup? effect)
    {
        if (_freeCleanups != null && _freeCleanups.TryPop(out var free)) {
            _slotCleanups[free] = new(effect);
            return free + 1;
        }
        var index = _cleanupCount;
        if (index == _slotCleanups.Length) GrowCleanups();
        _slotCleanups[index] = new(effect);
        return ++_cleanupCount;
    }

    private void GrowCleanups()
    {
        var entries = ArrayPool<SlotCleanup>.Shared.Rent(_cleanupCount + 1);
        if (_cleanupCount != 0) {
            _slotCleanups.CopyTo(entries, 0);
            ArrayPool<SlotCleanup>.Shared.Return(_slotCleanups, clearArray: true);
        }
        _slotCleanups = entries;
    }

    private void OnClearingHosts(World world)
    {
        if (_eachCleanups is not { Count: > 0 } cleanups) return;
        var result = Outcome<Exception>.Success;
        var worklist = RentDestroyWorklist();
        _destroyDepth++;
        try {
            for (var i = _cleanupCount - 1; i >= 0 && cleanups.Count != 0; i--) {
                if (_slotCleanups[i].Effect != null || !cleanups.TryGetValue(i + 1, out var entry)) continue;
                if (entry.Source != world && !(world == World && world.IsDisposed)) continue;
                cleanups.Remove(i + 1);
                result = CollectChildren(default, DetachEach(entry), worklist, result);
                result = DrainDestroyWorklist(worklist, result);
            }
        }
        finally {
            _destroyDepth--;
            ReturnDestroyWorklist(worklist);
        }
        FinishRetirement(result).ThrowIfFailed();
    }

    private Outcome<Exception> ReleaseCustomSlot(Entity entity, int index, List<DestroyFrame> worklist,
        Outcome<Exception> result)
    {
        if (index == SharedEffect) {
            var effect = _sharedEffect!;
            if (--_sharedUsers == 0) _sharedEffect = null;
            result = result.Attempt(effect, static (in IEffectCleanup value) => value.Unmount());
        }
        else {
            var effect = _slotCleanups[index - 1].Effect;
            _slotCleanups[index - 1] = default;
            if (index == _cleanupCount) _cleanupCount--;
            else (_freeCleanups ??= []).Push(index - 1);
            if (_freeCleanups is { Count: > 0 } free && free.Count == _cleanupCount) {
                free.Clear();
                _cleanupCount = 0;
            }
            if (effect != null) result = UnmountEffect(effect, result);
            else if (_eachCleanups!.Remove(index, out var each)) {
                return CollectChildren(entity, DetachEach(each), worklist, result);
            }
        }
        return ReleaseSlot(entity, result);
    }

    private static Outcome<Exception> UnmountEffect(IEffectCleanup effect, Outcome<Exception> result)
    {
        result = result.Attempt(effect, static (in IEffectCleanup value) => value.Unmount());
        if (effect is ISlotResource resource) Volatile.Write(ref resource.Claim, 0);
        return result;
    }

    internal void DestroySlot(Entity slot) => DestroySlot(slot, 0);

    private void DestroySlot(Entity slot, int cleanupIndex)
    {
        if (cleanupIndex == 0 && IsGraphCell(slot)) {
            DestroyCell(slot, slot.GetUnchecked<Cell>().Identity);
            return;
        }

        var worklist = RentDestroyWorklist();
        Outcome<Exception> result;
        try {
            result = cleanupIndex > 0
                ? ReleaseCustomSlot(slot, cleanupIndex, worklist, Outcome<Exception>.Success)
                : ProcessNonCellSlot(slot, worklist, Outcome<Exception>.Success);
            if (worklist.Count > 0) {
                result = DrainDestroyWorklist(worklist, result);
            }
        }
        finally {
            ReturnDestroyWorklist(worklist);
        }
        result.ThrowIfFailed();
    }

    internal void DestroySlot(in CellSlot slot)
    {
        var entity = slot.Entity;
        if (entity == default && slot.CleanupIndex <= 0) return;
        if (slot.IsOutput) ReleaseSlot(entity, Outcome<Exception>.Success).ThrowIfFailed();
        else DestroySlot(entity, slot.CleanupIndex);
    }

    private void DestroyCell(Entity cell, NodeIdentity identity)
    {
        ref var data = ref ResolveCell(cell);
        if (Unsafe.IsNullRef(ref data) || data.Identity != identity) return;

        var worklist = RentDestroyWorklist();
        Outcome<Exception> result;
        _destroyDepth++;
        try {
            PushCellFrame(worklist, cell, ref data);
            result = DrainDestroyWorklist(worklist, Outcome<Exception>.Success);
        }
        finally {
            _destroyDepth--;
            ReturnDestroyWorklist(worklist);
        }
        if (!_flushing) {
            _effects.RemoveAll(static setup => setup.Cell != default && !setup.Cell.IsValid);
        }
        if (_retirement == Retirement.Pending) result = FinishRetirement(result);
        result.ThrowIfFailed();
    }

    private struct DestroyFrame(
        Entity owner, CellSlot[] slots, int slotCount, IForEachCleanup? cleanup = null, bool recycle = false)
    {
        public readonly Entity Owner = owner;
        public readonly CellSlot[] Slots = slots;
        public readonly int SlotCount = slotCount;
        public readonly IForEachCleanup? Cleanup = cleanup;
        public readonly bool Recycle = recycle;
        public readonly bool IsEachNode => Cleanup != null;
        public int Cursor = cleanup == null ? slotCount - 1 : 0;
    }

    private List<DestroyFrame> RentDestroyWorklist()
        => _destroyWorklistPool.TryPop(out var worklist) ? worklist : [];

    private void ReturnDestroyWorklist(List<DestroyFrame> worklist)
    {
        foreach (ref readonly var frame in CollectionsMarshal.AsSpan(worklist)) {
            ReturnEachChildren(frame);
        }
        worklist.Clear();
        _destroyWorklistPool.Push(worklist);
    }

    private static void ReturnEachChildren(in DestroyFrame frame)
    {
        if (!frame.IsEachNode) return;
        if (!frame.Recycle && frame.Cleanup is ISlotResource resource) Volatile.Write(ref resource.Claim, 0);
        if (frame.Slots.Length != 0) {
            frame.Slots.AsSpan(frame.Cursor, frame.SlotCount - frame.Cursor).Clear();
            ArrayPool<CellSlot>.Shared.Return(frame.Slots);
        }
    }

    private void PushCellFrame(List<DestroyFrame> worklist, Entity cell, scoped ref Cell data)
    {
        data.IsDestroying = true;
        data.InDirty = false;
        if (data.Depth == 0) {
            _roots.Remove(data.Identity.Value);
            _nestedMounts?.Remove(cell);
        }
        if (data.ContextDependencies is { } dependencies) {
            foreach (var scope in dependencies) {
                scope.RemoveConsumer(data.Identity.Value);
            }
            dependencies.Clear();
        }
        worklist.Add(new DestroyFrame(cell, data.Slots, data.Slots.Length));
    }

    private Outcome<Exception> ProcessNonCellSlot(
        Entity entity, List<DestroyFrame> worklist, Outcome<Exception> result)
    {
        if (entity.ContainsUnchecked<SystemNode>()) {
            SystemStage? runtime = null;
            try {
                var registry = entity.GetUnchecked<SystemNode>().Registry;
                runtime = registry.Remove(entity);
                QueueRebuild(registry);
            }
            catch (Exception error) {
                result = result.Combine(Outcome<Exception>.Failure(error));
            }
            if (runtime != null) {
                result = ReleaseRuntime(runtime, result);
            }
        }
        else if (entity.ContainsUnchecked<ScheduleNode>()) {
            var registry = entity.GetUnchecked<ScheduleNode>().Registry;
            registry.ScopeCount--;
            if (registry.ScopeCount == 0) {
                var operation = (Owner: this, Registry: registry);
                result = result.Attempt(operation,
                    static (in (Reconciler Owner, ScheduleRegistry Registry) value)
                        => value.Owner.RemoveSchedule(value.Registry));
            }
        }
        else if (entity.ContainsUnchecked<EachNode>()) {
            return CollectChildren(entity, entity.GetUnchecked<EachNode>().Cleanup, worklist, result, recycle: true);
        }
        else if (entity.ContainsUnchecked<EffectNode>()) {
            result = UnmountEffect(entity.GetUnchecked<EffectNode>().Cleanup, result);
        }
        return ReleaseSlot(entity, result);
    }

    private Outcome<Exception> CollectChildren(Entity entity, IForEachCleanup cleanup,
        List<DestroyFrame> worklist, Outcome<Exception> result, bool recycle = false)
    {
        DestroyFrame frame;
        if (recycle && cleanup is IRecyclableForEachCleanup recyclable) {
            var slots = recyclable.RentChildren(out var count);
            frame = new DestroyFrame(entity, slots, count, recyclable, recycle: true);
        }
        else {
            var children = _destroyChildrenPool.TryPop(out var pooled) ? pooled : [];
            try {
                cleanup.CollectChildren(children);
            }
            catch (Exception error) {
                result = result.Combine(Outcome<Exception>.Failure(error));
            }
            var slots = children.Count == 0 ? [] : ArrayPool<CellSlot>.Shared.Rent(children.Count);
            var count = 0;
            SlotLayout layout = default;
            foreach (var child in children) {
                try {
                    if (child.IsValid && TryClaimSlot(child, ref layout, out var slot)) slots[count++] = slot;
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
            children.Clear();
            _destroyChildrenPool.Push(children);
            frame = new DestroyFrame(entity, slots, count, cleanup);
        }

        try {
            worklist.Add(frame);
        }
        catch {
            ReturnEachChildren(frame);
            throw;
        }
        return result;
    }

    private Outcome<Exception> ReleaseSlot(Entity entity, Outcome<Exception> result)
    {
        if (entity.Host is not { } host) return result;
        if (entity.GetStateUnchecked().NotifyingMigration) {
            World.DeferRelease(entity);
            return result;
        }
        try {
            host.Release(entity);
        }
        catch (Exception error) {
            if (entity.Host?.World == World) World.DeferRelease(entity);
            return result.Combine(Outcome<Exception>.Failure(error));
        }
        return result;
    }

    private Outcome<Exception> FinalizeCellFrame(
        in DestroyFrame frame, Outcome<Exception> result)
    {
        if (frame.Owner.GetUnchecked<Cell>().States is { } states) {
            result = result.Attempt(states,
                static (in StateCells cells) => cells.Unmount());
        }
        result = result.Attempt(frame.Owner, static (in value) => value.Host?.Release(value));
        if (result.IsSuccess) {
            ReturnCellSlots(frame.Slots);
        }
        return result;
    }

    private Outcome<Exception> FinalizeEachNodeFrame(
        in DestroyFrame frame, Outcome<Exception> result)
    {
        result = ReleaseSlot(frame.Owner, result);
        if (result.IsSuccess && frame.Recycle) {
            ReturnEachIndex((IRecyclableForEachCleanup)frame.Cleanup!);
        }
        return result;
    }

    private Outcome<Exception> DrainDestroyWorklist(
        List<DestroyFrame> worklist, Outcome<Exception> result)
    {
        while (worklist.Count > 0) {
            var topIndex = worklist.Count - 1;
            ref var frame = ref CollectionsMarshal.AsSpan(worklist)[topIndex];
            var hasNext = frame.IsEachNode
                ? frame.Cursor < frame.SlotCount
                : frame.Cursor >= 0;

            if (hasNext) {
                var slot = frame.Slots[frame.Cursor];
                frame.Slots[frame.Cursor] = default;
                frame.Cursor += frame.IsEachNode ? 1 : -1;

                // Child traversal can grow the list. The parent frame has already advanced.
                var entity = slot.Entity;
                if (slot.CleanupIndex > 0) {
                    result = ReleaseCustomSlot(entity, slot.CleanupIndex, worklist, result);
                    continue;
                }
                if (!entity.IsValid) {
                    continue;
                }
                if (slot.IsOutput) {
                    result = ReleaseSlot(entity, result);
                    continue;
                }
                if (IsGraphCell(entity)) {
                    ref var data = ref entity.GetUnchecked<Cell>();
                    if (!data.IsDestroying) {
                        PushCellFrame(worklist, entity, ref data);
                    }
                    continue;
                }
                result = ProcessNonCellSlot(entity, worklist, result);
                continue;
            }

            result = frame.IsEachNode
                ? FinalizeEachNodeFrame(frame, result)
                : FinalizeCellFrame(frame, result);
            var completed = frame;
            worklist.RemoveAt(topIndex);
            ReturnEachChildren(completed);
        }
        return result;
    }

    private void QueueRebuild(ScheduleRegistry registry)
    {
        if (registry.RebuildQueued) {
            return;
        }
        registry.RebuildQueued = true;
        _rebuildQueue.Add(registry);
    }

    private void RemoveSchedule(ScheduleRegistry registry)
    {
        Type? emptyLabel = null;
        foreach (var (labelType, registries) in _schedules) {
            if (!registries.Remove(registry)) {
                continue;
            }
            if (registries.Count == 0) {
                emptyLabel = labelType;
            }
            break;
        }
        if (emptyLabel != null) {
            _schedules.Remove(emptyLabel);
        }
        _rebuildQueue.Remove(registry);
        registry.RebuildQueued = false;
        DisposeRegistry(registry);
    }

    private void RebuildStage(ScheduleRegistry registry)
    {
        var slots = registry.Slots;
        slots.Sort(static (a, b) => CompareTreeOrder(
            a.OwnerCell, a.SlotIndex, b.OwnerCell, b.SlotIndex));

        SystemChain.Entry[] entries = slots.Count == 0 ? [] : new SystemChain.Entry[slots.Count];
        var sortedSlots = CollectionsMarshal.AsSpan(slots);
        for (var i = 0; i < sortedSlots.Length; i++) {
            entries[i] = sortedSlots[i].Entry;
        }
        var plan = Planner.Plan(ImmutableCollectionsMarshal.AsImmutableArray(entries), out var order);
        int SlotIndex(int i) => order.IsDefault ? i : order[i];

        SystemStage[] runtimes = entries.Length == 0 ? [] : new SystemStage[entries.Length];
        var built = 0;
        try {
            while (built < runtimes.Length) {
                var slot = slots[SlotIndex(built)];
                runtimes[built] = slot.Runtime ??
                    new SystemStage(World, new ExecutionPlan(ImmutableArray.Create(slot.Entry)));
                built++;
                if (registry.ScopeCount == 0) throw new ObjectDisposedException(nameof(ScheduleRegistry));
            }
        }
        catch (Exception error) {
            var result = Outcome<Exception>.Failure(error);
            for (var i = built - 1; i >= 0; i--) {
                if (registry.ScopeCount == 0 || slots[SlotIndex(i)].Runtime == null) {
                    result = ReleaseRuntime(runtimes[i], result);
                }
            }
            result.ThrowFailure();
        }
        for (var i = 0; i < runtimes.Length; i++) {
            var index = SlotIndex(i);
            var slot = slots[index];
            if (slot.Runtime == null) slots[index] = slot with { Runtime = runtimes[i] };
        }
        registry.Publish(plan, ImmutableCollectionsMarshal.AsImmutableArray(runtimes));
    }

    private Outcome<Exception> ReleaseRuntime(SystemStage runtime, Outcome<Exception> result)
    {
        try {
            runtime.Dispose(deferWhileExecuting: true);
        }
        catch (Exception error) {
            if (!runtime.IsDisposed) World.DeferDisposal(runtime);
            return result.Combine(Outcome<Exception>.Failure(error));
        }
        return result;
    }

    private void DisposeRegistry(ScheduleRegistry registry)
    {
        registry.ScopeCount = 0;
        var runtimes = registry.TakeRuntimes(out var current);
        var result = Outcome<Exception>.Success.Attempt(registry,
            static (in item) => item.Registration?.Dispose());
        registry.Registration = null;

        if (registry.Slots.Count != 0) {
            var remaining = current ? null : registry.Slots.Select(static slot => slot.Runtime).ToHashSet();
            for (var i = runtimes.Length - 1; i >= 0; i--) {
                var runtime = runtimes[i];
                if (remaining != null && !remaining.Contains(runtime)) continue;
                result = ReleaseRuntime(runtime, result);
            }
            registry.Slots.Clear();
        }
        result.ThrowIfFailed();
    }

    private static int CompareTreeOrder(Entity cellA, int slotA, Entity cellB, int slotB)
    {
        var originalA = cellA;
        var originalB = cellB;
        if (cellA == cellB) {
            return slotA.CompareTo(slotB);
        }

        var depthA = cellA.GetUnchecked<Cell>().Depth;
        var depthB = cellB.GetUnchecked<Cell>().Depth;
        while (depthA > depthB) {
            (cellA, slotA) = StepUp(cellA);
            depthA--;
        }
        while (depthB > depthA) {
            (cellB, slotB) = StepUp(cellB);
            depthB--;
        }
        while (cellA != cellB) {
            ref var cellDataA = ref cellA.GetUnchecked<Cell>();
            ref var cellDataB = ref cellB.GetUnchecked<Cell>();
            var parentA = cellDataA.ParentEntity;
            var parentB = cellDataB.ParentEntity;
            if (!parentA.IsValid || !parentB.IsValid) {
                return cellDataA.Identity.Value.CompareTo(cellDataB.Identity.Value);
            }
            slotA = cellDataA.SlotInParent;
            slotB = cellDataB.SlotInParent;
            cellA = parentA;
            cellB = parentB;
        }
        var order = slotA.CompareTo(slotB);
        return order != 0
            ? order
            : originalA.GetUnchecked<Cell>().Identity.Value.CompareTo(
                originalB.GetUnchecked<Cell>().Identity.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Entity, int) StepUp(Entity cell)
    {
        ref var cellData = ref cell.GetUnchecked<Cell>();
        var parent = cellData.ParentEntity;
        return parent.IsValid
            ? (parent, cellData.SlotInParent)
            : throw new InvalidOperationException("Reactive cell has no parent.");
    }

    private bool TryDequeueDirty(out CellEntry entry)
    {
        if (!_dirtyDepths.TryPeek(out var queue, out _)) {
            entry = default;
            return false;
        }
        entry = queue.Dequeue();
        if (queue.Count == 0) {
            _dirtyDepths.Dequeue();
        }
        return true;
    }

    private struct CellSignature<TProps> : ISpecSignatureHandler
        where TProps : struct, ISpec
    {
        public CellFactory<TProps>? Factory;

        public void Handle<TSpec, TState, TTree>()
            where TSpec : struct, ISpec<TSpec, TState, TTree>
            where TState : struct
            where TTree : struct, ITerm<TTree>
        {
            if (Factory != null) {
                throw new InvalidOperationException("The mounted spec provided multiple reactive signatures.");
            }
            if (CellExpander<TSpec, TState, TTree>.Instance is not CellFactory<TProps> factory) {
                throw new InvalidOperationException("The reactive signature must describe the mounted spec.");
            }
            Factory = factory;
        }
    }
}
