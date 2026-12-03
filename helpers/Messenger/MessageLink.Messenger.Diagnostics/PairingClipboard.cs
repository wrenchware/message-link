using System.Runtime.InteropServices;

namespace MessageLink.GoogleMessages.Spike;

internal static class PairingClipboard
{
    // Called only after the user explicitly presses P in the local pairing console.
    public static string ReadText()
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new InvalidOperationException("Clipboard is busy; copy the request and try again.");
        try
        {
            var handle = GetClipboardData(13); // CF_UNICODETEXT
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Clipboard contains no text.");
            var size = GlobalSize(handle).ToUInt64();
            if (size == 0 || size > 262146) throw new InvalidOperationException("Clipboard text exceeds the pairing input limit.");
            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero) throw new InvalidOperationException("Could not read clipboard text.");
            try
            {
                var text = Marshal.PtrToStringUni(pointer, checked((int)(size / 2))) ?? "";
                var end = text.IndexOf('\0');
                return end >= 0 ? text[..end] : text;
            }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
}
