namespace Sia;

public partial class World
{
    private sealed record PendingAddon(World World, ISystem System, AddonOwner Owner, int Index, long Version) : IDisposable
    {
        public bool IsRegistered => Index / AddonPageSize < World._addonPages.Length
            && World._addonPages[Index / AddonPageSize]?[Index % AddonPageSize].Version == Version;

        public void Dispose()
        {
            if (!IsRegistered) return;
            using var scope = new AddonSystemBase.Scope(System, World, Owner);
            World.ReleaseStageAddons(System, Owner, Outcome<Exception>.Success, World.AddonVersion, Index).ThrowIfFailed();
        }
    }

    private List<IDisposable>? _pendingDisposals;
    private bool _retryingDisposals;

    internal bool HasPendingDisposals => _pendingDisposals != null && !_retryingDisposals;

    internal void DeferDisposal(IDisposable resource)
    {
        var pending = _pendingDisposals ??= [];
        if (!pending.Contains(resource)) pending.Add(resource);
    }

    internal void RetryDisposals()
    {
        if (!HasPendingDisposals || _activeAddon >= 0 || _clearingAddons) return;
        using var cleanup = new WorldActor.DisposalScope(Actor);
        using var tick = IsDisposed ? default : new Tick(this);
        if (TryGetAddon<Scheduler>(out var scheduler) && scheduler.DisposalErrorMessage != null) return;

        using var lifecycle = new LifecycleScope(this);
        _retryingDisposals = true;
        var pending = _pendingDisposals!;
        _pendingDisposals = null;
        var result = Outcome<Exception>.Success;
        try {
            foreach (var resource in pending) {
                try {
                    resource.Dispose();
                }
                catch (Exception error) {
                    if (resource switch {
                        SubWorld child => !child.IsDisposed || child.World.HasPendingDisposals,
                        _ => SystemStage.NeedsDisposal(resource)
                    }) DeferDisposal(resource);
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
        finally {
            _retryingDisposals = false;
        }
        result.ThrowIfFailed();
    }
}
