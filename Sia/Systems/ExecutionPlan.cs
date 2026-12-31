using System.Collections.Immutable;

namespace Sia;

public sealed class ExecutionPlan
{
    public ImmutableArray<SystemChain.Entry> Entries { get; }

    private readonly int[]? _executionIndexes;

    internal ExecutionPlan(ImmutableArray<SystemChain.Entry> entries, ImmutableArray<int> order = default)
    {
        Entries = entries;
        if (order.IsDefaultOrEmpty) return;
        for (var i = 0; i < order.Length; i++) {
            if (order[i] == i) continue;
            _executionIndexes = new int[order.Length];
            for (var j = 0; j < order.Length; j++) _executionIndexes[order[j]] = j;
            break;
        }
    }

    public int GetExecutionIndex(int declarationIndex)
    {
        if ((uint)declarationIndex >= (uint)Entries.Length) throw new ArgumentOutOfRangeException(nameof(declarationIndex));
        return _executionIndexes?[declarationIndex] ?? declarationIndex;
    }
}
