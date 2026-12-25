using Avalonia;
using Avalonia.Media;

namespace QuickProtect.App.Views;

/// <summary>Looks up a geometry of <c>Views/Icons.axaml</c> for icons chosen in code.</summary>
internal static class Icons
{
    /// <summary>Null without a key, or without a running application (tests).</summary>
    public static Geometry? Find(string? key)
        => key != null && Application.Current is { } app && app.TryGetResource(key, null, out var found)
            ? found as Geometry : null;
}
