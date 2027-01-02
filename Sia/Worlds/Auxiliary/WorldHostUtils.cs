using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

internal static class WorldHostUtils
{
    private static readonly ConditionalWeakTable<IEntityHost, object> s_externalOwners = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowForeignStorage()
        => throw new InvalidOperationException("The inner host belongs to another world.");

    public static void Claim<THost>(THost host, object owner, string parameter)
        where THost : notnull, IEntityHost
    {
        if (typeof(THost).IsValueType) return;
        var acquired = host is IEntityRows rows
            ? Interlocked.CompareExchange(ref rows.Owner, owner, null) is null
            : s_externalOwners.TryAdd(host, owner);
        if (!acquired) throw new ArgumentException("The host already has an owner.", parameter);
    }

    public static void Relinquish<THost>(THost host)
        where THost : notnull, IEntityHost
    {
        if (typeof(THost).IsValueType) return;
        if (host is IEntityRows rows) Interlocked.Exchange(ref rows.Owner, null);
        else s_externalOwners.Remove(host);
    }

    public static void DisposeRegistration(IReactiveEntityHost host)
    {
        try {
            host.Dispose();
        }
        finally {
            if (host is not IWorldEntityHost) Relinquish(host);
        }
    }

    public static IEntityHost ResolveOwner(IEntityHost host)
        => host is IEntityRows rows && rows.Owner is IWorldEntityHost owner ? owner : host;

    public readonly struct AddEventSender(Entity entity, WorldDispatcher dispatcher) : IGenericTypeHandler
    {
        public void Handle<T>()
            => dispatcher.DispatchAddAndSet<T>(entity);
    }

    public readonly struct RemoveEventSender(Entity entity, WorldDispatcher dispatcher, EntityDescriptor descriptor)
        : IGenericTypeHandler
    {
        public void Handle<T>()
        {
            if (descriptor.Contains<T>()) {
                dispatcher.Dispatch<WorldEvents.Remove<T>>(entity);
            }
        }
    }

    public readonly ref struct ReleaseEventSender(Entity entity, WorldDispatcher dispatcher, ref Outcome<Exception> result)
        : IGenericTypeHandler
    {
        private readonly ref Outcome<Exception> _result = ref result;

        public void Send<TEntity>() where TEntity : struct, IHList
        {
            try {
                TEntity.HandleTypes(this);
            }
            catch (Exception error) {
                Record(error);
            }
            try {
                dispatcher.Send<WorldEvents.Remove>(entity, ref _result);
            }
            catch (Exception error) {
                Record(error);
            }
        }

        public void Detach()
        {
            try {
                dispatcher.DetachEntityListeners(entity);
            }
            catch (Exception error) {
                Record(error);
            }
        }

        public void Handle<T>()
        {
            try {
                dispatcher.Send<WorldEvents.Remove<T>>(entity, ref _result);
            }
            catch (Exception error) {
                Record(error);
            }
        }

        public void Record(Exception error)
            => _result = _result.Combine(Outcome<Exception>.Failure(error));
    }

    public static void Dispose<TStorage>(IWorldEntityHost host, TStorage storage, scoped in Action<IEntityHost>? onDisposed)
        where TStorage : notnull, IEntityHost
    {
        var dispatcher = host.World.Dispatcher;
        Dictionary<Entity, bool>? candidates = null;
        var result = Outcome<Exception>.Success;
        try {
            dispatcher.DetachHostListeners(host, out candidates);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        result = result
            .Attempt((host, storage), static (in item) =>
                item.host.World.Count -= item.storage is IEntityRows rows ? rows.Entities.Length : item.host.Count)
            .Attempt(storage, static (in inner) => inner.Dispose());
        if (candidates != null) {
            try {
                foreach (var (entity, member) in candidates) {
                    if (!entity.IsValid) {
                        dispatcher.DetachEntityListeners(entity);
                    }
                    else if (member && ReferenceEquals(entity.Host, host)) {
                        result = result.Attempt((dispatcher, host, entity), static (in item) =>
                            item.dispatcher.DetachRemainingHostMember(item.host, item.entity));
                    }
                }
            }
            finally {
                dispatcher.EndHostListenerCleanup();
            }
        }
        foreach (var observer in Delegate.EnumerateInvocationList(onDisposed)) {
            result = result.Attempt((observer, host), static (in item) => item.observer(item.host));
        }
        result.ThrowIfFailed();
    }
}
