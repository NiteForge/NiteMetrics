using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace NiteMetrics.App.Services;

/// <summary>
/// Registers a single system-wide Win32 hotkey to toggle the In-Game OSD live while gaming.
/// </summary>
public sealed partial class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x4E4D; // 'NM'
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource _source;
    private readonly Action _onPressed;
    private bool _registered;
    private bool _disposed;

    private static readonly IntPtr HwndMessage = new(-3);

    public GlobalHotkeyService(Action onPressed)
    {
        _onPressed = onPressed;
        var p = new HwndSourceParameters("NiteMetrics_HotkeyHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage // True message-only window — zero visual surface!
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    public bool Register(string? hotkeySpec)
    {
        Unregister();

        if (string.IsNullOrWhiteSpace(hotkeySpec) ||
            string.Equals(hotkeySpec, "None", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryParseHotkey(hotkeySpec, out uint modifiers, out uint vk))
            return false;

        _registered = RegisterHotKey(_source.Handle, HotkeyId, modifiers | ModNoRepeat, vk);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered)
        {
            UnregisterHotKey(_source.Handle, HotkeyId);
            _registered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _onPressed();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static bool TryParseHotkey(string spec, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        return spec.Trim().ToUpperInvariant() switch
        {
            "ALT+R" => Assign(ModAlt, 0x52, out modifiers, out vk),
            "ALT+O" => Assign(ModAlt, 0x4F, out modifiers, out vk),
            "CTRL+SHIFT+O" => Assign(ModControl | 0x0004, 0x4F, out modifiers, out vk),
            "F9" => Assign(0, 0x78, out modifiers, out vk),
            "F10" => Assign(0, 0x79, out modifiers, out vk),
            _ => false
        };

        static bool Assign(uint m, uint k, out uint mo, out uint ko)
        {
            mo = m;
            ko = k;
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Unregister();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);
}
