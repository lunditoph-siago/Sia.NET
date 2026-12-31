using System.Runtime.CompilerServices;
using Sia.Reactors;

namespace Sia.Reactive;

public delegate void ReactiveQueryAction<TCapture>(
    Entity entity,
    scoped in TCapture capture)
    where TCapture : struct;

public delegate void ReactiveGlobalEventAction<TEvent, TCapture>(
    Entity target,
    scoped in TEvent @event,
    scoped in TCapture capture)
    where TEvent : IEvent
    where TCapture : struct;

public static class HooksExtensions
{
    private abstract class Subscription<TBinding>(Reconciler owner) : SubscriptionBinding
        where TBinding : struct
    {
        private DeferredLifecycle _lifecycle;
        private TBinding _pending;
        private bool _queued;
        public TBinding Current;

        public abstract void Subscribe(World world);
        public abstract void Unsubscribe();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref TBinding BeginUpdate()
        {
            if (_queued) {
                owner.Track((Hook: this, Binding: _pending), static (_, saved, commit) => {
                    if (!commit) saved.Hook._pending = saved.Binding;
                });
            }
            else {
                _queued = true;
                owner.QueueSubscription(this, _lifecycle.Mounted);
            }
            return ref _pending;
        }

        public override long Commit()
        {
            Current = _pending;
            _queued = false;
            return _lifecycle.Mounted ? IEffectSetup.NoSetup : _lifecycle.NextVersion();
        }

        public override void Abort()
        {
            _pending = default;
            _queued = false;
        }

        public override void RunSetup(long version)
        {
            if (!_lifecycle.IsCurrent(version)) return;
            Subscribe(owner.World);
            if (_lifecycle.IsCurrent(version)) _lifecycle.MarkMounted();
            else owner.QueueEffectCleanup(Unsubscribe);
        }

        public override void Unmount()
        {
            if (!_lifecycle.TryBeginUnmount()) return;
            Current = _pending = default;
            if (_lifecycle.TryBeginCleanup()) owner.QueueEffectCleanup(Unsubscribe, prepend: true);
        }
    }

    private sealed class QueryHook<TTypeUnion, TCapture>(Reconciler owner)
        : Subscription<(TCapture Capture, ReactiveQueryAction<TCapture> Added, ReactiveQueryAction<TCapture> Removed)>(owner)
        where TTypeUnion : ITypeUnion, new()
        where TCapture : struct
    {
        private QuerySubscription _subscription = null!;

        public override void Subscribe(World world)
            => _subscription = new(world.Query<TTypeUnion>(),
                entity => {
                    var binding = Current;
                    binding.Added?.Invoke(entity, binding.Capture);
                },
                entity => {
                    var binding = Current;
                    binding.Removed?.Invoke(entity, binding.Capture);
                });

        public override void Unsubscribe() => _subscription.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UseQuery<TTypeUnion, TCapture>(
        this ref Hooks hooks,
        scoped in TCapture capture,
        [NestedCallback] ReactiveQueryAction<TCapture> onAdded,
        [NestedCallback] ReactiveQueryAction<TCapture> onRemoved)
        where TTypeUnion : ITypeUnion, new()
        where TCapture : struct
    {
        ArgumentNullException.ThrowIfNull(onAdded);
        ArgumentNullException.ThrowIfNull(onRemoved);
        ref var pending = ref hooks.UseSubscription(static owner => new QueryHook<TTypeUnion, TCapture>(owner)).BeginUpdate();
        pending.Capture = capture;
        pending.Added = onAdded;
        pending.Removed = onRemoved;
    }

    private sealed class EventHook<TEvent, TCapture>(Reconciler owner)
        : Subscription<(TCapture Capture, ReactiveGlobalEventAction<TEvent, TCapture> Action)>(owner)
        where TEvent : IEvent
        where TCapture : struct
    {
        private WorldDispatcher _dispatcher = null!;
        private WorldDispatcher.Listener<TEvent> _listener = null!;

        public override void Subscribe(World world)
        {
            _dispatcher = world.Dispatcher;
            _listener = (Entity target, in TEvent e) => {
                var binding = Current;
                binding.Action?.Invoke(target, e, binding.Capture);
                return false;
            };
            _dispatcher.Listen(_listener);
        }

        public override void Unsubscribe() => _dispatcher.RetireListener(_listener);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UseEvent<TEvent, TCapture>(
        this ref Hooks hooks,
        scoped in TCapture capture,
        [NestedCallback] ReactiveGlobalEventAction<TEvent, TCapture> action)
        where TEvent : IEvent
        where TCapture : struct
    {
        ArgumentNullException.ThrowIfNull(action);
        ref var pending = ref hooks.UseSubscription(static owner => new EventHook<TEvent, TCapture>(owner)).BeginUpdate();
        pending.Capture = capture;
        pending.Action = action;
    }
}
