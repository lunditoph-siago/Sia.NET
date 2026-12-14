namespace Sia;

internal static class WorldHostUtils
{
    public struct EntityAddEventSender(Entity entity, WorldDispatcher dispatcher) : IGenericTypeHandler
    {
        public readonly void Handle<T>()
            => dispatcher.SendAddAndSet<T>(entity);
    }

    public struct ExEntityRemoveEventSender(
        Entity entity, EntityDescriptor prevDesc, WorldDispatcher dispatcher) : IGenericTypeHandler
    {
        public readonly void Handle<T>()
        {
            if (prevDesc.Contains<T>()) {
                dispatcher.Send<WorldEvents.Remove<T>>(entity);
            }
        }
    }

    public readonly ref struct ReleaseEventSender(WorldDispatcher dispatcher, Entity entity, ref Outcome<Exception> result)
        : IGenericTypeHandler
    {
        private readonly ref Outcome<Exception> _result = ref result;

        public void Handle<T>()
        {
            try {
                dispatcher.Send<WorldEvents.Remove<T>>(entity);
            }
            catch (Exception error) {
                Record(error);
            }
        }

        public void Record(Exception error)
            => _result = _result.Combine(Outcome<Exception>.Failure(error));
    }

    public static void Dispose<TStorage>(IWorldEntityHost host, TStorage storage, ref Action<IEntityHost>? onDisposed)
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
            .Attempt(host, static (in owner) => owner.World.Count -= owner.Count)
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
