namespace Sia;

public partial class World
{
    private sealed record PendingRelease(World World, Entity Entity, HostRegistration? Registration = null) : IDisposable
    {
        public void Dispose()
        {
            var result = Outcome<Exception>.Success;
            if (Entity.Host is { } host) {
                var state = Entity.GetStateUnchecked();
                if (state.Releasing || state.NotifyingMigration
                    || state.Move is EntityState.MoveStatus.Pending or EntityState.MoveStatus.MovedOut) {
                    World.DeferDisposal(this);
                    return;
                }
                World.BeginHostCallback();
                result = Release(host, Entity, result)
                    .Attempt(World, static (in world) => world.EndHostCallback(null));
            }
            result.Attempt(this, static (in pending) => pending.Complete()).ThrowIfFailed();
        }

        public void Complete()
        {
            if (Entity.Host is IWorldEntityHost pending && Entity.GetStateUnchecked().Releasing) {
                pending.AfterRelease(Entity, Complete);
            }
            else if (Entity.IsValid) World.DeferDisposal(this);
            else if (Registration is { } added) World.RollbackHost(added, Outcome<Exception>.Success).ThrowIfFailed();
        }

        public static Outcome<Exception> Release(IEntityHost host, Entity entity, Outcome<Exception> result)
            => result.Attempt((host, entity), static (in item) => {
                if (item.entity.GetStateUnchecked().Publication == EntityState.PublicationStatus.Staged) {
                    ((IDeserializingEntityHost)item.host).Discard(item.entity);
                }
                else item.host.Release(item.entity);
            });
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
    public bool HasUnfinishedDisposals => _pendingDisposals != null || _retryingDisposals;

    internal void DeferRelease(Entity entity) => DeferDisposal(new PendingRelease(this, entity));

    internal Outcome<Exception> RollbackEntity(Entity entity, Stack<HostRegistration>? registrations, Outcome<Exception> result)
    {
        if (entity.Host is not { } host) return result;
        var state = entity.GetStateUnchecked();
        state.Publication = state.IsUnpublished
            ? EntityState.PublicationStatus.Staged : EntityState.PublicationStatus.RollingBack;
        result = PendingRelease.Release(host, entity, result);
        if (!entity.IsValid) return result;

        HostRegistration? registration = null;
        if (registrations != null && host is IWorldEntityHost owner) {
            var added = new HostRegistration(owner.RegistrationIndex, owner);
            if (registrations.Contains(added)) registration = added;
        }
        new PendingRelease(this, entity, registration).Complete();
        return result;
    }

    internal void DeferDisposal(IDisposable resource, Scheduler? scheduler = null)
    {
        scheduler ??= Scheduler.ActiveFor(this);
        if (scheduler != null) {
            var releasesScheduler = resource is PendingAddon addon && _addons[addon.Index] == scheduler;
            var releasesOwner = GetOwner<Scheduler>() is { } owner
                && _addons[WorldAddonIndexer<Scheduler>.Index] == scheduler
                && SystemStage.FromResource(resource)?.Owns(owner) == true;
            if (releasesScheduler || releasesOwner) scheduler = null;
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
        if (SchedulerDisposalError != null) return;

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
                    if (resource is SubWorld { NeedsDisposal: true }) DeferDisposal(resource, owner);
                }
                catch (Exception error) {
                    var retry = resource switch {
                        PendingRelease output => output.Entity.IsValid,
                        SubWorld child => child.NeedsDisposal,
                        _ => SystemStage.FromResource(resource) is { IsDisposed: false }
                    };
                    if (retry) DeferDisposal(resource, owner);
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
