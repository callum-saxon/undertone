using System.Windows;
using System.Windows.Interop;

namespace Undertone.Desktop.Platform;

internal static class WindowEffects
{
    /// <summary>
    /// Leaves the window out of screen sharing and screenshots. Most sharing
    /// apps respect this, but not all: check once with a test call.
    /// </summary>
    public static void HideFromCapture(Window window, bool hide)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        Native.SetWindowDisplayAffinity(handle, hide ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE);
    }

    /// <summary>Clicking the window does not take the keyboard away from the meeting app, and it stays out of Alt+Tab.</summary>
    public static void MakeNonActivating(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        var style = (long)Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE, (nint)(style | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
    }

    public static void Beep() => Native.MessageBeep(0xFFFFFFFF);
}
