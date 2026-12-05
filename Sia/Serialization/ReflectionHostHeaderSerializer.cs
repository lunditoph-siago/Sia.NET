using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Sia.Serialization;

/// <summary>Stores component and host type names, with aliases for the built-in array hosts.</summary>
/// <remarks>Custom reactive hosts must already be registered or provide a public constructor taking a World.</remarks>
[RequiresUnreferencedCode(
    "Serialized host and component types are resolved by name. Their members must be preserved by the caller.")]
[RequiresDynamicCode(
    "Deserializing arbitrary host types constructs generic types and methods at runtime.")]
public sealed class ReflectionHostHeaderSerializer : IHostHeaderSerializer
{
    private const string ArrayHostAlias = "$A";
    private const string UnmanagedArrayHostAlias = "$U";
    private static readonly byte[] s_delimiter = Encoding.Unicode.GetBytes(";");
    private static readonly byte[] s_storageAliasPrefix = Encoding.Unicode.GetBytes("$");
    private static readonly byte[] s_arrayHostAlias = Encoding.Unicode.GetBytes(ArrayHostAlias);
    private static readonly byte[] s_unmanagedArrayHostAlias = Encoding.Unicode.GetBytes(UnmanagedArrayHostAlias);
    private static readonly ConditionalWeakTable<Type, byte[]> s_componentHeaders = new();
    private delegate IReactiveEntityHost HostAcquirer(World world, out Action? releaseEmptyHost);
    private static readonly ConditionalWeakTable<Type, HostAcquirer> s_hostAcquirers = new();

    private static readonly FrozenDictionary<Type, byte[]> s_hostAlias = new Dictionary<Type, byte[]> {
        [typeof(ArrayEntityHost<>)] = s_arrayHostAlias,
        [typeof(UnmanagedArrayEntityHost<>)] = s_unmanagedArrayHostAlias,
    }.ToFrozenDictionary();

    public static void Serialize<TBufferWriter>(ref TBufferWriter writer, IEntityHost host)
        where TBufferWriter : IBufferWriter<byte>
    {
        var descriptor = host.Descriptor;
        writer.Write(s_componentHeaders.GetOrAdd(descriptor.Type, static (_, layout) => {
            var components = string.Join('|',
                layout.Components.Select(c => c.Type.AssemblyQualifiedName));
            return Encoding.Unicode.GetBytes(components);
        }, descriptor));
        writer.Write(s_delimiter);

        var type = host.GetType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(WorldEntityHost<,>)) {
            var innerHostType = type.GetGenericArguments()[1];
            if (innerHostType.IsGenericType
                    && s_hostAlias.TryGetValue(innerHostType.GetGenericTypeDefinition(), out var alias)) {
                writer.Write(alias);
            }
            else {
                writer.Write(s_storageAliasPrefix);
                writer.Write(Encoding.Unicode.GetBytes(
                    innerHostType.AssemblyQualifiedName!.Replace(
                        host.EntityType.AssemblyQualifiedName!, "%1")));
            }
            writer.Write(s_delimiter);
            return;
        }

        var entityType = host.EntityType.AssemblyQualifiedName!;
        writer.Write(Encoding.Unicode.GetBytes(
            type.AssemblyQualifiedName!.Replace(entityType, "%1")));
        writer.Write(s_delimiter);
    }

    public static IEntityHost? Deserialize(ref ReadOnlySequence<byte> buffer, World world)
        => Deserialize(ref buffer, world, out _);

    internal static IEntityHost? Deserialize(ref ReadOnlySequence<byte> buffer, World world, out Action? releaseEmptyHost)
    {
        releaseEmptyHost = null;
        if (buffer.IsEmpty) return null;

        var reader = new SequenceReader<byte>(buffer);

        if (!reader.TryReadTo(out ReadOnlySpan<byte> componentsRaw, s_delimiter, advancePastDelimiter: true)
            || !reader.TryReadTo(out ReadOnlySpan<byte> hostTypeRaw, s_delimiter, advancePastDelimiter: true)
            || hostTypeRaw.IsEmpty) {
            throw new InvalidDataException("Incomplete world host header.");
        }

        var components = Encoding.Unicode.GetString(componentsRaw);
        var entityTypeName = BuildHListTypeName(components);

        var hostTypeName = hostTypeRaw.SequenceEqual(s_arrayHostAlias) ? ArrayHostAlias
            : hostTypeRaw.SequenceEqual(s_unmanagedArrayHostAlias) ? UnmanagedArrayHostAlias
            : Encoding.Unicode.GetString(hostTypeRaw);
        var innerHostType = hostTypeName switch {
            ArrayHostAlias => typeof(ArrayEntityHost<>),
            UnmanagedArrayHostAlias => typeof(UnmanagedArrayEntityHost<>),
            _ => null
        };
        Type hostType;
        if (innerHostType != null || hostTypeName[0] == '$') {
            innerHostType ??= Type.GetType(hostTypeName[1..].Replace("%1", entityTypeName))
                ?? throw new InvalidDataException("Invalid host type: " + hostTypeName);
            var entityType = Type.GetType(entityTypeName)
                ?? throw new InvalidDataException("Invalid entity type: " + entityTypeName);
            if (innerHostType.IsGenericTypeDefinition) innerHostType = innerHostType.MakeGenericType(entityType);
            hostType = typeof(WorldEntityHost<,>).MakeGenericType(entityType, innerHostType);
        }
        else {
            hostTypeName = hostTypeName.Replace("%1", entityTypeName);
            hostType = Type.GetType(hostTypeName)
                ?? throw new InvalidDataException("Invalid host type: " + hostTypeName);
        }

        var acquire = s_hostAcquirers.GetValue(hostType, static type =>
            s_acquireHostMethod.MakeGenericMethod(type).CreateDelegate<HostAcquirer>());
        IReactiveEntityHost host;
        try {
            host = acquire(world, out releaseEmptyHost);
        }
        catch (Exception exception) {
            // Preserve the reflection boundary for failures from the host acquisition itself.
            var result = Outcome<Exception>.Failure(new TargetInvocationException(exception));
            if (releaseEmptyHost != null) result = result.Attempt(releaseEmptyHost);
            return result.ThrowFailure<IEntityHost>();
        }
        buffer = reader.UnreadSequence;
        return host;
    }

    private static readonly MethodInfo s_acquireHostMethod =
        typeof(ReflectionHostHeaderSerializer)
            .GetMethod("AcquireHost", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static IReactiveEntityHost AcquireHost<THost>(World world, out Action? releaseEmptyHost)
        where THost : class, IReactiveEntityHost
    {
        releaseEmptyHost = null;
        if (world.TryGetHost<THost>(out var existing)) return existing;

        THost? created = null;
        releaseEmptyHost = () => world.ReleaseEmptyHost(created);
        return world.AddHost<THost>(owner =>
            created = (THost)Activator.CreateInstance(typeof(THost), owner)!);
    }

    private static string BuildHListTypeName(ReadOnlySpan<char> components)
    {
        var builder = new StringBuilder();

        var componentCount = 0;
        if (!components.IsEmpty) {
            foreach (var range in components.Split('|')) {
                builder.Append("Sia.HList`2[[");
                builder.Append(components[range]);
                builder.Append("], [");
                componentCount++;
            }
        }

        builder.Append("Sia.EmptyHList, Sia");
        for (var i = 0; i != componentCount; ++i) {
            builder.Append("]], Sia");
        }

        return builder.ToString();
    }
}
