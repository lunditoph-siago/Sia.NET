using System.Numerics;

namespace Sia.Tests.Auxiliary;

public class TypeUnionTests
{
    [Fact]
    public void StaticUnions_ContainExactlyTheDeclaredTypesAtEveryArity()
    {
        ITypeUnion[] unions = [
            new TypeUnion<bool>(),
            new TypeUnion<bool, byte>(),
            new TypeUnion<bool, byte, sbyte>(),
            new TypeUnion<bool, byte, sbyte, short>(),
            new TypeUnion<bool, byte, sbyte, short, ushort>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal, char>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal, char, string>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal, char, string, Guid>(),
            new TypeUnion<bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal, char, string, Guid, Vector<string>>()
        ];

        Assert.All(unions, (union, index) => {
            var declared = union.GetType().GetGenericArguments();
            Assert.Equal(index + 1, union.Types.Length);
            Assert.All(declared, type => Assert.Contains(type, union.Types));
            Assert.True(union.TypeSet.SetEquals(declared));
        });
    }

    [Fact]
    public void EqualityAndLookup_IgnoreOrderAndRepeatedTypes()
    {
        ITypeUnion original = new TypeUnion<int, string, uint>();
        ITypeUnion reordered = new TypeUnion<string, uint, int>();
        ITypeUnion different = new TypeUnion<long, long, long>();

        Assert.Equal(original.GetHashCode(), new TypeUnion<int, string, uint>().GetHashCode());
        Assert.Equal(original.GetHashCode(), reordered.GetHashCode());
        Assert.NotEqual(original.GetHashCode(), different.GetHashCode());
        Assert.True(original.Equals(reordered));
        Assert.False(original.Equals(different));

        var lookup = new Dictionary<ITypeUnion, int> {
            [new TypeUnion<int, string>()] = 1,
            [new TypeUnion<string, string>()] = 2
        };
        Assert.Equal(1, lookup[new TypeUnion<string, int>()]);
        Assert.Equal(2, lookup[new TypeUnion<string, string, string>()]);
    }

    [Fact]
    public void Merge_CombinesStaticAndRuntimeTypesWithoutDuplicates()
    {
        var left = new TypeUnion<string, int>();
        var right = new TypeUnion(typeof(int), typeof(uint));
        var merged = left.Merge(right);

        Assert.Equal<Type>(new TypeUnion<int, string, uint>().Types, merged.Types);
        Assert.True(merged.TypeSet.SetEquals([typeof(int), typeof(uint), typeof(string)]));
        Assert.Equal(2, left.Types.Length);
        Assert.Equal(2, right.Types.Length);
    }
}
