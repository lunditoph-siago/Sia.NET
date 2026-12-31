using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public delegate void ReactiveEventAction<TEvent, TCapture>(
    scoped in TEvent @event,
    scoped in TCapture capture)
    where TEvent : IEvent
    where TCapture : struct;

public readonly record struct EventActionTerm<TEvent, TCapture>(
    TCapture Capture,
    ReactiveEventAction<TEvent, TCapture> Action)
    : ITerm<EventActionTerm<TEvent, TCapture>>
    where TEvent : IEvent
    where TCapture : struct
{
    public static int SlotCount => 1;

    public static void Mount(
        in EventActionTerm<TEvent, TCapture> self,
        ref GraphContext context)
    {
        EnsureOutput(context.Output);
        var state = new EventActionState<TEvent, TCapture>(context.Reconciler);
        context.MountEffect(state, (context.Output, self));
    }

    public static void Reconcile(
        in EventActionTerm<TEvent, TCapture> previous,
        in EventActionTerm<TEvent, TCapture> next,
        ref GraphContext context)
    {
        var node = context.PeekSlot();
        if (node is not { IsValid: true }) {
            Mount(next, ref context);
            return;
        }
        EnsureOutput(context.Output);
        var state = (EventActionState<TEvent, TCapture>)
            node.GetUnchecked<EffectNode>().Cleanup;
        state.Reconcile(context.Output, next);
        context.Advance();
    }

    private static void EnsureOutput(Entity output)
    {
        if (!output.IsValid) {
            throw new InvalidOperationException(
                "Reactive.On action must be declared inside Reactive.Entity children.");
        }
    }
}

internal sealed class EventActionState<TEvent, TCapture>(Reconciler owner)
    : DeferredEffect<(Entity Target, EventActionTerm<TEvent, TCapture> Term)>(owner), IEventListener<Entity>
    where TEvent : IEvent
    where TCapture : struct
{
    public void Reconcile(Entity target, in EventActionTerm<TEvent, TCapture> next)
    {
        if (Disposed) throw new InvalidOperationException("Cannot reconcile an unmounted reactive event action.");
        Update((target, next), Current.Target == target ? Change.Bind : Change.Replace);
    }

    public override void Setup() => Owner.World.Dispatcher.Listen(Current.Target, this);

    public override Action Detach()
    {
        var target = Current.Target;
        return () => Owner.World.Dispatcher.RetireListener(target, this);
    }

    public bool OnEvent<TActual>(Entity target, in TActual @event)
        where TActual : IEvent
    {
        if (!Mounted || target != Current.Target || typeof(TActual) != typeof(TEvent)) return false;
        ref var actual = ref Unsafe.AsRef(in @event);
        var term = Current.Term;
        term.Action(Unsafe.As<TActual, TEvent>(ref actual), term.Capture);
        return false;
    }
}
