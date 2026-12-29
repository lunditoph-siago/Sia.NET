using System.Runtime.CompilerServices;

namespace Sia.Tests.Buffers;

public class UnmanagedArrayBufferTests
{
    [Fact]
    public void Count_PreservesValuesAndRespectsLogicalBounds()
    {
        Assert.Throws<NotSupportedException>(() => new UnmanagedArrayBuffer<(int, string)>(1));
        var buffer = new UnmanagedArrayBuffer<int>(initialCapacity: 1);
        using (buffer) {
            buffer.Count = 1;
            buffer.GetRef(0) = int.MinValue;

            buffer.Count = 9;
            Assert.Equal(int.MinValue, buffer.GetRef(0));
            buffer.GetRef(8) = int.MaxValue;
            Assert.Equal(int.MaxValue, buffer.AsSpan()[^1]);

            buffer.Count = 1;
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Count = -1);
            Assert.Equal(1, buffer.Count);
            Assert.True(Unsafe.IsNullRef(ref buffer.GetRefOrNullRef(-1)));
            Assert.True(Unsafe.IsNullRef(ref buffer.GetRefOrNullRef(1)));
            Assert.Equal(int.MinValue, buffer.GetRefOrNullRef(0));
        }

        Assert.Throws<ObjectDisposedException>(() => buffer.Count = 1);
    }
}
