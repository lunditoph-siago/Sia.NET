using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Sia;

public struct HostVersionGuard(int version)
{
    public readonly int Version => version;

    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Capture(IEntityHost host)
        => version = host.Version;

    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Check(IEntityHost host)
    {
        if (version != host.Version) {
            throw new InvalidOperationException("Entity host cannot be modified during the task");
        }
    }
}
