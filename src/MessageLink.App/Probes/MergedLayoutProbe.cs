using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// Real message-bubble controls, synthetic messages, no account setup or provider connections.
internal sealed class MergedLayoutProbe : App
{
    private Window? window;
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        UnhandledException += (_, e) =>
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "merged-layout-probe-result.txt"), e.Exception.ToString());
            e.Handled = true; Environment.ExitCode = 1; Exit();
        };
        var backend = new SafeBackend();
        var tokens = new Tokens();
        var outbox = new Outbox(backend);
        var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        actions.SetLive(true);
        // Avatars are drawn by search results; their cache sits beside the probe, never in the app's data.
        // A link card drawn by a real bubble asks the app for its media reader; with no thumbnail it must never read.
        // The conversation view drawn for removing a member asks for typing; the synthetic backend neither watches nor sends it.
        SetSyntheticServices(new ServiceCollection().AddSingleton(actions).AddSingleton<IMediaReader>(new RefusedMedia()).AddSingleton<ITypingService>(backend)
            .AddSingleton(new MessageLink.App.Services.AttachmentTransfers(new AttachmentCardProbeChecks.Files(), tokens, outbox, backend))
            .AddSingleton(new MessageLink.App.Services.LocalAvatarStore(new PrivateState(new MemoryState(), tokens)))
            .AddSingleton(new MessageLink.App.Services.ProviderAvatarReader(new NoChats(), new RefusedMedia(), tokens, new MessageLink.Storage.MediaDiskCache(
                System.IO.Path.Combine(AppContext.BaseDirectory, "synthetic-merged-media.db"), new MessageLink.WindowsPlatform.WindowsStateProtector())))
            .BuildServiceProvider());
        var root = new Grid();
        window = new Window { Title = "Message Link synthetic merged conversation test", Content = root };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 900));
        root.Loaded += async (_, _) =>
        {
            var report = new System.Text.StringBuilder();
            // Parts by name. MESSAGELINK_PROBE_ONLY=labels,rows runs only those (Run-Probes.ps1 merged -Only labels), for
            // work on one of them; a release runs every part. A part that fails is reported and the rest still run, so one
            // flaky step does not hide every check after it.
            var only = (Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_ONLY") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var ran = 0;
            async Task Part(string name, Func<Task> run)
            {
                if (only.Length > 0 && !only.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
                ran++;
                try { await run(); }
                catch (Exception error) { Environment.ExitCode = 1; report.AppendLine($"FAIL part {name}: {error.Message}"); report.AppendLine(error.ToString()); }
            }
            try
            {
                await Part("merged", async () => {
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                foreach (var width in new[] { 360d, 800d })
                {
                    var sample = new Grid { Width = width, Height = 790, Padding = new Thickness(18), RequestedTheme = theme,
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                        Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250)) };
                    sample.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    sample.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
                    sample.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    var heading = new StackPanel { Spacing = 4 };
                    heading.Children.Add(new TextBlock { Text = "Alex Morgan", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    var linked = new TextBlock { Text = "4 linked conversations", FontSize = 12, Opacity = .7 };
                    ToolTipService.SetToolTip(linked, "Google Messages · Messenger · Instagram · Google Voice");
                    heading.Children.Add(linked);
                    sample.Children.Add(heading);
                    var history = new StackPanel { Spacing = 8, Margin = new Thickness(0, 16, 0, 12) };
                    var networks = new[] { "Google Messages", "Messenger", "Instagram", "Google Voice" };
                    var bodies = new[] { "The photos are ready for tomorrow.", "Great, I'll take a look this evening.", "I sent one more over here.", "Missed call" };
                    var now = new DateTimeOffset(2026, 9, 21, 16, 0, 0, TimeSpan.Zero);
                    ChatMessage? previous = null;
                    var bubbles = new List<MessageBubble>();
                    MessageItemViewModel? detailsRow = null;
                    for (var i = 0; i < networks.Length; i++)
                    {
                        var message = new ChatMessage("same-id", "synthetic:" + i, "person", "Alex", now.AddMinutes(i * 5), i.ToString(), bodies[i], i == 3 ? "system" : "text",
                            i == 1, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
                        var chat = new ChatSummary(message.ChatId, "synthetic", "Alex", networks[i], "single", now, 0, false, false, false, false, null,
                            message, [], null, null, ChatCapabilities.Unknown, [], 1);
                        var row = new MessageItemViewModel(message, previous, chat, new Dictionary<string, ChatMessage>(), showService: true);
                        var bubble = new MessageBubble { DataContext = row };
                        history.Children.Add(bubble);
                        if (i < 3) bubbles.Add(bubble);
                        detailsRow ??= row;
                        previous = message;
                    }
                    Grid.SetRow(history, 1); sample.Children.Add(history);
                    var compose = new Grid { ColumnSpacing = 2 };
                    compose.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    compose.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    var editor = new TextBox { PlaceholderText = "Instagram", IsReadOnly = true, MinWidth = 0, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                    var routes = new SendingServicePicker();
                    var members = networks.Select((n, i) => new ConversationMember("synthetic:" + i, n + " · Alex Morgan", n)).ToArray();
                    routes.Update(members, members[2].Id, true);
                    var chosen = "";
                    routes.RouteSelected += (_, member) => { chosen = member.Id; editor.PlaceholderText = member.DisplayRoute; routes.Update(members, member.Id, true); };
                    compose.Children.Add(editor); Grid.SetColumn(routes, 1); compose.Children.Add(routes);
                    var surface = new Border { Child = compose, CornerRadius = new CornerRadius(8), Padding = new Thickness(4),
                        Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 39, 39, 39) : Windows.UI.Color.FromArgb(255, 239, 239, 239)) };
                    Grid.SetRow(surface, 2); sample.Children.Add(surface);
                    root.Children.Clear(); root.Children.Add(sample);
                    await Task.Delay(150); root.UpdateLayout();
                    if (routes.ActualWidth > width || routes.ActualHeight < 32 || history.ActualHeight < 100)
                        throw new InvalidOperationException("Merged controls did not lay out within the viewport.");
                    foreach (var bubble in bubbles) await bubble.VerifyHoverReachabilityAsync();
                    await SaveAsync(sample, $"merged-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    if (!routes.OpenChoices()) throw new InvalidOperationException("Sending choices did not open.");
                    await Task.Delay(100); root.UpdateLayout();
                    var choices = (StackPanel)routes.ProbeChoices!;
                    // Each route row: the service's 20 px mark, at a menu's 32 px row unless a second line tells twins apart.
                    var routeRows = choices.Children.OfType<Button>().Where(button => button.Content is Grid).ToArray();
                    var routeMarks = routeRows.Select(button => ((Grid)button.Content).Children.OfType<FrameworkElement>()
                        .FirstOrDefault(child => Grid.GetColumn(child) == 0)).ToArray();
                    if (routeRows.Length != members.Length || routeMarks.Any(mark => mark is null || Math.Abs(mark.ActualWidth - 20) > .5 || Math.Abs(mark.ActualHeight - 20) > .5))
                        throw new InvalidOperationException("Sending-menu rows did not each show a 20 px service mark.");
                    var oneLine = routeRows.Where(button => ((Grid)button.Content).Children.OfType<StackPanel>().First().Children.Count == 1).ToArray();
                    if (oneLine.Any(button => Math.Abs(button.ActualHeight - 32) > .5))
                        throw new InvalidOperationException($"A one-line sending-menu row was {oneLine.Max(button => button.ActualHeight):0.#} px, not 32.");
                    if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(routes.XamlRoot) is not Button focusedChoice ||
                        !choices.Children.Contains(focusedChoice))
                        throw new InvalidOperationException("Sending choices did not receive keyboard focus.");
                    var choice = choices.Children.OfType<Button>().First();
                    VisualStateManager.GoToState(choice, "PointerOver", false);
                    await Task.Delay(40);
                    // Flatten the otherwise transparent content against the menu surface for readable exported PNGs.
                    choices.Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 43, 43, 43) : Windows.UI.Color.FromArgb(255, 249, 249, 249));
                    await SaveAsync(choices, $"merged-menu-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    choices.Background = null;
                    // The menu is light-dismiss: the probe window losing activation while the PC is in use closes it, and its
                    // rows' hints with it, so a hint begun then could never open, even with a 2.5 s wait. Open
                    // again once, said in the report; a second loss still fails, saying why.
                    var reopened = 0;
                    async Task<DelayedToolTip> LiveHint()
                    {
                        if (routes.ProbeChoices?.IsLoaded != true)
                        {
                            if (reopened++ > 0 || !routes.OpenChoices())
                                throw new InvalidOperationException("The delayed service tooltip did not open (menu open=False twice: focus taken).");
                            report.AppendLine($"NOTE sending menu closed before its tooltip check and was opened again theme={theme} width={width:0}");
                            await Task.Delay(100); root.UpdateLayout();
                        }
                        return routes.ProbeHint!;
                    }
                    var hint = await LiveHint(); hint.Cancel();
                    hint.Begin(); await Task.Delay(200);
                    if (hint.IsOpen) throw new InvalidOperationException("The service tooltip opened too soon.");
                    hint.Cancel(); await Task.Delay(900);
                    if (hint.IsOpen) throw new InvalidOperationException("Leaving a menu row did not cancel its tooltip.");
                    // Its timer is a second; the check allows for a busy thread (a 1.1 s allowance failed now and then).
                    hint = await LiveHint();
                    hint.Begin();
                    for (var waited = 0; waited < 2500 && !hint.IsOpen; waited += 50) await Task.Delay(50);
                    if (!hint.IsOpen) throw new InvalidOperationException($"The delayed service tooltip did not open (menu open={routes.ProbeChoices?.IsLoaded}, last cancel={hint.ProbeLastCancel}).");
                    choice = ((StackPanel)routes.ProbeChoices!).Children.OfType<Button>().First();
                    hint.Cancel();
                    var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(choice);
                    ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                    await Task.Delay(50);
                    if (chosen != members[0].Id) throw new InvalidOperationException("The selected service was not reported.");
                    routes.Update(members, chosen, false);
                    if (routes.OpenChoices()) throw new InvalidOperationException("A reply allowed switching its source.");
                    report.AppendLine($"PASS native merged header, stable hover controls and source picker theme={theme} width={width:0}");
                    var details = MessageDetailsView.Create(MessageDetails.Create(detailsRow!.Message, detailsRow.SourceChat, "Synthetic account"), 620);
                    var detailsSurface = new Border { Width = width, Padding = new Thickness(20), Child = details, RequestedTheme = theme,
                        Background = sample.Background, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    root.Children.Clear(); root.Children.Add(detailsSurface); await Task.Delay(50); root.UpdateLayout();
                    await SaveAsync(detailsSurface, $"merged-details-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    report.AppendLine($"PASS native message details theme={theme} width={width:0}");

                    var refusedMedia = new RefusedMedia();
                    var instagramCard = new AttachmentImage(refusedMedia,
                        new("A synthetic garden reel", "img", null, null, false, false, false,
                            Link: "https://www.instagram.com/reel/synthetic/", Description: "A short caption supplied by the service."));
                    var cardSurface = new Border { Width = width, Padding = new Thickness(18), Child = instagramCard,
                        RequestedTheme = theme, Background = sample.Background, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    root.Children.Clear(); root.Children.Add(cardSurface);
                    await Task.Delay(100); root.UpdateLayout();
                    if (refusedMedia.Reads != 0 || instagramCard.ActualHeight < 40 || instagramCard.ActualWidth > width)
                        throw new InvalidOperationException("A shared Instagram card without a thumbnail attempted media access or failed layout.");
                    await SaveAsync(cardSurface, $"instagram-share-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    report.AppendLine($"PASS native Instagram share without thumbnail or media access theme={theme} width={width:0}");

                    // The merge picker adding to a merged conversation: suggestions first, nothing checked, Add off until
                    // one is and off again past the room left.
                    var anchorChat = new ChatSummary("synthetic:anchor", "synthetic", "Alex Morgan", "Google Messages", "single", now, 0, false, false, false,
                        false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic:alex", "Alex Morgan")], 1);
                    ChatSummary Candidate(string id, string name, string network) =>
                        anchorChat with { Id = id, Title = name, Network = network, AccountId = network, Participants = [new(id + ":person", name)] };
                    var pickerCandidates = new[] { Candidate("synthetic:c1", "Alexander Morgan", "Instagram"), Candidate("synthetic:c2", "Alex Morgan", "Messenger"),
                        Candidate("synthetic:c3", "Jordan Lee", "Messenger"), Candidate("synthetic:c4", "Sam Rivera", "Google Voice") };
                    var pickerSuggestions = MergeSuggestions.Find([anchorChat], pickerCandidates);
                    var picker = new MergePickerContent("Add more chats with the same person to this history on this PC. Replies keep their original service.",
                        "Adding to Alex Morgan", [anchorChat], pickerCandidates, pickerSuggestions, chat => chat.Network + " · " + chat.Title, chat => chat.Network, 2, null);
                    var pickerSurface = new Border { Width = width, Padding = new Thickness(18), Child = picker, RequestedTheme = theme, Background = sample.Background,
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    root.Children.Clear(); root.Children.Add(pickerSurface);
                    await Task.Delay(100); root.UpdateLayout();
                    if (pickerSuggestions.Count != 2 || picker.SuggestedCount != 2 || picker.Boxes.Count != 4 || picker.Boxes.Any(box => box.IsChecked != false) ||
                        picker.IsValid || picker.TitleBox is not null || picker.ActualWidth > width || picker.Boxes.Any(box => box.ActualHeight < 20))
                        throw new InvalidOperationException("The merge picker started with a choice made, lost a suggestion or did not lay out.");
                    await SaveAsync(pickerSurface, $"merge-picker-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    picker.Boxes[0].IsChecked = true;
                    if (!picker.IsValid) throw new InvalidOperationException("Checking a suggestion did not allow adding it.");
                    picker.Boxes[1].IsChecked = true; picker.Boxes[2].IsChecked = true;
                    if (picker.IsValid) throw new InvalidOperationException("The merge picker allowed more conversations than the merge has room for.");
                    var merging = new MergePickerContent("Combine existing chats with the same person into one history on this PC.", "Starting with Alex Morgan",
                        [anchorChat], pickerCandidates, pickerSuggestions, chat => chat.Network + " · " + chat.Title, chat => chat.Network, 7, "Alex Morgan");
                    var mergingSurface = new Border { Width = width, Padding = new Thickness(18), Child = merging, RequestedTheme = theme,
                        Background = sample.Background, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    root.Children.Clear(); root.Children.Add(mergingSurface);
                    await Task.Delay(50); root.UpdateLayout();
                    merging.Boxes[3].IsChecked = true;
                    var named = merging.IsValid;
                    merging.TitleBox!.Text = " ";
                    if (!named || merging.IsValid || merging.OtherChosen != 1 || merging.SuggestedChosen != 0)
                        throw new InvalidOperationException("The merge picker's name or choice rule did not hold.");
                    report.AppendLine($"PASS native merge picker with suggestions, nothing pre-checked theme={theme} width={width:0}");
                    merging.TitleBox.Text = "Custom history";
                    merging.Filter.Text = "old";
                    var selectedId = merging.Selected.Single().Id;
                    var oldChat = Candidate("synthetic:old", "Alex Morgan (old)", "Google Messages") with { LastActivity = now.AddYears(-10), IsArchived = true };
                    var expanded = pickerCandidates.Append(oldChat).ToArray();
                    var gate = new TaskCompletionSource();
                    var canLoad = true; var loads = 0;
                    var older = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(async () => { loads++; await gate.Task; canLoad = false; }, () => canLoad);
                    merging.EnableOlderLoading(older, () => (expanded, MergeSuggestions.Find([anchorChat], expanded), null));
                    var loading = merging.LoadOlderAsync();
                    await merging.LoadOlderAsync(); // A second click cannot issue another read.
                    if (loads != 1 || merging.OlderButton.IsEnabled) throw new InvalidOperationException("Older merge choices loaded twice or remained enabled during loading.");
                    gate.SetResult(); await loading;
                    await Task.Delay(100);
                    root.UpdateLayout();
                    if (merging.Selected.Single().Id != selectedId || merging.TitleBox.Text != "Custom history" || merging.Filter.Text != "old" ||
                        merging.Boxes.Count != 5 || merging.Boxes.Count(b => b.Visibility == Visibility.Visible) != 1 || merging.OlderButton.IsEnabled || !merging.IsValid)
                        throw new InvalidOperationException("Older merge choices lost a selection, name or filter, did not appear, or did not stop at exhaustion.");
                    await SaveAsync(mergingSurface, $"merge-older-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
                    report.AppendLine($"PASS native merge picker loads old archived choices, retains selection/name/filter, prevents duplicate reads and stops at exhaustion theme={theme} width={width:0}");
                    merging.Dispose();

                    using var abandoned = new MergePickerContent("Combine existing chats on this PC.", "Starting with Alex Morgan", [anchorChat], pickerCandidates,
                        pickerSuggestions, chat => chat.Network, chat => chat.Network, 7, "Alex Morgan");
                    var abandonedGate = new TaskCompletionSource(); var callbacks = 0;
                    abandoned.EnableOlderLoading(new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => abandonedGate.Task),
                        () => { callbacks++; return (expanded, [], null); });
                    var abandonedLoad = abandoned.LoadOlderAsync(); abandoned.Dispose(); abandonedGate.SetResult(); await abandonedLoad;
                    if (callbacks != 0 || abandoned.Boxes.Count != 4) throw new InvalidOperationException("A closed merge picker applied a late read.");
                    report.AppendLine($"PASS closed merge picker ignores a late older-conversation load theme={theme} width={width:0}");
                    await CheckPhoneCautionAsync(root, anchorChat, theme, width, sample.Background, report);
                    await CheckJoinPickerAsync(root, anchorChat, theme, width, sample.Background, report);
                }
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                    await CheckDropMembersAsync(root, theme, composer, outbox, backend, tokens, report);
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                    await CheckSourceFilterAsync(root, theme, composer, outbox, backend, tokens, report);
                await CheckPinnedRouteLabelAsync(root, ElementTheme.Dark, composer, outbox, backend, tokens, report);
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                    await CheckRouteAskAsync(root, theme, composer, outbox, backend, tokens, report);
                });
                await Part("instagram", () => InstagramCardLayoutProbeChecks.RunAsync(root, report));
                await Part("pindrop", () => PinnedDropLayoutProbeChecks.RunAsync(root, report));
                await Part("labels", () => LabelLayoutProbeChecks.RunAsync(root, report));
                await Part("switcher", () => RecentSwitcherProbeChecks.RunAsync(root, report));
                await Part("startup", () => StartupConversationLayoutProbeChecks.RunAsync(root, report));
                await Part("saved", () => SavedMessagesLayoutProbeChecks.RunAsync(root, report));
                await Part("search", () => SearchLayoutProbeChecks.RunAsync(root, report));
                await Part("links", () => SharedLinksLayoutProbeChecks.RunAsync(root, window, report));
                await Part("cards", () => AttachmentCardProbeChecks.RunAsync(root, report));
                await Part("colours", () => BubbleColourProbeChecks.RunAsync(root, report));
                await Part("stream", () => HermesStreamProbeChecks.RunAsync(root, report));
                await Part("hovertime", () => HoverTimeProbeChecks.RunAsync(root, report));
                await Part("rows", () => ChatRowProbeChecks.RunAsync(root, report));
                await Part("loading", () => StartupDotProbeChecks.RunAsync(root, report));
                if (ran == 0) { Environment.ExitCode = 1; report.AppendLine($"FAIL no part named {string.Join(",", only)}: merged, instagram, pindrop, labels, switcher, startup, saved, search, links, cards, colours, stream, hovertime, rows, loading"); }
            }
            catch (Exception error) { Environment.ExitCode = 1; report.AppendLine(error.ToString()); }
            finally
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "merged-layout-probe-result.txt"), report.ToString());
                window.Close(); outbox.Dispose(); composer.Dispose(); Exit();
            }
        };
        window.Activate();
    }
    // Different numbers put one caution line in the hint's place. Nothing shows before a box is checked, nor for the same
    // number written another way or a service with no number, and neither the list nor the footer moves when it shows.
    private static async Task CheckPhoneCautionAsync(Grid root, ChatSummary anchorChat, ElementTheme theme, double width, Brush? background,
        System.Text.StringBuilder report)
    {
        var anchor = anchorChat with { Participants = [new("synthetic:alex", "Alex Morgan", Phone: "+1 (555) 010-1234"),
            new("synthetic:me", "Me", IsSelf: true, Phone: "+1 555 010 9999")] };
        ChatSummary Numbered(string id, string network, string? phone) => anchorChat with { Id = id, Network = network, AccountId = network,
            Participants = [new(id + ":person", "Alex Morgan", Phone: phone)] };
        var candidates = new[] { Numbered("synthetic:same-number", "Google Voice", "5550101234"), Numbered("synthetic:no-number", "Messenger", null),
            Numbered("synthetic:other-number", "Google Voice", "(555) 010-4321") };
        var picker = new MergePickerContent("Combine existing chats with the same person into one history on this PC.", "Starting with Alex Morgan",
            [anchor], candidates, [], chat => chat.Network + " · " + chat.Title, chat => chat.Network, 7, "Alex Morgan");
        var surface = new Border { Width = width, Padding = new Thickness(18), Child = picker, RequestedTheme = theme, Background = background,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Clear(); root.Children.Add(surface);
        await Task.Delay(80);
        (double ListY, double Footer) Measure()
        {
            root.UpdateLayout();
            return (picker.List.TransformToVisual(picker).TransformPoint(new(0, 0)).Y, picker.Footer.ActualHeight);
        }
        var before = Measure();
        if (picker.CautionShown || before.Footer < 10) throw new InvalidOperationException("The phone caution showed before anything was chosen, or the hint did not lay out.");
        picker.Boxes[0].IsChecked = true; picker.Boxes[1].IsChecked = true;
        if (picker.CautionShown) throw new InvalidOperationException("The phone caution showed for the same number written another way, or for a service with no number.");
        picker.Boxes[2].IsChecked = true;
        await Task.Delay(50);
        var after = Measure();
        if (!picker.CautionShown || Math.Abs(after.ListY - before.ListY) > .5 || Math.Abs(after.Footer - before.Footer) > .5)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"The phone caution did not show, or moved the list or the footer: list y {before.ListY:F2} -> {after.ListY:F2}, footer {before.Footer:F2} -> {after.Footer:F2}."));
        await SaveAsync(surface, $"merge-caution-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
        picker.Boxes[2].IsChecked = false;
        if (picker.CautionShown) throw new InvalidOperationException("Unchecking the different number left the phone caution showing.");
        report.AppendLine($"PASS native merge picker phone caution takes the hint's slot, list and footer unmoved theme={theme} width={width:0}");
    }

    // A plain conversation's Merge listing the merged conversations it could join (MergeJoins): the one whose
    // member looks like it suggested first, another under its own heading, both found by a member's name. Choosing one is a
    // join that keeps the merge's name, so the name box goes off; past its room, or with a second merged one, nothing can be
    // done. Nothing is merged: the picker is drawn without a dialog.
    private static async Task CheckJoinPickerAsync(Grid root, ChatSummary anchorChat, ElementTheme theme, double width, Brush? background,
        System.Text.StringBuilder report)
    {
        ChatSummary Member(string id, string name, string network) => anchorChat with { Id = id, Title = name, Network = network, AccountId = network,
            Participants = [new(id + ":person", name)] };
        ChatSummary Row(string id, string name) => anchorChat with { Id = id, Title = name, Network = "Merged", AccountId = "local", Participants = [] };
        var alike = new MergeJoins.Target(Row("merged:synthetic-alex", "Alex"),
            [Member("synthetic:m1", "Alex Morgan", "Messenger"), Member("synthetic:m2", "alex.morgan", "Instagram")], 1);
        var other = new MergeJoins.Target(Row("merged:synthetic-jordan", "Jordan"),
            [Member("synthetic:m3", "Jordan Lee", "Messenger"), Member("synthetic:m4", "Jordan", "Instagram")], 6);
        var candidates = new[] { Member("synthetic:c5", "Sam Rivera", "Google Voice"), Member("synthetic:c6", "Alex Morgan", "Instagram") };
        var picker = new MergePickerContent("Combine existing chats with the same person into one history on this PC.", "Starting with Alex Morgan",
            [anchorChat], candidates, MergeSuggestions.Find([anchorChat], candidates), chat => chat.Network + " · " + chat.Title, chat => chat.Network, 7, "Alex Morgan",
            joinable: [alike, other]);
        var surface = new Border { Width = width, Padding = new Thickness(18), Child = picker, RequestedTheme = theme, Background = background,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Clear(); root.Children.Add(surface);
        await Task.Delay(80); root.UpdateLayout();
        // Suggested: the merged Alex, then the plain Alex; Merged conversations: Jordan; All conversations: Sam.
        var boxes = picker.Boxes;
        if (picker.JoinCount != 2 || picker.SuggestedCount != 2 || boxes.Count != 4 || boxes.Any(box => box.IsChecked != false) || picker.IsValid ||
            picker.ActualWidth > width || boxes.Any(box => box.ActualHeight < 20))
            throw new InvalidOperationException($"The merge picker did not list two merged conversations to join, or did not lay out (joins={picker.JoinCount} suggested={picker.SuggestedCount} rows={boxes.Count}).");
        await SaveAsync(surface, $"merge-join-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
        boxes[0].IsChecked = true;
        picker.TitleBox!.Text = " ";
        if (!picker.IsValid || !picker.JoinChosen || picker.TitleBox.IsEnabled || picker.Choice is not { JoinId: "merged:synthetic-alex" } joined ||
            joined.Additions.Count != 1 || joined.Additions[0].Id != anchorChat.Id)
            throw new InvalidOperationException("Choosing a merged conversation was not a join of the starting conversation that keeps the merge's name.");
        picker.TitleBox.Text = "Alex Morgan";
        boxes[1].IsChecked = true;
        if (picker.IsValid) throw new InvalidOperationException("The merge picker allowed more conversations than the merged conversation has room for.");
        boxes[1].IsChecked = false; boxes[2].IsChecked = true;
        if (picker.IsValid) throw new InvalidOperationException("The merge picker allowed joining two merged conversations.");
        boxes[0].IsChecked = false; boxes[1].IsChecked = true;
        if (!picker.IsValid || picker.Choice is not { JoinId: "merged:synthetic-jordan" } withPlain || withPlain.Additions.Count != 2)
            throw new InvalidOperationException("A merged conversation with room did not take the starting conversation and a plain one chosen with it.");
        boxes[1].IsChecked = false; boxes[2].IsChecked = false; boxes[3].IsChecked = true;
        if (!picker.IsValid || picker.JoinChosen || !picker.TitleBox.IsEnabled || picker.Choice is not { JoinId: null })
            throw new InvalidOperationException("A plain choice after a merged one was not a new merge with its name box back on.");
        boxes[3].IsChecked = false;
        // TextBox raises TextChanged after the text is set, on a later turn, and the filter applies there: read at once, every
        // row is still shown. Waited for, with a deadline.
        picker.Filter.Text = "alex.morgan";
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.ElapsedMilliseconds < 2000 && boxes.Count(box => box.Visibility == Visibility.Visible) == boxes.Count;)
        { await Task.Delay(20); root.UpdateLayout(); }
        var shown = boxes.Where(box => box.Visibility == Visibility.Visible).Select(box => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(box)).ToArray();
        if (shown.Length != 1 || boxes[0].Visibility != Visibility.Visible)
            throw new InvalidOperationException($"Filtering by a member's name did not find only the merged conversation holding it: shown [{string.Join("; ", shown)}] of {boxes.Count}.");
        picker.Filter.Text = "";
        picker.Dispose();
        report.AppendLine($"PASS native merge picker offers merged conversations to join, suggested by their members, found by a member's name, within their room theme={theme} width={width:0}");
    }

    // A conversation removed from an open merged conversation, drawn by the real conversation view: its rows go, the newest
    // row (a member that stays) keeps its place, and paging on never asks the conversation that left. Synthetic history;
    // the view is never made active, so nothing is marked read, and nothing is sent.
    private static async Task CheckDropMembersAsync(Grid root, ElementTheme theme, ComposerViewModel composer, Outbox outbox, SafeBackend backend,
        Tokens tokens, System.Text.StringBuilder report)
    {
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var source = new DropSource();
        var id = await merges.MergeAsync("Generated linked conversation", source.Chats);
        var reader = new MergedChatReader(source, merges);
        var cache = new ConversationCache();
        var transfers = new MessageLink.App.Services.AttachmentTransfers(new AttachmentCardProbeChecks.Files(), tokens, outbox, backend);
        using var history = new ConversationViewModel(reader, cache, merges: merges) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(reader));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
        {
            Width = 620, Height = 560, RequestedTheme = theme,
            Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250))
        };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await Task.Delay(60); root.UpdateLayout();
            view.BeginConversationSwitch();
            await history.OpenAsync(merges.Summary(id));
            await Until(() => history.Messages.Count > 0 && !history.IsBusy && !view.ProbeHistoryHidden);
            // Past the conversation's entrance slide, so what is measured is the removal alone.
            await Task.Delay(400); root.UpdateLayout();
            var list = (ListView)view.FindName("MessageList");
            var newest = history.Messages[^1];
            if (newest.Message.ChatId == DropSource.Leaving || !history.Messages.Any(m => m.Message.ChatId == DropSource.Leaving) || !history.HasMore)
                throw new InvalidOperationException("The synthetic merged history did not open with the leaving conversation's rows and more to page.");
            var before = Top(list, newest, view);
            var removed = (await merges.RemoveMemberAsync(id, DropSource.Leaving)).ToHashSet(StringComparer.Ordinal);
            cache.Remove(id);
            var reads = source.Reads.Count;
            history.DropMembers(removed);
            await Task.Delay(60); root.UpdateLayout();
            var droppedAt = Top(list, newest, view);
            var drawnAfterDrop = Drawn(list);
            await history.ReloadMembershipAsync();
            await Task.Delay(200); root.UpdateLayout();
            var reloadedAt = Top(list, history.Messages[^1], view);
            var drawnAfterReload = Drawn(list);
            if (!removed.SetEquals([DropSource.Leaving]) || history.Messages.Any(m => removed.Contains(m.Message.ChatId)) ||
                drawnAfterDrop.Any(removed.Contains) || drawnAfterReload.Any(removed.Contains) || drawnAfterDrop.Length == 0)
                throw new InvalidOperationException("A removed conversation's rows stayed drawn, or nothing was drawn.");
            if (Math.Abs(droppedAt - before) > .5 || Math.Abs(reloadedAt - before) > .5)
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Removing a member moved the newest row: y {before:F2} -> {droppedAt:F2} after the removal, {reloadedAt:F2} after the reload."));
            while (history.HasMore) await history.LoadOlderCommand.ExecuteAsync(null);
            if (source.Reads.Skip(reads).Contains(DropSource.Leaving) || view.IsWindowActive || history.Messages.Any(m => removed.Contains(m.Message.ChatId)))
                throw new InvalidOperationException("Paging after the removal read the conversation that left, or the view became able to mark read.");
            await SaveAsync(view, $"merge-remove-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS native merged conversation drops a removed member's rows, keeps the newest row in place and pages without it theme={theme}");
        }
        finally { view.Close(); root.Children.Clear(); await Task.Delay(40); }

        static double Top(ListView list, object item, FrameworkElement relative) =>
            list.ContainerFromItem(item) is FrameworkElement row ? row.TransformToVisual(relative).TransformPoint(new(0, 0)).Y : double.NaN;
        static string[] Drawn(ListView list) => RealizedRows.Of(list).Where(item => item.Visibility == Visibility.Visible)
            .Select(item => item.Content).OfType<MessageItemViewModel>().Select(row => row.Message.ChatId).ToArray();
        static async Task Until(Func<bool> condition)
        {
            for (var waited = 0; !condition() && waited < 3000; waited += 15) await Task.Delay(15);
            if (!condition()) throw new InvalidOperationException("The synthetic merged history did not settle in time.");
        }
    }

    // Showing one service of an open merged conversation, drawn by the real conversation view: at every frame drawn
    // from the switch until it has settled, the newest row shown sits where the newest row sat before — in both
    // directions — the history is never covered, and only the chosen service's rows are drawn. Nothing is read to switch;
    // paging on reads that service's rows to the end. The newest row of all is Instagram's and the one shown is Messenger's,
    // so the row at the bottom really changes. The view is never made active, so nothing is marked read; nothing is sent.
    private static async Task CheckSourceFilterAsync(Grid root, ElementTheme theme, ComposerViewModel composer, Outbox outbox, SafeBackend backend,
        Tokens tokens, System.Text.StringBuilder report)
    {
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var source = new DropSource();
        var id = await merges.MergeAsync("Generated linked conversation", source.Chats);
        var reader = new MergedChatReader(source, merges);
        var transfers = new MessageLink.App.Services.AttachmentTransfers(new AttachmentCardProbeChecks.Files(), tokens, outbox, backend);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: merges) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(reader));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
        {
            Width = 620, Height = 560, RequestedTheme = theme,
            Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250))
        };
        root.Children.Clear(); root.Children.Add(view);
        ListView? list = null;
        var step = "";
        var samples = new List<(string Step, double Bottom, bool Hidden, string[] Drawn, bool Adjusting)>();
        void Sample(object? sender, Microsoft.UI.Xaml.Media.RenderedEventArgs args)
        {
            // A frame drawn with no rows at all is a misplaced newest row too: a switch never empties the history.
            if (step.Length > 0 && list is not null)
                samples.Add((step, history.Messages.Count > 0 ? Bottom(list, history.Messages[^1], view) : double.NaN, view.ProbeHistoryHidden, Drawn(list), view.ProbeAdjustingScroll));
        }
        try
        {
            await Task.Delay(60); root.UpdateLayout();
            view.BeginConversationSwitch();
            await history.OpenAsync(merges.Summary(id));
            await Until(() => history.Messages.Count > 0 && !history.IsBusy && !view.ProbeHistoryHidden);
            // Past the conversation's entrance slide, so what is measured is the switch alone.
            await Task.Delay(400); root.UpdateLayout();
            list = (ListView)view.FindName("MessageList");
            var messenger = ConversationViewModel.SourceKey(source.Chats[1]);
            var route = history.SendChatId;
            var before = Bottom(list, history.Messages[^1], view);
            if (history.Messages[^1].Message.ChatId == DropSource.Leaving || double.IsNaN(before) || !history.HasSourceChoices ||
                // Enough to fill the view: a merge's newest page ends where a service runs out (about 16 Messenger rows here).
                history.Messages.Count(m => m.Message.ChatId == DropSource.Leaving) < 12)
                throw new InvalidOperationException("The synthetic merged history did not open with another service's row newest and enough Messenger rows.");
            var reads = source.Reads.Count;
            // At every frame drawn, as it was drawn. Not at every layout pass: a pass the bottom anchor corrects before the frame
            // is drawn showed the history at its top, offset 0 with the newest row not realized, and three more passes put it
            // back before the frame (light theme). Nor at Rendering, which comes before its frame's layout.
            CompositionTarget.Rendered += Sample;
            foreach (var (name, key) in new[] { ("one", messenger), ("all", (string?)null) })
            {
                step = name;
                view.ChooseSource(key);
                for (var waited = 0; waited < 400; waited += 20) await Task.Delay(20);
                step = "";
                var mine = samples.Where(s => s.Step == name).ToArray();
                var moved = mine.Where(s => double.IsNaN(s.Bottom) || Math.Abs(s.Bottom - before) > .5).ToArray();
                if (history.SourceFilter != key || mine.Length == 0 || moved.Length > 0 || mine.Any(s => s.Hidden))
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"Switching to {name} moved the newest row or covered the history: y {before:F2} -> {string.Join(", ", moved.Take(6).Select(s => s.Bottom.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))} ({mine.Length} frames, hidden={mine.Any(s => s.Hidden)}, adjusting={string.Join(",", moved.Take(6).Select(s => s.Adjusting))})."));
                if (key is not null && (history.Messages.Any(m => m.Message.ChatId != DropSource.Leaving) || mine.Any(s => s.Drawn.Any(chat => chat != DropSource.Leaving))))
                    throw new InvalidOperationException($"Showing Messenger alone still drew another service's rows: model={history.Messages.Count(m => m.Message.ChatId != DropSource.Leaving)} of {history.Messages.Count}, frames={mine.Count(s => s.Drawn.Any(chat => chat != DropSource.Leaving))} of {mine.Length}, first={string.Join('|', mine.FirstOrDefault(s => s.Drawn.Any(chat => chat != DropSource.Leaving)).Drawn ?? [])}");
                if (key is null && !history.Messages.Any(m => m.Message.ChatId != DropSource.Leaving))
                    throw new InvalidOperationException("Showing all services again did not bring the other rows back.");
                if (source.Reads.Count != reads || history.SendChatId != route)
                    throw new InvalidOperationException("Switching what the history shows read a service or changed the sending route.");
                await SaveAsync(view, $"merged-show-{name}-{theme.ToString().ToLowerInvariant()}.png");
            }
            CompositionTarget.Rendered -= Sample;
            view.ChooseSource(messenger);
            await Task.Delay(100);
            while (history.HasMore) await history.LoadOlderCommand.ExecuteAsync(null);
            await Task.Delay(100); root.UpdateLayout();
            if (history.Messages.Count != 40 || history.Messages.Any(m => m.Message.ChatId != DropSource.Leaving) || source.Reads.Count == reads ||
                view.IsWindowActive || history.SendChatId != route)
                throw new InvalidOperationException("Paging while showing Messenger alone did not reach its first row, drew another service, or became able to mark read.");
            report.AppendLine($"PASS native merged history shows one service and all again with the newest row in place, uncovered, and pages on theme={theme}");
        }
        finally
        {
            CompositionTarget.Rendered -= Sample;
            view.Close(); root.Children.Clear(); await Task.Delay(40);
        }
    }

    // "Always send with Messenger": the composer names the pinned route, wearing its pin, at every layout pass and frame from
    // the moment the conversation is opened, never another service first and never nothing. Nothing is sent or typed.
    private static async Task CheckPinnedRouteLabelAsync(Grid root, ElementTheme theme, ComposerViewModel composer, Outbox outbox, SafeBackend backend,
        Tokens tokens, System.Text.StringBuilder report)
    {
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var source = new DropSource();
        var id = await merges.MergeAsync("Generated linked conversation", source.Chats);
        await merges.PinSendingRouteAsync(id, DropSource.Leaving);
        var reader = new MergedChatReader(source, merges);
        var transfers = new MessageLink.App.Services.AttachmentTransfers(new AttachmentCardProbeChecks.Files(), tokens, outbox, backend);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: merges) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(reader));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
        {
            Width = 620, Height = 560, RequestedTheme = theme,
            Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250))
        };
        root.Children.Clear(); root.Children.Add(view);
        SendingServicePicker picker = null!; TextBox box = null!;
        var sampling = false;
        var samples = new List<(bool Pin, string Placeholder, string? Route)>();
        void Sample(object? sender, object args) { if (sampling) samples.Add((picker.ProbePinShown, box.PlaceholderText, history.SendChatId)); }
        try
        {
            await Task.Delay(60); root.UpdateLayout();
            // Looked up once the view has laid out: the composer's named parts are not found before its first layout pass.
            picker = (SendingServicePicker?)view.FindName("ServicePicker") ?? throw new InvalidOperationException("The composer has no ServicePicker.");
            box = (TextBox?)view.FindName("ComposeBox") ?? throw new InvalidOperationException("The composer has no ComposeBox.");
            CompositionTarget.Rendering += Sample; view.LayoutUpdated += Sample;
            view.BeginConversationSwitch();
            var opening = history.OpenAsync(merges.Summary(id));
            sampling = true; Sample(null, EventArgs.Empty);
            await opening;
            await Until(() => history.Messages.Count > 0 && !history.IsBusy && !view.ProbeHistoryHidden);
            await Task.Delay(400); root.UpdateLayout();
            sampling = false;
            var wrong = samples.Where(s => !s.Pin || s.Route != DropSource.Leaving || !s.Placeholder.StartsWith("Messenger", StringComparison.Ordinal)).ToArray();
            if (samples.Count < 2 || wrong.Length > 0)
                throw new InvalidOperationException($"The composer did not name the pinned route from the first frame: {wrong.Length} of {samples.Count} samples " +
                    $"(first: pin={wrong.FirstOrDefault().Pin} placeholder=\"{wrong.FirstOrDefault().Placeholder}\").");
            if (!(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(picker) ?? "").StartsWith("Always sends with Messenger", StringComparison.Ordinal) ||
                !history.Members.Single(m => m.Id == DropSource.Leaving).IsPinned || history.Members.Count(m => m.IsPinned) != 1)
                throw new InvalidOperationException("The route picker did not say the pinned route is always used.");
            // The picker offers the kept choice, checked, when the composer can choose a route here.
            if (picker.OpenChoices())
            {
                await Task.Delay(80);
                if (picker.ProbePinChoice is not { IsChecked: true } keep || (keep.Content as TextBlock)?.Text.StartsWith("Always use for ", StringComparison.Ordinal) != true
                    || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(keep).StartsWith("Always send with Messenger to ", StringComparison.Ordinal) != true)
                    throw new InvalidOperationException("The route picker did not offer the kept route, checked.");
                await SaveAsync((FrameworkElement)picker.ProbeChoices!, $"merged-pinned-menu-{theme.ToString().ToLowerInvariant()}.png");
            }
            await SaveAsync(view, $"merged-pinned-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS native composer names a pinned route, with its pin, from the first frame of opening ({samples.Count} samples) theme={theme}");
        }
        finally
        {
            CompositionTarget.Rendering -= Sample; view.LayoutUpdated -= Sample;
            view.Close(); root.Children.Clear(); await Task.Delay(40);
        }
    }
    // Send's change-of-service card: the last message sent went by Instagram and Messenger is chosen, so Send asks first. The card sits in the
    // reply bar's place above the composer, whose row stays where it was; the picker is its arrows alone while words wait; Cancel leaves the words and
    // sends nothing, and Send runs what Send was asked to do. Nothing is sent: the probe's send is a counter.
    private static async Task CheckRouteAskAsync(Grid root, ElementTheme theme, ComposerViewModel composer, Outbox outbox, SafeBackend backend,
        Tokens tokens, System.Text.StringBuilder report)
    {
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var source = new DropSource();
        var id = await merges.MergeAsync("Generated linked conversation", source.Chats);
        var reader = new MergedChatReader(source, merges);
        var transfers = new MessageLink.App.Services.AttachmentTransfers(new AttachmentCardProbeChecks.Files(), tokens, outbox, backend);
        using var history = new ConversationViewModel(reader, new ConversationCache(), merges: merges) { LinkPreviewsEnabled = false };
        using var chats = new ChatListViewModel(new InboxState(reader));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
        {
            Width = 620, Height = 560, RequestedTheme = theme,
            Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 25, 25, 25) : Windows.UI.Color.FromArgb(255, 250, 250, 250))
        };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await history.OpenAsync(merges.Summary(id));
            await Until(() => history.Messages.Count > 0 && !history.IsBusy && !view.ProbeHistoryHidden);
            if (!history.SelectSendRoute(DropSource.Leaving)) throw new InvalidOperationException("The probe could not choose Messenger.");
            composer.Text = "Generated reply";
            await Task.Delay(100); root.UpdateLayout();
            var picker = (SendingServicePicker?)view.FindName("ServicePicker") ?? throw new InvalidOperationException("The composer has no ServicePicker.");
            var row = (FrameworkElement?)view.FindName("ComposeRow") ?? throw new InvalidOperationException("The composer has no ComposeRow.");
            var host = (FrameworkElement?)view.FindName("ComposerHost") ?? throw new InvalidOperationException("The composer has no ComposerHost.");
            double RowBottom() => row.TransformToVisual(view).TransformPoint(new(0, row.ActualHeight)).Y;
            var before = RowBottom();
            // Arrows alone, the emoji button's 32 px, while words wait to go.
            if (picker.ProbeLabelShown || Math.Abs(picker.ActualWidth - 32) > .5)
                throw new InvalidOperationException($"The route picker showed words or was not 32 px while typing (width {picker.ActualWidth:0.#}).");
            var sends = 0;
            Task Send() { sends++; return Task.CompletedTask; }
            if (!view.ProbeAskRoute(Send) || view.ProbeRouteAsk is not { Kind: RouteAskKind.Change } ask || ask.Route.Id != DropSource.Leaving)
                throw new InvalidOperationException("Send did not ask before changing from Instagram to Messenger.");
            await Task.Delay(100); root.UpdateLayout();
            var card = view.ProbeRouteAskCard;
            var cardBottom = card.TransformToVisual(view).TransformPoint(new(0, card.ActualHeight)).Y;
            var hostTop = host.TransformToVisual(view).TransformPoint(default).Y;
            if (card.Visibility != Visibility.Visible || card.ActualHeight < 40 || cardBottom > hostTop + .5 || card.ActualWidth > view.ActualWidth)
                throw new InvalidOperationException($"The change-of-service card was not laid out above the composer (height {card.ActualHeight:0.#}, bottom {cardBottom:0.#}, composer {hostTop:0.#}).");
            if (Math.Abs(RowBottom() - before) > .5)
                throw new InvalidOperationException($"The composer row moved when the card showed: {before:0.##} -> {RowBottom():0.##}.");
            if (view.ProbeRouteAskKeep.Visibility != Visibility.Visible || composer.Text != "Generated reply" || sends != 0)
                throw new InvalidOperationException("The card left out Always use, changed the words, or sent before it was answered.");
            await SaveAsync(view, $"merged-route-ask-{theme.ToString().ToLowerInvariant()}.png");
            view.ProbeCancelRouteAsk();
            await Task.Delay(50); root.UpdateLayout();
            if (card.Visibility != Visibility.Collapsed || composer.Text != "Generated reply" || sends != 0 || Math.Abs(RowBottom() - before) > .5)
                throw new InvalidOperationException("Cancel did not close the card with the words left as they were and nothing sent.");
            if (!view.ProbeAskRoute(Send)) throw new InvalidOperationException("Send did not ask again after Cancel.");
            await view.ProbeConfirmRouteAskAsync();
            if (sends != 1 || card.Visibility != Visibility.Collapsed || view.ProbeRouteAsk is not null)
                throw new InvalidOperationException("The card's Send did not send once and close.");
            report.AppendLine($"PASS native change-of-service card above the composer, row unmoved, arrows alone, Cancel keeps the words, Send sends once theme={theme}");
        }
        finally
        {
            composer.Text = "";
            view.Close(); root.Children.Clear(); await Task.Delay(40);
        }
    }
    private static double Bottom(ListView list, object item, FrameworkElement relative) =>
        list.ContainerFromItem(item) is FrameworkElement row ? row.TransformToVisual(relative).TransformPoint(new(0, row.ActualHeight)).Y : double.NaN;
    // What is on screen: a container waiting to be reused keeps its old row but sits far outside the list (y -15,647 in a
    // 344 px list), and would count as drawn once a shown service had fewer rows than the list had containers.
    private static string[] Drawn(ListView list) => RealizedRows.Of(list).Where(item => item.Visibility == Visibility.Visible && OnScreen(list, item))
        .Select(item => item.Content).OfType<MessageItemViewModel>().Select(row => row.Message.ChatId).ToArray();
    private static bool OnScreen(ListView list, FrameworkElement item)
    {
        var top = item.TransformToVisual(list).TransformPoint(default).Y;
        return top + item.ActualHeight > 0 && top < list.ActualHeight;
    }
    private static async Task Until(Func<bool> condition)
    {
        for (var waited = 0; !condition() && waited < 3000; waited += 15) await Task.Delay(15);
        if (!condition()) throw new InvalidOperationException("The synthetic merged history did not settle in time.");
    }

    // Three services' history of one person, 40 rows each and 17 to a page, interleaved so the newest row is a member that stays.
    private sealed class DropSource : IChatReader
    {
        public const string Leaving = "synthetic:drop-messenger";
        public readonly List<string> Reads = [];
        public ChatSummary[] Chats { get; }
        public ChatMessage[] Messages { get; }
        public DropSource()
        {
            var at = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);
            Chats = [Chat("synthetic:drop-google", "Google Messages", at), Chat(Leaving, "Messenger", at), Chat("synthetic:drop-instagram", "Instagram", at)];
            Messages = Enumerable.Range(0, 120).Select(index => new ChatMessage("drop-" + index, Chats[index % 3].Id, "synthetic:person", "Generated participant",
                at.AddMinutes(index), index.ToString("D3"), "Generated linked conversation row " + index + ".", "text", index % 4 == 0, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>()))).ToArray();
        }
        private static ChatSummary Chat(string id, string network, DateTimeOffset at) => new(id, "account:" + id, "Generated participant", network,
            "single", at, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("synthetic:person", "Generated participant", IsSelf: false)], 2);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Reads.Add(chatId);
            var offset = olderThan is null ? 0 : int.Parse(olderThan, System.Globalization.CultureInfo.InvariantCulture);
            var rows = Messages.Where(m => m.ChatId == chatId).OrderByDescending(m => m.Timestamp).ToArray();
            var page = rows.Skip(offset).Take(17).ToArray();
            var more = rows.Length > offset + page.Length;
            return Task.FromResult(new Page<ChatMessage>(page, more, more ? (offset + page.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null));
        }
    }

    private static async Task SaveAsync(FrameworkElement sample, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(sample);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0)); await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, name), png);
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic"); }
    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> data = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(data.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { data[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { data.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(data.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
    // Synthetic conversations carry no picture address, so there is nothing for the avatar reader to look up.
    private sealed class NoChats : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatSummary>(new InvalidOperationException("A synthetic avatar must not read a conversation."));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class RefusedMedia : IMediaReader
    {
        public int Reads;
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        { Reads++; throw new InvalidOperationException("A synthetic card must not read media."); }
    }
    private sealed class SafeBackend : IMessageSender, IMessageActions, ISearchBackend, ITypingService, IChatBackend
    {
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Synthetic preview"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(true, ["👍", "❤"], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            var at = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
            var message = new ChatMessage("synthetic-photo", "synthetic:search", "person", "Alex", at, "1", "A synthetic birthday photo", "text", false,
                false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
            var chat = new ChatSummary(message.ChatId, "synthetic", "Alex Morgan", "Instagram", "single", at, 0, false, false, false,
                false, null, message, [], null, null, ChatCapabilities.Unknown, [], 1);
            return Task.FromResult(new Page<SearchHit>([new(chat, message)], false, null, null));
        }
    }
}
