using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

internal sealed class EntityState
{
    public enum MoveStatus : byte { None, Pending, MovedOut }
    public enum PublicationStatus : byte { Published, Staged, Creating, Queued, Provisional, RollingBack }

    [Flags]
    private enum Flags : byte { Migrating = 1, ListenerCleanup = 2, Claimed = 4, External = 8 }
    public enum ReleaseStatus : byte { None, Authorizing, Pending, Notifying, Removing }

    public EntityOwner? Owner { get; private set; }
    public IEntityHost? Host => Owner?.Host;
    public IEventSink<Entity>? EventSink;
    public int Slot = -1;
    public MoveStatus Move;
    public ReleaseStatus Release;
    public PublicationStatus Publication;
    private Flags _flags;
    public ulong Token;
    public uint Generation => (uint)(Token >> 32);

    public bool Releasing => Release != ReleaseStatus.None;
    public bool NotifyingMigration {
        get => (_flags & Flags.Migrating) != 0;
        set => _flags = value ? _flags | Flags.Migrating : _flags & ~Flags.Migrating;
    }

    public bool HasPendingListenerCleanup {
        get => (_flags & Flags.ListenerCleanup) != 0;
        set => _flags = value ? _flags | Flags.ListenerCleanup : _flags & ~Flags.ListenerCleanup;
    }

    public bool IsClaimed {
        get => (_flags & Flags.Claimed) != 0;
        set => _flags = value ? _flags | Flags.Claimed : _flags & ~(Flags.Claimed | Flags.External);
    }

    public bool IsClaimedExternally => (_flags & Flags.External) != 0;
    public void ClaimExternally() => _flags |= Flags.Claimed | Flags.External;

    public bool IsUnpublished => Publication is PublicationStatus.Staged or PublicationStatus.Creating or PublicationStatus.Queued;
    public bool IsTransitioning => Releasing || NotifyingMigration || Publication is not (PublicationStatus.Published or PublicationStatus.Provisional);
    public bool IsLeaving => Releasing || Move == MoveStatus.Pending || Publication == PublicationStatus.RollingBack;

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

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowUnpublished()
        => throw new InvalidOperationException("The imported entity has not been published.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowCannotMigrate()
        => throw new InvalidOperationException("Cannot migrate an entity during import, release or a migration callback.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowMigrationChanged()
        => throw new InvalidOperationException("The entity changed during migration.");

    public void ValidateMoveIn()
    {
        if (Move != MoveStatus.Pending || IsTransitioning) ThrowMigrationChanged();
    }

    public void ValidateDestination(Entity entity, IEntityHost destination, World? world)
    {
        using var move = BeginMove(entity);
        if (!ReferenceEquals(destination.World, world) || destination is IWorldEntityHost { HasForeignStorage: true }) {
            throw new InvalidOperationException("Migration destination belongs to another world.");
        }
        ObjectDisposedException.ThrowIf(destination.IsClosed, destination);
        if (!move.IsPending) ThrowMigrationChanged();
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
        public bool IsPending => State.Move == MoveStatus.Pending && _entity.References(State);

        public void EnsureAdopted<TEntity, THost>(IEntityHost source, WorldEntityHost<TEntity, THost> destination)
            where TEntity : struct, IHList
            where THost : notnull, IEntityHost<TEntity>, new()
        {
            var owner = _entity.Host;
            if (owner != null) {
                if (State.Move != MoveStatus.MovedOut
                    && (owner == destination || ReferenceEquals(owner, destination.InnerHost))) return;
                if (State.Move == MoveStatus.Pending && owner == source) return;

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
    public int ExternalClaims { get; private set; }

    public void ClaimExternally(EntityState state)
    {
        state.ClaimExternally();
        ExternalClaims++;
    }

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
        return new Entity(state, state.Generation + 1, NextId());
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
        if (state.IsClaimedExternally) ExternalClaims--;
        state.IsClaimed = false;
        state.Publication = EntityState.PublicationStatus.Published;
        state.Publish(null, -1);
        if (state.Generation == uint.MaxValue || _retired) {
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
