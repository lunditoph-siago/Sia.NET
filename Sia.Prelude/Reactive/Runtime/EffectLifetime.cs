namespace Sia.Reactive;

internal sealed class EffectLifetime<TDependencies, TResource>
    : IEffectCleanup, IEffectSetup
    where TDependencies : struct, IEquatable<TDependencies>
{
    private readonly Reconciler _owner;
    private DeferredLifecycle _lifecycle;
    private DeferredEffectTerm<TDependencies, TResource> _current;
    private DeferredEffectTerm<TDependencies, TResource> _pending;
    private Action? _runCleanup;
    private ReactiveEffectCleanup<TResource>? _cleanup;
    private TResource _resource = default!;

    public EffectLifetime(
        Reconciler owner,
        in TDependencies dependencies,
        ReactiveEffectSetup<TDependencies, TResource> setup,
        ReactiveEffectCleanup<TResource> cleanup)
    {
        _owner = owner;
        _pending = new(dependencies, setup, cleanup);
    }

    public void ScheduleSetup()
        => _owner.QueueEffectSetup(this);

    public void Reconcile(
        in TDependencies dependencies,
        ReactiveEffectSetup<TDependencies, TResource> setup,
        ReactiveEffectCleanup<TResource> cleanup)
    {
        if (_lifecycle.Disposed) {
            throw new InvalidOperationException(
                "Cannot reconcile an unmounted reactive effect.");
        }
        var queued = _pending.Setup != null;
        if (queued) {
            _owner.Track((Effect: this, Term: _pending), static (_, saved, commit) => {
                if (!commit) saved.Effect._pending = saved.Term;
            });
        }
        if (_lifecycle.Mounted
                && EqualityComparer<TDependencies>.Default.Equals(
                    _current.Dependencies, dependencies)) {
            _pending = default;
            return;
        }

        _pending = new(dependencies, setup, cleanup);
        if (!queued) ScheduleSetup();
    }

    long IEffectSetup.Commit()
    {
        if (_pending.Setup == null) return IEffectSetup.NoSetup;
        ScheduleCleanup();
        _current = _pending;
        _pending = default;
        return _lifecycle.NextVersion();
    }

    void IEffectSetup.Abort() => _pending = default;

    public void Unmount()
    {
        if (!_lifecycle.TryBeginUnmount()) {
            return;
        }
        ScheduleCleanup(prepend: true);
    }

    void IEffectSetup.RunSetup(long version)
    {
        if (!_lifecycle.IsCurrent(version)) {
            return;
        }
        var current = _current;
        var resource = current.Setup(current.Dependencies);
        if (!_lifecycle.IsCurrent(version)) {
            var cleanup = current.Cleanup;
            var stale = resource;
            _owner.QueueEffectCleanup(() => cleanup(stale));
            return;
        }
        _resource = resource;
        _lifecycle.MarkMounted();
    }

    private void ScheduleCleanup(bool prepend = false)
    {
        if (!_lifecycle.TryBeginCleanup()) {
            return;
        }
        _cleanup = _current.Cleanup;
        _owner.QueueEffectCleanup(_runCleanup ??= Cleanup, prepend);
    }

    private void Cleanup()
    {
        var cleanup = _cleanup!;
        var resource = _resource;
        _cleanup = null;
        _resource = default!;
        try {
            cleanup(resource);
        }
        catch {
            _lifecycle.NextVersion();
            throw;
        }
    }
}
