using System.Collections.Immutable;

namespace Sia;

public sealed record SystemChain
{
    public readonly record struct Entry(
        SystemId Id,
        Func<ISystem> Creator,
        SystemDescriptor Descriptor)
    {
        private readonly SystemDescriptor? _descriptor = WithId(Descriptor, Id);

        public SystemId Id {
            get => _descriptor?.Id ?? default;
            init => _descriptor = _descriptor is null
                ? SystemDescriptor.ForId(value)
                : WithId(_descriptor, value);
        }

        public SystemDescriptor Descriptor {
            get => _descriptor!;
            init => _descriptor = WithId(value, Id);
        }

        private static SystemDescriptor WithId(SystemDescriptor descriptor, SystemId id)
            => descriptor.Id == id ? descriptor : descriptor with { Id = id };
    }

    public static readonly SystemChain Empty = new([]);

    public ImmutableList<Entry> Entries { get; }

    private SystemChain(ImmutableList<Entry> entries)
    {
        Entries = entries;
    }

    public SystemChain Add<TSystem>()
        where TSystem : ISystem, new()
        => Add(
            SystemId.For<TSystem>(),
            static () => new TSystem(),
            SystemDescriptorProvider.GetOrDefault(typeof(TSystem)));

    public SystemChain Add<TSystem>(Func<TSystem> creator)
        where TSystem : ISystem
        => Add(SystemId.For<TSystem>(), creator);

    public SystemChain Add<TSystem>(SystemId id, Func<TSystem> creator)
        where TSystem : ISystem
        => Add(id, () => creator(), SystemDescriptorProvider.GetOrDefault(typeof(TSystem), id));

    public SystemChain Add(SystemId id, Func<ISystem> creator)
        => Add(id, creator, SystemDescriptor.ForId(id));

    public SystemChain Add(
        SystemId id,
        Func<ISystem> creator,
        SystemDescriptor descriptor)
        => new(Entries.Add(new(id, creator, descriptor)));

    public SystemChain Concat(SystemChain chain)
        => new(Entries.AddRange(chain.Entries));

    public SystemChain Remove<TSystem>()
        where TSystem : ISystem
        => Remove(SystemId.For<TSystem>());

    public SystemChain Remove(SystemId id)
    {
        var index = 0;
        foreach (var entry in Entries) {
            if (entry.Id == id) {
                return new(Entries.RemoveAt(index));
            }
            index++;
        }
        return this;
    }

    public SystemChain RemoveAll<TSystem>()
        where TSystem : ISystem
        => RemoveAll(SystemId.For<TSystem>());

    public SystemChain RemoveAll(SystemId id)
    {
        var entries = Entries.RemoveAll(entry => entry.Id == id);
        return ReferenceEquals(entries, Entries) ? this : new(entries);
    }

    public SystemChain Configure<TSystem>(
        Func<SystemDescriptor, SystemDescriptor> configure)
        where TSystem : ISystem
        => Configure(SystemId.For<TSystem>(), configure);

    public SystemChain Configure(
        SystemId id,
        Func<SystemDescriptor, SystemDescriptor> configure)
    {
        var entries = Entries;
        ImmutableList<Entry>.Builder? updates = null;
        for (var index = 0; index < entries.Count; index++) {
            var entry = entries[index];
            if (entry.Id != id) {
                continue;
            }

            var descriptor = configure(entry.Descriptor);
            if (ReferenceEquals(descriptor, entry.Descriptor)) {
                continue;
            }
            var updated = entry with { Descriptor = descriptor };
            if (ReferenceEquals(entries, Entries)) {
                entries = entries.SetItem(index, updated);
            }
            else {
                (updates ??= entries.ToBuilder())[index] = updated;
            }
        }
        return ReferenceEquals(entries, Entries) ? this : new(updates?.ToImmutable() ?? entries);
    }

    public ExecutionPlan Plan()
        => Planner.Plan(Entries);

    public SystemStage CreateStage(World world)
        => new(world, Plan());
}
