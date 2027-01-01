using System.Runtime.CompilerServices;

namespace Sia;

public static class EntityWorldContextExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Send<TEvent>(this Entity entity, in TEvent e)
        where TEvent : IEvent
        => EntityWorldOwner.Require(entity).Send(entity, e);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Execute<TCommand>(this Entity entity, in TCommand command)
        where TCommand : ICommand
        => EntityWorldOwner.Require(entity).Execute(entity, command, owned: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Execute<TComponent, TCommand>(
        this Entity entity, ref TComponent component, in TCommand command)
        where TCommand : ICommand<TComponent>
        => EntityWorldOwner.Require(entity).Execute(entity, ref component, command, owned: true);
}
