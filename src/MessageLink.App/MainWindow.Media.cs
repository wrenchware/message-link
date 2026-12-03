using Microsoft.UI.Xaml;
using MessageLink.Core.Messaging;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private MediaWindow? photoWindow;
    public async Task OpenMediaAsync(MessageAttachment attachment, Views.PhotoOpenOrigin? openFrom = null)
    {
        if (dialogOpen || photoWindow is not null) return;
        MessengerHost.IsEnabled = false; AppTitleBar.IsEnabled = false;
        photoWindow = new MediaWindow(this);
        photoWindow.Closed += (_, _) => { photoWindow = null; MessengerHost.IsEnabled = true; AppTitleBar.IsEnabled = true; ReturnedToConversation(); };
        await photoWindow.ShowAsync(attachment, Conversation.History, openFrom);
    }
    // Opened from the gallery, which stays open underneath, holding the dialog lease: the gallery's own is the one
    // guard that must not apply here. The rest still do: two photo windows, or one over a message-action dialog,
    // would both be a window with nothing to return to.
    internal async Task OpenMediaFromGalleryAsync(Views.PhotoGallerySelection selection, Views.PhotoOpenOrigin? openFrom)
    {
        if (Dialogs.IsHeld && !Dialogs.IsHeldBy(GalleryDialog) || photoWindow is not null) return;
        MessengerHost.IsEnabled = false; AppTitleBar.IsEnabled = false;
        photoWindow = new MediaWindow(this);
        photoWindow.Closed += (_, _) => { photoWindow = null; MessengerHost.IsEnabled = true; AppTitleBar.IsEnabled = true; ReturnedToConversation(); };
        await photoWindow.ShowAsync(selection, openFrom);
    }
    // Photos waiting in the composer, before they are sent. Every guard of an ordinary open applies: nothing is open
    // underneath. returned runs once the viewer has closed and the conversation is usable again, for the composer to
    // take focus back.
    internal async Task OpenStagedPhotosAsync(Views.PhotoGallerySelection selection, Views.PhotoOpenOrigin? openFrom, Action returned)
    {
        if (dialogOpen || photoWindow is not null) return;
        MessengerHost.IsEnabled = false; AppTitleBar.IsEnabled = false;
        photoWindow = new MediaWindow(this);
        photoWindow.Closed += (_, _) => { photoWindow = null; MessengerHost.IsEnabled = true; AppTitleBar.IsEnabled = true; ReturnedToConversation(); returned(); };
        await photoWindow.ShowAsync(selection, openFrom);
    }
    private void InitializeMediaViewer()
    {
        Closed += (_, _) => photoWindow?.Close();
    }
}
