namespace Sia;

public abstract class ScheduleRegistration : IDisposable
{
    public abstract bool IsAttached { get; }

    private protected ScheduleRegistration() {}

    public abstract void Dispose();
}
