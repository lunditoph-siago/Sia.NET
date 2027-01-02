namespace Sia.Reactive;

internal sealed class EffectLifetime<TDependencies, TResource>(Reconciler owner)
    : DeferredEffect<DeferredEffectTerm<TDependencies, TResource>>(owner)
    where TDependencies : struct, IEquatable<TDependencies>
{
    private Action? _runCleanup;
    private ReactiveEffectCleanup<TResource>? _cleanup;
    private TResource _resource = default!;

    public void Reconcile(in DeferredEffectTerm<TDependencies, TResource> next)
    {
        if (Disposed) throw new InvalidOperationException("Cannot reconcile an unmounted reactive effect.");
        var changed = !Mounted || !EqualityComparer<TDependencies>.Default.Equals(Current.Dependencies, next.Dependencies);
        ObjectDisposedException.ThrowIf(Owner.IsRetired, Owner);
        Update(next, changed ? Change.Replace : Change.Cancel);
    }

    public override void Setup()
    {
        var current = Current;
        _resource = current.Setup(current.Dependencies);
        _cleanup = current.Cleanup;
    }

    public override Action Detach() => _runCleanup ??= Cleanup;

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
            InvalidateSetup();
            throw;
        }
    }
}
