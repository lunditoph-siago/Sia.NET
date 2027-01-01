using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactive;

public sealed partial class Reconciler
{
    private readonly record struct PendingCleanup(Action Callback, Entity Cell);
    private struct PendingEffect(IDeferredEffect effect, Entity cell)
    {
        public readonly IDeferredEffect Effect = effect;
        public readonly Entity Cell = cell;
        public long SetupVersion;
        public readonly bool Committed => SetupVersion != 0;
    }

    private List<PendingCleanup> _effectCleanups = [];
    private List<PendingEffect> _effects = [];
    private List<PendingCleanup>? _spareEffectCleanups;
    private List<PendingEffect>? _spareEffects;
    private EffectWrites? _effectWrites;

    internal void QueueEffectCleanup(Action cleanup, Entity cell = default)
        => _effectCleanups.Add(new(cleanup, cell));

    internal void QueueUnmountCleanup(Action cleanup)
        => _effectCleanups.Insert(0, new(cleanup, _reconcilingCell));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void QueueEffect(IDeferredEffect effect)
    {
        var entry = new PendingEffect(effect, _reconcilingCell);
        if (_reconcilingCell == default) {
            if (effect.Commit(default) is not { } version) return;
            entry.SetupVersion = version;
        }
        _effects.Add(entry);
    }

    private sealed class EffectWrites
    {
        private readonly Dictionary<Entity, (int Pass, HashSet<Entity> Sources)> _writers = [];
        public readonly HashSet<Entity> Nested = [];
        public Entity Source;
        public int Pass;

        public void Record(Entity cell)
        {
            if (Source == default) return;
            var target = FindRoot(cell);
            if (!_writers.TryGetValue(target, out var entry)) {
                _writers.Add(target, (Pass, [Source]));
                return;
            }
            if (entry.Pass != Pass) {
                entry.Sources.Clear();
                _writers[target] = (Pass, entry.Sources);
            }
            entry.Sources.Add(Source);
        }

        public IEnumerable<Entity> CyclicMounts()
        {
            var visited = new HashSet<(Entity, bool)>();
            var pending = new Stack<(Entity Cell, bool Current)>();
            foreach (var target in Nested) {
                if (!_writers.ContainsKey(target)) continue;
                pending.Clear();
                visited.Clear();
                pending.Push((target, false));
                while (pending.TryPop(out var step)) {
                    if (!visited.Add(step) || !_writers.TryGetValue(step.Cell, out var prior)) continue;
                    var current = step.Current || prior.Pass == Pass;
                    if (current && prior.Sources.Contains(target)) {
                        yield return target;
                        break;
                    }
                    foreach (var source in prior.Sources) pending.Push((source, current));
                }
            }
        }
    }

    private static void InvalidateEffect(Entity cell)
    {
        while (cell.IsValid) {
            ref var data = ref ResolveCellUnchecked(cell);
            if (Unsafe.IsNullRef(ref data)) return;
            data.Invalidated = true;
            cell = data.ParentEntity;
        }
    }

    private static Entity ForwardingParent(Entity cell)
    {
        var parent = cell.GetUnchecked<Cell>().ParentEntity;
        if (!parent.IsValid) return default;
        foreach (ref readonly var slot in parent.GetUnchecked<Cell>().Slots.AsSpan()) {
            var output = slot.Entity;
            if (output != default && (output.Host.World != null || !output.ContainsUnchecked<Cell>())) return default;
        }
        return parent;
    }

    private void RollbackEffects(Entity cell, int start)
    {
        if (_effects.Count == 0) return;
        while (cell.IsValid) {
            for (var i = _effects.Count - 1; i >= start; i--) {
                var entry = _effects[i];
                if (entry.Cell != cell || entry.Committed) continue;
                entry.Effect.Rollback();
                _effects.RemoveAt(i);
            }
            if (_effects.Count == 0) return;
            start = 0;
            cell = ForwardingParent(cell);
        }
    }

    private void FinishInterruptedExpansion(Exception error)
    {
        if (_effects.Count != 0) {
            HashSet<Entity> waiting = [];
            foreach (var cell in PendingCells()) {
                var owner = cell;
                while (owner.IsValid && waiting.Add(owner)) owner = ForwardingParent(owner);
            }
            CommitEffects(waiting);
        }
        DrainEffectCleanups(Outcome<Exception>.Failure(error)).ThrowFailure();
    }

    private void CommitEffects(HashSet<Entity>? waiting = null)
    {
        var entries = CollectionsMarshal.AsSpan(_effects);
        var retained = 0;
        for (var i = 0; i < entries.Length; i++) {
            ref var entry = ref entries[i];
            if (!entry.Committed && waiting?.Contains(entry.Cell) != true) {
                if (entry.Effect.Commit(entry.Cell) is not { } version) continue;
                entry.SetupVersion = version;
            }
            if (retained != i) entries[retained] = entry;
            retained++;
        }
        if (retained == 0) _effects.Clear();
        else if (retained < entries.Length) _effects.RemoveRange(retained, entries.Length - retained);
    }

    private Outcome<Exception> DrainEffectCleanups(Outcome<Exception> result)
    {
        while (_effectCleanups.Count != 0) {
            var cleanups = TakeEffectBatch(ref _effectCleanups, ref _spareEffectCleanups);
            var previous = _effectWrites?.Source ?? default;
            try {
                var actions = CollectionsMarshal.AsSpan(cleanups);
                for (var index = actions.Length - 1; index >= 0; index--) {
                    ref readonly var cleanup = ref actions[index];
                    if (_effectWrites != null) _effectWrites.Source = FindRoot(cleanup.Cell);
                    try {
                        cleanup.Callback();
                    }
                    catch (Exception error) {
                        InvalidateEffect(cleanup.Cell);
                        result = result.Combine(Outcome<Exception>.Failure(error));
                        result = RollbackNestedMount(cleanup.Cell, result);
                    }
                }
            }
            finally {
                if (_effectWrites != null) _effectWrites.Source = previous;
                ReturnEffectBatch(cleanups, ref _spareEffectCleanups);
            }
        }
        return result;
    }

    private void DrainEffects()
    {
        if (_effectCleanups.Count == 0 && _effects.Count == 0) return;

        var result = DrainEffectCleanups(Outcome<Exception>.Success);
        if (_effects.Count != 0) {
            List<Entity>? failed = null;
            var setups = TakeEffectBatch(ref _effects, ref _spareEffects);
            try {
                foreach (ref readonly var setup in CollectionsMarshal.AsSpan(setups)) {
                    try {
                        if (_effectWrites != null) _effectWrites.Source = FindRoot(setup.Cell);
                        setup.Effect.RunSetup(setup.SetupVersion);
                    }
                    catch (Exception error) {
                        InvalidateEffect(setup.Cell);
                        result = result.Combine(Outcome<Exception>.Failure(error));
                        if (_nestedMounts is { Count: > 0 }) {
                            (failed ??= []).Add(setup.Cell);
                        }
                    }
                }
            }
            finally {
                if (_effectWrites != null) _effectWrites.Source = default;
                ReturnEffectBatch(setups, ref _spareEffects);
            }
            if (failed != null) {
                foreach (var cell in failed) {
                    result = RollbackNestedMount(cell, result);
                }
            }
        }
        if (!result.IsSuccess || _retirement != Retirement.None) result = DrainEffectCleanups(result);
        result.ThrowIfFailed();
    }

    private static List<T> TakeEffectBatch<T>(ref List<T> pending, ref List<T>? spare)
    {
        var batch = pending;
        pending = spare ?? [];
        spare = null;
        return batch;
    }

    private static void ReturnEffectBatch<T>(List<T> batch, ref List<T>? spare)
    {
        batch.Clear();
        spare ??= batch;
    }
}
