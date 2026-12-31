using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia;

public sealed class Scheduler : IAddon, IDisposable
{
    private enum SchedulerPhase
    {
        Idle,
        BeginTick,
        BeforeSchedule,
        Executing
    }

    private sealed class ScheduleSlot(ScheduleLabel label)
    {
        public ScheduleLabel Label { get; } = label;
        public Schedule? Schedule { get; set; }
        public SystemStage? Stage { get; set; }
        public RuntimePlan? Plan { get; set; }
        public List<EntryRegistration> Entries { get; } = [];
        public bool EntriesNeedCompaction { get; set; }
    }

    private sealed class SourceRegistration(
        Scheduler scheduler,
        IScheduleSource source) : ScheduleRegistration
    {
        public override bool IsAttached => Source != null;
        public IScheduleSource? Source { get; private set; } = source;

        private Scheduler? _scheduler = scheduler;

        public override void Dispose() => _scheduler?.DetachSource(this);

        public bool TryDeactivate(out IScheduleSource source)
        {
            source = Source!;
            _scheduler = null;
            Source = null;
            return source != null;
        }
    }

    private sealed class EntryRegistration(
        Scheduler scheduler,
        ScheduleSlot slot,
        IScheduleEntry entry) : ScheduleRegistration
    {
        public override bool IsAttached => Entry != null;
        public IScheduleEntry? Entry { get; private set; } = entry;
        public bool Deferred { get; set; }

        private Scheduler? _scheduler = scheduler;
        private ScheduleSlot? _slot = slot;

        public override void Dispose() => _scheduler?.DetachEntry(this);

        public bool TryDeactivate(out IScheduleEntry entry, out ScheduleSlot slot)
        {
            entry = Entry!;
            if (entry is SystemStage stage) stage.Registrations?.Remove(this);
            slot = _slot!;
            _scheduler = null;
            Entry = null;
            _slot = null;
            return entry != null;
        }
    }

    private readonly record struct RuntimeNode(
        EntryRegistration? Registration,
        ISystemScheduleEntry? SystemEntry = null,
        int SystemIndex = 0,
        int Version = 0);

    private readonly record struct EntryVersion(EntryRegistration Registration, int Version);

    private sealed class RuntimePlan(SystemStage? stage, RuntimeNode[] nodes, EntryVersion[] versions, int entryCount)
    {
        public int EntryCount { get; } = entryCount;

        public bool IsCurrent {
            get {
                foreach (ref readonly var snapshot in versions.AsSpan()) {
                    if (snapshot.Registration.Entry is not ISystemScheduleEntry entry
                        || entry.Version != snapshot.Version) return false;
                }
                return true;
            }
        }

        public void Tick(WorldContext context)
        {
            stage?.Execute(context);
            foreach (ref readonly var node in nodes.AsSpan()) {
                if (node.Registration is { IsAttached: false }) continue;

                if (node.SystemEntry is not { } entry) {
                    node.Registration!.Entry!.Tick(context);
                }
                else if (entry.Version == node.Version && node.Registration is not { IsAttached: false }) {
                    entry.TickSystem(node.SystemIndex, context);
                }
            }
        }
    }

    public bool IsDisposed { get; private set; }

    internal World World => _world;

    internal bool Owns(AddonOwner owner)
    {
        foreach (var slot in _registrationOrder) {
            if (slot.Stage?.Owns(owner) == true) return true;
        }
        return false;
    }

    internal string? DisposalErrorMessage
        => _phase != SchedulerPhase.Idle || _lifecycleCallbackDepth != 0
            ? "The scheduler cannot be disposed during a tick or lifecycle callback."
            : null;

    [ThreadStatic] private static Stack<Scheduler>? s_callbacks;
    private readonly Dictionary<ScheduleLabel, ScheduleSlot> _slots = [];
    private readonly List<ScheduleSlot> _registrationOrder = [];
    private readonly List<ScheduleSlot> _executionOrder = [];
    private readonly List<SourceRegistration> _sourceRegistrations = [];
    private readonly List<ScheduleSlot> _dirtyEntrySlots = [];
    private SourceRegistration[]? _sourceSnapshot;
    private bool _sourcesNeedCompaction;
    private bool _planValid;
    private int _lifecycleCallbackDepth;
    private SchedulerPhase _phase;
    private World _world = null!;

    void IAddon.OnInitialize(World world)
    {
        if (IsDisposed || Interlocked.CompareExchange(ref _world, world, null!) is not null) {
            throw new InvalidOperationException("The scheduler has already been attached or disposed.");
        }
        try {
            foreach (var slot in _registrationOrder) {
                foreach (var registration in slot.Entries) {
                    if (registration.Entry is SystemStage stage && stage.World != world) {
                        throw new InvalidOperationException("A registered stage belongs to another world.");
                    }
                }
            }
        }
        catch {
            Volatile.Write(ref _world, null!);
            throw;
        }
    }

    void IAddon.OnUninitialize(World world)
    {
        if (world != _world) {
            throw new InvalidOperationException("The scheduler belongs to another world.");
        }
        Dispose();
    }

    private void EnsureCanChange()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _world?.EnsureOwnerThread();
    }

    private void EnsureCanConfigure()
    {
        EnsureCanChange();
        if (_lifecycleCallbackDepth != 0
            || _phase is SchedulerPhase.BeforeSchedule or SchedulerPhase.Executing) {
            throw new InvalidOperationException(
                "Schedules can only be changed while idle or from OnBeginTick.");
        }
        if (_phase == SchedulerPhase.Idle && _world is { HasPendingDisposals: true }) {
            _world.RetryDisposals();
            ObjectDisposedException.ThrowIf(IsDisposed, this);
        }
    }

    public Scheduler AddSchedule(Schedule schedule)
    {
        EnsureCanConfigure();
        return SetSchedule(schedule);
    }

    public Scheduler ConfigureSchedule(
        ScheduleLabel label,
        Func<Schedule, Schedule> configure)
    {
        EnsureCanConfigure();
        var current = _slots.TryGetValue(label, out var existing)
            ? existing.Schedule
            : null;
        var schedule = InvokeLifecycle(current ?? new Schedule(label), configure);
        if (schedule.Label != label) {
            throw new ArgumentException(
                "A schedule configuration cannot change its label.",
                nameof(configure));
        }
        return SetSchedule(schedule);
    }

    private Scheduler SetSchedule(Schedule schedule)
    {
        var slot = GetOrCreateSlot(schedule.Label);
        var previous = slot.Schedule;
        if (previous == schedule) return this;

        var replace = (previous?.Chain ?? SystemChain.Empty) != schedule.Chain
            || (previous?.Manual ?? false) != schedule.Manual;
        var stage = slot.Stage;
        if (replace && stage != null) _world.EnsureCanDisposeStage(stage);
        slot.Schedule = schedule;
        _planValid = false;
        if (replace) {
            slot.Stage = null;
            slot.Plan = null;
            if (stage is not null) ReleaseStage(stage, Outcome<Exception>.Success).ThrowIfFailed();
        }
        return this;
    }

    public Schedule? TryGet(ScheduleLabel label)
        => _slots.TryGetValue(label, out var slot) ? slot.Schedule : null;

    public Scheduler UseCorePipeline()
        => ConfigureSchedule(CoreSchedules.Startup, static schedule => schedule.AsManual())
            .ConfigureSchedule(CoreSchedules.First,
                static schedule => schedule.Before(CoreSchedules.PreUpdate))
            .ConfigureSchedule(CoreSchedules.PreUpdate,
                static schedule => schedule.Before(CoreSchedules.Update))
            .ConfigureSchedule(CoreSchedules.Update,
                static schedule => schedule.Before(CoreSchedules.PostUpdate))
            .ConfigureSchedule(CoreSchedules.PostUpdate,
                static schedule => schedule.Before(CoreSchedules.Last));

    public ScheduleRegistration RegisterEntry(
        ScheduleLabel label,
        IScheduleEntry entry)
    {
        EnsureCanChange();
        if (entry is SystemStage stage) {
            if (_world is not null && stage.World != _world) {
                throw new ArgumentException("The stage belongs to another world.", nameof(entry));
            }
            ObjectDisposedException.ThrowIf(stage.IsDisposed, stage);
        }
        var slot = GetOrCreateSlot(label);
        foreach (var registration in slot.Entries) {
            if (ReferenceEquals(registration.Entry, entry)) {
                throw new InvalidOperationException(
                    "The schedule entry is already registered for this label.");
            }
        }

        var state = new EntryRegistration(this, slot, entry);
        slot.Entries.Add(state);
        try {
            if (entry is SystemStage borrowed) (borrowed.Registrations ??= []).Add(state);
            InvokeLifecycle((this, entry, label),
                static (in (Scheduler Scheduler, IScheduleEntry Entry, ScheduleLabel Label) state)
                    => state.Entry.OnAttached(state.Scheduler, state.Label));
        }
        catch {
            state.TryDeactivate(out _, out _);
            MarkEntriesForCompaction(slot);
            if (_phase == SchedulerPhase.Idle && _lifecycleCallbackDepth == 0) CompactRegistrations();
            throw;
        }
        slot.Plan = null;
        return state;
    }

    public ScheduleRegistration RegisterSource(IScheduleSource source)
    {
        EnsureCanChange();
        foreach (var registration in _sourceRegistrations) {
            if (ReferenceEquals(registration.Source, source)) {
                throw new InvalidOperationException(
                    "The schedule source is already registered.");
            }
        }

        var state = new SourceRegistration(this, source);
        _sourceRegistrations.Add(state);
        _sourceSnapshot = null;
        try {
            InvokeLifecycle((this, source),
                static (in (Scheduler Scheduler, IScheduleSource Source) state)
                    => state.Source.OnAttached(state.Scheduler));
        }
        catch {
            state.TryDeactivate(out _);
            _sourcesNeedCompaction = true;
            if (_phase == SchedulerPhase.Idle && _lifecycleCallbackDepth == 0) CompactRegistrations();
            throw;
        }
        return state;
    }

    private void Build()
    {
        var sorted = TopologicalSort(_registrationOrder);
        List<ScheduleSlot>? created = null;
        _planValid = true;
        try {
            foreach (var slot in sorted) {
                var previous = slot.Stage;
                var count = GetSlotPlan(slot).EntryCount;
                if (previous is null && slot.Stage is not null) (created ??= []).Add(slot);
                if (slot.Entries.Count != count) {
                    for (var i = count; i < slot.Entries.Count; i++) slot.Entries[i].Deferred = true;
                    MarkEntriesForCompaction(slot);
                }
            }
        }
        catch (Exception error) {
            _planValid = false;
            var result = Outcome<Exception>.Failure(error);
            for (var i = (created?.Count ?? 0) - 1; i >= 0; i--) {
                var slot = created![i];
                var stage = slot.Stage!;
                slot.Stage = null;
                slot.Plan = null;
                result = ReleaseStage(stage, result);
            }
            result.ThrowFailure();
        }

        _executionOrder.Clear();
        _executionOrder.AddRange(sorted);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Tick(CancellationToken cancellation = default)
    {
        if (ShouldTick()) Run(cancellation);
    }

    private void Run(CancellationToken cancellation)
    {
        using var tick = new World.Tick(_world);
        _phase = SchedulerPhase.BeginTick;
        var context = new WorldContext(_world, cancellation);
        Exception? failure = null;
        try {
            var sources = GetSourceSnapshot();
            foreach (var registration in sources) {
                registration.Source?.OnBeginTick();
            }
            if (!_planValid) {
                _phase = SchedulerPhase.BeforeSchedule;
                Build();
            }

            var scheduleCount = _executionOrder.Count;
            for (var i = 0; i < scheduleCount; i++) {
                var slot = _executionOrder[i];
                _phase = SchedulerPhase.BeforeSchedule;
                foreach (var registration in sources) {
                    registration.Source?.OnBeforeSchedule(slot.Label);
                }
                var plan = GetSlotPlan(slot);
                if (slot.Schedule is not { Manual: true }) {
                    _phase = SchedulerPhase.Executing;
                    plan.Tick(context);
                }
                _phase = SchedulerPhase.BeginTick;
            }

            tick.Commit();
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            EndTick(failure);
        }
    }

    public void TickSchedule(
        ScheduleLabel label, CancellationToken cancellation = default)
    {
        if (!ShouldTick()) return;
        using var tick = new World.Tick(_world);
        _phase = SchedulerPhase.BeforeSchedule;
        var context = new WorldContext(_world, cancellation);
        Exception? failure = null;
        try {
            var sources = GetSourceSnapshot();
            foreach (var registration in sources) {
                registration.Source?.OnBeforeSchedule(label);
            }
            if (_slots.TryGetValue(label, out var slot)) {
                var plan = GetSlotPlan(slot);
                _phase = SchedulerPhase.Executing;
                plan.Tick(context);
            }

            tick.Commit();
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            EndTick(failure);
        }
    }

    public void Dispose()
    {
        if (IsDisposed) {
            if (_world is { HasPendingDisposals: true }) _world.RetryDisposals();
            return;
        }
        if (_world?.Actor?.TryRunCleanup(this, static (in item) => item.Dispose()) == true) return;
        if (DisposalErrorMessage is { } message) {
            throw new InvalidOperationException(message);
        }
        _world?.EnsureCanDisposeScheduler(this);
        IsDisposed = true;

        var detachedEntries = new List<(IScheduleEntry Entry, ScheduleLabel Label)>();
        foreach (var slot in _registrationOrder) {
            foreach (var registration in slot.Entries) {
                if (registration.TryDeactivate(out var entry, out _)) {
                    detachedEntries.Add((entry, slot.Label));
                }
            }
        }

        var detachedSources = new List<IScheduleSource>(_sourceRegistrations.Count);
        foreach (var registration in _sourceRegistrations) {
            if (registration.TryDeactivate(out var source)) {
                detachedSources.Add(source);
            }
        }

        var stages = new List<SystemStage>();
        foreach (var slot in _registrationOrder) {
            if (slot.Stage is { } stage) {
                stages.Add(stage);
                slot.Stage = null;
            }
            slot.Plan = null;
        }

        _slots.Clear();
        _registrationOrder.Clear();
        _executionOrder.Clear();
        _sourceRegistrations.Clear();
        _sourceSnapshot = null;
        _dirtyEntrySlots.Clear();
        _sourcesNeedCompaction = false;
        _planValid = false;

        var result = Outcome<Exception>.Success;
        if (_world is { HasPendingDisposals: true }) {
            result = result.Attempt(_world, static (in world) => world.RetryDisposals());
        }
        foreach (var (entry, label) in detachedEntries) {
            result = result.Attempt((this, entry, label),
                static (in (Scheduler Scheduler, IScheduleEntry Entry, ScheduleLabel Label) state)
                    => state.Scheduler.NotifyEntryDetached(state.Entry, state.Label));
        }
        foreach (var source in detachedSources) {
            result = result.Attempt((this, source),
                static (in (Scheduler Scheduler, IScheduleSource Source) state)
                    => state.Scheduler.NotifySourceDetached(state.Source));
        }
        foreach (var stage in stages) {
            result = ReleaseStage(stage, result);
        }
        result.ThrowIfFailed();
    }

    private void DetachSource(SourceRegistration registration)
    {
        if (_world?.Actor?.TryRunCleanup((Owner: this, registration),
            static (in item) => item.Owner.DetachSource(item.registration)) == true) return;
        if (!registration.TryDeactivate(out var source)) {
            return;
        }
        _sourcesNeedCompaction = true;
        _sourceSnapshot = null;
        NotifySourceDetached(source);
    }

    private void DetachEntry(EntryRegistration registration)
    {
        if (_world?.Actor?.TryRunCleanup((Owner: this, registration),
            static (in item) => item.Owner.DetachEntry(item.registration)) == true) return;
        if (!registration.TryDeactivate(out var entry, out var slot)) {
            return;
        }
        slot.Plan = null;
        MarkEntriesForCompaction(slot);
        NotifyEntryDetached(entry, slot.Label);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldTick()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _world.EnsureOwnerThread();
        if (_phase != SchedulerPhase.Idle || _lifecycleCallbackDepth != 0) {
            throw new InvalidOperationException(
                "Scheduler ticks cannot be nested or started from a lifecycle callback.");
        }
        ObjectDisposedException.ThrowIf(_world.IsDisposed, _world);
        if (_world.HasPendingDisposals) {
            _world.RetryDisposals();
            if (IsDisposed) return false;
        }
        return _slots.Count != 0 || _sourceRegistrations.Count != 0 || !_world.CanSkipTick;
    }

    private void EndTick(Exception? failure)
    {
        _phase = SchedulerPhase.Idle;
        if (_sourcesNeedCompaction || _dirtyEntrySlots.Count != 0) CompactRegistrations();
        if (!_world.HasPendingDisposals) return;
        try {
            _world.RetryDisposals();
        }
        catch (Exception cleanup) when (failure != null) {
            throw new AggregateException(failure, cleanup);
        }
    }

    private RuntimePlan GetSlotPlan(ScheduleSlot slot)
    {
        var cached = slot.Plan;
        return cached is { IsCurrent: true } ? cached : BuildSlotPlan(slot, cached);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RuntimePlan BuildSlotPlan(ScheduleSlot slot, RuntimePlan? previous)
    {
        RuntimePlan plan;
        if (slot.Stage is not null || slot.Schedule is not { } schedule || schedule.Chain.Entries.IsEmpty) {
            plan = AssemblePlan(slot, slot.Stage, previous?.EntryCount ?? slot.Entries.Count);
        }
        else {
            var stage = InvokeLifecycle((schedule.Chain, World: _world),
                static state => state.Chain.CreateStage(state.World));
            try {
                plan = AssemblePlan(slot, stage, slot.Entries.Count);
                slot.Stage = stage;
            }
            catch (Exception error) {
                return ReleaseStage(stage, Outcome<Exception>.Failure(error)).ThrowFailure<RuntimePlan>();
            }
        }
        if (!slot.EntriesNeedCompaction && slot.Entries.Count == plan.EntryCount) slot.Plan = plan;
        return plan;
    }

    private static RuntimePlan AssemblePlan(ScheduleSlot slot, SystemStage? stage, int count)
    {
        if (count == 0) return new(stage, [], [], 0);

        (int Version, ExecutionPlan? Plan)[]? snapshots = null;
        for (var i = 0; i < count; i++) {
            var registration = slot.Entries[i];
            if (registration.Deferred || registration.Entry is not ISystemScheduleEntry entry) continue;
            var version = entry.Version;
            if (!registration.IsAttached) continue;
            snapshots ??= new (int, ExecutionPlan?)[count];
            snapshots[i] = (version, entry.Plan);
        }
        var nodes = new List<RuntimeNode>();
        var systems = new List<SystemChain.Entry?>();
        var versions = new List<EntryVersion>();
        if (stage != null && snapshots != null) {
            for (var i = 0; i < count; i++) {
                if (snapshots[i].Plan is not { Entries.IsEmpty: false } || !slot.Entries[i].IsAttached) continue;
                AddSystems(null, stage, stage.Plan, 0);
                stage = null;
                break;
            }
        }

        for (var i = 0; i < count; i++) {
            var registration = slot.Entries[i];
            if (registration.Deferred) continue;
            if (registration.Entry is ISystemScheduleEntry entry) {
                var (version, plan) = snapshots![i];
                versions.Add(new(registration, version));
                if (plan != null) AddSystems(registration, entry, plan, version);
            }
            else if (registration.IsAttached) {
                nodes.Add(new(registration));
                systems.Add(null);
            }
        }

        if (stage != null) return new(stage, [.. nodes], [.. versions], count);

        var order = Planner.PlanOrder(systems);
        var runtimeOrder = new RuntimeNode[nodes.Count];
        for (var i = 0; i < runtimeOrder.Length; i++) {
            runtimeOrder[i] = nodes[order[i]];
        }
        return new(null, runtimeOrder, [.. versions], count);

        void AddSystems(EntryRegistration? registration, ISystemScheduleEntry entry, ExecutionPlan plan, int version)
        {
            for (var i = 0; i < plan.Entries.Length; i++) {
                nodes.Add(new(registration, entry, i, version));
                systems.Add(plan.Entries[i]);
            }
        }
    }

    private ScheduleSlot GetOrCreateSlot(ScheduleLabel label)
    {
        if (!_slots.TryGetValue(label, out var slot)) {
            slot = new ScheduleSlot(label);
            _slots.Add(label, slot);
            _registrationOrder.Add(slot);
            _planValid = false;
        }
        return slot;
    }

    internal static Scheduler? ActiveFor(World world)
    {
        if (s_callbacks is { } callbacks) {
            foreach (var scheduler in callbacks) {
                if (scheduler._world == world) return scheduler;
            }
        }
        return null;
    }

    internal void Release(IDisposable resource)
        => InvokeLifecycle(resource, static (in item) => item.Dispose());

    private Outcome<Exception> ReleaseStage(SystemStage stage, Outcome<Exception> result)
    {
        try {
            Release(stage);
        }
        catch (Exception error) {
            if (!stage.IsDisposed) _world.DeferDisposal(stage, this);
            return result.Combine(Outcome<Exception>.Failure(error));
        }
        return result;
    }

    private void MarkEntriesForCompaction(ScheduleSlot slot)
    {
        if (slot.EntriesNeedCompaction) {
            return;
        }
        slot.EntriesNeedCompaction = true;
        _dirtyEntrySlots.Add(slot);
    }

    private void CompactRegistrations()
    {
        if (_sourcesNeedCompaction) {
            _sourceRegistrations.RemoveAll(static registration => !registration.IsAttached);
            _sourcesNeedCompaction = false;
            _sourceSnapshot = null;
        }

        foreach (var slot in _dirtyEntrySlots) {
            slot.Entries.RemoveAll(static registration => {
                registration.Deferred = false;
                return !registration.IsAttached;
            });
            slot.EntriesNeedCompaction = false;
            if (slot.Schedule is null && slot.Entries.Count == 0) {
                slot.Plan = null;
                _slots.Remove(slot.Label);
                _registrationOrder.Remove(slot);
                _executionOrder.Remove(slot);
                _planValid = false;
            }
        }
        _dirtyEntrySlots.Clear();
    }

    private SourceRegistration[] GetSourceSnapshot()
        => _sourceSnapshot ??= [.. _sourceRegistrations.Where(static registration => registration.IsAttached)];

    private void NotifyEntryDetached(IScheduleEntry entry, ScheduleLabel label)
        => InvokeLifecycle((this, entry, label),
            static (in (Scheduler Scheduler, IScheduleEntry Entry, ScheduleLabel Label) state)
                => state.Entry.OnDetached(state.Scheduler, state.Label));

    private void NotifySourceDetached(IScheduleSource source)
        => InvokeLifecycle((this, source),
            static (in (Scheduler Scheduler, IScheduleSource Source) state)
                => state.Source.OnDetached(state.Scheduler));

    private TResult InvokeLifecycle<TState, TResult>(TState state, Func<TState, TResult> callback)
        where TState : notnull
        where TResult : notnull
    {
        (s_callbacks ??= new()).Push(this);
        _lifecycleCallbackDepth++;
        try {
            return callback(state);
        }
        finally {
            EndLifecycleCallback();
        }
    }

    private void InvokeLifecycle<TState>(in TState state, InAction<TState> callback)
        where TState : notnull
    {
        (s_callbacks ??= new()).Push(this);
        _lifecycleCallbackDepth++;
        try {
            callback(state);
        }
        finally {
            EndLifecycleCallback();
        }
    }

    private void EndLifecycleCallback()
    {
        s_callbacks!.Pop();
        _lifecycleCallbackDepth--;
        if (_lifecycleCallbackDepth == 0 && _phase == SchedulerPhase.Idle && !IsDisposed) {
            CompactRegistrations();
        }
    }

    private static ImmutableArray<ScheduleSlot> TopologicalSort(
        IReadOnlyList<ScheduleSlot> slots)
    {
        var labelIndex = new Dictionary<ScheduleLabel, int>(slots.Count);
        for (var i = 0; i < slots.Count; i++) {
            labelIndex[slots[i].Label] = i;
        }

        var edges = new HashSet<DependencyEdge>();
        for (var i = 0; i < slots.Count; i++) {
            if (slots[i].Schedule is not { } schedule) {
                continue;
            }
            foreach (var before in schedule.RunsBefore) {
                if (labelIndex.TryGetValue(before, out var target) && target != i) {
                    edges.Add(new(i, target));
                }
            }
            foreach (var after in schedule.RunsAfter) {
                if (labelIndex.TryGetValue(after, out var predecessor) && predecessor != i) {
                    edges.Add(new(predecessor, i));
                }
            }
        }

        var sorted = DependencyGraph.Sort(slots, edges);
        if (sorted.HasCycle) {
            throw new ScheduleCycleException(
                sorted.Cycle.Select(slot => slot.Label).ToArray());
        }
        return sorted.Order;
    }
}
