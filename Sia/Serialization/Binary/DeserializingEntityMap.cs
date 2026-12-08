namespace Sia.Serialization.Binary;

// Entity handles captured by component formatters keep their identity when a later block publishes them.
internal sealed class DeserializingEntityMap(World world) : Dictionary<EntityId, Entity>
{
    private World? _world = world;
    internal Dictionary<EntityId, Entity>? Reserved { get; private set; }

    internal Entity? Reserve(EntityId id)
    {
        if (_world == null) return null;
        var entity = _world.EntityStates.Rent();
        Add(id, entity);
        (Reserved ??= []).Add(id, entity);
        return entity;
    }

    internal Outcome<Exception> EndRead(Outcome<Exception> result)
    {
        var states = _world!.EntityStates;
        _world = null;
        if (Reserved is { } reserved) {
            foreach (var (id, entity) in reserved) {
                Remove(id);
                result = result.Attempt((states, entity),
                    static (in item) => item.states.Return(item.entity.GetStateUnchecked()));
            }
            Reserved = null;
        }
        return result;
    }
}
