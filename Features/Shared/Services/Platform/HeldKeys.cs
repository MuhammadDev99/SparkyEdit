namespace SparkyEdit.Features;

using Avalonia.Input;
using Avalonia.Interactivity;
using System;
using System.Runtime.InteropServices;

/// <summary>
/// Whether Ctrl / Alt / Shift are held right now, on every platform. Windows asks the keyboard (user32);
/// elsewhere it follows the modifiers Avalonia reports on every key and pointer event, so no Win32 call is made off Windows.
/// </summary>
internal static class HeldKeys
{
    private static KeyModifiers _mods;
    private static bool _hooked;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    /// <summary>Starts following the modifiers (call once; later calls do nothing). Returns true so it can seed a static field.</summary>
    public static bool Hook()
    {
        if (_hooked || OperatingSystem.IsWindows())
            return true;
        _hooked = true;

        void Track(InputElement _, KeyEventArgs e) => _mods = e.KeyModifiers;
        void TrackPointer(InputElement _, PointerEventArgs e) => _mods = e.KeyModifiers;
        void TrackPress(InputElement _, PointerPressedEventArgs e) => _mods = e.KeyModifiers;

        // handledEventsToo: a control that handles the event must not freeze the modifier state
        InputElement.KeyDownEvent.AddClassHandler<InputElement>(Track, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.KeyUpEvent.AddClassHandler<InputElement>(Track, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.PointerMovedEvent.AddClassHandler<InputElement>(TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.PointerPressedEvent.AddClassHandler<InputElement>(TrackPress, RoutingStrategies.Tunnel, handledEventsToo: true);
        return true;
    }

    public static bool Ctrl => Held(0x11 /* VK_CONTROL */, KeyModifiers.Control);
    public static bool Alt => Held(0x12 /* VK_MENU */, KeyModifiers.Alt);
    public static bool Shift => Held(0x10 /* VK_SHIFT */, KeyModifiers.Shift);

    private static bool Held(int virtualKey, KeyModifiers flag)
    {
        if (OperatingSystem.IsWindows())
            return (GetKeyState(virtualKey) & 0x8000) != 0;
        Hook(); // the first ask starts following the keys
        return _mods.HasFlag(flag);
    }
}
