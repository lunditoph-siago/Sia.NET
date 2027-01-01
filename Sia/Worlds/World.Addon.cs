using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance.Buffers;

namespace Sia;

public sealed class AddonOwner;

public partial class World
{
    public event Action<IAddon>? OnAddonCreated;
    public event Action<IAddon>? OnAddonRemoved;

    public IEnumerable<IAddon> Addons {
        get {
            for (int i = 0, addonAcc = 0; addonAcc < _addonCount; ++i) {
                if (_addons[i] is { } addon) {
                    addonAcc++;
                    if (IsAvailable(addon)) yield return addon;
                }
            }
        }
    }

    private const int AddonPageSize = 8;
    private record struct AddonLink(AddonOwner? Owner, long Version, int Previous, int Next);

    private sealed class Retirement(AddonOwner owner, Retirement? outer)
    {
        public AddonOwner Owner { get; } = owner;
        public Retirement? Outer { get; } = outer;
        private int _first = -1;
        private HashSet<int>? _others;

        public bool Contains(int index) => _first == index || _others?.Contains(index) == true;

        public bool Add(int index)
        {
            if (_first >= 0) return _first != index && (_others ??= []).Add(index);
            _first = index;
            return true;
        }
    }

    private sealed class AddonGroups : Dictionary<AddonOwner, (int Head, int Count)>
    {
        public Retirement? Active;

        public Retirement? FindRetirement(AddonOwner owner)
        {
            for (var scope = Active; scope != null; scope = scope.Outer) {
                if (scope.Owner == owner) return scope;
            }
            return null;
        }
    }

    private IAddon?[] _addons = [];
    private volatile SubWorld[] _subWorlds = [];
    private AddonLink[]?[] _addonPages = [];
    private AddonGroups? _addonGroups;
    public long AddonVersion { get; private set; }
    private int _activeAddon = -1;
    private HashSet<int>? _nestedAddonOperations;
    private bool _clearingAddons;
    private int _addonCount;

    private static bool IsAvailable(IAddon addon)
        => addon is not SubWorldAddon { SubWorld.IsDisposed: true };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TAddon AcquireAddon<TAddon>()
        where TAddon : class, IAddon, new()
    {
        var index = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)index < (uint)addons.Length && addons[index] is { } addon
            && (typeof(TAddon) != typeof(SubWorldAddon) || IsAvailable(addon))) {
            return Unsafe.As<TAddon>(addon);
        }
        return AddAddon(static () => new TAddon());
    }

    public TAddon AddAddon<TAddon>(Func<TAddon> create)
        where TAddon : class, IAddon
        => AddAddon(create, owner: null);

    public TAddon AddAddon<TAddon>(Func<TAddon> create, AddonOwner? owner)
        where TAddon : class, IAddon
    {
        if (!IsOwnerThread) ThrowNotOwner();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var index = WorldAddonIndexer<TAddon>.Index;
        var addons = _addons;
        if ((uint)index < (uint)addons.Length && addons[index] is { } current) {
            if (IsAvailable(current)) throw new Exception("Addon already exists: " + typeof(TAddon));
            RemoveAddon(index);
        }
        if (_clearingAddons || (owner != null && _addonGroups?.FindRetirement(owner)?.Contains(index) == true)
            || !BeginAddonOperation(index)) {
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
            if (addon is SubWorldAddon child) _subWorlds = [.._subWorlds, child.SubWorld];
            _addons[index] = addon;
            _addonCount++;
        }
        finally {
            EndAddonOperation(index);
        }
        if (OnAddonCreated is { } created) {
            NotifyObservers(created, (IAddon)addon, Outcome<Exception>.Success).ThrowIfFailed();
        }
        return addon;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref AddonLink GetAddonLink(int index)
        => ref _addonPages[index / AddonPageSize]![index % AddonPageSize];

    private bool BeginAddonOperation(int index)
    {
        if (_activeAddon >= 0) {
            return _activeAddon != index && (_nestedAddonOperations ??= []).Add(index);
        }
        _activeAddon = index;
        return true;
    }

    private void EndAddonOperation(int index)
    {
        if (_activeAddon == index) _activeAddon = -1;
        else _nestedAddonOperations!.Remove(index);
    }

    private void LinkAddon(int index, AddonOwner owner)
    {
        var pageIndex = index / AddonPageSize;
        if (pageIndex >= _addonPages.Length) {
            Array.Resize(ref _addonPages, Math.Max(pageIndex + 1, _addonPages.Length * 2));
        }
        var page = _addonPages[pageIndex] ??= new AddonLink[AddonPageSize];
        ref var entry = ref page[index % AddonPageSize];
        ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(_addonGroups ??= [], owner, out var exists);
        if (!exists) {
            entry = new(owner, ++AddonVersion, index, index);
            group = (index, 1);
            return;
        }
        ref var head = ref GetAddonLink(group.Head);
        entry = new(owner, ++AddonVersion, head.Previous, group.Head);
        GetAddonLink(head.Previous).Next = index;
        head.Previous = index;
        group.Count++;
    }

    private void UnlinkAddon(int index)
    {
        var pageIndex = index / AddonPageSize;
        if (pageIndex >= _addonPages.Length || _addonPages[pageIndex] is not { } page) return;
        ref var link = ref page[index % AddonPageSize];
        var entry = link;
        if (entry.Owner is null) return;
        link = default;
        if (entry.Next == index) {
            _addonGroups!.Remove(entry.Owner);
            return;
        }
        GetAddonLink(entry.Previous).Next = entry.Next;
        GetAddonLink(entry.Next).Previous = entry.Previous;
        ref var group = ref CollectionsMarshal.GetValueRefOrNullRef(_addonGroups!, entry.Owner);
        if (group.Head == index) group.Head = entry.Next;
        group.Count--;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool RemoveAddon<TAddon>()
        where TAddon : class, IAddon
        => RemoveAddon(WorldAddonIndexer<TAddon>.Index, retry: true);

    internal bool RemoveAddon(IAddon addon)
    {
        for (var index = 0; index < _addons.Length; index++) {
            if (_addons[index] == addon) return RemoveAddon(index);
        }
        return false;
    }

    private AddonOwner? GetOwner<T>() where T : class, IAddon
    {
        var index = WorldAddonIndexer<T>.Index;
        var page = index / AddonPageSize;
        return page < _addonPages.Length ? _addonPages[page]?[index % AddonPageSize].Owner : null;
    }

    internal void EnsureCanDisposeScheduler(Scheduler scheduler)
    {
        if (_addonGroups is { Count: > 0 } && GetOwner<SubWorldAddon>() is { } owner && scheduler.Owns(owner)) {
            ((SubWorldAddon)_addons[WorldAddonIndexer<SubWorldAddon>.Index]!).SubWorld.PrepareDisposal();
        }
    }

    internal void EnsureCanDisposeStage(SystemStage stage)
    {
        if (_addonGroups is not { Count: > 0 }) return;
        if (GetOwner<Scheduler>() is { } owner && stage.Owns(owner)) {
            var scheduler = (Scheduler)_addons[WorldAddonIndexer<Scheduler>.Index]!;
            if (scheduler.DisposalErrorMessage is { } message) throw new InvalidOperationException(message);
            EnsureCanDisposeScheduler(scheduler);
        }
        if (GetOwner<SubWorldAddon>() is { } childOwner && stage.Owns(childOwner)) {
            ((SubWorldAddon)_addons[WorldAddonIndexer<SubWorldAddon>.Index]!).SubWorld.PrepareDisposal();
        }
    }

    internal Outcome<Exception> ReleaseStageAddons(ISystem system, AddonOwner owner, Outcome<Exception> result,
        long afterVersion = 0, int retryIndex = -1)
    {
        if (_addonGroups is null || !_addonGroups.TryGetValue(owner, out var group)) return result;
        var previous = _addonGroups.Active;
        var retiring = _addonGroups.FindRetirement(owner) ?? (_addonGroups.Active = new(owner, previous));
        try {
            do {
                var index = group.Head;
                while ((index != retryIndex && GetAddonLink(index).Version <= afterVersion) || !retiring.Add(index)) {
                    index = GetAddonLink(index).Next;
                    if (index == group.Head) return result;
                }
                var version = GetAddonLink(index).Version;
                try {
                    RemoveAddon(index);
                }
                catch (Exception error) {
                    var pending = new PendingAddon(this, system, owner, index, version);
                    if (pending.IsRegistered) DeferDisposal(pending);
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            } while (_addonGroups.TryGetValue(owner, out group));
        }
        finally {
            _addonGroups.Active = previous;
        }
        return result;
    }

    public void RemoveAddons(AddonOwner owner, long afterVersion = 0)
    {
        if (Actor?.TryRunCleanup((World: this, owner, afterVersion),
            static (in item) => item.World.RemoveAddons(item.owner, item.afterVersion)) == true) return;
        if (_addonGroups is null || !_addonGroups.TryGetValue(owner, out var group)) return;
        if (group.Count == 1) {
            if (GetAddonLink(group.Head).Version > afterVersion) RemoveAddon(group.Head);
            return;
        }

        using var buffer = SpanOwner<(int Index, long Version)>.Allocate(group.Count);
        var pending = buffer.Span;
        var slot = group.Head;
        foreach (ref var item in pending) {
            var entry = GetAddonLink(slot);
            item = (slot, entry.Version);
            slot = entry.Next;
        }

        var result = Outcome<Exception>.Success;
        foreach (var (index, version) in pending) {
            if (version <= afterVersion) continue;
            var current = GetAddonLink(index);
            if (current.Owner != owner || current.Version != version) continue;
            result = result.Attempt((world: this, index),
                static (in item) => item.world.RemoveAddon(item.index));
        }
        result.ThrowIfFailed();
    }

    private bool RemoveAddon(int index, bool retry = false)
    {
        var cleanup = new WorldActor.CleanupScope(Actor);
        var result = Outcome<Exception>.Success;
        var removing = false;
        var removedScheduler = false;
        try {
            if ((uint)index < (uint)_addons.Length && _addons[index] is { } addon) {
                removing = BeginAddonOperation(index);
                if (!removing) throw new InvalidOperationException("The addon is already being removed.");
                DetachAddon(index, addon);
                removedScheduler = addon is Scheduler;
                result = UninitializeAddon(addon, result);
            }
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        finally {
            if (removing) EndAddonOperation(index);
            result = cleanup.Finish(result);
        }
        if (HasPendingDisposals && (removedScheduler || retry && result.IsSuccess)) {
            result = result.Attempt(this, static (in world) => world.RetryDisposals());
        }
        result.ThrowIfFailed();
        return removing;
    }

    private void DetachAddon(int index, IAddon addon)
    {
        if (addon is Scheduler scheduler) {
            if (scheduler.DisposalErrorMessage is { } message) throw new InvalidOperationException(message);
            EnsureCanDisposeScheduler(scheduler);
        }
        else if (addon is SubWorldAddon child) {
            child.SubWorld.PrepareDisposal();
            _subWorlds = _subWorlds.Length == 1 ? [] : _subWorlds.Where(item => item != child.SubWorld).ToArray();
        }
        UnlinkAddon(index);
        _addons[index] = null;
        _addonCount--;
    }

    private Outcome<Exception> UninitializeAddon(IAddon addon, Outcome<Exception> result)
    {
        result = result.Attempt((addon, world: this),
            static (in item) => item.addon.OnUninitialize(item.world));
        return NotifyObservers(OnAddonRemoved, addon, result);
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
        if ((uint)exactIndex < (uint)addons.Length && addons[exactIndex] is { } exact && IsAvailable(exact)) {
            yield return Unsafe.As<TAddon>(exact);
        }

        for (int i = 0, addonAcc = 0; addonAcc < _addonCount; ++i) {
            if (_addons[i] is { } addon) {
                addonAcc++;
                if (i != exactIndex && addon is TAddon converted && IsAvailable(addon)) {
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
        if ((uint)index < (uint)addons.Length && addons[index] is { } exact && IsAvailable(exact)) {
            addon = Unsafe.As<TAddon>(exact);
            return true;
        }

        for (int i = 0, remaining = _addonCount; remaining != 0; ++i) {
            if (addons[i] is { } candidate) {
                if (candidate is TAddon converted && IsAvailable(candidate)) {
                    addon = converted;
                    return true;
                }
                remaining--;
            }
        }

        addon = default;
        return false;
    }

    private string? SchedulerDisposalError
    {
        get {
            for (int i = 0, remaining = _addonCount; remaining != 0; ++i) {
                if (_addons[i] is not { } addon) continue;
                remaining--;
                if (addon is Scheduler { DisposalErrorMessage: { } message }) return message;
            }
            return null;
        }
    }

    private void EnsureAddonsIdle(bool disposing)
    {
        if (SchedulerDisposalError is { } message) throw new InvalidOperationException(message);
        if (!disposing) return;
        var children = _subWorlds;
        if (children.Length > 1) {
            foreach (var child in children) child.World.EnsureCanDisposeChild(prepare: false);
        }
        foreach (var child in children) child.PrepareDisposal();
    }

    public void ClearAddons()
    {
        if (Actor?.TryRunCleanup(this, static (in item) => item.ClearAddons()) == true) return;
        if (_clearingAddons || _activeAddon >= 0) {
            throw new InvalidOperationException("Cannot clear addons during addon initialization or removal.");
        }
        if (!IsDisposed && HasPendingDisposals) RetryDisposals();
        if (!IsDisposed) EnsureAddonsIdle(disposing: true);
        var count = _addonCount;
        var addons = _addons;
        _addonPages = [];
        if (count == 0) return;
        _addons = [];
        _subWorlds = [];
        _addonGroups?.Clear();
        _addonCount = 0;

        _clearingAddons = true;
        try {
            var result = Outcome<Exception>.Success;
            for (int i = 0, removed = 0; removed < count; ++i) {
                if (addons[i] is { } addon) {
                    removed++;
                    result = UninitializeAddon(addon, result);
                }
            }
            result.ThrowIfFailed();
        }
        finally {
            _clearingAddons = false;
        }
    }
}
