using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

internal sealed class EntityState
{
    public enum MoveStatus : byte { None, Pending, MovedOut, Staged }
    public enum ReleaseStatus : byte { None, Authorizing, Pending, Notifying, Removing }

    public EntityOwner? Owner { get; private set; }
    public IEntityHost? Host => Owner?.Host;
    public IEventSink<Entity>? EventSink;
    public int Slot = -1;
    public MoveStatus Move;
    public ReleaseStatus Release;
    public bool NotifyingMigration;
    public bool HasPendingListenerCleanup;
    public ulong Token;

    public bool Releasing => Release != ReleaseStatus.None;
    public bool IsTransitioning => Releasing || NotifyingMigration || Move == MoveStatus.Staged;
    public bool IsLeaving => Releasing || Move == MoveStatus.Pending;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(EntityOwner? owner, int slot)
    {
        Owner = owner;
        Slot = slot;
        Move = MoveStatus.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TComponent GetUnchecked<TComponent>()
    {
        var host = Owner!.Host;
        ref var byteRef = ref host.GetByteRef(Slot);
        return ref host.Descriptor.GetOffsetUnchecked<TComponent>().Get(ref byteRef);
    }

    public void Withdraw()
    {
        Slot = -1;
        Move = MoveStatus.MovedOut;
    }

    public void EnsureCanMigrate()
    {
        if (IsTransitioning) ThrowCannotMigrate();
    }

    public void EnsurePublished()
    {
        if (Move == MoveStatus.Staged) throw new InvalidOperationException("The imported entity has not been published.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowCannotMigrate()
        => throw new InvalidOperationException("Cannot migrate an entity during import, release or a migration callback.");

    public void ValidateMoveIn()
    {
        if (Move != MoveStatus.Pending || IsTransitioning) ThrowMigrationChanged();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowMigrationChanged()
        => throw new InvalidOperationException("The entity changed during migration.");

    public void ValidateDestination(Entity entity, IEntityHost destination, World? world)
    {
        using var move = BeginMove(entity);
        if (!ReferenceEquals(destination.World, world) || destination is IWorldEntityHost { HasForeignStorage: true }) {
            throw new InvalidOperationException("Migration destination belongs to another world.");
        }
        ObjectDisposedException.ThrowIf(destination.IsClosed, destination);
        move.EnsurePending();
    }

    public Migration BeginMove(Entity entity) => new(this, entity);

    public readonly ref struct Migration
    {
        private readonly Entity _entity;
        private readonly MoveStatus _previous;

        public Migration(EntityState state, Entity entity)
        {
            _entity = entity;
            _previous = state.Move;
            state.Move = MoveStatus.Pending;
        }

        private EntityState State => _entity.GetStateUnchecked();
        private bool IsPending => State.Move == MoveStatus.Pending && _entity.References(State);

        public void EnsurePending()
        {
            if (!IsPending) ThrowMigrationChanged();
        }

        public void EnsureAdopted<TEntity, THost>(IEntityHost source, WorldEntityHost<TEntity, THost> destination)
            where TEntity : struct, IHList
            where THost : notnull, IEntityHost<TEntity>, new()
        {
            var owner = _entity.Host;
            if (owner is not null) {
                if (State.Move != MoveStatus.MovedOut
                    && (ReferenceEquals(owner, destination) || ReferenceEquals(owner, destination.InnerHost))) return;
                if (State.Move == MoveStatus.Pending && ReferenceEquals(owner, source)) return;

                // A custom host can delegate storage. Its membership query can itself move the entity.
                using var check = State.BeginMove(_entity);
                if (destination.InnerHost.Contains(_entity) && check.IsPending) return;
            }
            ThrowMigrationChanged();
        }

        public void Dispose()
        {
            if (IsPending) State.Move = _previous;
        }
    }
}

internal sealed class EntityStatePool
{
    private const int EntityIdBlockSize = 256;

    private EntityState[] _states = [];
    private int _count;
    private int _nextId;
    private int _remainingIds;
    private bool _retired;
    public long ReleaseVersion { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Rent()
    {
        ObjectDisposedException.ThrowIf(_retired, this);
        EntityState state;
        if (_count != 0) {
            var index = --_count;
            state = _states[index];
        }
        else {
            state = new EntityState();
        }
        var generation = (uint)(state.Token >> 32) + 1;
        return new Entity(state, generation, NextId());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityId NextId()
    {
        if (_remainingIds == 0) {
            _nextId = EntityId.Reserve(EntityIdBlockSize);
            _remainingIds = EntityIdBlockSize;
        }
        _remainingIds--;
        return new(_nextId++);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(EntityState state)
    {
        ReleaseVersion++;
        state.EventSink = null;
        state.Publish(null, -1);
        if ((uint)(state.Token >> 32) == uint.MaxValue || _retired) {
            return;
        }
        if (_count == _states.Length) {
            Array.Resize(ref _states, _count == 0 ? 4 : _count * 2);
        }
        _states[_count++] = state;
    }

    public void Retire()
    {
        _retired = true;
        Array.Clear(_states);
        _count = 0;
    }
}
