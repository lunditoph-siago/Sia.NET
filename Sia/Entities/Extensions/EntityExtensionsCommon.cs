using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal static partial class EntityExtensionsCommon
{
    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardVersion(int currentVersion, int requiredVersion)
    {
        if (currentVersion != requiredVersion) {
            throw new InvalidOperationException("Entity host cannot be modified during the task");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSequentialBytes(IEntityHost host, Span<byte> bytes)
    {
        if (host.TryGetSequentialBytes(out var current)
            && !Unsafe.AreSame(
                ref MemoryMarshal.GetReference(current),
                ref MemoryMarshal.GetReference(bytes))) {
            throw new InvalidOperationException(
                "Entity host storage was reallocated during the iteration");
        }
    }
}
