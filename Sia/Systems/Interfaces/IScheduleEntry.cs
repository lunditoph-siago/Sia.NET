namespace Sia;

public interface IScheduleEntry
{
    void OnAttached(Scheduler scheduler, ScheduleLabel label) {}

    void Tick(WorldContext context);

    void OnDetached(Scheduler scheduler, ScheduleLabel label) {}
}

/// <summary>
/// Contributes the systems in <see cref="Plan"/> individually to the scheduler.
/// An empty or absent plan contributes zero systems. Change <see cref="Version"/>
/// whenever the plan changes so the scheduler rebuilds its order.
/// </summary>
public interface ISystemScheduleEntry : IScheduleEntry
{
    int Version { get; }
    ExecutionPlan? Plan { get; }

    void TickSystem(int index, WorldContext context);

    void IScheduleEntry.Tick(WorldContext context)
    {
        var count = Plan?.Entries.Length ?? 0;
        for (var index = 0; index < count; index++) {
            TickSystem(index, context);
        }
    }
}
