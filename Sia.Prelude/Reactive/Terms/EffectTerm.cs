namespace Sia.Reactive;

public interface IEffect<TSelf>
    where TSelf : struct, IEffect<TSelf>
{
    public static abstract void Mount(in TSelf self);
    public static abstract void Reconcile(in TSelf previous, in TSelf next);
    public static abstract void Unmount(in TSelf self);
}

public interface IEffectCleanup
{
    public void Unmount();
}

public readonly record struct EffectNode(IEffectCleanup Cleanup);

public sealed class EffectState<TEffect>(TEffect effect) : IEffectCleanup, ISlotResource
    where TEffect : struct, IEffect<TEffect>
{
    private TEffect _current = effect;
    private bool _mounted;
    private int _claim;
    ref int ISlotResource.Claim => ref _claim;

    public void Mount()
    {
        _mounted = true;
        TEffect.Mount(_current);
    }

    public void Reconcile(in TEffect next)
    {
        if (!_mounted) {
            throw new InvalidOperationException("Cannot reconcile an unmounted effect.");
        }
        TEffect.Reconcile(_current, next);
        _current = next;
    }

    public void Unmount()
    {
        if (!_mounted) {
            return;
        }
        _mounted = false;
        TEffect.Unmount(_current);
    }
}

public readonly record struct EffectTerm<TEffect>(TEffect Effect)
    : ITerm<EffectTerm<TEffect>>
    where TEffect : struct, IEffect<TEffect>
{
    public static int SlotCount => 1;

    public static void Mount(in EffectTerm<TEffect> self, ref GraphContext context)
    {
        var index = context.GetMountSlot();
        var state = new EffectState<TEffect>(self.Effect);
        ((ISlotResource)state).Claim = 1;
        var reconciler = context.Reconciler;
        var node = reconciler.CreateNode(new EffectNode(state));
        if (context.Changes is { } changes) {
            context.AttachSlot(index, node);
            changes.Record((state, node), commit: Start);
        }
        else {
            Start(reconciler, (state, node));
            context.AttachSlot(index, node);
        }

        static void Start(Reconciler owner, (EffectState<TEffect> state, Entity node) item)
        {
            if (owner.IsRetired) return;
            try {
                item.state.Mount();
                ObjectDisposedException.ThrowIf(owner.IsRetired, owner);
            }
            catch (Exception error) {
                Outcome<Exception>.Failure(error)
                    .Attempt((owner, item.node), static (in saved) => saved.owner.DestroySlot(saved.node))
                    .ThrowFailure();
            }
        }
    }

    public static void Reconcile(
        in EffectTerm<TEffect> previous,
        in EffectTerm<TEffect> next,
        ref GraphContext context)
    {
        var node = context.PeekSlot();
        if (node is not { IsValid: true } effectNode) {
            Mount(next, ref context);
            return;
        }
        var state = (EffectState<TEffect>)effectNode.GetUnchecked<EffectNode>().Cleanup;
        if (context.Changes is { } changes) {
            changes.Record((state, next.Effect), commit: static (owner, update) => {
                if (!owner.IsRetired) update.state.Reconcile(update.Effect);
            });
        }
        else state.Reconcile(next.Effect);
        context.Advance();
    }
}
