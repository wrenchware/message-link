using System.Runtime.InteropServices;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// Taskbar jump list for this unpackaged app: pinned chats, three suggested ones (ConversationSuggestions), and the New chat,
// Search and Quit tasks (Quit worded as the tray's, TrayMenuModel.QuitText). Windows stores the chats' names (never messages) and their pictures' paths in its per-user
// jump list file; the pictures are JumpListIcons' files. The list follows the process's taskbar identity.
internal static class TaskbarJumpList
{
    public sealed record Entry(string ChatId, string Title, string? Icon);
    private readonly record struct Item(string Argument, string Title, string? Icon);
    private static readonly ShownJumpList listed = new(AppPaths.Combine("jump-list.sha256"));
    private static bool started;
    private static readonly HashSet<string> removedArguments = new(StringComparer.Ordinal);

    /// <summary>Puts these chats in the list; returns the pictures the list Windows holds now uses, for JumpListIcons.Keep, or
    /// null when that list is not known, so every picture is kept until one commits.</summary>
    public static IReadOnlyCollection<string>? Update(IEnumerable<Entry> pinnedChats, IEnumerable<Entry> suggestedChats)
    {
        if (Part != JumpListPart.Kept) return null;
        var pinned = Items(pinnedChats).OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Argument, StringComparer.Ordinal).ToArray();
        var suggested = Items(suggestedChats).Where(c => pinned.All(p => p.Argument != c.Argument)).ToArray();
        var exe = Environment.ProcessPath;
        if (exe is null) return listed.Pictures;
        var signature = string.Join("\n", pinned.Select(c => "p\t" + c.Argument + "\t" + c.Title + "\t" + c.Icon)
            .Concat(suggested.Select(c => "s\t" + c.Argument + "\t" + c.Title + "\t" + c.Icon)));
        // With the program every entry starts, and whether Windows shows custom categories (below), either of which changing
        // makes the list Windows holds stale though the chats are the same.
        var hash = ShownJumpList.Hash(exe + "\n" + CategoriesShown() + "\n" + signature);
        var same = listed.Holds(hash);
        if (!started)
        {
            started = true;
            if (same) AppLog.Write($"jump list kept from last run pinned={pinned.Length} suggested={suggested.Length}");
        }
        if (same) return listed.Pictures;
        // Windows refuses custom categories (E_ACCESSDENIED) when "Show recently opened items in Jump Lists" is off;
        // the chats then join the tasks after a separator, which that setting does not affect. Refused both ways, the
        // list Windows holds is still the one before, and so are its pictures.
        if ((Commit(exe, pinned, suggested, asCategory: true) ?? Commit(exe, pinned, suggested, asCategory: false)) is not { } shown) return listed.Pictures;
        listed.Committed(hash, Pictures(shown));
        AppLog.Write($"jump list updated pinned={pinned.Length} suggested={suggested.Length} shown={shown.Length} pictures={listed.Pictures?.Count}");
        return listed.Pictures;
    }

    /// <summary>Every picture was removed (JumpListIcons.Clear): none is kept for the list Windows holds from here.</summary>
    public static void PicturesCleared() => listed.PicturesCleared();

    /// <summary>Whether this copy keeps a list (ShownJumpList.Part): Update commits only when Kept.</summary>
    public static JumpListPart Part => ShownJumpList.Part(AppPaths.IsIsolated, AppPaths.IsPackaged, DevelopmentBuild);

#if DEBUG
    private const bool DevelopmentBuild = true;
#else
    private const bool DevelopmentBuild = false;
#endif

    /// <summary>For Withdrawn: removes the list Windows keeps for this process's taskbar identity, and in a scratch folder
    /// the pictures an earlier build drew for it, again at every start until none is left. A folder that is the real data
    /// keeps its pictures, which the installed copy's list may show.</summary>
    public static void Withdraw(JumpListIcons? icons)
    {
        if (Part != JumpListPart.Withdrawn) return;
        var outcome = "removed";
        try { ((ICustomDestinationList)new DestinationList()).DeleteList(null); }
        catch (Exception e) { outcome = "failed error=" + e.GetType().Name; }
        var pictures = AppPaths.IsScratch ? icons?.Keep([]) ?? 0 : 0;
        AppLog.Write($"jump list withdrawn outcome={outcome} pictures={pictures}");
    }

    private static string[] Pictures(IEnumerable<Item> items) => items.Select(c => c.Icon).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // "Show recently opened items in Start, Jump Lists and File Explorer" (on unless set to 0). Read only to tell a list
    // committed under the other setting from this one.
    private static int CategoriesShown()
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackDocs", 1) is int shown
                ? shown : 1;
        }
        catch (Exception) { return 1; }
    }


    private static IEnumerable<Item> Items(IEnumerable<Entry> chats) =>
        chats.Where(c => LaunchCommand.IsChatId(c.ChatId))
            .Select(c => new Item(LaunchCommand.OpenChatArgument(c.ChatId), Clean(c.Title), c.Icon is { } path && File.Exists(path) ? path : null))
            .DistinctBy(c => c.Argument);

    // The entries committed, or null when Windows refused the list.
    private static Item[]? Commit(string exe, Item[] pinned, Item[] suggested, bool asCategory)
    {
        ICustomDestinationList? list = null;
        try
        {
            list = (ICustomDestinationList)new DestinationList();
            var arrayId = typeof(IObjectArray).GUID;
            list.BeginList(out var slots, ref arrayId, out var removed);
            RememberRemoved((IObjectArray)removed);
            var (showPinned, showSuggested) = ConversationSuggestions.Fit(pinned, suggested, slots, c => removedArguments.Contains(c.Argument));
            var tasks = (IObjectCollection)new EnumerableObjectCollection();
            tasks.AddObject(Link(exe, LaunchCommand.NewChatArgument, "New chat", null));
            tasks.AddObject(Link(exe, LaunchCommand.SearchArgument, "Search", null));
            if (asCategory)
            {
                if (showPinned.Length > 0) list.AppendCategory("Pinned", Collection(exe, showPinned));
                if (showSuggested.Length > 0) list.AppendCategory("Suggested", Collection(exe, showSuggested));
            }
            else if (showPinned.Length + showSuggested.Length > 0)
            {
                tasks.AddObject(Separator());
                foreach (var chat in showPinned.Concat(showSuggested)) tasks.AddObject(Link(exe, chat.Argument, chat.Title, chat.Icon));
            }
            // The tray's own quit, by the same name (App.Redirected, QuitFromTray): drafts saved, pending sends finished. "Close Message Link" where this PC's server
            // keeps running after it.
            tasks.AddObject(Separator());
            tasks.AddObject(Link(exe, LaunchCommand.QuitFromMenuArgument, TrayMenuModel.QuitText(ProtocolMode.Current.OwnServer), null));
            list.AddUserTasks((IObjectArray)tasks);
            list.CommitList();
            return [.. showPinned, .. showSuggested];
        }
        catch (Exception)
        {
            try { list?.AbortList(); } catch (Exception) { }
            return null;
        }
    }

    private static IObjectArray Collection(string exe, Item[] chats)
    {
        var items = (IObjectCollection)new EnumerableObjectCollection();
        foreach (var chat in chats) items.AddObject(Link(exe, chat.Argument, chat.Title, chat.Icon));
        return (IObjectArray)items;
    }

    private static IShellLinkW Separator()
    {
        var link = (IShellLinkW)new ShellLink();
        var key = new PropertyKey { FormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 6 }; // PKEY_AppUserModel_IsDestListSeparator
        var value = new PropVariant { ValueType = 11 /* VT_BOOL */, Pointer = new IntPtr(0xFFFF) /* VARIANT_TRUE */ };
        var store = (IPropertyStore)link;
        store.SetValue(ref key, ref value);
        store.Commit();
        return link;
    }

    private static string Clean(string? title)
    {
        var clean = new string((title ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? "Conversation" : clean.Length > 80 ? clean[..80] : clean;
    }

    private static void RememberRemoved(IObjectArray removed)
    {
        removed.GetCount(out var count);
        var linkId = typeof(IShellLinkW).GUID;
        for (uint i = 0; i < count; i++)
        {
            removed.GetAt(i, ref linkId, out var item);
            var buffer = Marshal.AllocCoTaskMem(1024 * sizeof(char));
            try
            {
                ((IShellLinkW)item).GetArguments(buffer, 1024);
                if (Marshal.PtrToStringUni(buffer) is { Length: > 0 } arguments) removedArguments.Add(arguments);
            }
            finally { Marshal.FreeCoTaskMem(buffer); }
        }
    }

    private static IShellLinkW Link(string exe, string arguments, string title, string? icon)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(exe);
        link.SetArguments(arguments);
        link.SetIconLocation(icon ?? exe, 0);
        var key = new PropertyKey { FormatId = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), PropertyId = 2 }; // PKEY_Title
        var value = new PropVariant { ValueType = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(title) };
        try
        {
            var store = (IPropertyStore)link;
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally { Marshal.FreeCoTaskMem(value.Pointer); }
        return link;
    }

    [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6")] private class DestinationList { }
    [ComImport, Guid("2D3468C1-36A7-43B6-AC24-D3F02FD9607A")] private class EnumerableObjectCollection { }
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }

    [ComImport, Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void BeginList(out uint minSlots, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, [MarshalAs(UnmanagedType.Interface)] IObjectArray items);
        void AppendKnownCategory(int category);
        void AddUserTasks([MarshalAs(UnmanagedType.Interface)] IObjectArray tasks);
        void CommitList();
        void GetRemovedDestinations(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string? appId);
        void AbortList();
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    [ComImport, Guid("5632B1A4-E38A-400A-928A-D4CD63230295"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
        void AddObject([MarshalAs(UnmanagedType.Interface)] object item);
        void AddFromArray([MarshalAs(UnmanagedType.Interface)] IObjectArray source);
        void RemoveObjectAt(uint index);
        void Clear();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr directory, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments(IntPtr arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation(IntPtr iconPath, int size, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey { public Guid FormatId; public uint PropertyId; }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant { [FieldOffset(0)] public ushort ValueType; [FieldOffset(8)] public IntPtr Pointer; }
}
