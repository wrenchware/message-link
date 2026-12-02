using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Views;
using Windows.Foundation;

namespace MessageLink.App;

// A Google conversation as it reads in Messages for Web: an RCS line, a message with an email address,
// the line where it became end-to-end encrypted, then an encrypted message. Google words both lines "RCS chat with …";
// Web draws the second as a lock and "Private chat with …", links the address, and puts a lock by the newest receipt.
// Runs alone with MESSAGELINK_PROBE_FROM=lock, and with every full run as an extra case.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseGoogleEncryptionLinesAsync()
    {
        var root = ProbeRoot;
        foreach (var lastIncoming in new[] { false, true })
        {
            var backend = new PolishBackend();
            var google = new GoogleChat("synthetic-lock-" + lastIncoming, "Synthetic peer", [new("peer", "Synthetic peer", false, "peer")],
                "", DateTimeOffset.UtcNow, false, false, Transport: "RCS");
            var at = google.At.AddMinutes(-3);
            var created = new GoogleMessage("created", google.Id, "peer", "RCS chat with Synthetic peer", at, "TOMBSTONE_ONE_ON_ONE_RCS_CREATED", Transport: "RCS");
            var asked = new GoogleMessage("asked", google.Id, "me", "Synthetic@example.com still valid?", at.AddSeconds(20), "OUTGOING_DELIVERED", Transport: "RCS");
            var switched = created with { Id = "switched", At = at.AddSeconds(70), Status = "TOMBSTONE_PROTOCOL_SWITCH_TO_ENCRYPTED_RCS_INFO" };
            var answered = lastIncoming
                ? new GoogleMessage("answered", google.Id, "peer", "Synthetic encrypted answer", at.AddSeconds(80), "INCOMING_COMPLETE", Transport: "RCS", Encrypted: true)
                : new GoogleMessage("answered", google.Id, "me", "Synthetic encrypted reply", at.AddSeconds(80), "OUTGOING_DELIVERED", Transport: "RCS", Encrypted: true);
            var id = GoogleModels.Qualify(google.Id);
            var chat = backend.Add(id, "Google Messages", new[] { created, asked, switched, answered }.Select(message => GoogleModels.Map(message, google)));
            using var rig = CreatePolishRig(root, backend, 620, ElementTheme.Dark);
            try
            {
                await rig.OpenAsync(chat);
                await Task.Delay(200); root.UpdateLayout();
                var lines = rig.History.Messages.Where(row => row.IsSystem).ToArray();
                Check(lines.Length == 2 && !lines[0].IsEncryptionLine && lines[0].SystemBody == "RCS chat with Synthetic peer" &&
                    lines[1].IsEncryptionLine && lines[1].SystemBody == "Private chat with Synthetic peer",
                    "The line where the conversation became encrypted did not read \"Private chat with\" beside a plain RCS line.");
                var note = (Border)(rig.Bubble(lines[1]) ?? throw new InvalidOperationException("The encryption line did not realize.")).FindName("SystemNote");
                Check(Descendants<FontIcon>(note).Any(icon => icon.Visibility == Visibility.Visible && icon.Glyph == ((char)0xE72E).ToString()) &&
                    !Descendants<FontIcon>((Border)rig.Bubble(lines[0])!.FindName("SystemNote")).Any(icon => icon.Visibility == Visibility.Visible),
                    "Only the encryption line should draw a lock.");
                var mail = ((TextBlock)rig.Bubble(rig.Row(GoogleModels.Qualify(asked.Id)))!.FindName("MessageBody")).Inlines.OfType<Hyperlink>().SingleOrDefault();
                Check(mail?.NavigateUri?.Scheme == "mailto", "The email address was not a link that writes to it.");
                report.AppendLine("PASS Google encryption line reads \"Private chat with\" behind a lock, and an email address is a mail link");

                var newest = rig.Row(GoogleModels.Qualify(answered.Id));
                var bubble = rig.Bubble(newest) ?? throw new InvalidOperationException("The newest message did not realize.");
                Check(newest.ShowLock, "The newest encrypted message has no lock.");
                var footerLock = (FrameworkElement)bubble.FindName("FooterLock");
                var toolbarLock = (FrameworkElement)bubble.FindName("ToolbarLock");
                var hover = (FrameworkElement)bubble.FindName("HoverActions");
                var body = (FrameworkElement)bubble.FindName("Bubble");
                Rect Bounds(FrameworkElement element) => element.TransformToVisual(bubble).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var restBody = Bounds(body); var restHeight = bubble.ActualHeight; var restHover = hover.ActualWidth;
                var resting = lastIncoming ? hover.Opacity : footerLock.Opacity;
                bubble.ProbeShowToolbar(true); root.UpdateLayout(); await Task.Delay(60); root.UpdateLayout();
                var shownBody = Bounds(body);
                Check(Math.Abs(restBody.X - shownBody.X) < .5 && Math.Abs(restBody.Y - shownBody.Y) < .5 && Math.Abs(restBody.Width - shownBody.Width) < .5 &&
                    Math.Abs(restHeight - bubble.ActualHeight) < .5 && Math.Abs(restHover - hover.ActualWidth) < .5,
                    $"Showing the lock moved the message: {restBody} -> {shownBody}, height {restHeight:0.#} -> {bubble.ActualHeight:0.#}.");
                if (lastIncoming)
                {
                    Check(resting == 0 && hover.Opacity == 1 && toolbarLock.Visibility == Visibility.Visible && footerLock.Visibility == Visibility.Collapsed,
                        "An incoming newest message's lock did not come with the toolbar.");
                }
                else
                {
                    // The receipt as it shows: words by default, the icon when Settings asks for icons.
                    var icon = (FrameworkElement)bubble.FindName("MessageReceiptIcon");
                    var receipt = Bounds(icon.Visibility == Visibility.Visible ? icon : (FrameworkElement)bubble.FindName("MessageReceipt"));
                    var shown = Bounds(footerLock);
                    Check(resting == 0 && footerLock.Opacity == 1 && toolbarLock.Visibility == Visibility.Collapsed &&
                        shown.Right <= receipt.Left + .5 && receipt.Left - shown.Right < 10 && Math.Abs((shown.Top + shown.Bottom) / 2 - (receipt.Top + receipt.Bottom) / 2) < 2,
                        $"The lock did not appear just left of the receipt on hover: lock={shown} receipt={receipt} resting={resting}.");
                    // Sized to the 10 px circle receipt, the 11 px glyph loses a pixel top and bottom.
                    var glyph = Descendants<FontIcon>(footerLock).Single();
                    Check(Math.Max(glyph.ActualHeight, glyph.DesiredSize.Height) <= footerLock.ActualHeight + .5,
                        $"The lock beside the receipt is clipped: glyph {glyph.ActualHeight:0.#} in {footerLock.ActualHeight:0.#}.");
                    await SaveRecoveryAsync(bubble, "google-encryption-lock-hover.png");
                }
                bubble.ProbeShowToolbar(false); root.UpdateLayout();
                Check((lastIncoming ? hover.Opacity : footerLock.Opacity) == 0, "The lock stayed after the pointer left.");
                report.AppendLine($"PASS the newest encrypted message's lock appears on hover {(lastIncoming ? "in the toolbar of an incoming message" : "just left of the receipt")} and moves nothing");
            }
            finally { rig.Close(root); }
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
