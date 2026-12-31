using System.Collections.Immutable;

namespace Sia.Reactive;

public sealed class ScheduleRegistry(ScheduleLabel label) : ISystemScheduleEntry
{
    internal readonly record struct Slot(
        Entity slotEntity,
        Entity ownerCell,
        int slotIndex,
        SystemChain.Entry entry,
        SystemStage? runtime = null)
    {
        private readonly EntityReference _slotEntity = new(slotEntity);
        private readonly EntityReference _ownerCell = new(ownerCell);

        internal Entity SlotEntity => _slotEntity.GetOrDefault();
        internal Entity OwnerCell => _ownerCell.GetOrDefault();
        internal int SlotIndex { get; } = slotIndex;
        internal SystemChain.Entry Entry { get; } = entry;
        internal SystemStage? Runtime { get; init; } = runtime;
    }

    public ScheduleLabel Label { get; } = label;
    public ExecutionPlan? CurrentPlan { get; internal set; }
    public int Version { get; internal set; }

    internal readonly List<Slot> Slots = [];
    internal World? World;
    internal ScheduleRegistration? Registration;
    internal bool RebuildQueued;
    internal int ScopeCount;
    internal ImmutableArray<SystemStage> RuntimeOrder = [];

    ExecutionPlan? ISystemScheduleEntry.Plan => CurrentPlan;

    void IScheduleEntry.OnAttached(Scheduler scheduler, ScheduleLabel label)
    {
        if (World != null && scheduler.World != World) {
            throw new ArgumentException("The schedule belongs to another world.", nameof(scheduler));
        }
    }

    void IScheduleEntry.Tick(WorldContext context)
    {
        var version = Version;
        var count = CurrentPlan?.Entries.Length ?? 0;
        for (var index = 0; index < count && version == Version; index++) {
            ((ISystemScheduleEntry)this).TickSystem(index, context);
        }
    }

    void ISystemScheduleEntry.TickSystem(int index, WorldContext context)
    {
        if (CurrentPlan == null) return;
        var stage = RuntimeOrder[index];
        if (stage.World != context.World) {
            throw new ArgumentException("The schedule belongs to another world.", nameof(context));
        }
        stage.Tick(context.Cancellation);
    }

    internal void InvalidatePlan()
    {
        CurrentPlan = null;
        Version++;
    }

    internal SystemStage? Remove(Entity slotEntity)
    {
        for (var i = 0; i < Slots.Count; i++) {
            if (Slots[i].SlotEntity == slotEntity) {
                var runtime = Slots[i].Runtime;
                Slots.RemoveAt(i);
                if (runtime != null && CurrentPlan != null) InvalidatePlan();
                return runtime;
            }
        }
        return null;
    }
}

public readonly record struct SystemNode(ScheduleRegistry Registry);
public readonly record struct ScheduleNode(ScheduleRegistry Registry);
