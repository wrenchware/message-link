using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;

namespace MessageLink.App;

// "Always send with <service> to <name>" in a merged conversation: the check at the foot of the route picker keeps the
// chosen service, and clears it. A pin that ends by itself is said once, in the notice bar, under its own owner so the
// history's routine progress lines do not take it straight down again.
public sealed partial class ConversationView
{
    private static readonly object RouteNoticeOwner = new();

    private void InitializeRoutePin()
    {
        ServicePicker.PinChanged += ServicePicker_PinChanged;
        History.PropertyChanged += RouteNotice_PropertyChanged;
        OnClose(() => { ServicePicker.PinChanged -= ServicePicker_PinChanged; History.PropertyChanged -= RouteNotice_PropertyChanged; });
    }

    private async void ServicePicker_PinChanged(object? sender, RoutePinRequest request)
    {
        try
        {
            if (closed || !Composer.CanChooseRoute) return;
            await History.SetRoutePinnedAsync(request.Member, request.Pinned);
            MessageLink.App.Services.AppLog.Write($"merged route pin {(request.Pinned ? "set" : "cleared")}");
            await sendSelection;
            if (!closed) ComposeBox.Focus(FocusState.Programmatic);
        }
        catch (Exception failure) { MessageLink.App.Services.AppLog.Write($"merged route pin failed type={failure.GetType().Name}"); }
    }

    private void RouteNotice_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (closed || args.PropertyName != nameof(History.RouteNotice)) return;
        if (History.RouteNotice is { Length: > 0 } text)
        {
            ComposerNotice.Message = text;
            composerNoticeOwner = RouteNoticeOwner;
            ComposerNotice.Severity = InfoBarSeverity.Informational;
            ComposerNotice.IsOpen = true;
            NoteNotice();
            MessageLink.App.Services.AppLog.Write("merged route pin ended notice shown");
        }
        else if (ReferenceEquals(composerNoticeOwner, RouteNoticeOwner)) { ComposerNotice.IsOpen = false; composerNoticeOwner = null; }
    }
}
