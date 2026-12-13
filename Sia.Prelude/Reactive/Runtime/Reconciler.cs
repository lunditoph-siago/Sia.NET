using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sia.Reactors;

namespace Sia.Reactive;

public sealed class Reconciler : ReactorBase, IScheduleSource
{
    private readonly record struct DirtyEntry(EntityReference Cell, NodeIdentity Identity);
    private readonly record struct PendingEntry(EntityReference Cell, NodeIdentity Identity);
    private readonly struct PendingSetup(IEffectSetup effect, long version)
    {
        public readonly IEffectSetup Effect = effect;
        public readonly long Version = version;
    }

    public int MaxFlushPasses { get; set; } = 100;

    private readonly Dictionary<int, Queue<DirtyEntry>> _dirtyByDepth = [];
    private readonly PriorityQueue<Queue<DirtyEntry>, int> _dirtyDepths = new();
    private readonly List<PendingEntry> _pendingWork = [];
    private List<Action> _effectCleanups = [];
    private List<PendingSetup> _effectSetups = [];
    private List<Action>? _spareEffectCleanups;
    private List<PendingSetup>? _spareEffectSetups;
    private readonly Dictionary<long, EntityReference> _roots = [];
    private readonly SparseSet<IEntityHost> _graphHosts = [];
    private Entity _expandingCell;
    private bool _reconciling;
    private bool _flushing;
    private long _nextIdentity;

    private readonly Dictionary<Type, List<ScheduleRegistry>> _schedules = [];
    private readonly List<ScheduleRegistry> _rebuildQueue = [];
    private readonly Dictionary<int, Stack<CellSlot[]>> _cellSlotPools = [];
    private readonly Dictionary<Type, Stack<IRecyclableForEachCleanup>> _eachIndexPools = [];
    private readonly Stack<List<DestroyFrame>> _destroyWorklistPool = [];
    private readonly Stack<List<Entity>> _destroyChildrenPool = [];
    private Scheduler? _scheduler;
    private ScheduleRegistration? _sourceRegistration;

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            _scheduler = world.AcquireAddon<Scheduler>();
            _sourceRegistration = _scheduler.RegisterSource(this);
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt(() => base.OnUninitialize(world))
                .ThrowFailure();
        }
    }

    public override void OnUninitialize(World world)
    {
        var result = Outcome<Exception>.Success;
        result = result.Attempt(() => _sourceRegistration?.Dispose());
        _sourceRegistration = null;
        foreach (var (identity, reference) in _roots.ToArray()) {
            if (reference.TryGet(out var cell)) {
                result = result.Attempt(() => DestroyCell(cell, new(identity)));
            }
        }
        _roots.Clear();
        result = result.Attempt(DrainEffects);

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
        _scheduler = null;
        _expandingCell = default;
        result = result.Attempt(() => base.OnUninitialize(world));
        result.ThrowIfFailed();
    }

    void IScheduleSource.OnBeginTick() => Flush();
    void IScheduleSource.OnBeforeSchedule(ScheduleLabel label) => Flush();

    public MountHandle<TSpec> Mount<TSpec>(in TSpec props)
        where TSpec : struct, ISpec
    {
        var cell = MountSub(
            props,
            parent: default,
            depth: 0,
            slotInParent: -1,
            schedule: null,
            scope: null,
            output: default);
        var identity = cell.GetUnchecked<Cell>().Identity;
        _roots.Add(identity.Value, new(cell));
        try {
            Flush();
            return new(this, cell, identity);
        }
        catch (Exception error) {
            _roots.Remove(identity.Value);
            var operation = (Owner: this, Cell: cell, Identity: identity);
            return Outcome<Exception>.Failure(error)
                .Attempt(operation,
                    static (in (Reconciler Owner, Entity Cell, NodeIdentity Identity) value)
                        => value.Owner.DestroyCell(value.Cell, value.Identity))
                .ThrowFailure<MountHandle<TSpec>>();
        }
    }

    internal void Unmount(Entity cell, NodeIdentity identity)
    {
        if (_reconciling) {
            throw new InvalidOperationException(
                "Reactive mounts cannot be unmounted while a spec is expanding "
                + "or its tree is reconciling.");
        }
        if (!IsCell(cell, identity)) {
            throw new ObjectDisposedException(nameof(MountHandle<int>));
        }
        _roots.Remove(identity.Value);
        var operation = (Owner: this, Cell: cell, Identity: identity);
        var result = Outcome<Exception>.Success
            .Attempt(operation,
                static (in (Reconciler Owner, Entity Cell, NodeIdentity Identity) value)
                    => value.Owner.DestroyCell(value.Cell, value.Identity))
            .Attempt(this, static (in Reconciler owner) => owner.DrainEffects());
        result.ThrowIfFailed();
    }

    internal void UpdateMount<TProps>(Entity cell, in TProps props)
        where TProps : struct
    {
        cell.GetUnchecked<TProps>() = props;
        EnqueueDirty(cell);
    }

    internal void InvalidateMount(Entity cell)
        => EnqueueDirty(cell);

    internal void QueueEffectCleanup(Action cleanup, bool prepend = false)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (prepend) {
            _effectCleanups.Insert(0, cleanup);
        }
        else {
            _effectCleanups.Add(cleanup);
        }
    }

    internal void QueueEffectSetup(IEffectSetup effect, long version)
        => _effectSetups.Add(new(effect, version));

    private void ExpandCell(Entity cell)
    {
        _reconciling = true;
        var mark = _pendingWork.Count;
        try {
            cell.GetUnchecked<Cell>().Expander.Expand(this, cell);
            cell.GetUnchecked<Cell>().Expanded = true;
        }
        finally {
            _reconciling = false;
            if (_pendingWork.Count > mark) {
                _pendingWork.Reverse(mark, _pendingWork.Count - mark);
            }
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
    internal bool IsCell(Entity cell, NodeIdentity identity)
    {
        if (!cell.IsValid || !cell.ContainsUnchecked<Cell>()) {
            return false;
        }
        ref var data = ref cell.GetUnchecked<Cell>();
        return data.Identity == identity && !data.IsDestroying;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsCell(EntityReference cell, NodeIdentity identity)
    {
        if (!cell.IsValid || !cell.ContainsUnchecked<Cell>()) {
            return false;
        }
        ref var data = ref cell.GetUnchecked<Cell>();
        return data.Identity == identity && !data.IsDestroying;
    }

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

    internal Entity Validate(in CellSlot slot)
        => slot.Entity;

    internal Entity CreateOutput<TList>(in TList components)
        where TList : struct, IHList
    {
        var host = World.GetArrayHost<TList>();
        Entity output = default;
        try {
            return host.Create(components, out output);
        }
        catch (Exception error) {
            return Outcome<Exception>.Failure(error)
                .Attempt(output, static (in value) => value.Host?.Release(value))
                .ThrowFailure<Entity>();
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
        }
        return ((ArrayEntityHost<TEntity>)rawHost).Create(initial);
    }

    private Outcome<Exception> DisposeGraphHosts(Outcome<Exception> result)
    {
        var hosts = _graphHosts.UnsafeRawValues;
        for (var i = 0; i < hosts.Count; i++) {
            result = result.Attempt(hosts[i], static (in IEntityHost host) => host.Dispose());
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

    internal void EnqueueDirty(Entity cell)
    {
        if (!cell.IsValid || !cell.ContainsUnchecked<Cell>()) {
            return;
        }
        ref var cellData = ref cell.GetUnchecked<Cell>();
        if (cellData.InDirty) {
            return;
        }
        cellData.InDirty = true;
        var entry = new DirtyEntry(new(cell), cellData.Identity);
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

    private void EnqueuePendingWork(Entity cell)
        => _pendingWork.Add(new(new(cell), cell.GetUnchecked<Cell>().Identity));

    public void Flush()
    {
        if (_flushing) {
            return;
        }
        _flushing = true;
        try {
            for (var pass = 0; ; pass++) {
                try {
                    while (true) {
                        if (_pendingWork.Count > 0) {
                            var entry = _pendingWork[^1];
                            _pendingWork.RemoveAt(_pendingWork.Count - 1);

                            if (!entry.Cell.TryGet(out var pendingCell)
                                || !IsCell(pendingCell, entry.Identity)) {
                                continue;
                            }
                            ExpandCell(pendingCell);
                            continue;
                        }
                        if (TryDequeueDirty(out var dirtyEntry)) {
                            if (!dirtyEntry.Cell.TryGet(out var cell)
                                || !IsCell(cell, dirtyEntry.Identity)) {
                                continue;
                            }
                            ref var cellData = ref cell.GetUnchecked<Cell>();
                            if (!cellData.InDirty) {
                                continue;
                            }
                            cellData.InDirty = false;
                            ExpandCell(cell);
                            continue;
                        }
                        if (_rebuildQueue.Count > 0) {
                            var registry = _rebuildQueue[^1];
                            _rebuildQueue.RemoveAt(_rebuildQueue.Count - 1);
                            registry.RebuildQueued = false;
                            try {
                                RebuildStage(registry);
                            }
                            catch {
                                QueueRebuild(registry);
                                throw;
                            }
                            continue;
                        }
                        break;
                    }
                }
                catch (Exception error) {
                    var result = DrainEffectCleanups(
                        Outcome<Exception>.Failure(error));
                    result.ThrowFailure();
                }

                DrainEffects();

                if (_pendingWork.Count == 0
                    && _dirtyDepths.Count == 0
                    && _rebuildQueue.Count == 0
                    && _effectSetups.Count == 0
                    && _effectCleanups.Count == 0) {
                    break;
                }
                if (pass + 1 >= MaxFlushPasses) {
                    throw new InvalidOperationException(
                        $"Reactive flush did not settle after {MaxFlushPasses} "
                        + "passes. Effects or the state changes they trigger may "
                        + "be retriggering each other indefinitely; increase "
                        + "Reconciler.MaxFlushPasses if this many settle passes "
                        + "is expected.");
                }
            }
        }
        finally {
            _flushing = false;
        }
    }

    private Outcome<Exception> DrainEffectCleanups(
        Outcome<Exception> result)
    {
        if (_effectCleanups.Count == 0) {
            return result;
        }
        var cleanups = TakeEffectBatch(ref _effectCleanups, ref _spareEffectCleanups);
        try {
            var actions = CollectionsMarshal.AsSpan(cleanups);
            for (var index = actions.Length - 1; index >= 0; index--) {
                result = result.Attempt(actions[index]);
            }
            return result;
        }
        finally {
            ReturnEffectBatch(cleanups, ref _spareEffectCleanups);
        }
    }

    private void DrainEffects()
    {
        var result = DrainEffectCleanups(Outcome<Exception>.Success);
        if (_effectSetups.Count != 0) {
            var setups = TakeEffectBatch(ref _effectSetups, ref _spareEffectSetups);
            try {
                foreach (ref readonly var setup in CollectionsMarshal.AsSpan(setups)) {
                    result = result.Attempt(setup,
                        static (in PendingSetup work) => work.Effect.RunSetup(work.Version));
                }
            }
            finally {
                ReturnEffectBatch(setups, ref _spareEffectSetups);
            }
        }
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
        var registry = new ScheduleRegistry(label);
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
        if (Validate(slot) is { IsValid: true } entity) {
            DestroySlot(entity);
        }
    }

    private void DestroyCell(Entity cell, NodeIdentity identity)
    {
        if (!IsCell(cell, identity)) {
            return;
        }

        var worklist = RentDestroyWorklist();
        Outcome<Exception> result;
        try {
            PushCellFrame(worklist, cell, identity);
            result = DrainDestroyWorklist(worklist, Outcome<Exception>.Success);
        }
        finally {
            ReturnDestroyWorklist(worklist);
        }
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

    private void PushCellFrame(List<DestroyFrame> worklist, Entity cell, NodeIdentity identity)
    {
        ref var data = ref cell.GetUnchecked<Cell>();
        data.IsDestroying = true;
        data.InDirty = false;
        _roots.Remove(identity.Value);
        if (data.ContextDependencies is { } dependencies) {
            foreach (var scope in dependencies) {
                scope.RemoveConsumer(identity.Value);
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
                result = result.Attempt(runtime,
                    static (in SystemStage stage) => stage.Dispose(deferWhileExecuting: true));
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
        result = result.Attempt(entity, static (in value) => value.Host?.Release(value));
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
                    entity = Validate(frame.Slots[frame.Cursor]);
                    frame.Slots[frame.Cursor] = default;
                }
                frame.Cursor += frame.IsEachNode ? 1 : -1;

                // Child traversal can grow the list. The parent frame has already advanced.
                if (!entity.IsValid) {
                    continue;
                }
                if (entity.ContainsUnchecked<Cell>()) {
                    var identity = entity.GetUnchecked<Cell>().Identity;
                    if (IsCell(entity, identity)) {
                        PushCellFrame(worklist, entity, identity);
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
        registry.ScopeCount = 0;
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
        List<(int Index, SystemStage Runtime)>? created = null;
        try {
            for (var planIndex = 0; planIndex < order.Length; planIndex++) {
                var index = order[planIndex];
                var slot = slots[index];
                var runtime = slot.Runtime;
                if (runtime == null) {
                    runtime = new SystemStage(World, new ExecutionPlan(ImmutableArray.Create(slot.Entry)));
                    slots[index] = slot with { Runtime = runtime };
                    (created ??= []).Add((index, runtime));
                }
                planEntries[planIndex] = entries[index].GetValueOrDefault();
                runtimes[planIndex] = runtime;
            }
        }
        catch (Exception error) {
            var result = Outcome<Exception>.Failure(error);
            if (created != null) {
                for (var i = created.Count - 1; i >= 0; i--) {
                    var item = created[i];
                    slots[item.Index] = slots[item.Index] with {
                        Runtime = null,
                    };
                    result = result.Attempt(item.Runtime.Dispose);
                }
            }
            result.ThrowFailure();
        }
        registry.CurrentPlan = new ExecutionPlan(ImmutableCollectionsMarshal.AsImmutableArray(planEntries));
        registry.RuntimeOrder = ImmutableCollectionsMarshal.AsImmutableArray(runtimes);
        registry.Version++;
    }

    private static void DisposeRegistry(ScheduleRegistry registry)
    {
        var result = Outcome<Exception>.Success.Attempt(registry,
            static (in item) => item.Registration?.Dispose());
        registry.Registration = null;

        for (var i = registry.RuntimeOrder.Length - 1; i >= 0; i--) {
            var runtime = registry.RuntimeOrder[i];
            result = result.Attempt(runtime, static (in stage) => stage.Dispose(deferWhileExecuting: true));
        }
        for (var i = registry.Slots.Count - 1; i >= 0; i--) {
            var runtime = registry.Slots[i].Runtime;
            if (runtime is not null) {
                result = result.Attempt(runtime, static (in stage) => stage.Dispose(deferWhileExecuting: true));
            }
        }
        registry.Slots.Clear();
        registry.RuntimeOrder = [];
        registry.CurrentPlan = null;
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

    private bool TryDequeueDirty(out DirtyEntry entry)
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
            var cell = _reconciler.CreateGraphEntity(HList.From(
                typedProps,
                TSpec.InitialState(typedProps),
                new PrevTree<TTree>(),
                new Cell {
                    Identity = _reconciler.NextIdentity(),
                    Parent = _parent.GetOrDefault(),
                    Depth = _depth,
                    SlotInParent = _slotInParent,
                    Slots = _reconciler.RentCellSlots(TTree.SlotCount),
                    Expander = Expander<TSpec, TState, TTree>.Instance,
                    Schedule = _schedule,
                    Scope = _scope,
                    Output = _output,
                }));
            Result = cell;
            _reconciler.EnqueuePendingWork(cell);
        }
    }
}
