using System.Runtime.CompilerServices;

namespace Sia.Reactors;

// SID: Sia Identifier
public partial struct Sid<TId>(TId value)
    where TId : notnull
{
    [Sia(GenerateSetCommand = false)]
    public TId Value {
        readonly get => _value;
        set {
            Previous = _value;
            _value = value;
        }
    }

    public TId? Previous { get; private set; }

    private TId _value = value;

    public readonly ref partial struct View
    {
        public TId Value {
            get => GetRef().Value;
            set => _world.Execute(_entity, new SetValue(value));
        }
    }

    public readonly record struct SetValue(TId Value)
        : IReconstructableCommand<SetValue>, IPureCommand<Sid<TId>>, IPropertyCommand<TId>
    {
        public static string PropertyName => nameof(Value);

        public static SetValue ReconstructFromCurrentState(Entity entity)
            => new(entity.Get<Sid<TId>>().Value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Execute(World world, Entity target)
        {
            ref var component = ref target.Get<Sid<TId>>();
            if (world.GetComponentIndex<Sid<TId>>() is { } update) {
                var state = target.GetStateUnchecked();
                if (state.Releasing || state.Move == EntityState.MoveStatus.Pending) return;
                var previous = component;
                component.Value = Value;
                update(target, previous, component);
            }
            else {
                component.Value = Value;
            }
        }

        public void Execute(World world, Entity target, ref Sid<TId> component)
        {
            if (Unsafe.AreSame(ref component, ref target.GetOrNullRef<Sid<TId>>())) Execute(world, target);
            else Execute(ref component);
        }

        public void Execute(ref Sid<TId> component)
            => component.Value = Value;
    }
}

public static class Sid
{
    public static Sid<TId> From<TId>(in TId id)
        where TId : notnull
        => new(id);

    public static void SetSid<TId>(this Entity entity, in TId id)
        where TId : notnull
        => entity.Execute(new Sid<TId>.SetValue(id));
}
