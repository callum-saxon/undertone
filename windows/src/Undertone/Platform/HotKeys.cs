using System.Windows.Interop;
using Undertone.Core;

namespace Undertone.Desktop.Platform;

/// <summary>
/// Shortcuts that work from any app, even a full-screen call: Windows'
/// RegisterHotKey, on a hidden message-only window.
/// </summary>
internal sealed class HotKeys : IDisposable
{
    private readonly HwndSource window;
    private readonly Dictionary<int, ShortcutAction> registered = [];

    public HotKeys()
    {
        // HWND_MESSAGE (-3): a window that only receives messages.
        window = new HwndSource(new HwndSourceParameters("Undertone shortcuts") { ParentWindow = -3, WindowStyle = 0 });
        window.AddHook(WndProc);
    }

    public event Action<ShortcutAction>? Pressed;

    /// <summary>Registers every shortcut; returns the ones another app already uses.</summary>
    public List<ShortcutAction> Register(UndertoneSettings settings)
    {
        UnregisterAll();
        var failed = new List<ShortcutAction>();
        var id = 1;
        foreach (var action in Enum.GetValues<ShortcutAction>())
        {
            var shortcut = settings.ShortcutFor(action);
            if (shortcut.KeyCode == 0)
            {
                continue;
            }
            if (Native.RegisterHotKey(window.Handle, id, shortcut.Modifiers | Native.MOD_NOREPEAT, shortcut.KeyCode))
            {
                registered[id] = action;
            }
            else
            {
                failed.Add(action);
            }
            id++;
        }
        return failed;
    }

    /// <summary>True if Windows accepts this shortcut (nothing else has it).</summary>
    public bool IsFree(Shortcut shortcut)
    {
        const int probe = 0xBFFF;
        if (!Native.RegisterHotKey(window.Handle, probe, shortcut.Modifiers | Native.MOD_NOREPEAT, shortcut.KeyCode)) return false;
        Native.UnregisterHotKey(window.Handle, probe);
        return true;
    }

    public void UnregisterAll()
    {
        foreach (var id in registered.Keys) Native.UnregisterHotKey(window.Handle, id);
        registered.Clear();
    }

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Native.WM_HOTKEY && registered.TryGetValue((int)wParam, out var action))
        {
            handled = true;
            Pressed?.Invoke(action);
        }
        return 0;
    }

    public void Dispose()
    {
        UnregisterAll();
        window.RemoveHook(WndProc);
        window.Dispose();
    }
}
