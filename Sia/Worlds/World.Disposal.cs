namespace Sia;

public partial class World
{
    private sealed record PendingRelease(World World, Entity Entity) : IDisposable
    {
        public void Dispose()
        {
            if (Entity.Host is not { } host) return;
            var state = Entity.GetStateUnchecked();
            if (state.IsTransitioning || state.Move != EntityState.MoveStatus.None) {
                World.DeferDisposal(this);
                return;
            }
            host.Release(Entity);
        }
    }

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

    private List<(IDisposable Resource, Scheduler? Scheduler)>? _pendingDisposals;
    private bool _retryingDisposals;

    internal bool HasPendingDisposals => _pendingDisposals != null && !_retryingDisposals;

    internal void DeferRelease(Entity entity) => DeferDisposal(new PendingRelease(this, entity));

    internal void DeferDisposal(IDisposable resource, Scheduler? scheduler = null)
    {
        if (scheduler == null && TryGetAddon<Scheduler>(out var active) && active.IsInLifecycle) {
            scheduler = active;
        }
        if (scheduler != null && (resource is PendingAddon addon && _addons[addon.Index] == scheduler
            || GetOwner<Scheduler>() is { } owner && SystemStage.Owns(resource, owner))) {
            scheduler = null;
        }
        var pending = _pendingDisposals ??= [];
        for (var i = 0; i < pending.Count; i++) {
            var item = pending[i];
            if (!item.Resource.Equals(resource)) continue;
            if (item.Scheduler == null && scheduler != null) pending[i] = (resource, scheduler);
            return;
        }
        pending.Add((resource, scheduler));
    }

    internal void RetryDisposals()
    {
        if (!HasPendingDisposals || _activeAddon >= 0 || _clearingAddons) return;
        if (Actor?.TryRunCleanup(this, static (in item) => item.RetryDisposals()) == true) return;
        using var tick = IsDisposed ? default : new Tick(this);
        if (TryGetAddon<Scheduler>(out var scheduler) && scheduler.DisposalErrorMessage != null) return;

        using var lifecycle = new LifecycleScope(this);
        _retryingDisposals = true;
        var pending = _pendingDisposals!;
        _pendingDisposals = null;
        var result = Outcome<Exception>.Success;
        try {
            foreach (var (resource, owner) in pending) {
                try {
                    if (owner == null) resource.Dispose();
                    else owner.Release(resource);
                }
                catch (Exception error) {
                    if (resource switch {
                        PendingRelease output => output.Entity.IsValid,
                        SubWorld child => !child.IsDisposed || child.World.HasPendingDisposals,
                        _ => SystemStage.NeedsDisposal(resource)
                    }) DeferDisposal(resource, owner);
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
