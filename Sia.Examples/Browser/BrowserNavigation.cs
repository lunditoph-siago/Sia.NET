#if BROWSER
using System.Runtime.InteropServices.JavaScript;

namespace Sia.Examples.Browser;

internal sealed partial class BrowserNavigation : IApplicationNavigation
{
    public BrowserNavigation() => InitialPath = StartNavigation();

    public string InitialPath { get; }
    public bool IsCurrent(int ticket) => IsCurrentNavigation(ticket);
    public Task HoldAsync(int ticket) => HoldNavigationAsync(ticket);
    public Task CommitAsync(string path, int ticket = 0, bool replace = false)
        => CommitNavigationAsync(path, ticket, replace);
    public void Dispose() => StopNavigation();

    [JSImport("showNotFound", "main.js")]
    internal static partial void ShowNotFound();

    [JSImport("startNavigation", "main.js")]
    private static partial string StartNavigation();

    [JSImport("isCurrentNavigation", "main.js")]
    private static partial bool IsCurrentNavigation(int ticket);

    [JSImport("holdNavigation", "main.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Void>>]
    private static partial Task HoldNavigationAsync(int ticket);

    [JSImport("commitNavigation", "main.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Void>>]
    private static partial Task CommitNavigationAsync(string path, int ticket, bool replace);

    [JSImport("stopNavigation", "main.js")]
    private static partial void StopNavigation();
}
#endif
