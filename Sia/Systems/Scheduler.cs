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
        public RuntimeNode[] RuntimeOrder { get; set; } = [];
        public EntryVersion[] VersionSnapshot { get; set; } = [];
        public List<EntryRegistration> Entries { get; } = [];
        public bool EntriesNeedCompaction { get; set; }
        public bool RuntimePlanDirty { get; set; } = true;
    }

    private sealed class SourceRegistration(
        Scheduler scheduler,
        IScheduleSource source) : ScheduleRegistration
    {
        public override bool IsAttached => Active;
        public bool Active { get; private set; } = true;
        public IScheduleSource? Source { get; private set; } = source;

        private Scheduler? _scheduler = scheduler;

        public override void Dispose() => _scheduler?.DetachSource(this);

        public bool TryDeactivate(out IScheduleSource source)
        {
            if (!Active) {
                source = null!;
                return false;
            }
            Active = false;
            _scheduler = null;
            source = Source!;
            Source = null;
            return true;
        }
    }

    private sealed class EntryRegistration(
        Scheduler scheduler,
        ScheduleSlot slot,
        IScheduleEntry entry) : ScheduleRegistration
    {
        public override bool IsAttached => Active;
        public bool Active { get; private set; } = true;
        public IScheduleEntry? Entry { get; private set; } = entry;
        public ScheduleSlot? Slot { get; private set; } = slot;

        private Scheduler? _scheduler = scheduler;

        public override void Dispose() => _scheduler?.DetachEntry(this);

        public bool TryDeactivate(
            out IScheduleEntry entry,
            out ScheduleSlot slot)
        {
            if (!Active) {
                entry = null!;
                slot = null!;
                return false;
            }
            Active = false;
            _scheduler = null;
            entry = Entry!;
            slot = Slot!;
            Entry = null;
            Slot = null;
            return true;
        }
    }

    private readonly record struct RuntimeNode(
        EntryRegistration? Registration,
        IScheduleEntry Entry,
        ISystemScheduleEntry? SystemEntry,
        int SystemIndex,
        int Version);

    private readonly record struct EntryVersion(
        ISystemScheduleEntry Entry,
        int Version);

    public bool IsDisposed { get; private set; }

    internal string? DisposalErrorMessage
        => !IsDisposed && (_phase != SchedulerPhase.Idle || _lifecycleCallbackDepth != 0)
            ? "The scheduler cannot be disposed during a tick or lifecycle callback."
            : null;

    private readonly Dictionary<ScheduleLabel, ScheduleSlot> _slots = [];
    private readonly List<ScheduleSlot> _registrationOrder = [];
    private readonly List<ScheduleSlot> _executionOrder = [];
    private readonly List<SourceRegistration> _sourceRegistrations = [];
    private readonly List<ScheduleSlot> _dirtyEntrySlots = [];
    private SourceRegistration[] _sourceSnapshot = [];
    private bool _sourcesChanged;
    private bool _sourcesNeedCompaction;
    private bool _planValid;
    private int _lifecycleCallbackDepth;
    private SchedulerPhase _phase;
    private World _world = null!;

    void IAddon.OnInitialize(World world)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (Interlocked.CompareExchange(ref _world, world, null!) is not null) {
            throw new InvalidOperationException("The scheduler is already attached to a world.");
        }
    }

    void IAddon.OnUninitialize(World world) => Dispose();

    /// <summary>Sets the definition for a label. Replacing a definition invalidates the built stages.</summary>
    public Scheduler AddSchedule(Schedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_lifecycleCallbackDepth != 0
            || _phase is SchedulerPhase.BeforeSchedule or SchedulerPhase.Executing) {
            throw new InvalidOperationException(
                "Schedules can only be changed while idle or from OnBeginTick.");
        }
        return SetSchedule(schedule);
    }

    public Scheduler ConfigureSchedule(
        ScheduleLabel label,
        Func<Schedule, Schedule> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_lifecycleCallbackDepth != 0
            || _phase is SchedulerPhase.BeforeSchedule or SchedulerPhase.Executing) {
            throw new InvalidOperationException(
                "Schedules can only be changed while idle or from OnBeginTick.");
        }
        var current = _slots.TryGetValue(label, out var existing)
            ? existing.Schedule
            : null;
        Schedule schedule = null!;
        InvokeLifecycle(() => schedule = configure(current ?? new Schedule(label)));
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
        if (!ReferenceEquals(slot.Schedule, schedule)) {
            slot.Schedule = schedule;
            InvalidateStages().ThrowIfFailed();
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
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var slot = GetOrCreateSlot(label);
        foreach (var registration in slot.Entries) {
            if (registration.Active && ReferenceEquals(registration.Entry, entry)) {
                throw new InvalidOperationException(
                    "The schedule entry is already registered for this label.");
            }
        }

        var state = new EntryRegistration(this, slot, entry);
        slot.Entries.Add(state);
        try {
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
        slot.RuntimePlanDirty = true;
        return state;
    }

    public ScheduleRegistration RegisterSource(IScheduleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        foreach (var registration in _sourceRegistrations) {
            if (registration.Active && ReferenceEquals(registration.Source, source)) {
                throw new InvalidOperationException(
                    "The schedule source is already registered.");
            }
        }

        var state = new SourceRegistration(this, source);
        _sourceRegistrations.Add(state);
        _sourcesChanged = true;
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
        // Initializers may register new labels for the next automatic tick.
        _planValid = true;
        try {
            foreach (var slot in sorted) {
                if (NeedsRuntimePlan(slot)) BuildSlotPlan(slot);
            }
        }
        catch (Exception error) {
            InvalidateStages(Outcome<Exception>.Failure(error)).ThrowFailure();
        }

        _executionOrder.Clear();
        _executionOrder.AddRange(sorted);
    }

    public void Tick(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        BeginTick();
        var context = new WorldContext(_world, cancellation);
        try {
            var sources = GetSourceSnapshot();
            for (var i = 0; i < sources.Length; i++) {
                var registration = sources[i];
                if (registration.Active) {
                    registration.Source!.OnBeginTick();
                }
            }
            if (!_planValid) {
                Build();
            }

            var scheduleCount = _executionOrder.Count;
            for (var i = 0; i < scheduleCount; i++) {
                var slot = _executionOrder[i];
                _phase = SchedulerPhase.BeforeSchedule;
                for (var j = 0; j < sources.Length; j++) {
                    var registration = sources[j];
                    if (registration.Active) {
                        registration.Source!.OnBeforeSchedule(slot.Label);
                    }
                }
                if (NeedsRuntimePlan(slot)) BuildSlotPlan(slot);
                if (slot.Schedule is not { Manual: true }) {
                    _phase = SchedulerPhase.Executing;
                    TickSlot(slot, context);
                }
                _phase = SchedulerPhase.BeginTick;
            }

            context.World.Commands.Apply(context.World);
        }
        finally {
            _phase = SchedulerPhase.Idle;
            CompactRegistrations();
        }
    }

    public void TickSchedule(
        ScheduleLabel label, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        BeginTick();
        var context = new WorldContext(_world, cancellation);
        try {
            var sources = GetSourceSnapshot();
            _phase = SchedulerPhase.BeforeSchedule;
            for (var i = 0; i < sources.Length; i++) {
                var registration = sources[i];
                if (registration.Active) {
                    registration.Source!.OnBeforeSchedule(label);
                }
            }
            if (_slots.TryGetValue(label, out var slot)) {
                if (NeedsRuntimePlan(slot)) BuildSlotPlan(slot);
                _phase = SchedulerPhase.Executing;
                TickSlot(slot, context);
            }

            context.World.Commands.Apply(context.World);
        }
        finally {
            _phase = SchedulerPhase.Idle;
            CompactRegistrations();
        }
    }

    public void Dispose()
    {
        if (IsDisposed) {
            return;
        }
        if (DisposalErrorMessage is { } message) {
            throw new InvalidOperationException(message);
        }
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
            slot.RuntimeOrder = [];
            slot.VersionSnapshot = [];
        }

        _slots.Clear();
        _registrationOrder.Clear();
        _executionOrder.Clear();
        _sourceRegistrations.Clear();
        _sourceSnapshot = [];
        _dirtyEntrySlots.Clear();
        _sourcesChanged = false;
        _sourcesNeedCompaction = false;
        _planValid = false;

        var result = Outcome<Exception>.Success;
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
            result = result.Attempt(stage.Dispose);
        }
        result.ThrowIfFailed();
    }

    private void DetachSource(SourceRegistration registration)
    {
        if (!registration.TryDeactivate(out var source)) {
            return;
        }
        _sourcesNeedCompaction = true;
        _sourcesChanged = true;
        NotifySourceDetached(source);
    }

    private void DetachEntry(EntryRegistration registration)
    {
        if (!registration.TryDeactivate(out var entry, out var slot)) {
            return;
        }
        slot.RuntimePlanDirty = true;
        MarkEntriesForCompaction(slot);
        NotifyEntryDetached(entry, slot.Label);
    }

    private void BeginTick()
    {
        _world.EnsureOwnerThread();
        if (_phase != SchedulerPhase.Idle || _lifecycleCallbackDepth != 0) {
            throw new InvalidOperationException(
                "Scheduler ticks cannot be nested or started from a lifecycle callback.");
        }
        _phase = SchedulerPhase.BeginTick;
    }

    private static void TickSlot(ScheduleSlot slot, WorldContext context)
    {
        var nodes = slot.RuntimeOrder;
        for (var i = 0; i < nodes.Length; i++) {
            ref var node = ref nodes[i];
            var registration = node.Registration;
            if (registration != null && !registration.Active) {
                continue;
            }
            var systemEntry = node.SystemEntry;
            if (systemEntry == null) {
                node.Entry.Tick(context);
            }
            else if (systemEntry.Version == node.Version) {
                systemEntry.TickSystem(node.SystemIndex, context);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void BuildSlotPlan(ScheduleSlot slot)
    {
        if (slot.Stage is null && slot.Schedule is { } schedule
            && !schedule.Chain.Entries.IsEmpty) {
            InvokeLifecycle(() => slot.Stage = schedule.Chain.CreateStage(_world));
        }

        var nodes = new List<RuntimeNode>();
        var systems = new List<SystemChain.Entry?>();
        var hasDynamicSystems = slot.Entries.Any(static registration =>
            registration is {
                Active: true,
                Entry: ISystemScheduleEntry { Plan.Entries.IsEmpty: false }
            });
        if (slot.Stage is { } staticStage) {
            if (!hasDynamicSystems) {
                nodes.Add(new(null, staticStage, null, -1, 0));
                systems.Add(null);
            }
            else {
                var staticEntry = (ISystemScheduleEntry)staticStage;
                var staticPlan = staticEntry.Plan!;
                for (var i = 0; i < staticPlan.Entries.Length; i++) {
                    nodes.Add(new(
                        null, staticEntry, staticEntry, i, staticEntry.Version));
                    systems.Add(staticPlan.Entries[i]);
                }
            }
        }

        foreach (var registration in slot.Entries) {
            if (!registration.Active) {
                continue;
            }
            if (registration.Entry is ISystemScheduleEntry systemEntry) {
                var version = systemEntry.Version;
                var contributed = systemEntry.Plan?.Entries ?? [];
                for (var i = 0; i < contributed.Length; i++) {
                    var system = contributed[i];
                    nodes.Add(new(registration, systemEntry, systemEntry, i, version));
                    systems.Add(system);
                }
            }
            else {
                nodes.Add(new(registration, registration.Entry!, null, -1, 0));
                systems.Add(null);
            }
        }

        var order = Planner.PlanOrder(systems);
        var runtimeOrder = new RuntimeNode[nodes.Count];
        for (var i = 0; i < runtimeOrder.Length; i++) {
            runtimeOrder[i] = nodes[order[i]];
        }

        var versionCount = 0;
        foreach (var registration in slot.Entries) {
            if (registration is { Active: true, Entry: ISystemScheduleEntry }) {
                versionCount++;
            }
        }
        var versionSnapshot = versionCount == 0
            ? []
            : new EntryVersion[versionCount];
        versionCount = 0;
        foreach (var registration in slot.Entries) {
            if (registration is { Active: true, Entry: ISystemScheduleEntry entry }) {
                versionSnapshot[versionCount++] = new(entry, entry.Version);
            }
        }

        slot.VersionSnapshot = versionSnapshot;
        slot.RuntimeOrder = runtimeOrder;
        slot.RuntimePlanDirty = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsRuntimePlan(ScheduleSlot slot)
    {
        if (slot.RuntimePlanDirty) {
            return true;
        }
        var snapshot = slot.VersionSnapshot;
        for (var i = 0; i < snapshot.Length; i++) {
            ref var entry = ref snapshot[i];
            if (entry.Entry.Version != entry.Version) {
                return true;
            }
        }
        return false;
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

    private Outcome<Exception> InvalidateStages(Outcome<Exception> outcome = default)
    {
        List<SystemStage>? stagesToDispose = null;

        // Uninitialize callbacks can register new slots while releasing a stage.
        foreach (var slot in _registrationOrder) {
            if (slot.Stage is { } stage) {
                (stagesToDispose ??= []).Add(stage);
                slot.Stage = null;
            }
            slot.RuntimeOrder = [];
            slot.VersionSnapshot = [];
            slot.RuntimePlanDirty = true;
        }
        _planValid = false;

        if (stagesToDispose is not null) {
            foreach (var stage in stagesToDispose) {
                outcome = outcome.Attempt(() => InvokeLifecycle(stage.Dispose));
            }
        }
        return outcome;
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
            _sourceRegistrations.RemoveAll(
                static registration => !registration.Active);
            _sourcesNeedCompaction = false;
            _sourcesChanged = true;
            _sourceSnapshot = [];
        }

        foreach (var slot in _dirtyEntrySlots) {
            slot.Entries.RemoveAll(static registration => !registration.Active);
            slot.EntriesNeedCompaction = false;
            if (slot.Schedule is null && slot.Entries.Count == 0) {
                slot.RuntimeOrder = [];
                slot.VersionSnapshot = [];
                _slots.Remove(slot.Label);
                _registrationOrder.Remove(slot);
                _executionOrder.Remove(slot);
                _planValid = false;
            }
        }
        _dirtyEntrySlots.Clear();
    }

    private SourceRegistration[] GetSourceSnapshot()
    {
        if (_sourcesChanged) {
            _sourceSnapshot = [.._sourceRegistrations.Where(
                static registration => registration.Active)];
            _sourcesChanged = false;
        }
        return _sourceSnapshot;
    }

    private void NotifyEntryDetached(IScheduleEntry entry, ScheduleLabel label)
        => InvokeLifecycle((this, entry, label),
            static (in (Scheduler Scheduler, IScheduleEntry Entry, ScheduleLabel Label) state)
                => state.Entry.OnDetached(state.Scheduler, state.Label));

    private void NotifySourceDetached(IScheduleSource source)
        => InvokeLifecycle((this, source),
            static (in (Scheduler Scheduler, IScheduleSource Source) state)
                => state.Source.OnDetached(state.Scheduler));

    private void InvokeLifecycle(Action callback)
    {
        _lifecycleCallbackDepth++;
        try {
            callback();
        }
        finally {
            EndLifecycleCallback();
        }
    }

    private void InvokeLifecycle<TState>(in TState state, InAction<TState> callback)
    {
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
