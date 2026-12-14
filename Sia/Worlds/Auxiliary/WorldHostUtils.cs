namespace Sia;

internal static class WorldHostUtils
{
    public readonly struct AddEventSender(Entity entity, WorldDispatcher dispatcher) : IGenericTypeHandler
    {
        public void Handle<T>()
            => dispatcher.SendAddAndSet<T>(entity);
    }

    public readonly struct RemoveEventSender(Entity entity, WorldDispatcher dispatcher, EntityDescriptor descriptor)
        : IGenericTypeHandler
    {
        public void Handle<T>()
        {
            if (descriptor.Contains<T>()) {
                dispatcher.Send<WorldEvents.Remove<T>>(entity);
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
