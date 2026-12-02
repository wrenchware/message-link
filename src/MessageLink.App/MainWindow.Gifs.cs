using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// The GIPHY key lives in Settings; the picker itself is in Views.ComposerPicker, whose GIF tab searches only while a key
// is saved (GiphyKeyStore.IsSaved) and otherwise points here, so saving or forgetting one shows at the picker's next opening.
public sealed partial class MainWindow
{
    internal void GiphyKey_Click(object sender, RoutedEventArgs args) => ShowGiphyKeyScreen();

    private void ShowGiphyKeyScreen()
    {
        if (closed || settingsView is null) return;
        bool saved;
        try { saved = GiphyKeyStore.Exists(); }
        catch { saved = false; }
        var content = new StackPanel { Spacing = 12 };
        var said = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        void Say(string sentence) { said.Text = sentence; said.Visibility = Visibility.Visible; }
        if (saved)
        {
            content.Children.Add(new TextBlock { Text = "A GIPHY key is saved on this PC, so the GIF tab can search.", TextWrapping = TextWrapping.Wrap });
            var remove = new Button { Content = "Remove key\u2026", HorizontalAlignment = HorizontalAlignment.Left };
            remove.Click += async (_, _) => { if (await RemoveGiphyKeyAsync() is { } problem) Say(problem); };
            content.Children.Add(remove);
        }
        else
        {
            content.Children.Add(new TextBlock { Text = "GIF search uses a free key from GIPHY. It's kept on this PC.", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new HyperlinkButton { Content = "Get a free key", NavigateUri = new Uri("https://developers.giphy.com/dashboard/"), Padding = new Thickness(0) });
            var box = new PasswordBox { Header = "Key", PasswordRevealMode = PasswordRevealMode.Peek };
            AutomationProperties.SetName(box, "GIPHY API key");
            content.Children.Add(box);
            var save = new Button { Content = "Save", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, Style = ThemeResources.Style("AccentButtonStyle") };
            box.PasswordChanged += (_, _) => save.IsEnabled = box.Password.Trim().Length > 0;
            void Save()
            {
                if (!save.IsEnabled) return;
                try
                {
                    GiphyKeyStore.Save(box.Password.Trim());
                    UpdateGiphyKeyState();
                    AppLog.Write("gif key saved gif_search=on");
                    ShowGiphyKeyScreen();
                }
                catch { Say("Windows couldn't save the key. Try again."); }
            }
            save.Click += (_, _) => Save();
            box.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; Save(); } };
            content.Children.Add(save);
        }
        content.Children.Add(said);
        settingsView.ShowScreen("GIF search", ScreenCard(content));
    }

    // Asked first; a problem to say on the screen, or null.
    private async Task<string?> RemoveGiphyKeyAsync()
    {
        var answer = await AskFromScreenAsync(new ContentDialog
        {
            Title = "Remove the GIPHY key?", Content = new TextBlock { Text = "GIF search stops until you add a key again.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        });
        if (answer != ContentDialogResult.Primary || closed) return null;
        try
        {
            GiphyKeyStore.Forget();
            UpdateGiphyKeyState();
            AppLog.Write("gif key forgotten gif_search=off");
            ShowGiphyKeyScreen();
            return null;
        }
        catch { return "Windows couldn't remove the key. Try again."; }
    }

    // A conversation asked for the GIF picker without a key saved; Settings is here in the main window.
    internal void ShowGifKeySettings()
    {
        if (closed) return;
        BringToFront();
        ShowSettings(true, SettingsPage.Conversations);
        ShowGiphyKeyScreen();
    }
}
