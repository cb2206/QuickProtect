using Avalonia.Controls;

namespace QuickProtect.App.Platform;

/// <summary>
/// Whether the user is moving or resizing the window right now. Windows runs
/// such a drag itself and says when it starts and ends, however long the
/// pointer rests in between.
/// </summary>
internal sealed class WindowsSizeMove
{
    internal const uint WmEnterSizeMove = 0x0231;
    internal const uint WmExitSizeMove = 0x0232;

    public bool IsUnderWay { get; private set; }

    /// <summary>The button was released, or the drag was cancelled.</summary>
    public event EventHandler? Ended;

    public void Watch(TopLevel window)
        => Win32Properties.AddWndProcHookCallback(window, (IntPtr _, uint message, IntPtr _, IntPtr _, ref bool _) =>
        {
            Handle(message);
            return IntPtr.Zero;
        });

    internal void Handle(uint message)
    {
        if (message == WmEnterSizeMove) IsUnderWay = true;
        if (message != WmExitSizeMove || !IsUnderWay) return;
        IsUnderWay = false;
        Ended?.Invoke(this, EventArgs.Empty);
    }
}
