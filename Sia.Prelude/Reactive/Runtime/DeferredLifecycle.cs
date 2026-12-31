namespace Sia.Reactive;

internal interface IEffectSetup
{
    const long NoSetup = -1;

    long Commit();
    void Abort();
    void RunSetup(long version);
}

internal abstract class SubscriptionBinding : IEffectSetup, IEffectCleanup
{
    public Entity Cell;
    public SubscriptionBinding? Next;

    public abstract long Commit();
    public abstract void Abort();
    public abstract void RunSetup(long version);
    public abstract void Unmount();
}

internal struct DeferredLifecycle
{
    private long _version;

    public bool Mounted { get; private set; }
    public bool Disposed { get; private set; }

    public long NextVersion() => ++_version;

    public readonly bool IsCurrent(long version) => !Disposed && version == _version;

    public void MarkMounted() => Mounted = true;

    public bool TryBeginCleanup()
    {
        if (!Mounted) {
            return false;
        }
        Mounted = false;
        return true;
    }

    public bool TryBeginUnmount()
    {
        if (Disposed) {
            return false;
        }
        Disposed = true;
        _version++;
        return true;
    }
}
