using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance.Buffers;

namespace Sia;

public partial class World
{
    public event Action<IAddon>? OnAddonCreated;
    public event Action<IAddon>? OnAddonRemoved;

    public IEnumerable<IAddon> Addons {
        get {
            for (int i = 0, addonAcc = 0; addonAcc < _addonCount; ++i) {
                if (_addons[i] is { } addon) {
                    addonAcc++;
                    yield return addon;
                }
            }
        }
    }

    private IAddon?[] _addons = [];
    // Each owner's ring uses stable addon slots, independent of the sparse set's dense order.
    private SparseSet<(AddonOwner Owner, long Version, int Previous, int Next)>? _addonOwners;
    private Dictionary<AddonOwner, (int Head, int Count)>? _addonGroups;
    private long _addonVersion;
    private readonly HashSet<int> _addonOperations = [];
    private bool _clearingAddons;
    private int _addonCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TAddon AcquireAddon<TAddon>()
        where TAddon : class, IAddon, new()
    {
        var index = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)index < (uint)addons.Length && addons[index] is { } addon) {
            return Unsafe.As<TAddon>(addon);
        }
        return AddAddon(static () => new TAddon());
    }

    public TAddon AddAddon<TAddon>(Func<TAddon> create)
        where TAddon : class, IAddon
        => AddAddon(create, owner: null);

    /// <summary>
    /// Registers an addon and associates it with <paramref name="owner"/> until removal.
    /// Passing null registers the addon without an owner.
    /// </summary>
    public TAddon AddAddon<TAddon>(Func<TAddon> create, AddonOwner? owner)
        where TAddon : class, IAddon
    {
        EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var index = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)index < (uint)addons.Length && addons[index] != null) {
            throw new Exception("Addon already exists: " + typeof(TAddon));
        }
        if (_clearingAddons || !_addonOperations.Add(index)) {
            throw new InvalidOperationException("Cannot register an addon during its lifecycle operation or while clearing addons.");
        }
        TAddon addon;
        try {
            if (index >= addons.Length) {
                var capacity = Math.Max(index + 1, Math.Max(4, addons.Length * 2));
                if (_addonCount == 0) {
                    _addons = new IAddon?[capacity];
                }
                else {
                    Array.Resize(ref _addons, capacity);
                }
            }
            addon = create();
            addon.OnInitialize(this);
            if (owner is not null) LinkAddon(index, owner);
            _addons[index] = addon;
            _addonCount++;
        }
        finally {
            _addonOperations.Remove(index);
        }
        OnAddonCreated?.Invoke(addon);
        return addon;
    }

    private void LinkAddon(int index, AddonOwner owner)
    {
        var owners = _addonOwners ??= new();
        ref var entry = ref owners.GetOrAddValueRef(index, out _);
        ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(_addonGroups ??= [], owner, out var exists);
        if (!exists) {
            entry = (owner, ++_addonVersion, index, index);
            group = (index, 1);
            return;
        }
        ref var head = ref owners.GetValueRefOrNullRef(group.Head);
        entry = (owner, ++_addonVersion, head.Previous, group.Head);
        owners.GetValueRefOrNullRef(head.Previous).Next = index;
        head.Previous = index;
        group.Count++;
    }

    private void UnlinkAddon(int index)
    {
        if (_addonOwners is not { } owners || !owners.Remove(index, out var entry)) return;
        if (entry.Next == index) {
            _addonGroups!.Remove(entry.Owner);
            return;
        }
        owners.GetValueRefOrNullRef(entry.Previous).Next = entry.Next;
        owners.GetValueRefOrNullRef(entry.Next).Previous = entry.Previous;
        ref var group = ref CollectionsMarshal.GetValueRefOrNullRef(_addonGroups!, entry.Owner);
        if (group.Head == index) group.Head = entry.Next;
        group.Count--;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool RemoveAddon<TAddon>()
        where TAddon : class, IAddon
        => RemoveAddon(WorldAddonIndexer<TAddon>.Index);

    /// <summary>
    /// Removes the owner's addons in this world in registration order, oldest first.
    /// Re-registering an addon puts it last. Only registrations present at the start are removed.
    /// Registrations made by callbacks survive. Cleanup failures are reported after all attempts.
    /// </summary>
    public void RemoveAddons(AddonOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        EnsureOwnerThread();
        if (_addonGroups is null || !_addonGroups.TryGetValue(owner, out var group)) return;
        if (group.Count == 1) {
            RemoveAddon(group.Head);
            return;
        }

        // Snapshot the ring before callbacks can remove or reuse slots.
        var owners = _addonOwners!;
        using var buffer = SpanOwner<(int Index, long Version)>.Allocate(group.Count);
        var pending = buffer.Span;
        var slot = group.Head;
        foreach (ref var item in pending) {
            var entry = owners[slot];
            item = (slot, entry.Version);
            slot = entry.Next;
        }

        var result = Outcome<Exception>.Success;
        foreach (var (index, version) in pending) {
            if (!owners.TryGetValue(index, out var current) || current.Version != version) continue;
            result = result.Attempt((world: this, index),
                static (in item) => item.world.RemoveAddon(item.index));
        }
        result.ThrowIfFailed();
    }

    private bool RemoveAddon(int index)
    {
        EnsureOwnerThread();
        var addons = _addons;
        if ((uint)index >= (uint)addons.Length || addons[index] is not { } addon) return false;
        if (addon is Scheduler { DisposalErrorMessage: { } message }) {
            throw new InvalidOperationException(message);
        }
        _addonOperations.Add(index);
        UnlinkAddon(index);
        addons[index] = null;
        _addonCount--;
        try {
            var result = Outcome<Exception>.Success.Attempt((addon, world: this),
                static (in item) => item.addon.OnUninitialize(item.world));
            NotifyObservers(OnAddonRemoved, addon, result).ThrowIfFailed();
            return true;
        }
        finally {
            _addonOperations.Remove(index);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TAddon GetAddon<TAddon>()
        where TAddon : class, IAddon
        => TryGetAddon<TAddon>(out var addon)
            ? addon : throw new KeyNotFoundException("Addon not found: " + typeof(TAddon));

    public IEnumerable<TAddon> GetAddons<TAddon>()
        where TAddon : class, IAddon
    {
        var exactIndex = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)exactIndex < (uint)addons.Length && addons[exactIndex] is { } exact) {
            yield return Unsafe.As<TAddon>(exact);
        }

        for (int i = 0, addonAcc = 0; addonAcc < _addonCount; ++i) {
            if (_addons[i] is { } addon) {
                addonAcc++;
                if (i != exactIndex && addon is TAddon converted) {
                    yield return converted;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetAddon<TAddon>([MaybeNullWhen(false)] out TAddon addon)
        where TAddon : class, IAddon
    {
        var index = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)index < (uint)addons.Length && addons[index] is { } exact) {
            addon = Unsafe.As<TAddon>(exact);
            return true;
        }

        for (int i = 0, remaining = _addonCount; remaining != 0; ++i) {
            if (addons[i] is { } candidate) {
                if (candidate is TAddon converted) {
                    addon = converted;
                    return true;
                }
                remaining--;
            }
        }

        addon = default;
        return false;
    }

    public void ClearAddons()
    {
        if (!IsDisposed) {
            EnsureOwnerThread();
        }
        if (_clearingAddons || _addonOperations.Count != 0) {
            throw new InvalidOperationException("Cannot clear addons during addon initialization or removal.");
        }
        var count = _addonCount;
        if (count == 0) return;

        var addons = _addons;
        for (int i = 0, inspected = 0; inspected < count; ++i) {
            if (addons[i] is { } addon) {
                inspected++;
                if (addon is Scheduler { DisposalErrorMessage: { } message }) {
                    throw new InvalidOperationException(message);
                }
            }
        }
        _addons = [];
        _addonOwners?.Clear();
        _addonGroups?.Clear();
        _addonCount = 0;

        _clearingAddons = true;
        try {
            var result = Outcome<Exception>.Success;
            for (int i = 0, removed = 0; removed < count; ++i) {
                if (addons[i] is { } addon) {
                    removed++;
                    result = result.Attempt((addon, world: this),
                        static (in item) => item.addon.OnUninitialize(item.world));
                    result = NotifyObservers(OnAddonRemoved, addon, result);
                }
            }
            result.ThrowIfFailed();
        }
        finally {
            _clearingAddons = false;
        }
    }
}
