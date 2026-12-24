using System.Windows.Input;
using NHotkey;
using NHotkey.Wpf;

namespace NiteMetrics.App.Services;

/// <summary>
/// Registers the global In-Game OSD toggle hotkey using the proven NHotkey.Wpf package.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const string HotkeyName = "NiteMetrics_ToggleOsd";
    private readonly Action _onPressed;
    private bool _disposed;

    public GlobalHotkeyService(Action onPressed)
    {
        _onPressed = onPressed;
    }

    public bool Register(string? hotkeySpec)
    {
        Unregister();

        if (string.IsNullOrWhiteSpace(hotkeySpec) ||
            string.Equals(hotkeySpec, "None", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryParseHotkey(hotkeySpec, out ModifierKeys modifiers, out Key key))
            return false;

        try
        {
            HotkeyManager.Current.AddOrReplace(HotkeyName, key, modifiers, OnHotkeyPressed);
            return true;
        }
        catch (HotkeyAlreadyRegisteredException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void Unregister()
    {
        try
        {
            HotkeyManager.Current.Remove(HotkeyName);
        }
        catch
        {
            // Ignore if not registered.
        }
    }

    private void OnHotkeyPressed(object? sender, HotkeyEventArgs e)
    {
        _onPressed();
        e.Handled = true;
    }

    private static bool TryParseHotkey(string spec, out ModifierKeys modifiers, out Key key)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;

        return spec.Trim().ToUpperInvariant() switch
        {
            "ALT+R" => Assign(ModifierKeys.Alt, Key.R, out modifiers, out key),
            "ALT+O" => Assign(ModifierKeys.Alt, Key.O, out modifiers, out key),
            "CTRL+SHIFT+O" => Assign(ModifierKeys.Control | ModifierKeys.Shift, Key.O, out modifiers, out key),
            "F9" => Assign(ModifierKeys.None, Key.F9, out modifiers, out key),
            "F10" => Assign(ModifierKeys.None, Key.F10, out modifiers, out key),
            _ => false
        };

        static bool Assign(ModifierKeys m, Key k, out ModifierKeys mo, out Key ko)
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
    }
}
