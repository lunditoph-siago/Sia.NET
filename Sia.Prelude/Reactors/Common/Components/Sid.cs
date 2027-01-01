using System.Buffers;
using System.Runtime.CompilerServices;
using Sia.Serialization.Binary;

namespace Sia.Reactors;

// SID: Sia Identifier
public partial struct Sid<TId>(TId value) : IBinaryComponent
    where TId : notnull
{
    [Sia(GenerateSetCommand = false)]
    public TId Value {
        readonly get => _value;
        private set {
            Previous = _value;
            _value = value;
        }
    }

    public TId? Previous { get; private set; }

    private TId _value = value;

    internal void RestoreKey(TId key) => _value = key;

    readonly bool IBinaryComponent.Write<TWriter>(ref MemoryPackComponentSerializer codec, ref TWriter writer, Entity entity)
        => codec.Serialize(ref writer, KeyIndex<TId>.TryRead(entity, out var key) ? key : Value);

    bool IBinaryComponent.Read(ref MemoryPackComponentSerializer codec, ref ReadOnlySequence<byte> buffer,
        Dictionary<EntityId, Entity> entityMap)
    {
        TId id = default!;
        if (!codec.Deserialize(ref buffer, ref id, entityMap)) return false;
        this = new(id);
        return true;
    }

    public readonly ref partial struct View
    {
        public TId Value {
            get => KeyIndex<TId>.TryRead(_entity, out var key) ? key : GetRef().Value;
            set => _world.Execute(_entity, new SetValue(value));
        }
    }

    public readonly record struct SetValue(TId Value)
        : IReconstructableCommand<SetValue>, IPureCommand<Sid<TId>>, IPropertyCommand<TId>
    {
        public static string PropertyName => nameof(Value);

        public static SetValue ReconstructFromCurrentState(Entity entity)
            => new(KeyIndex<TId>.TryRead(entity, out var key) ? key : entity.Get<Sid<TId>>().Value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Execute(World world, Entity target)
        {
            ref var component = ref target.Get<Sid<TId>>();
            world.TrySet(target, ref component, component with { Value = Value });
        }

        public void Execute(World world, Entity target, ref Sid<TId> component)
        {
            if (Unsafe.AreSame(ref component, ref target.GetOrNullRef<Sid<TId>>())) {
                world.TrySet(target, ref component, component with { Value = Value });
            }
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
