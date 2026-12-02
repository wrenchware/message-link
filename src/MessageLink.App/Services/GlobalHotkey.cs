using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// The shortcut that shows Message Link from any app: Ctrl+Alt+Shift+M until the user picks another or Off. Ctrl+Shift+M is
// not offered: it is the in-app mute key. Win+Shift+M is Windows' own (restore minimized windows), and so is Win+Alt+M
// (Game Bar's microphone), which is why it is offered but not the default. Appended: the order is the Settings list's.
internal enum HotkeyChoice { Off, CtrlAltM, WinAltM, CtrlAltShiftM }

// Handles, not WinUI windows, so the contract harness can drive it with a message-only window of its own. Register and
// Unregister on the window's own thread: Windows posts WM_HOTKEY to the thread that owns the window.
internal static class GlobalHotkey
{
    public const int Id = 1;
    public const uint Message = 0x0312; // WM_HOTKEY
    public const int AlreadyRegistered = 1409; // ERROR_HOTKEY_ALREADY_REGISTERED
    internal const uint Alt = 0x0001, Control = 0x0002, Shift = 0x0004, Win = 0x0008, NoRepeat = 0x4000;
    private const uint KeyM = 0x4D;

    // What AppPreferences.ShowShortcut holds. "off" is an explicit choice, kept apart from never chosen (null) so a
    // backup restore does not turn on a shortcut this PC turned off.
    public static HotkeyChoice Parse(string? saved) => saved switch
    {
        "ctrl_alt_m" => HotkeyChoice.CtrlAltM,
        "win_alt_m" => HotkeyChoice.WinAltM,
        "ctrl_alt_shift_m" => HotkeyChoice.CtrlAltShiftM,
        _ => HotkeyChoice.Off
    };

    // The shortcut a PC has: its choice, or Ctrl+Alt+Shift+M where none was ever made. Win+Alt+M is Game Bar's, and
    // Ctrl+Alt+M can be held by another app. An isolated development copy never takes it by default, so it cannot hold
    // the installed app's key.
    public static readonly HotkeyChoice Default = HotkeyChoice.CtrlAltShiftM;
    // Tried in order where nothing was chosen: the first one no other app holds is the shortcut.
    public static readonly HotkeyChoice[] Defaults = [HotkeyChoice.CtrlAltShiftM, HotkeyChoice.CtrlAltM];
    public static HotkeyChoice Effective(string? saved, bool isolated) => saved is null ? isolated ? HotkeyChoice.Off : Default : Parse(saved);

    public static string Store(HotkeyChoice choice) => choice switch
    {
        HotkeyChoice.CtrlAltM => "ctrl_alt_m",
        HotkeyChoice.WinAltM => "win_alt_m",
        HotkeyChoice.CtrlAltShiftM => "ctrl_alt_shift_m",
        _ => "off"
    };

    public static string Label(HotkeyChoice choice) => choice switch
    {
        HotkeyChoice.CtrlAltM => "Ctrl+Alt+M",
        HotkeyChoice.WinAltM => "Win+Alt+M",
        HotkeyChoice.CtrlAltShiftM => "Ctrl+Alt+Shift+M",
        _ => "Off"
    };

    public static (bool Ok, int Error) Register(nint hwnd, HotkeyChoice choice) => choice switch
    {
        HotkeyChoice.CtrlAltM => Register(hwnd, Control | Alt | NoRepeat, KeyM),
        HotkeyChoice.WinAltM => Register(hwnd, Win | Alt | NoRepeat, KeyM),
        HotkeyChoice.CtrlAltShiftM => Register(hwnd, Control | Alt | Shift | NoRepeat, KeyM),
        _ => (false, 0)
    };

    internal static (bool Ok, int Error) Register(nint hwnd, uint modifiers, uint key) =>
        RegisterHotKey(hwnd, Id, modifiers, key) ? (true, 0) : (false, Marshal.GetLastPInvokeError());

    public static void Unregister(nint hwnd) => UnregisterHotKey(hwnd, Id);

    // Whether a WM_HOTKEY is this shortcut's.
    public static bool IsOurs(nint wParam) => wParam == Id;

    // What a press does. Shown and in front: it goes away again, to the tray where there is one and nothing a hide would
    // strand (the same rule as minimizing to the tray), otherwise to the taskbar. Anything else: it is brought forward.
    public static string Action(bool visibleAndForeground, bool hasTray, string? keptOnTaskbar) =>
        !visibleAndForeground ? "show" : hasTray && keptOnTaskbar is null ? "hide" : "minimize";

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
