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
}
