namespace Sia;

public static class EntityUtility
{
    public static void CheckComponent<TComponent>(Entity entity)
        => CheckComponent<TComponent>(entity.Descriptor);

    public static void CheckComponent<TEntity, TComponent>()
        where TEntity : struct, IHList
        => EntityDescriptor<TEntity>.GetOffset<TComponent>();

    public static void CheckComponent<TComponent>(EntityDescriptor descriptor)
        => descriptor.GetOffset<TComponent>();
}
