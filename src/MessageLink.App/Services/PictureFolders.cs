namespace MessageLink.App.Services;

// Contact photos sit unencrypted in these two folders of the data folder, because Windows takes those pictures only as files: the taskbar jump list's
// (JumpListIcons) and notifications' (NotificationPhotos, whose files are swept while the app runs). Both go with the data folder when the Store package is
// uninstalled. Plain C#, so the harness checks the names the app makes them with.
internal static class PictureFolders
{
    public const string JumpListIcons = "JumpListIcons", NotificationPhotos = "NotificationPhotos";
    public static readonly IReadOnlyList<string> Plaintext = [JumpListIcons, NotificationPhotos];
}
