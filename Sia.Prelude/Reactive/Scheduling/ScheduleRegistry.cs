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

        public Entity SlotEntity => _slotEntity.GetOrDefault();
        public Entity OwnerCell => _ownerCell.GetOrDefault();
        public int SlotIndex { get; } = slotIndex;
        public SystemChain.Entry Entry { get; } = entry;
        public SystemStage? Runtime { get; init; } = runtime;
    }

    public ScheduleLabel Label { get; }
    internal ISystemScheduleEntry Entry { get; }
    public ExecutionPlan? CurrentPlan { get; private set; }
    public int Version { get; private set; }

    internal readonly List<Slot> Slots = [];
    internal ScheduleRegistration? Registration;
    internal bool RebuildQueued;
    internal int ScopeCount;
    private ImmutableArray<SystemStage> RuntimeOrder = [];

    internal void Publish(ExecutionPlan plan, ImmutableArray<SystemStage> runtimes)
    {
        CurrentPlan = plan;
        RuntimeOrder = runtimes;
        Version++;
    }

    internal ImmutableArray<SystemStage> TakeRuntimes(out bool current)
    {
        current = CurrentPlan != null;
        if (current) InvalidatePlan();
        var runtimes = RuntimeOrder;
        RuntimeOrder = [];
        return runtimes;
    }

    private void InvalidatePlan()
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
