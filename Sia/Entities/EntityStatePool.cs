using System.Runtime.CompilerServices;

namespace Sia;

internal sealed class EntityState
{
    public enum MoveStatus : byte { None, Pending, MovedOut }

    public IEntityHost? Host {
        get;
        set {
            field = value;
            Move = MoveStatus.None;
        }
    }
    public IEventSink<Entity>? EventSink;
    public int Slot = -1;
    public MoveStatus Move;
    public bool Releasing;
    public bool NotifyingMigration;
    public bool HasPendingListenerCleanup;
    public ulong Token;

    public bool IsTransitioning => Releasing || NotifyingMigration;

    public MoveStatus BeginMoveIn()
    {
        var previous = Move;
        Move = MoveStatus.Pending;
        return previous;
    }

    public void EndMoveIn(MoveStatus previous)
    {
        if (Move == MoveStatus.Pending) Move = previous;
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
        state.EventSink = null;
        state.Host = null;
        state.Slot = -1;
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
