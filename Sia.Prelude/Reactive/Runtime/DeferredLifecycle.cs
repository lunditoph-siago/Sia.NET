using System.Runtime.CompilerServices;

namespace Sia.Reactive;

internal interface IDeferredEffect : IEffectCleanup, ISlotResource
{
    long? Commit(Entity cell);
    void Rollback();
    void RunSetup(long version);
}

internal abstract class DeferredEffect<T>(Reconciler owner) : IDeferredEffect
    where T : struct
{
    public enum Change : byte { None, Bind, Replace, Cancel }

    private Change _change;
    private T _pending;
    private long _version;
    private int _claim = 1;
    ref int ISlotResource.Claim => ref _claim;

    public Reconciler Owner { get; } = owner;
    public T Current { get; private set; }
    public bool Mounted { get; private set; }
    public bool Disposed { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(in T next, Change change = Change.Bind)
    {
        var queued = _change != Change.None;
        if (!queued && change == Change.Cancel) return;
        if (queued) {
            Owner.Changes.Record((Effect: this, Previous: _pending, Change: _change),
                static (_, saved) => {
                    saved.Effect._pending = saved.Previous;
                    saved.Effect._change = saved.Change;
                });
        }
        _pending = next;
        _change = change;
        if (!queued) Owner.QueueEffect(this);
    }

    public long? Commit(Entity cell)
    {
        var change = _change;
        _change = Change.None;
        if (change is Change.Cancel or Change.None) {
            _pending = default;
            return null;
        }
        if (change == Change.Replace && Mounted) {
            Mounted = false;
            Owner.QueueEffectCleanup(Detach(), cell);
        }
        Current = _pending;
        return Mounted ? null : ++_version;
    }

    public void Rollback()
    {
        _pending = default;
        _change = Change.None;
    }

    public void RunSetup(long version)
    {
        if (Disposed || version != _version) return;
        Setup();
        if (Disposed || version != _version) Owner.QueueEffectCleanup(Detach());
        else Mounted = true;
    }

    public void Unmount()
    {
        if (Disposed) return;
        Disposed = true;
        if (Mounted) {
            Mounted = false;
            Owner.QueueUnmountCleanup(Detach());
        }
        Current = default;
        Rollback();
    }

    public void InvalidateSetup() => _version++;
    public abstract void Setup();
    public abstract Action Detach();
}
