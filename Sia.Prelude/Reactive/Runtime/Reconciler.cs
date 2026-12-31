using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sia.Reactors;

namespace Sia.Reactive;

public sealed class Reconciler : ReactorBase, IScheduleSource
{
    private readonly record struct CellEntry(EntityReference Cell, NodeIdentity Identity);
    private readonly record struct PendingCleanup(Action Callback, Entity Cell);
    private struct PendingSetup(IEffectSetup effect, Entity cell)
    {
        public readonly IEffectSetup Effect = effect;
        public long Version;
        public readonly Entity Cell = cell;
    }

    public int MaxFlushPasses {
        get;
        set {
            if (_scheduler != null) World.EnsureOwnerThread();
            field = value;
        }
    } = 100;

    private readonly Dictionary<int, Queue<CellEntry>> _dirtyByDepth = [];
    private readonly PriorityQueue<Queue<CellEntry>, int> _dirtyDepths = new();
    private readonly List<CellEntry> _pendingWork = [];
    private List<IChange>? _changes;
    private int _changeCount;
    private List<PendingCleanup> _effectCleanups = [];
    private List<PendingSetup> _effectSetups = [];
    private SubscriptionBinding? _bindings;
    private List<PendingCleanup>? _spareEffectCleanups;
    private List<PendingSetup>? _spareEffectSetups;
    private readonly Dictionary<long, (EntityReference Cell, long ReleaseVersion)> _roots = [];
    private HashSet<Entity>? _nestedMounts;
    private EffectWrites? _effectWrites;
    private readonly SparseSet<IEntityHost> _graphHosts = [];
    private Entity _expandingCell;
    private Entity _reconcilingCell;
    private bool _flushing;
    private long _nextIdentity;

    private readonly Dictionary<Type, List<ScheduleRegistry>> _schedules = [];
    private readonly List<ScheduleRegistry> _rebuildQueue = [];
    private ScheduleRegistry? _rebuilding;
    private readonly Dictionary<int, Stack<CellSlot[]>> _cellSlotPools = [];
    private readonly Dictionary<Type, Stack<IRecyclableForEachCleanup>> _eachIndexPools = [];
    private readonly Stack<List<DestroyFrame>> _destroyWorklistPool = [];
    private readonly Stack<List<Entity>> _destroyChildrenPool = [];
    private Scheduler? _scheduler;
    private ScheduleRegistration? _sourceRegistration;
    private enum Retirement { None, Pending, Complete }
    private Retirement _retirement;
    private int _destroyDepth;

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
                    registry.Registration = scheduler.RegisterEntry(registry.Label, registry);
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
        world.EnsureOwnerThread();
        if (!ReferenceEquals(world, World)) {
            throw new InvalidOperationException("The reconciler belongs to another world.");
        }
        if (_scheduler == null) return;
        using var lifecycle = new World.LifecycleScope(world);
        _retirement = Retirement.Pending;
        world.OnAddonCreated -= OnAddonCreated;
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
        _effectSetups.Clear();
        _bindings = null;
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
        World.EnsureOwnerThread();
        if (_scheduler.IsDisposed && World.TryGetAddon<Scheduler>(out var scheduler) && !scheduler.IsDisposed) {
            BindScheduler(scheduler);
        }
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

    internal object StateIdentity => _roots;

    internal EntityReference GetStateReference(Entity cell, NodeIdentity identity)
    {
        var reference = new EntityReference(cell);
        var expanding = cell == _expandingCell;
        if (!expanding) EnsureActive();
        ref var data = ref ResolveCellUnchecked(cell);
        if (!Unsafe.IsNullRef(ref data) && data.Identity == identity) {
            if (expanding) return reference;
            if (_graphHosts.UnsafeRawValues.Contains(cell.Host)
                && FindRoot(cell) is { IsValid: true } root
                && _roots.TryGetValue(root.GetUnchecked<Cell>().Identity.Value, out var entry)
                && entry.Cell.Matches(root)) return reference;
        }
        else if (expanding) EnsureActive();
        throw new ArgumentException("The state does not belong to this reconciler.", nameof(cell));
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

    internal void QueueEffectCleanup(Action cleanup, bool prepend = false)
    {
        var pending = new PendingCleanup(cleanup, _reconcilingCell);
        if (prepend) {
            _effectCleanups.Insert(0, pending);
        }
        else {
            _effectCleanups.Add(pending);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void QueueEffectSetup(IEffectSetup effect)
    {
        var pending = new PendingSetup(effect, _reconcilingCell);
        if (_reconcilingCell == default) pending.Version = effect.Commit();
        _effectSetups.Add(pending);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void QueueSubscription(SubscriptionBinding binding, bool mounted)
    {
        if (mounted) {
            binding.Next = _bindings;
            _bindings = binding;
        }
        else {
            binding.Cell = _reconcilingCell;
            _effectSetups.Add(new(binding, _reconcilingCell));
        }
    }

    private void DeferBindings()
    {
        while (_bindings is { } binding) {
            _bindings = binding.Next;
            binding.Next = null;
            _effectSetups.Add(new(binding, binding.Cell));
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
        foreach (var setup in _effectSetups) yield return FindRoot(setup.Cell);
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

    private interface IChange
    {
        void Finish(Reconciler owner, bool commit);
    }

    private sealed class Change<T> : IChange
    {
        public T State = default!;
        public Action<Reconciler, T, bool> Apply = null!;

        public void Finish(Reconciler owner, bool commit)
        {
            var state = State;
            State = default!;
            Apply(owner, state, commit);
        }
    }

    internal void Track<T>(in T state, Action<Reconciler, T, bool> apply)
    {
        _changes ??= [];
        if (_changeCount == _changes.Count) _changes.Add(new Change<T>());
        if (_changes[_changeCount] is not Change<T> change) {
            _changes[_changeCount] = change = new Change<T>();
        }
        change.State = state;
        change.Apply = apply;
        _changeCount++;
    }

    internal Outcome<Exception> FinishChanges(Outcome<Exception> result)
    {
        var commit = result.IsSuccess;
        for (var i = 0; i < _changeCount; i++) {
            var change = _changes![commit ? i : _changeCount - 1 - i];
            result = result.Attempt((Owner: this, change, commit),
                static (in item) => item.change.Finish(item.Owner, item.commit));
        }
        _changeCount = 0;
        return result;
    }

    private void ExpandCell(Entity cell, Expander expander)
    {
        _reconcilingCell = cell;
        var mark = _pendingWork.Count;
        var setupMark = _effectSetups.Count;
        var bindingMark = _bindings;
        var rendered = false;
        try {
            expander.Expand(this, cell);
            rendered = true;
            if (_changeCount != 0) FinishChanges(Outcome<Exception>.Success).ThrowIfFailed();
            ref var data = ref ResolveCell(cell);
            if (Unsafe.IsNullRef(ref data)) throw new ObjectDisposedException(nameof(Cell));
            data.Expanded = true;
            data.Rebinding = false;
        }
        catch (Exception error) {
            _reconcilingCell = default;
            var result = Outcome<Exception>.Failure(error);
            if (!rendered) {
                if (_changeCount != 0) result = FinishChanges(result);
                AbortEffects(cell, setupMark, bindingMark);
            }
            ref var data = ref ResolveCell(cell);
            if (!Unsafe.IsNullRef(ref data)) {
                InvalidateEffect(cell);
                if (data.Rebinding) EnqueueDirty(cell, ref data);
            }
            result = RollbackNestedMount(cell, result);
            FinishRetirement(result).ThrowFailure();
        }
        finally {
            _reconcilingCell = default;
            if (_pendingWork.Count > mark) {
                _pendingWork.Reverse(mark, _pendingWork.Count - mark);
            }
        }
        if (_retirement == Retirement.Pending) {
            FinishRetirement(Outcome<Exception>.Failure(new ObjectDisposedException(nameof(Reconciler)))).ThrowFailure();
        }
    }

    internal void BeginExpansion(Entity cell, scoped in Cell data)
    {
        if (_expandingCell.IsValid) {
            throw new InvalidOperationException("Reactive expansions cannot be nested.");
        }
        _expandingCell = cell;
        data.States?.BeginExpansion();
        data.PendingContextDependencies?.Clear();
    }

    internal GraphContext CompleteExpansion(Entity cell)
    {
        try {
            ref var data = ref cell.GetUnchecked<Cell>();
            data.States?.CompleteExpansion();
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
            (data.ContextDependencies, data.PendingContextDependencies) =
                (current, previous);
            return new GraphContext(this, cell, data.Slots, data.Depth, data.Schedule, data.Scope) {
                Output = data.Output,
            };
        }
        finally {
            _expandingCell = default;
        }
    }

    internal void AbortExpansion()
        => _expandingCell = default;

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

    internal NodeIdentity NextIdentity()
        => new(++_nextIdentity);

    internal CellSlot[] RentCellSlots(int length)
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
        return _eachIndexPools.TryGetValue(type, out var pool)
            && pool.TryPop(out var index)
                ? (EachIndex<TKey>)index
                : new EachIndex<TKey>();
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
        Entity output = default;
        try {
            return host.Create(components, out output);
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
        return ((ArrayEntityHost<TEntity>)rawHost).Create(initial);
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
        var factory = new CellFactory<TSpec>(
            this,
            props,
            parent,
            depth,
            slotInParent,
            schedule,
            scope,
            output);
        TSpec.HandleSignature(ref factory);
        return factory.Result.IsValid
            ? factory.Result
            : throw new InvalidOperationException("Reactive cell factory produced no entity.");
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
                    if (!child.IsValid || child.Host.World != null) continue;
                    if (child.ContainsUnchecked<Cell>()) {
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
        || _effectSetups.Count != 0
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

                if (_bindings != null || _effectSetups.Count != 0) CommitEffects();
                if (_nestedMounts is { Count: > 0 } mounts && (_effectSetups.Count != 0 || _effectCleanups.Count != 0)) {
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
                    && _effectSetups.Count == 0 && _dirtyDepths.Count == 0) {
                    nested.Clear();
                }
                else {
                    nested.IntersectWith(PendingRoots());
                }
            }
        }
    }

    private sealed class EffectWrites
    {
        private readonly Dictionary<Entity, (int Pass, HashSet<Entity> Sources)> _writers = [];
        public readonly HashSet<Entity> Nested = [];
        public Entity Source;
        public int Pass;

        public void Record(Entity cell)
        {
            if (Source == default) return;
            var target = FindRoot(cell);
            if (!_writers.TryGetValue(target, out var entry)) {
                _writers.Add(target, (Pass, [Source]));
                return;
            }
            if (entry.Pass != Pass) {
                entry.Sources.Clear();
                _writers[target] = (Pass, entry.Sources);
            }
            entry.Sources.Add(Source);
        }

        public IEnumerable<Entity> CyclicMounts()
        {
            var visited = new HashSet<(Entity, bool)>();
            var pending = new Stack<(Entity Cell, bool Current)>();
            foreach (var target in Nested) {
                if (!_writers.ContainsKey(target)) continue;
                pending.Clear();
                visited.Clear();
                pending.Push((target, false));
                while (pending.TryPop(out var step)) {
                    if (!visited.Add(step) || !_writers.TryGetValue(step.Cell, out var prior)) continue;
                    var current = step.Current || prior.Pass == Pass;
                    if (current && prior.Sources.Contains(target)) {
                        yield return target;
                        break;
                    }
                    foreach (var source in prior.Sources) pending.Push((source, current));
                }
            }
        }
    }

    private static void InvalidateEffect(Entity cell)
    {
        while (cell.IsValid) {
            ref var data = ref ResolveCellUnchecked(cell);
            if (Unsafe.IsNullRef(ref data)) return;
            data.Invalidated = true;
            cell = data.ParentEntity;
        }
    }

    private static Entity ForwardingParent(Entity cell)
    {
        var parent = cell.GetUnchecked<Cell>().ParentEntity;
        if (!parent.IsValid) return default;
        foreach (ref readonly var slot in parent.GetUnchecked<Cell>().Slots.AsSpan()) {
            var output = slot.Entity;
            if (output != default && !output.ContainsUnchecked<Cell>()) return default;
        }
        return parent;
    }

    private void AbortEffects(Entity cell, int start, SubscriptionBinding? bindingMark)
    {
        while (_bindings is { } binding && binding != bindingMark) {
            _bindings = binding.Next;
            binding.Next = null;
            binding.Abort();
        }
        while (cell.IsValid) {
            for (var i = _effectSetups.Count - 1; i >= start; i--) {
                var setup = _effectSetups[i];
                if (setup.Version != 0 || setup.Cell != cell) continue;
                setup.Effect.Abort();
                _effectSetups.RemoveAt(i);
            }
            if (_bindings != null) DeferBindings();
            if (_effectSetups.Count == 0) break;
            start = 0;
            cell = ForwardingParent(cell);
        }
    }

    private void FinishInterruptedExpansion(Exception error)
    {
        DeferBindings();
        HashSet<Entity>? waiting = null;
        if (_effectSetups.Count != 0 && (_pendingWork.Count != 0 || _dirtyDepths.Count != 0)) {
            waiting = [];
            foreach (var pending in PendingCells()) {
                var cell = pending;
                while (cell.IsValid && waiting.Add(cell)) cell = ForwardingParent(cell);
            }
        }
        CommitEffects(waiting);
        DrainEffectCleanups(Outcome<Exception>.Failure(error)).ThrowFailure();
    }

    private void CommitEffects(HashSet<Entity>? waiting = null)
    {
        while (_bindings is { } binding) {
            _bindings = binding.Next;
            binding.Next = null;
            binding.Commit();
        }
        if (_effectSetups.Count == 0) return;
        try {
            foreach (ref var setup in CollectionsMarshal.AsSpan(_effectSetups)) {
                if (setup.Version != 0 || waiting?.Contains(setup.Cell) == true) continue;
                _reconcilingCell = setup.Cell;
                setup.Version = setup.Effect.Commit();
            }
        }
        finally {
            _reconcilingCell = default;
        }
    }

    private Outcome<Exception> DrainEffectCleanups(Outcome<Exception> result)
    {
        while (_effectCleanups.Count != 0) {
            var cleanups = TakeEffectBatch(ref _effectCleanups, ref _spareEffectCleanups);
            var previous = _effectWrites?.Source ?? default;
            try {
                var actions = CollectionsMarshal.AsSpan(cleanups);
                for (var index = actions.Length - 1; index >= 0; index--) {
                    ref readonly var cleanup = ref actions[index];
                    if (_effectWrites != null) _effectWrites.Source = FindRoot(cleanup.Cell);
                    try {
                        cleanup.Callback();
                    }
                    catch (Exception error) {
                        InvalidateEffect(cleanup.Cell);
                        result = result.Combine(Outcome<Exception>.Failure(error));
                        result = RollbackNestedMount(cleanup.Cell, result);
                    }
                }
            }
            finally {
                if (_effectWrites != null) _effectWrites.Source = previous;
                ReturnEffectBatch(cleanups, ref _spareEffectCleanups);
            }
        }
        return result;
    }

    private void DrainEffects()
    {
        if (_effectCleanups.Count == 0 && _effectSetups.Count == 0) return;

        var result = DrainEffectCleanups(Outcome<Exception>.Success);
        if (_effectSetups.Count != 0) {
            List<Entity>? failed = null;
            var setups = TakeEffectBatch(ref _effectSetups, ref _spareEffectSetups);
            try {
                foreach (ref readonly var setup in CollectionsMarshal.AsSpan(setups)) {
                    if (setup.Version == IEffectSetup.NoSetup) continue;
                    try {
                        if (_effectWrites != null) _effectWrites.Source = FindRoot(setup.Cell);
                        setup.Effect.RunSetup(setup.Version);
                    }
                    catch (Exception error) {
                        InvalidateEffect(setup.Cell);
                        result = result.Combine(Outcome<Exception>.Failure(error));
                        if (_nestedMounts is { Count: > 0 }) {
                            (failed ??= []).Add(setup.Cell);
                        }
                    }
                }
            }
            finally {
                if (_effectWrites != null) _effectWrites.Source = default;
                ReturnEffectBatch(setups, ref _spareEffectSetups);
            }
            if (failed != null) {
                foreach (var cell in failed) {
                    result = RollbackNestedMount(cell, result);
                }
            }
        }
        if (!result.IsSuccess || _retirement != Retirement.None) result = DrainEffectCleanups(result);
        result.ThrowIfFailed();
    }

    private static List<T> TakeEffectBatch<T>(ref List<T> pending, ref List<T>? spare)
    {
        // A callback can enqueue work or drain it recursively. Keep this batch detached.
        var batch = pending;
        pending = spare ?? [];
        spare = null;
        return batch;
    }

    private static void ReturnEffectBatch<T>(List<T> batch, ref List<T>? spare)
    {
        batch.Clear();
        spare ??= batch;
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
        var registry = new ScheduleRegistry(label) { World = World };
        if (!_schedules.TryGetValue(labelType, out var registries)) {
            registries = [];
            _schedules.Add(labelType, registries);
        }
        registries.Add(registry);
        try {
            registry.Registration = (_scheduler
                ?? throw new InvalidOperationException("The reconciler is not initialized."))
                .RegisterEntry(label, registry);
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

    internal void DestroySlot(Entity slot)
    {
        if (slot.ContainsUnchecked<Cell>()) {
            DestroyCell(slot, slot.GetUnchecked<Cell>().Identity);
            return;
        }

        var worklist = RentDestroyWorklist();
        Outcome<Exception> result;
        try {
            result = ProcessNonCellSlot(slot, worklist, Outcome<Exception>.Success);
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
        if (slot.Entity is { IsValid: true } entity) {
            DestroySlot(entity);
        }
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
        if (!_flushing && _effectSetups.Count != 0) {
            _effectSetups.RemoveAll(static setup => setup.Cell != default && !setup.Cell.IsValid);
        }
        if (_retirement == Retirement.Pending) result = FinishRetirement(result);
        result.ThrowIfFailed();
    }

    private struct DestroyFrame(
        Entity owner, CellSlot[] slots, int slotCount, IRecyclableForEachCleanup? recyclable,
        bool isEachNode, List<Entity>? children = null)
    {
        public readonly Entity Owner = owner;
        public readonly CellSlot[] Slots = slots;
        public readonly int SlotCount = slotCount;
        public readonly IRecyclableForEachCleanup? Recyclable = recyclable;
        public readonly bool IsEachNode = isEachNode;
        public readonly List<Entity>? Children = children;
        public int Cursor = isEachNode ? 0 : slotCount - 1;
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

    private void ReturnEachChildren(in DestroyFrame frame)
    {
        if (frame.Children is { } children) {
            children.Clear();
            _destroyChildrenPool.Push(children);
        }
        else if (frame.Recyclable != null && frame.Slots.Length != 0) {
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
        worklist.Add(new DestroyFrame(cell, data.Slots, data.Slots.Length, recyclable: null, isEachNode: false));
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
            var cleanup = entity.GetUnchecked<EachNode>().Cleanup;
            DestroyFrame frame;
            if (cleanup is IRecyclableForEachCleanup recyclable) {
                var slots = recyclable.RentChildren(out var count);
                frame = new DestroyFrame(entity, slots, count, recyclable, isEachNode: true);
            }
            else {
                var children = _destroyChildrenPool.TryPop(out var pooled) ? pooled : [];
                try {
                    cleanup.CollectChildren(children);
                }
                catch {
                    children.Clear();
                    _destroyChildrenPool.Push(children);
                    throw;
                }
                frame = new DestroyFrame(entity, [], children.Count, recyclable: null,
                    isEachNode: true, children);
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
        else if (entity.ContainsUnchecked<EffectNode>()) {
            result = result.Attempt(entity.GetUnchecked<EffectNode>().Cleanup,
                static (in IEffectCleanup cleanup) => cleanup.Unmount());
        }
        return ReleaseSlot(entity, result);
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
        result = result.Attempt(frame.Owner, static (in value) => value.Host?.Release(value));
        if (result.IsSuccess && frame.Recyclable != null) {
            ReturnEachIndex(frame.Recyclable);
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
                Entity entity;
                if (frame.Children is { } children) {
                    entity = children[frame.Cursor];
                    children[frame.Cursor] = default;
                }
                else {
                    entity = frame.Slots[frame.Cursor].Entity;
                    frame.Slots[frame.Cursor] = default;
                }
                frame.Cursor += frame.IsEachNode ? 1 : -1;

                // Child traversal can grow the list. The parent frame has already advanced.
                if (!entity.IsValid) {
                    continue;
                }
                if (entity.ContainsUnchecked<Cell>()) {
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

        SystemChain.Entry?[] entries = slots.Count == 0 ? [] : new SystemChain.Entry?[slots.Count];
        var sortedSlots = CollectionsMarshal.AsSpan(slots);
        for (var i = 0; i < sortedSlots.Length; i++) {
            entries[i] = sortedSlots[i].Entry;
        }
        var order = Planner.PlanOrder(entries);
        SystemChain.Entry[] planEntries = order.IsEmpty ? [] : new SystemChain.Entry[order.Length];
        SystemStage[] runtimes = order.IsEmpty ? [] : new SystemStage[order.Length];
        var built = 0;
        try {
            while (built < order.Length) {
                var index = order[built];
                var slot = slots[index];
                planEntries[built] = entries[index].GetValueOrDefault();
                runtimes[built] = slot.Runtime ??
                    new SystemStage(World, new ExecutionPlan(ImmutableArray.Create(slot.Entry)));
                built++;
                if (registry.ScopeCount == 0) throw new ObjectDisposedException(nameof(ScheduleRegistry));
            }
        }
        catch (Exception error) {
            var result = Outcome<Exception>.Failure(error);
            for (var i = built - 1; i >= 0; i--) {
                if (registry.ScopeCount == 0 || slots[order[i]].Runtime == null) {
                    result = ReleaseRuntime(runtimes[i], result);
                }
            }
            result.ThrowFailure();
        }
        for (var i = 0; i < order.Length; i++) {
            var index = order[i];
            var slot = slots[index];
            if (slot.Runtime == null) slots[index] = slot with { Runtime = runtimes[i] };
        }
        registry.CurrentPlan = new ExecutionPlan(ImmutableCollectionsMarshal.AsImmutableArray(planEntries));
        registry.RuntimeOrder = ImmutableCollectionsMarshal.AsImmutableArray(runtimes);
        registry.Version++;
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
        registry.World = null;
        var current = registry.CurrentPlan != null;
        if (current) registry.InvalidatePlan();
        var runtimes = registry.RuntimeOrder;
        registry.RuntimeOrder = [];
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

    private struct CellFactory<TProps>(
        Reconciler reconciler, TProps props, Entity parent, int depth, int slotInParent,
        ScheduleRegistry? schedule, ContextScope? scope, Entity output)
        : ISpecSignatureHandler
        where TProps : struct, ISpec
    {
        public Entity Result;

        private readonly Reconciler _reconciler = reconciler;
        private TProps _props = props;
        private readonly EntityReference _parent = parent.IsValid ? new(parent) : default;
        private readonly int _depth = depth;
        private readonly int _slotInParent = slotInParent;
        private readonly ScheduleRegistry? _schedule = schedule;
        private readonly ContextScope? _scope = scope;
        private readonly Entity _output = output;

        public void Handle<TSpec, TState, TTree>()
            where TSpec : struct, ISpec<TSpec, TState, TTree>
            where TState : struct
            where TTree : struct, ITerm<TTree>
        {
            ref var typedProps = ref Unsafe.As<TProps, TSpec>(ref _props);
            var state = TSpec.InitialState(typedProps);
            var identity = _reconciler.NextIdentity();
            var cell = _reconciler.CreateGraphEntity(HList.From(
                typedProps,
                state,
                new PrevTree<TTree>(),
                new Cell {
                    Identity = identity,
                    Parent = _parent.GetOrDefault(),
                    Depth = _depth,
                    SlotInParent = _slotInParent,
                    Slots = _reconciler.RentCellSlots(TTree.SlotCount),
                    Expander = Expander<TSpec, TState, TTree>.Instance,
                    Schedule = _schedule,
                    Scope = _scope,
                    Output = _output,
                }));
            cell.GetUnchecked<Cell>().Bind(cell);
            Result = cell;
            _reconciler._pendingWork.Add(new(new(cell), identity));
        }
    }
}
