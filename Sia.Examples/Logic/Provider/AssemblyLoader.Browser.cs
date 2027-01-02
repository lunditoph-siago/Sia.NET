#if BROWSER
using System.Collections.Immutable;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Sia.Examples.Browser;

namespace Sia.Examples.Notebook;

public sealed partial class AssemblyLoader
{
    private static ImmutableArray<AssemblyAsset> s_Manifest;

    private readonly BrowserMainThread _mainThread;
    private readonly BrowserResourceLoader _resources;
    private readonly Dictionary<string, string> _urls;
    private readonly Dictionary<string, MetadataReference> _references =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<MetadataReference>> _loads =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _images = new(StringComparer.OrdinalIgnoreCase);

    [JSExport]
    public static Task InitializeAsync(
        string[] assemblyVirtualPaths,
        string[] assemblyUrls)
    {
        ArgumentNullException.ThrowIfNull(assemblyVirtualPaths);
        ArgumentNullException.ThrowIfNull(assemblyUrls);
        if (assemblyVirtualPaths.Length != assemblyUrls.Length) {
            throw new ArgumentException(
                "Assembly virtual paths and URLs must contain the same number of entries.");
        }

        var assets = ImmutableArray.CreateBuilder<AssemblyAsset>(assemblyVirtualPaths.Length);
        for (var index = 0; index < assemblyVirtualPaths.Length; index++) {
            var name = Path.GetFileNameWithoutExtension(assemblyVirtualPaths[index]);
            if (!string.IsNullOrWhiteSpace(name)) {
                assets.Add(new(name, assemblyUrls[index]));
            }
        }
        s_Manifest = assets.MoveToImmutable();
        return Task.CompletedTask;
    }

    public IReadOnlySet<string> KnownAssemblyNames { get; }

    public AssemblyLoader(BrowserMainThread mainThread, BrowserResourceLoader resources)
    {
        if (s_Manifest.IsDefault) {
            throw new InvalidOperationException(
                "The browser assembly manifest has not been initialized.");
        }

        _mainThread = mainThread;
        _resources = resources;
        _urls = s_Manifest.ToDictionary(
            static asset => asset.Name,
            static asset => asset.Url,
            StringComparer.OrdinalIgnoreCase);
        KnownAssemblyNames = _urls.Keys.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGetLoaded(string name, out MetadataReference reference)
    {
        _mainThread.VerifyAccess();
        return _references.TryGetValue(name, out reference!);
    }

    public async ValueTask<MetadataReference> LoadAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        _mainThread.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (_references.TryGetValue(name, out var cached)) {
            return cached;
        }
        if (!_urls.TryGetValue(name, out var url)) {
            throw new KeyNotFoundException($"Framework assembly '{name}' is not available.");
        }

        if (!_loads.TryGetValue(name, out var load)) {
            load = FetchAndCacheAsync(name, url);
            _loads.Add(name, load);
            if (load.IsCompleted) {
                _loads.Remove(name);
            }
        }
        return await load.WaitAsync(cancellationToken);
    }

    private async Task<MetadataReference> FetchAndCacheAsync(string name, string url)
    {
        try {
            var image = await _resources.FetchBytesAsync(url);
            _mainThread.VerifyAccess();

            // Reuse the owned image without creating another immutable-array copy.
            var reference = MetadataReference.CreateFromImage(
                ImmutableCollectionsMarshal.AsImmutableArray(image), filePath: name);
            _references.Add(name, reference);
            _images.Add(name, image);
            return reference;
        }
        finally {
            _loads.Remove(name);
        }
    }

    internal async ValueTask<ReadOnlyMemory<byte>> GetImageAsync(
        string name, CancellationToken cancellationToken = default)
    {
        await LoadAsync(name, cancellationToken);
        _mainThread.VerifyAccess();
        return _images[name];
    }

    private readonly record struct AssemblyAsset(string Name, string Url);
}
#endif
