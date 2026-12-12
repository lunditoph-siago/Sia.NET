using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

public static class EntityExceptionHelper
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowComponentExisted<T>()
        => throw new ComponentConflictException("Component has already existed: " + typeof(T));

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowComponentNotExisted<T>()
        => throw new ComponentConflictException("Component does not exist: " + typeof(T));

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    internal static void ThrowComponentNotFound<T>()
        => throw new ComponentNotFoundException("Component does not exist: " + typeof(T));
}
