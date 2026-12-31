using System.Collections.Immutable;

namespace Sia.Reactive;

public sealed class ScheduleRegistry
{
    private sealed class ScheduleEntry(ScheduleRegistry registry) : ISystemScheduleEntry
    {
        public ExecutionPlan? Plan => registry.CurrentPlan;
        public int Version => registry.Version;

        public void TickSystem(int index, WorldContext context)
            => registry.RuntimeOrder[index].Tick(context.Cancellation);
    }

    internal ScheduleRegistry(ScheduleLabel label)
    {
        Label = label;
        Entry = new ScheduleEntry(this);
    }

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

    public ScheduleLabel Label { get; }
    internal ISystemScheduleEntry Entry { get; }
    public ExecutionPlan? CurrentPlan { get; internal set; }
    public int Version { get; internal set; }

    internal readonly List<Slot> Slots = [];
    internal ScheduleRegistration? Registration;
    internal bool RebuildQueued;
    internal int ScopeCount;
    internal ImmutableArray<SystemStage> RuntimeOrder = [];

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
