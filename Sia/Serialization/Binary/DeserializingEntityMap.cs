namespace Sia.Serialization.Binary;

// Entity handles captured by component formatters keep their identity when a later block publishes them.
internal sealed class DeserializingEntityMap(World world) : Dictionary<EntityId, Entity>
{
    internal readonly Dictionary<EntityId, Entity> Reserved = [];

    internal Entity Reserve(EntityId id)
    {
        var entity = world.EntityStates.Rent();
        Add(id, entity);
        Reserved.Add(id, entity);
        return entity;
    }
}
