using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

// Which SIM a dual-SIM phone sends this Google Messages conversation from, as a small chip beside the route label.
// Display only: the phone keeps each conversation's SIM, and nothing here changes it. A single-SIM phone, another
// service and an edit in progress show nothing.
public sealed partial class ConversationView
{
    private MessageLink.Core.Services.GoogleSimChip? simShown;

    private void InitializeSimChip()
    {
        if (GoogleAccount is { } google)
        {
            void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => { if (!closed) UpdateSimChip(); });
            google.SimsChanged += Changed;
            OnClose(() => google.SimsChanged -= Changed);
        }
        // A conversation moved to the other SIM on the phone arrives as a changed summary, which renders again.
        History.PropertyChanged += SimChip_HistoryChanged;
        OnClose(() => History.PropertyChanged -= SimChip_HistoryChanged);
        UpdateSimChip();
    }

    private void SimChip_HistoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(History.Accounts)) UpdateSimChip();
    }

    private void UpdateSimChip()
    {
        if (closed) return;
        var sim = Composer.HasConversation && !Composer.IsEditing && IsGoogleSend && !(History.IsMerged && !History.HasMembers)
            ? GoogleAccount?.SimFor(History.SendChat?.Id) : null;
        if (sim == simShown) return;
        simShown = sim;
        SimChip.Visibility = sim is null ? Visibility.Collapsed : Visibility.Visible;
        if (sim is null) return;
        SimChipText.Text = sim.Label;
        if (SimColor(sim.Color) is { } color)
        {
            SimChipDot.Fill = new SolidColorBrush(color);
            SimChipDot.Visibility = Visibility.Visible;
        }
        else SimChipDot.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(SimChip, sim.Hint);
        AutomationProperties.SetName(SimChip, sim.Hint);
    }

    private static Windows.UI.Color? SimColor(string? hex) =>
        hex is { Length: 7 } && uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var rgb)
            ? Microsoft.UI.ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;
}
