using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public sealed class ContextScope(Type contextType, Entity providerSlot, ContextScope? parent)
{
    private readonly Dictionary<long, Entity> _consumers = [];

    public readonly Type ContextType = contextType;
    public readonly Entity ProviderSlot = providerSlot;
    public readonly ContextScope? Parent = parent;

    internal void AddConsumer(long identity, Entity cell)
        => _consumers[identity] = cell;

    internal void RemoveConsumer(long identity)
        => _consumers.Remove(identity);

    internal void InvalidateConsumers(Reconciler reconciler)
    {
        List<long>? stale = null;
        foreach (var (identity, cell) in _consumers) {
            ref var data = ref Reconciler.ResolveCell(cell);
            if (Unsafe.IsNullRef(ref data) || data.Identity.Value != identity) {
                (stale ??= []).Add(identity);
            }
            else reconciler.EnqueueDirty(cell, ref data);
        }
        if (stale != null) {
            foreach (var identity in stale) {
                _consumers.Remove(identity);
            }
        }
    }
}
