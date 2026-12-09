using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// Unread conversation count as a small red overlay on the taskbar button (ITaskbarList3.SetOverlayIcon), which works
// for this unpackaged app. Icons Badge1–Badge9 and Badge9Plus come from installer\New-BadgeIcons.ps1.
internal static class TaskbarBadge
{
    private const int SmallIconWidth = 49, ImageIcon = 1;
    private const uint LoadFromFile = 0x0010;
    private static ITaskbarList3? taskbar;
    private static readonly Dictionary<string, IntPtr> icons = [];

    public static void Set(IntPtr window, int count)
    {
        if (window == IntPtr.Zero) return;
        // Skip creating the shell COM object on launch while there is nothing unread to overlay.
        if (count <= 0 && taskbar is null) return;
        try
        {
            taskbar ??= Create();
            var name = count <= 0 ? null : count > 9 ? "Badge9Plus.ico" : $"Badge{count}.ico";
            var description = count switch { <= 0 => "", 1 => "1 unread conversation", _ => $"{count} unread conversations" };
            taskbar.SetOverlayIcon(window, name is null ? IntPtr.Zero : Icon(name), description);
        }
        catch (Exception) { /* The taskbar may not have created the button yet; the next change sets it again. */ }
    }

    private static ITaskbarList3 Create()
    {
        var list = (ITaskbarList3)new TaskbarList();
        list.HrInit();
        return list;
    }

    private static IntPtr Icon(string name)
    {
        if (icons.TryGetValue(name, out var cached)) return cached;
        var size = GetSystemMetrics(SmallIconWidth);
        var icon = LoadImageW(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", name), ImageIcon, size, size, LoadFromFile);
        if (icon != IntPtr.Zero) icons[name] = icon;
        return icon;
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")] private class TaskbarList { }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr window);
        void DeleteTab(IntPtr window);
        void ActivateTab(IntPtr window);
        void SetActiveAlt(IntPtr window);
        void MarkFullscreenWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr window, ulong completed, ulong total);
        void SetProgressState(IntPtr window, int flags);
        void RegisterTab(IntPtr tab, IntPtr parent);
        void UnregisterTab(IntPtr tab);
        void SetTabOrder(IntPtr tab, IntPtr insertBefore);
        void SetTabActive(IntPtr tab, IntPtr parent, uint reserved);
        void ThumbBarAddButtons(IntPtr window, uint count, IntPtr buttons);
        void ThumbBarUpdateButtons(IntPtr window, uint count, IntPtr buttons);
        void ThumbBarSetImageList(IntPtr window, IntPtr imageList);
        void SetOverlayIcon(IntPtr window, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
        void SetThumbnailTooltip(IntPtr window, [MarshalAs(UnmanagedType.LPWStr)] string tip);
        void SetThumbnailClip(IntPtr window, IntPtr clip);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
