using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sia;

public abstract class Dispatcher<TTarget, TKey, TEvent> : IEventSender<TTarget, TEvent>
    where TKey : notnull
    where TEvent : IEvent
{
    public delegate bool Listener<UEvent>(TTarget target, in UEvent e)
        where UEvent : TEvent;

    private protected class ListenerList : List<object?>
    {
        public TKey Key { get; set; } = default!;
        public bool Targeted { get; init; }
        public bool NeedsCompaction { get; set; }
    }

    private int _sendDepth;
    private List<ListenerList>? _pendingListenerCompactions;
    private List<Action>? _afterSendActions;
    private int _afterSendActionIndex;
    private bool _flushingAfterSendActions;

    public bool IsSending => _sendDepth != 0;

    public int PendingAfterSendActionCount => (_afterSendActions?.Count ?? 0) - _afterSendActionIndex;
    public bool IsFlushingAfterSendActions => _flushingAfterSendActions;

    private readonly ListenerList _globalListeners = [];
    private ListenerList?[] _valueListeners = [];
    private ListenerList?[] _referenceListeners = [];
    private readonly Dictionary<TKey, ListenerList> _targetListeners = [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasNoListeners<UEvent>() where UEvent : TEvent
        => HasNoTypedListeners<UEvent>() && HasNoUntypedListeners;

    private readonly Stack<ListenerList> _targetListenersPool = new();

    protected abstract TKey GetKey(TTarget target);
    private protected Dictionary<TKey, ListenerList>.ValueCollection? TargetListeners
        => _targetListeners.Count == 0 ? null : _targetListeners.Values;

    private protected virtual ListenerList BindTarget(ListenerList? listeners, TTarget target)
        => listeners ?? new() { Targeted = true };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ListenerList? FindEventListeners<UEvent>() where UEvent : TEvent
    {
        var lists = typeof(UEvent).IsValueType ? _valueListeners : _referenceListeners;
        return EventTypeIndexState<UEvent>.TryGetIndex(out var index) && index < lists.Length
            ? lists[index] : null;
    }

    public void Listen(IEventListener<TTarget> listener)
    {
        _globalListeners.Add(listener);
    }

    public void Listen<UEvent>(Listener<UEvent> listener)
        where UEvent : TEvent
    {
        ref var lists = ref (typeof(UEvent).IsValueType ? ref _valueListeners : ref _referenceListeners);
        var typeIndex = EventTypeIndexer<UEvent>.Index;
        if (typeIndex >= lists.Length) {
            Array.Resize(ref lists, (int)BitOperations.RoundUpToPowerOf2((uint)typeIndex + 1));
        }
        (lists[typeIndex] ??= []).Add(listener);
    }

    public void Listen(TTarget target, IEventListener<TTarget> listener)
    {
        var key = GetKey(target);
        if (!_targetListeners.TryGetValue(key, out var listeners)) {
            _targetListenersPool.TryPop(out var pooled);
            listeners = BindTarget(pooled, target);
            listeners.Key = key;
            _targetListeners.Add(key, listeners);
        }
        listeners.Add(listener);
    }

    public bool Unlisten(IEventListener<TTarget> listener)
    {
        GuardNotSending();
        return RetireListener(listener);
    }

    public bool Unlisten<UEvent>(Listener<UEvent> listener)
        where UEvent : TEvent
    {
        GuardNotSending();
        return RetireListener(listener);
    }

    public bool Unlisten(TTarget target, IEventListener<TTarget> listener)
    {
        GuardNotSending();
        return RetireListener(target, listener);
    }

    internal bool RetireListener(IEventListener<TTarget> listener)
    {
        if (!IsSending) return _globalListeners.Remove(listener);
        var index = _globalListeners.IndexOf(listener);
        if (index < 0) return false;
        MarkListenerForRemoval(_globalListeners, index);
        return true;
    }

    internal bool RetireListener<UEvent>(Listener<UEvent> listener)
        where UEvent : TEvent
        => FindEventListeners<UEvent>() is { } listeners
            && RetireListener(listeners, listener);

    internal bool RetireListener(TTarget target, IEventListener<TTarget> listener)
    {
        var key = GetKey(target);
        if (!_targetListeners.TryGetValue(key, out var listeners)) {
            return false;
        }

        if (!IsSending && listeners.Count == 1) {
            if (!Equals(listeners[0], listener)) {
                return false;
            }
            _targetListeners.Remove(key);
            listeners.Clear();
            listeners.Key = default!;
            _targetListenersPool.Push(listeners);
            return true;
        }

        return RetireListener(listeners, listener);
    }

    public void UnlistenAll<UEvent>()
        where UEvent : TEvent
    {
        GuardNotSending();

        FindEventListeners<UEvent>()?.Clear();
    }

    public virtual void UnlistenAll(TTarget target)
    {
        GuardNotSending();
        RetireTargetListeners(target);
    }

    private protected void RetireTargetListeners(TTarget target)
    {
        var key = GetKey(target);
        if (IsSending) {
            if (_targetListeners.TryGetValue(key, out var active)) {
                for (var i = 0; i < active.Count; i++) MarkListenerForRemoval(active, i);
            }
        }
        else if (_targetListeners.Remove(key, out var listeners)) {
            listeners.Clear();
            listeners.Key = default!;
            _targetListenersPool.Push(listeners);
        }
    }

    public virtual void Clear()
    {
        GuardNotSending();

        _globalListeners.Clear();
        _valueListeners = [];
        _referenceListeners = [];
        _targetListeners.Clear();
        _targetListenersPool.Clear();
    }

    internal bool HasNoUntypedListeners => _globalListeners.Count == 0 && _targetListeners.Count == 0;
    public bool MayHaveReferenceListeners => _referenceListeners.Length != 0 || !HasNoUntypedListeners;
    public bool MayHaveListeners => _valueListeners.Length != 0 || MayHaveReferenceListeners;

    internal bool HasNoTypedListeners<UEvent>() where UEvent : TEvent
        => FindEventListeners<UEvent>() is not { Count: > 0 };

    public void RunAfterSend(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_sendDepth == 0 && !_flushingAfterSendActions) {
            action();
            return;
        }
        (_afterSendActions ??= []).Add(action);
    }

    private void FlushAfterSendActions()
    {
        if (_flushingAfterSendActions || _afterSendActions is not { Count: > 0 } actions) {
            return;
        }
        FlushAfterSendActions(actions);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CompleteSend(Exception? error = null)
        => (error is null ? Outcome<Exception>.Success : Outcome<Exception>.Failure(error))
            .Attempt(this, static (in Dispatcher<TTarget, TKey, TEvent> dispatcher) => dispatcher.CompactListenerLists())
            .Attempt(this, static (in Dispatcher<TTarget, TKey, TEvent> dispatcher) => dispatcher.FlushAfterSendActions())
            .ThrowIfFailed();

    private void FlushAfterSendActions(List<Action> actions)
    {
        _flushingAfterSendActions = true;
        try {
            while (_afterSendActionIndex < actions.Count) {
                var action = actions[_afterSendActionIndex++];
                action();
            }
        }
        catch (Exception error) {
            FlushAfterSendActions(actions, error);
        }
        finally {
            actions.Clear();
            _afterSendActionIndex = 0;
            _flushingAfterSendActions = false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FlushAfterSendActions(List<Action> actions, Exception error)
    {
        var result = Outcome<Exception>.Failure(error);
        while (_afterSendActionIndex < actions.Count) {
            result = result.Attempt(actions[_afterSendActionIndex++]);
        }
        result.ThrowIfFailed();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected void GuardNotSending()
    {
        if (_sendDepth != 0) {
            throw new InvalidOperationException("This operation is not allowed while sending event.");
        }
    }

    public virtual void Send<UEvent>(TTarget target, in UEvent e)
        where UEvent : TEvent
    {
        if (MayHaveListeners) SendToListeners(target, e, null);
    }

    protected void SendToListeners<UEvent>(TTarget target, in UEvent e, IEventSink<TTarget, UEvent>? owner)
        where UEvent : TEvent
    {
        var globalListeners = _globalListeners;
        var globalListenerCount = globalListeners.Count;

        var eventListeners = FindEventListeners<UEvent>();
        var eventListenerCount = eventListeners?.Count ?? 0;

        ListenerList? targetListeners = null;
        var targetListenerCount = 0;
        if (_targetListeners.Count != 0
            && _targetListeners.TryGetValue(GetKey(target), out targetListeners)) {
            targetListenerCount = targetListeners.Count;
        }

        if ((globalListenerCount | eventListenerCount | targetListenerCount) == 0 && owner is null) {
            return;
        }

        _sendDepth++;
        try {
            if (globalListenerCount != 0) {
                ExecuteListeners(target, globalListeners, e, globalListenerCount);
            }
            if (eventListenerCount != 0) {
                ExecuteTypedListeners(target, eventListeners!, e, eventListenerCount);
            }
            owner?.OnEvent(target, e);
            if (targetListenerCount != 0) {
                ExecuteListeners(target, targetListeners!, e, targetListenerCount);
            }
        }
        catch (Exception error) {
            _sendDepth--;
            if (_sendDepth == 0) {
                CompleteSend(error);
            }
            throw;
        }
        _sendDepth--;
        if (_sendDepth == 0) {
            if (_pendingListenerCompactions is { Count: > 0 }) CompleteSend();
            else FlushAfterSendActions();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void SendToListeners<UEvent>(
        TTarget target, IEventSink<TTarget, UEvent>? owner, scoped ref Outcome<Exception> result)
        where UEvent : SingletonEvent<UEvent>, TEvent, new()
    {
        var listeners = FindEventListeners<UEvent>();
        if (listeners is not { Count: > 0 } && owner is null && HasNoUntypedListeners) return;

        var e = SingletonEvent<UEvent>.Instance;
        Dispatch(listeners, owner, ref result);

        void Dispatch(ListenerList? typed, IEventSink<TTarget, UEvent>? sink, scoped ref Outcome<Exception> result)
        {
            var length = typed?.Count ?? 0;
            ListenerList? targetListeners = null;
            if (_targetListeners.Count != 0) _targetListeners.TryGetValue(GetKey(target), out targetListeners);
            var targetListenerCount = targetListeners?.Count ?? 0;

            _sendDepth++;
            try {
                if (_globalListeners.Count != 0) Execute(_globalListeners, _globalListeners.Count, ref result);
                for (var i = 0; i < length; ++i) {
                    if (typed![i] is not { } listener) continue;
                    try {
                        if (Unsafe.As<Listener<UEvent>>(listener)(target, e)
                            && RetireCurrentListener(typed, i, length)) {
                            length--;
                            i--;
                        }
                    }
                    catch (Exception error) {
                        result = result.Combine(Outcome<Exception>.Failure(error));
                    }
                }
                if (sink is not null) {
                    try {
                        sink.OnEvent(target, e);
                    }
                    catch (Exception error) {
                        result = result.Combine(Outcome<Exception>.Failure(error));
                    }
                }
                if (targetListenerCount != 0) Execute(targetListeners!, targetListenerCount, ref result);
            }
            finally {
                if (--_sendDepth == 0) {
                    if (_pendingListenerCompactions is { Count: > 0 }) CompleteSend();
                    else FlushAfterSendActions();
                }
            }
        }

        void Execute(ListenerList listeners, int length, scoped ref Outcome<Exception> result)
        {
            for (var i = 0; i < length; ++i) {
                if (listeners[i] is not { } listener) continue;
                try {
                    if (Unsafe.As<IEventListener<TTarget>>(listener).OnEvent(target, e)
                        && RetireCurrentListener(listeners, i, length)) {
                        length--;
                        i--;
                    }
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteListeners<UEvent>(
        TTarget target, ListenerList listeners, in UEvent e, int length)
        where UEvent : TEvent
    {
        for (var i = 0; i < length; ++i) {
            if (listeners[i] is { } listener && Unsafe.As<IEventListener<TTarget>>(listener).OnEvent(target, e)
                && RetireCurrentListener(listeners, i, length)) {
                length--;
                i--;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExecuteTypedListeners<UEvent>(
        TTarget target, ListenerList listeners, in UEvent e, int length)
        where UEvent : TEvent
    {
        for (var i = 0; i < length; ++i) {
            if (listeners[i] is { } listener && Unsafe.As<Listener<UEvent>>(listener)(target, e)
                && RetireCurrentListener(listeners, i, length)) {
                length--;
                i--;
            }
        }
    }

    private bool RetireListener(ListenerList listeners, object listener)
    {
        var index = listeners.IndexOf(listener);
        if (index < 0) return false;
        if (IsSending || listeners.NeedsCompaction) MarkListenerForRemoval(listeners, index);
        else RemoveListenerAt(listeners, index, listeners.Count - 1);
        return true;
    }

    private bool RetireCurrentListener(ListenerList listeners, int index, int length)
    {
        if (_sendDepth != 1 || listeners.NeedsCompaction) {
            MarkListenerForRemoval(listeners, index);
            return false;
        }
        RemoveListenerAt(listeners, index, length - 1);
        return true;
    }

    private void RemoveListenerAt(ListenerList listeners, int index, int lastIndex)
    {
        if (index != lastIndex) listeners[index] = listeners[lastIndex];
        listeners.RemoveAt(lastIndex);
        if (listeners.Targeted && listeners.Count == 0) RecycleTargetListeners(listeners);
    }

    private void MarkListenerForRemoval(ListenerList listeners, int index)
    {
        listeners[index] = null;
        if (!listeners.NeedsCompaction) {
            (_pendingListenerCompactions ??= []).Add(listeners);
            listeners.NeedsCompaction = true;
        }
    }

    private void RecycleTargetListeners(ListenerList listeners)
    {
        _targetListeners.Remove(listeners.Key);
        listeners.Key = default!;
        _targetListenersPool.Push(listeners);
    }

    private void CompactListenerLists()
    {
        if (_pendingListenerCompactions is not { Count: > 0 } lists) return;
        var result = Outcome<Exception>.Success;
        try {
            foreach (var listeners in lists) {
                try {
                    listeners.RemoveAll(static listener => listener is null);
                    listeners.NeedsCompaction = false;
                    if (listeners.Targeted && listeners.Count == 0) RecycleTargetListeners(listeners);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
        finally {
            lists.Clear();
        }
        result.ThrowIfFailed();
    }
}

public class Dispatcher<TTarget, TEvent> : Dispatcher<TTarget, TTarget, TEvent>
    where TTarget : notnull
    where TEvent : IEvent
{
    protected override TTarget GetKey(TTarget target) => target;
}
