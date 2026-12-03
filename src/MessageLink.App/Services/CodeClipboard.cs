using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App.Services;

// Copy code, from the message menu. Kept out of clipboard history and off other devices, as a password manager does: a
// sign-in code is useful for a minute and should not be found in Win+V a week later. Flushed so it can still be pasted
// if Message Link closes straight after.
internal static class CodeClipboard
{
    // On the interface thread. False when another app held the clipboard or Windows refused the content.
    public static bool Copy(string code)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(code);
            if (!Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false })) return false;
            try { Clipboard.Flush(); }
            catch (Exception) { /* Still on the clipboard while Message Link runs. */ }
            return true;
        }
        catch (Exception) { return false; /* The clipboard may be held briefly by another application. */ }
    }
}
