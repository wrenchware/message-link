using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.Presentation.Services;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// Photo when available (local override first, then the active backend). Otherwise initials,
// or a person glyph for names without letters, on the app's stable Fluent-style color.
public sealed partial class ChatAvatar : UserControl
{
    private readonly Ellipse circle = new();
    private readonly TextBlock initials = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) };
    private readonly FontIcon person = new() { Glyph = ((char)0xE77B).ToString(), FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Colors.White) };
    // Photos use PersonPicture (proven to render decoded avatar bitmaps); an ImageBrush fill did not.
    private readonly PersonPicture photo = new() { Width = 42, Height = 42, Visibility = Visibility.Collapsed };
    // Hermes' own icon, drawn as a photo is: as the circle's ImageBrush fill it came out jagged.
    private readonly PersonPicture hermesFace = new() { Width = 42, Height = 42, Visibility = Visibility.Collapsed };
    // A group with no picture of its own shows up to four member faces, with nothing drawn behind them.
    private static readonly SolidColorBrush GroupBackdrop = new(Microsoft.UI.Colors.Transparent);
    private readonly Grid composite = new() { Width = 42, Height = 42, Visibility = Visibility.Collapsed };
    private readonly PersonPicture[] members = [new(), new(), new(), new()];
    // Everything the avatar draws, and the blank circle drawn instead of it until AvatarGate opens at a launch. A
    // translucent grey reads as an empty circle on either theme.
    private readonly Grid drawn = new() { Width = 42, Height = 42 };
    private readonly Ellipse blank = new() { Fill = BlankFill, Visibility = Visibility.Collapsed };
    private static readonly SolidColorBrush BlankFill = new(Windows.UI.Color.FromArgb(0x33, 0x80, 0x80, 0x80));
    private bool hasPhoto;
    private CancellationTokenSource? loading;
    public static readonly DependencyProperty DisplayNameProperty = DependencyProperty.Register(nameof(DisplayName), typeof(string), typeof(ChatAvatar), new PropertyMetadata("", Changed));
    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(nameof(SourceUrl), typeof(string), typeof(ChatAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty ChatIdProperty = DependencyProperty.Register(nameof(ChatId), typeof(string), typeof(ChatAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty OverrideIdProperty = DependencyProperty.Register(nameof(OverrideId), typeof(string), typeof(ChatAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty AvatarColorProperty = DependencyProperty.Register(nameof(AvatarColor), typeof(string), typeof(ChatAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty MembersProperty = DependencyProperty.Register(nameof(Members), typeof(object), typeof(ChatAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty IsGroupProperty = DependencyProperty.Register(nameof(IsGroup), typeof(bool), typeof(ChatAvatar), new PropertyMetadata(false, Changed));
    // The conversation's participants, used only when the chat itself has no picture.
    public object? Members { get => GetValue(MembersProperty); set => SetValue(MembersProperty, value); }
    public string DisplayName { get => (string)GetValue(DisplayNameProperty); set => SetValue(DisplayNameProperty, value); }
    public string? SourceUrl { get => (string?)GetValue(SourceUrlProperty); set => SetValue(SourceUrlProperty, value); }
    public string? ChatId { get => (string?)GetValue(ChatIdProperty); set => SetValue(ChatIdProperty, value); }
    public string? OverrideId { get => (string?)GetValue(OverrideIdProperty); set => SetValue(OverrideIdProperty, value); }
    public string? AvatarColor { get => (string?)GetValue(AvatarColorProperty); set => SetValue(AvatarColorProperty, value); }
    public bool IsGroup { get => (bool)GetValue(IsGroupProperty); set => SetValue(IsGroupProperty, value); }
    public ChatAvatar()
    {
        var face = new Grid { Width = 42, Height = 42 };
        face.Children.Add(drawn); face.Children.Add(blank);
        drawn.Children.Add(circle); drawn.Children.Add(initials); drawn.Children.Add(person); drawn.Children.Add(hermesFace); drawn.Children.Add(photo);
        composite.RowDefinitions.Add(new RowDefinition()); composite.RowDefinitions.Add(new RowDefinition());
        composite.ColumnDefinitions.Add(new ColumnDefinition()); composite.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var member in members)
        {
            member.Width = member.Height = 19;
            member.Margin = new Thickness(1);
            member.HorizontalAlignment = HorizontalAlignment.Center;
            member.VerticalAlignment = VerticalAlignment.Center;
            member.Visibility = Visibility.Collapsed;
            composite.Children.Add(member);
        }
        drawn.Children.Add(composite);
        Content = new Viewbox { Child = face, Stretch = Stretch.Uniform };
        if (AvatarGate.IsClosed)
        {
            Motion.SetOpacity(drawn, 0);
            blank.Visibility = Visibility.Visible;
            AvatarGate.Opened += ShowDrawn;
        }
        HookPhotoCache();
        UpdatePlaceholder();
        Loaded += (_, _) =>
        {
            SubscribeStores(true);
            TryDrawCached();
            // A row that was away when its service connected asks now, the once it would have then (RetryAfterConnect).
            QueueRefresh(retry: retryOnShow);
            retryOnShow = false;
            WarmUpSoon();
        };
        // Detaching a row does not change its identity. Rebinding cancels obsolete work.
        // A row the list moves (a merge, a reorder) can hear its Loaded before the Unloaded of the place it left. Taken
        // as it comes, that Unloaded would let go of the stores while the row stays on screen, and a photo chosen for
        // it would show only after a restart. A row that is loaded again keeps listening.
        Unloaded += (_, _) =>
        {
            if (IsLoaded) { if (++lateUnloads is 1 or 10 or 100) MessageLink.App.Services.AppLog.Write($"avatar unloaded while loaded n={lateUnloads}"); return; }
            SubscribeStores(false);
        };
    }
    private static int lateUnloads;
    // Rows that redrew for a custom photo set or removed, for the save's own log line (MainWindow.SetChatPhotoAsync).
    internal static int OverrideRedraws { get; private set; }
    // Once however often Loaded comes, and released from the stores subscribed to (see MessageBubble.Subscribe).
    private (Services.LocalAvatarStore Kept, Services.ProviderAvatarReader Provider)? stores;
    private void SubscribeStores(bool on)
    {
        if (on && stores is { } current && ReferenceEquals(current.Kept, App.Ports.Avatars) && ReferenceEquals(current.Provider, App.Ports.ProviderAvatars)) return;
        if (stores is { } previous) { previous.Kept.Changed -= AvatarChanged; previous.Provider.Changed -= ProviderAvatarChanged; stores = null; }
        if (!on) return;
        stores = (App.Ports.Avatars, App.Ports.ProviderAvatars);
        App.Ports.Avatars.Changed += AvatarChanged; App.Ports.ProviderAvatars.Changed += ProviderAvatarChanged;
    }
    // Both stores announce changes from whatever thread made them, and a kept picture's check runs on a background
    // thread. Every property read here must happen on the interface thread: a read from the background throws, the
    // check swallows it, and a picture dropped or replaced on disk (Google's letter tiles) stays on screen until the
    // next launch. DispatcherQueue itself may be read from any thread.
    private void AvatarChanged(object? sender, string id) => OnInterfaceThread(DispatcherQueue, () =>
    {
        if (OverrideId != id && ChatId != id) return;
        OverrideRedraws++;
        QueueRefresh(force: true);
    });
    private void ProviderAvatarChanged(object? sender, string source) => OnInterfaceThread(DispatcherQueue, () =>
    {
        // Announced by source, or by conversation or member id for a kept picture (ProviderAvatarReader.ChatKey).
        if (!IsLoaded || source != SourceUrl && source != ChatId && !FacesOf(Members).Split('\n').Contains(source, StringComparer.Ordinal) &&
            !(Members is IEnumerable<MessageLink.Core.Messaging.ChatParticipant> people && people.Any(person => MemberKey(person.Id) == source))) return;
        QueueRefresh(force: true);
    });
    private static void OnInterfaceThread(Microsoft.UI.Dispatching.DispatcherQueue? queue, Action action)
    {
        if (queue is null) return;
        if (queue.HasThreadAccess) action();
        else queue.TryEnqueue(() => action());
    }
    private static string MemberKey(string participantId) => "member:" + participantId;
    private static string FacesOf(object? members) =>
        members is IEnumerable<MessageLink.Core.Messaging.ChatParticipant> people
            ? string.Join("\n", people.Where(person => person.IsSelf != true).Select(person => person.AvatarUrl ?? ""))
            : "";
    private (string? Chat, string? Override, string? Source, string Faces, bool Group)? requestedIdentity;
    private bool refreshQueued, forceRefresh, retryRefresh, attempted;
    // Drawn from members' decoded faces by TryDrawCached, with the conversation's own picture still to be asked for: the
    // queued refresh goes ahead for it rather than taking the drawn faces as the end of it.
    private bool ownPending;
    // Waiting for a service that connected while this row was away: asked when it is shown again (RetryAfterConnect).
    private bool retryOnShow;
    private int revision;
    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var avatar = (ChatAvatar)sender;
        if (args.Property == SourceUrlProperty || args.Property == ChatIdProperty || args.Property == MembersProperty || args.Property == IsGroupProperty)
        {
            avatar.TryDrawCached();
            avatar.QueueRefresh();
        }
        else if (args.Property == OverrideIdProperty) { avatar.TryDrawCached(); avatar.UpdatePlaceholder(); }
        else avatar.UpdatePlaceholder();
    }
    private void QueueRefresh(bool force = false, bool retry = false)
    {
        forceRefresh |= force;
        retryRefresh |= retry;
        // x:Bind sets these properties separately while recycling a container. Wait for the
        // final combination instead of fetching each intermediate mixture of two chats.
        if (refreshQueued) return;
        refreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            refreshQueued = false;
            var identity = (ChatId, OverrideId, SourceUrl, FacesOf(Members), IsGroup);
            var changed = requestedIdentity != identity;
            var forced = forceRefresh;
            var retrying = retryRefresh;
            forceRefresh = retryRefresh = false;
            if (!changed && !forced && (loading is not null || (attempted && !retrying || hasPhoto && !incomplete) && !ownPending)) return;
            if (changed || forced)
            {
                revision++;
                loading?.Cancel();
                retried = false;
                retryOnShow = false;
                requestedIdentity = identity;
                ClearPhoto();
            }
            attempted = true;
            _ = RefreshAsync();
        });
    }
    // Every avatar of a launch at once, in one short fade: from the blank circle to whatever it drew meanwhile.
    private void ShowDrawn()
    {
        // A row realised during the launch but not on screen now has nothing to fade, and an animation started on a
        // detached element is not something to rely on finishing.
        if (!Motion.Enabled || !IsLoaded) { Motion.ResetOpacity(drawn); blank.Visibility = Visibility.Collapsed; return; }
        Motion.FadeIn(drawn, 160);
        Motion.FadeOut(blank, 160, () => blank.Visibility = Visibility.Collapsed);
    }
    private void ClearPhoto()
    {
        hasPhoto = false;
        incomplete = false;
        ownPending = false;
        photo.ProfilePicture = null;
        photo.Visibility = Visibility.Collapsed;
        composite.Visibility = Visibility.Collapsed;
        foreach (var member in members) { member.ProfilePicture = null; member.Visibility = Visibility.Collapsed; }
        UpdatePlaceholder();
    }

    // Two faces sit diagonally and larger, three put one across the bottom, four fill the quadrants.
    private void ArrangeMembers(int count)
    {
        var size = count == 2 ? 27 : 19;
        for (var index = 0; index < members.Length; index++)
        {
            Grid.SetColumnSpan(members[index], 1);
            Grid.SetRowSpan(members[index], 1);
            members[index].Width = members[index].Height = size;
            members[index].Margin = new Thickness(1);
            members[index].HorizontalAlignment = HorizontalAlignment.Center;
            members[index].VerticalAlignment = VerticalAlignment.Center;
            members[index].Visibility = index < count ? Visibility.Visible : Visibility.Collapsed;
        }
        static void Place(PersonPicture member, int row, int column) { Grid.SetRow(member, row); Grid.SetColumn(member, column); }
        switch (count)
        {
            case 2:
                // Both faces live in the whole 42px square rather than one quarter of it. A quadrant is 21px across
                // and these faces are 27px, so placing one per cell would cut each of them down to a corner of itself.
                foreach (var member in members[..2])
                {
                    Place(member, 0, 0);
                    Grid.SetColumnSpan(member, 2);
                    Grid.SetRowSpan(member, 2);
                    member.Margin = new Thickness(0);
                }
                // Opposite corners, so the larger faces overlap in the middle as Messenger shows them.
                members[0].HorizontalAlignment = HorizontalAlignment.Left;
                members[0].VerticalAlignment = VerticalAlignment.Top;
                members[1].HorizontalAlignment = HorizontalAlignment.Right;
                members[1].VerticalAlignment = VerticalAlignment.Bottom;
                break;
            case 3:
                Place(members[0], 0, 0); Place(members[1], 0, 1);
                Place(members[2], 1, 0); Grid.SetColumnSpan(members[2], 2);
                break;
            default:
                Place(members[0], 0, 0); Place(members[1], 0, 1);
                Place(members[2], 1, 0); Place(members[3], 1, 1);
                break;
        }
    }

    // Two members, drawn diagonally like the stacked circles Messenger shows for a group.
    // keptOnly: drawn from faces already on this PC, and only when every face is — otherwise the ordinary pass draws it
    // once, rather than a group picture filling in one face at a time.
    // pass: what this refresh's requests found, so a face asked of a service that had not connected waits for it rather
    // than spending the one delayed retry.
    private async Task<bool> TryComposeMembersAsync(CancellationToken token, RefreshPass pass, bool keptOnly = false)
    {
        if (Members is not IEnumerable<MessageLink.Core.Messaging.ChatParticipant> participants) return false;
        var people = AvatarComposite.Members(participants, IsGroup);
        if (people.Count == 0) return false;
        var photos = new BitmapImage?[people.Count];
        var missingPhoto = false;
        var pixels = FacePixels(people.Count);
        for (var index = 0; index < people.Count; index++)
        {
            var person = people[index];
            if (!string.IsNullOrEmpty(person.AvatarUrl))
            {
                photos[index] = await ReadKeptPhotoAsync(null, null, person.AvatarUrl, pixels, token, MemberKey(person.Id));
                if (photos[index] is null && !keptOnly)
                    photos[index] = pass.Took(await FetchPhotoAsync(null, null, person.AvatarUrl, pixels, token, MemberKey(person.Id)));
                if (photos[index] is null) { if (keptOnly) return false; missingPhoto = true; }
            }
            token.ThrowIfCancellationRequested();
        }
        // An empty response may mean no contact photo or a transient helper miss. Draw the generic member now and
        // retain the one delayed retry so a real photo can replace it when the miss was transient. A face whose service
        // had not connected waits for it instead (RefreshAsync).
        incomplete = missingPhoto;
        if (incomplete && pass.WaitingFor is null) RetryOnce();
        return DrawMembers(people, photos);
    }
    // The members' faces, or the one face where there is only one with a picture. False when there is nothing to draw.
    private bool DrawMembers(IReadOnlyList<MessageLink.Core.Messaging.ChatParticipant> people, BitmapImage?[] photos)
    {
        for (var index = 0; index < people.Count; index++)
        {
            // PersonPicture makes its own initials from the name when given none: a member known only by a phone number
            // would draw two of its digits. Without a name it draws the person, as a single avatar does.
            var letter = AvatarText.Initials(people[index].DisplayName);
            members[index].Initials = letter;
            members[index].DisplayName = letter.Length > 0 ? people[index].DisplayName : null;
        }
        if (people.Count == 1 && photos[0] is { } onlyPhoto)
        {
            DrawOwn(onlyPhoto, keepIncomplete: true);
            return true;
        }
        if (people.Count < 2) return false;
        for (var index = 0; index < people.Count; index++) members[index].ProfilePicture = photos[index];
        ArrangeMembers(people.Count);
        composite.Visibility = Visibility.Visible;
        photo.Visibility = Visibility.Collapsed;
        hasPhoto = true;
        UpdatePlaceholder();
        // Nothing behind the faces: no colour, no grey.
        circle.Fill = GroupBackdrop;
        return true;
    }
    private void DrawOwn(BitmapImage bitmap, bool keepIncomplete = false)
    {
        composite.Visibility = Visibility.Collapsed;
        if (!keepIncomplete) incomplete = false;
        photo.ProfilePicture = bitmap;
        photo.Visibility = Visibility.Visible;
        hasPhoto = true;
        UpdatePlaceholder();
    }

    // A picture already decoded is drawn now, in the frame its row first appears in. Left to the queued refresh it
    // would come a frame or more after the row, which draws initials first: rows scrolled into view after a launch
    // would swap from initials to their photo a few frames later. Only what that refresh would draw first anyway: the
    // conversation's own picture, or, where it is known to have none kept, its members' faces when every one of them is
    // decoded. The own picture is still asked of its service then, by the refresh queued behind this.
    private void TryDrawCached()
    {
        var identity = (ChatId, OverrideId, SourceUrl, FacesOf(Members), IsGroup);
        if (requestedIdentity == identity && (loading is not null || hasPhoto && !incomplete)) return;
        var own = PhotoKey(ChatId, OverrideId, SourceUrl);
        var ownKey = Sized(own, OwnPixels);
        if (PhotoCache.TryGetValue(ownKey, out var cached))
        {
            Adopt(identity);
            DrawOwn(Shown(ownKey, cached));
            return;
        }
        if (!NoKeptOwn.Contains(own) || Members is not IEnumerable<MessageLink.Core.Messaging.ChatParticipant> participants) return;
        var people = AvatarComposite.Members(participants, IsGroup);
        if (people.Count == 0) return;
        var faces = new (string Key, CachedPhoto Face)?[people.Count];
        var facePixels = FacePixels(people.Count);
        for (var index = 0; index < people.Count; index++)
        {
            if (string.IsNullOrEmpty(people[index].AvatarUrl)) continue;
            var key = Sized(PhotoKey(null, null, people[index].AvatarUrl), facePixels);
            if (!PhotoCache.TryGetValue(key, out var face)) return;
            faces[index] = (key, face);
        }
        // As TryComposeMembersAsync: one member draws only with a picture, and fewer than two otherwise draw nothing.
        if (people.Count < 2 && faces[0] is null) return;
        Adopt(identity);
        DrawMembers(people, [.. faces.Select(face => face is { } found ? Shown(found.Key, found.Face) : null)]);
        ownPending = true;
        QueueRefresh();
    }
    // This identity is the one drawn now: whatever was being read for another is dropped, as a change of identity does.
    private void Adopt((string?, string?, string?, string, bool) identity)
    {
        if (requestedIdentity != identity)
        {
            revision++;
            loading?.Cancel();
            loading = null;
            retried = false;
            retryOnShow = false;
            requestedIdentity = identity;
        }
        incomplete = false;
        ownPending = false;
        attempted = true;
    }
    // Hermes Agent's own app icon (THIRD_PARTY_NOTICES.md), the picture a Hermes thread shows until one is set here.
    // Hermes has no picture to ask for, so it sits where the initials would, under any picture set on this PC.
    internal const string HermesPicture = "ms-appx:///Assets/AvatarHermes.png";
    // Decoded at the drawn size as a photo is (DecodeAsync), once per size.
    private static readonly Dictionary<int, Task<BitmapImage?>> HermesPictures = [];
    private void UpdatePlaceholder()
    {
        if (!hasPhoto && MessageLink.Core.Services.HermesIds.Owns(ChatId))
        {
            initials.Visibility = person.Visibility = Visibility.Collapsed;
            circle.Fill = null;
            var pixels = OwnPixels;
            if (!HermesPictures.TryGetValue(pixels, out var load)) HermesPictures[pixels] = load = HermesPictureAsync(pixels);
            if (load.IsCompletedSuccessfully && load.Result is { } ready) { ShowHermes(ready); return; }
            _ = DrawHermesAsync(load);
            return;
        }
        hermesFace.ProfilePicture = null;
        hermesFace.Visibility = Visibility.Collapsed;
        var text = AvatarText.Initials(DisplayName);
        initials.Text = text;
        initials.Visibility = !hasPhoto && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        person.Visibility = !hasPhoto && text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hasPhoto) return;
        // Provider contact colors include vivid yellow/cyan/pink values that clash with the native shell and can make
        // white initials hard to read. A photo still wins; every placeholder uses our restrained deterministic palette.
        var (r, g, b) = AvatarText.Color(null, ChatId ?? DisplayName);
        circle.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
    }
    private static async Task<BitmapImage?> HermesPictureAsync(int pixels)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AvatarHermes.png"));
            return await DecodeAsync(bytes, pixels);
        }
        catch (Exception error)
        {
            MessageLink.App.Services.AppLog.Write($"avatar hermes picture fallback error={error.GetType().Name} hresult=0x{error.HResult:x8}");
            return new BitmapImage(new Uri(HermesPicture));
        }
    }
    private void ShowHermes(BitmapImage picture)
    {
        hermesFace.ProfilePicture = picture;
        hermesFace.Visibility = Visibility.Visible;
    }
    private async Task DrawHermesAsync(Task<BitmapImage?> load)
    {
        var picture = await load;
        if (picture is not null && !hasPhoto && MessageLink.Core.Services.HermesIds.Owns(ChatId)) ShowHermes(picture);
    }
    // Local override first, then the active backend; null when there is no photo. Shared with the typing indicator.
    // A decoded picture, kept so that scrolling back to a row, reordering the list or rebuilding it does not read the
    // bytes and decode them again. Every one of those decodes builds a stream, a writer and a bitmap — reference-tracked
    // objects whose collection is always a full blocking one — and seventy-two of them cost three and a half seconds
    // of a single startup. Only successes are kept: a conversation whose picture has not arrived yet must keep asking.
    private sealed record CachedPhoto(string? Chat, string? Override, string? Source, BitmapImage Bitmap);
    // Room for the first rows' pictures decoded ahead after a launch (ChatAvatar.Launch) beside the ones on screen. A
    // list row's picture is 42 px at 100% (7 KB of decoded surface), 63 px at 150% (16 KB).
    private const int PhotoCacheLimit = 384;
    // Each picture is decoded at the size it is drawn at, in the screen's own pixels, and kept per size. Decoded once
    // at 96 px and drawn at 42 on a 100% screen, the compositor's sampling (bilinear, no mipmaps) skips pixels of it
    // and photos look rough; drawn larger than 96 pixels it is stretched instead.
    // The last scale an avatar on screen reported stands in for one not in the tree yet (a recycled row's bindings, the
    // warm-up), so both look up the size the row will draw at.
    private static double lastScale = 1;
    internal static int Pixels(double dips, XamlRoot? root)
    {
        if (root is { RasterizationScale: > 0 and var scale }) lastScale = scale;
        return Math.Clamp((int)Math.Ceiling(dips * lastScale - 0.01), 8, 512);
    }
    // The avatar's own width: every use sets one; the 42 px frame inside is scaled to it (the Viewbox).
    private double DrawnWidth => double.IsNaN(Width) || Width <= 0 ? 42 : Width;
    private int OwnPixels => Pixels(DrawnWidth, XamlRoot);
    // A member's face in a group's composite (ArrangeMembers); a lone face is drawn as the avatar's own picture.
    private int FacePixels(int count) => FacePixels(count, DrawnWidth, XamlRoot);
    private static int FacePixels(int count, double width, XamlRoot? root) => Pixels(count < 2 ? width : (count == 2 ? 27 : 19) * width / 42, root);
    private static string Sized(string key, int pixels) => $"{key}@{pixels}";
    private static readonly Dictionary<string, CachedPhoto> PhotoCache = [];
    // Conversations whose own picture is known not to be on this PC (ReadKeptPhotoAsync found none), so a row can draw
    // its members' decoded faces at once (TryDrawCached). Forgotten when its picture is announced as changed, or is kept
    // after all.
    private static readonly HashSet<string> NoKeptOwn = [];
    // Pictures decoded ahead by the warm-up whose check against their service (ProviderAvatarReader) was held back: it is
    // queued when a row first shows the picture, as a row reading it from disk would have queued it, so a picture decoded
    // ahead is not one that is never checked again.
    private static readonly Dictionary<string, (string? Chat, string? Source, string? KeepAs)> Unchecked = [];
    private static BitmapImage Shown(string key, CachedPhoto cached)
    {
        if (Unchecked.Remove(key, out var check)) _ = CheckAsync(App.Ports.ProviderAvatars, check);
        return cached.Bitmap;
        static async Task CheckAsync(Services.ProviderAvatarReader reader, (string? Chat, string? Source, string? KeepAs) check)
        {
            try { await reader.ReadKeptAsync(check.Chat, check.Source, CancellationToken.None, check.KeepAs); }
            catch (Exception) { /* The check is the next session's then. */ }
        }
    }
    internal static int HeldPhotos => PhotoCache.Count;
    private static readonly Queue<string> PhotoCacheOrder = new();
    private static bool photoCacheHooked;
    // The interface thread's queue: the decoded pictures are read and written there, and the change events arrive from
    // background threads too.
    private static Microsoft.UI.Dispatching.DispatcherQueue? photoCacheQueue;
    private static string PhotoKey(string? chatId, string? overrideId, string? sourceUrl) =>
        $"{overrideId}{chatId}{sourceUrl}";
    // The two events that can make a kept picture wrong: a local override was set or cleared, or the provider served a
    // different photo for a source. Hooked once, off any instance, so an entry is dropped whether or not a row
    // displaying it happens to be loaded.
    private static void HookPhotoCache()
    {
        if (photoCacheHooked) return;
        photoCacheHooked = true;
        photoCacheQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        // Subscribed before any avatar, so on the interface thread a stale picture is dropped before the avatar showing it
        // asks again.
        App.Ports.Avatars.Changed += (_, id) => OnInterfaceThread(photoCacheQueue, () => DropPhotos(entry => entry.Override == id || entry.Chat == id, id));
        App.Ports.ProviderAvatars.Changed += (_, source) => OnInterfaceThread(photoCacheQueue, () => DropPhotos(entry => entry.Source == source || entry.Chat == source, source));
        // A service connected: the avatars that asked it too early ask again (ChatAvatar.Launch). Raised on the feed's
        // thread, so only handed to the interface thread here.
        App.Ports.ConnectionHealth.Connected += scope => OnInterfaceThread(photoCacheQueue, () => _ = RetryWaitingAsync(scope));
    }
    private static void DropPhotos(Func<CachedPhoto, bool> stale, string changed)
    {
        // The picture that changed may be one now kept where none was. A key is the ids it was read by run together
        // (PhotoKey), so any key holding the one announced goes.
        NoKeptOwn.RemoveWhere(key => key.Contains(changed, StringComparison.Ordinal));
        var dropped = 0;
        foreach (var key in PhotoCache.Where(pair => stale(pair.Value)).Select(pair => pair.Key).ToArray())
        {
            Unchecked.Remove(key);
            dropped += PhotoCache.Remove(key) ? 1 : 0;
        }
        if (dropped == 0) return;
        // The eviction order forgets them too. Left in it, a dropped key would take a slot of the limit, and one read
        // back later would be queued a second time behind its stale copy, which would then evict the fresh picture
        // early.
        var kept = PhotoCacheOrder.Where(PhotoCache.ContainsKey).ToArray();
        var pruned = PhotoCacheOrder.Count - kept.Length;
        PhotoCacheOrder.Clear();
        foreach (var key in kept) PhotoCacheOrder.Enqueue(key);
        // A picture change can drop a whole list's worth at once, so the log gets running totals now and then: pruned
        // equal to dropped, and kept equal to the pictures held, say the order carries nothing stale.
        droppedTotal += dropped; prunedTotal += pruned;
        if (++dropBatches is 1 or 10 or 100 || dropBatches % 1000 == 0)
            MessageLink.App.Services.AppLog.Write($"avatar cache drops={dropBatches} dropped={droppedTotal} order_pruned={prunedTotal} kept={kept.Length} held={PhotoCache.Count}");
    }
    private static int dropBatches, droppedTotal, prunedTotal;
    // keepAs: see ProviderAvatarReader.ReadKeptAsync. A group member's face passes "member:" and the member's id.
    // pixels: the size it is drawn at, in screen pixels (Pixels).
    internal static async Task<BitmapImage?> ReadPhotoAsync(string? chatId, string? overrideId, string? sourceUrl, int pixels, CancellationToken token, string? keepAs = null) =>
        await ReadKeptPhotoAsync(chatId, overrideId, sourceUrl, pixels, token, keepAs) ?? (await FetchPhotoAsync(chatId, overrideId, sourceUrl, pixels, token, keepAs)).Bitmap;

    // Rows are realised in a batch, so without a limit every one of them reads and decodes at once and they finish
    // together, against each other and against the thread drawing them: one launch recorded 31.8 and then 97 seconds of
    // cumulative read time inside single two-second windows. Pictures already on this PC and pictures that have to be
    // asked of a service are limited separately: with one limit for both, a few rows waiting on a provider that had not
    // connected yet hold every slot, and rows whose pictures are on disk wait behind them.
    // A picture already on this PC: a local override, or a provider's picture kept on disk. Never asks a service.
    // ahead: the warm-up's read of a row not on screen yet. It holds back the provider check until the row shows it
    // (Unchecked) and is not counted among the launch's own reads.
    private static async Task<BitmapImage?> ReadKeptPhotoAsync(string? chatId, string? overrideId, string? sourceUrl, int pixels, CancellationToken token, string? keepAs = null,
        bool ahead = false)
    {
        var picture = PhotoKey(chatId, overrideId, sourceUrl);
        var key = Sized(picture, pixels);
        if (PhotoCache.TryGetValue(key, out var cached)) return ahead ? cached.Bitmap : Shown(key, cached);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        AvatarGate.ReadStarted();
        try
        {
            byte[]? bytes;
            var provider = false;
            await KeptReads.WaitAsync(token);
            try
            {
                if (PhotoCache.TryGetValue(key, out var waited)) return ahead ? waited.Bitmap : Shown(key, waited);
                bytes = await App.Ports.Avatars.ReadAsync(overrideId, chatId);
                token.ThrowIfCancellationRequested();
                if (bytes is null)
                {
                    provider = true;
                    bytes = await App.Ports.ProviderAvatars.ReadKeptAsync(chatId, sourceUrl, token, keepAs, check: !ahead);
                }
                token.ThrowIfCancellationRequested();
            }
            finally { KeptReads.Release(); }
            if (bytes is not { Length: > 0 })
            {
                if (NoKeptOwn.Count >= 4096) NoKeptOwn.Clear();
                NoKeptOwn.Add(picture);
                return null;
            }
            if (!ahead) AvatarLaunch.Note(kept: true, began);
            // Decoding is the part the interface thread pays for. At a launch it waits until the window is on screen, so
            // the window is not held back for it; the blank circles cover the moment it takes (AvatarGate).
            await AvatarGate.WindowShown.WaitAsync(token);
            if (PhotoCache.TryGetValue(key, out var decoded)) return ahead ? decoded.Bitmap : Shown(key, decoded);
            var bitmap = Keep(picture, key, keepAs ?? chatId, overrideId, sourceUrl, await DecodeAsync(bytes, pixels));
            if (ahead && provider && PhotoCache.ContainsKey(key)) Unchecked[key] = (chatId, sourceUrl, keepAs);
            return bitmap;
        }
        finally { AvatarGate.ReadFinished(); }
    }

    // A picture only a service has, asked for when nothing is kept. WaitingFor: the service it could not be asked of
    // because that had not connected yet, which is no answer about the picture (AvatarConnectRetry).
    private readonly record struct Fetched(BitmapImage? Bitmap, string? WaitingFor);
    private static async Task<Fetched> FetchPhotoAsync(string? chatId, string? overrideId, string? sourceUrl, int pixels, CancellationToken token, string? keepAs = null)
    {
        var picture = PhotoKey(chatId, overrideId, sourceUrl);
        var key = Sized(picture, pixels);
        if (PhotoCache.TryGetValue(key, out var cached)) return new(Shown(key, cached), null);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        await Fetches.WaitAsync(token);
        try
        {
            if (PhotoCache.TryGetValue(key, out var waited)) return new(Shown(key, waited), null);
            var read = await App.Ports.ProviderAvatars.ReadOrWaitAsync(chatId, sourceUrl, token, keepAs);
            token.ThrowIfCancellationRequested();
            if (read.WaitingFor is { } service) { AvatarLaunch.NotReady(); return new(null, service); }
            AvatarLaunch.Note(kept: false, began);
            if (read.Bytes is not { Length: > 0 } bytes) return default;
            await AvatarGate.WindowShown.WaitAsync(token);
            return new(Keep(picture, key, keepAs ?? chatId, overrideId, sourceUrl, await DecodeAsync(bytes, pixels)), null);
        }
        finally { Fetches.Release(); }
    }
    private static readonly SemaphoreSlim KeptReads = new(4), Fetches = new(4);
    // A stream over the bytes rather than a writer copying them into one: the picture is already in memory, and the
    // writer is a second WinRT object and a second copy for every avatar in the list.
    // Only the shorter side is set: both would squash a picture that isn't square, where one keeps its proportions and
    // PersonPicture's fill crops the middle to the circle.
    // The scaling is done here with Fant (an area average) rather than by BitmapImage's DecodePixelWidth: that one
    // point-samples a large reduction, and at a row's 42 px it leaves photos and line drawings jagged.
    private static async Task<BitmapImage> DecodeAsync(byte[] bytes, int pixels)
    {
        using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        var bitmap = new BitmapImage();
        try
        {
            if (await ScaleAsync(stream, pixels) is { } scaled)
            {
                using (scaled) await bitmap.SetSourceAsync(scaled);
                return bitmap;
            }
        }
        catch (Exception error)
        {
            // The BitmapImage's own decode below.
            MessageLink.App.Services.AppLog.Write($"avatar scale fallback error={error.GetType().Name} hresult=0x{error.HResult:x8}");
        }
        stream.Seek(0);
        var tall = false;
        try
        {
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            tall = decoder.OrientedPixelHeight > decoder.OrientedPixelWidth;
        }
        catch (Exception) { /* Width it is; the BitmapImage reports a picture it can't read. */ }
        stream.Seek(0);
        if (tall) bitmap.DecodePixelWidth = pixels; else bitmap.DecodePixelHeight = pixels;
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
    // The picture with its shorter side at pixels, proportions kept, as an uncompressed-quality PNG in memory.
    private static async Task<Windows.Storage.Streams.InMemoryRandomAccessStream?> ScaleAsync(
        Windows.Storage.Streams.IRandomAccessStream stream, int pixels)
    {
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var shorter = Math.Min(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        if (shorter == 0) return null;
        var factor = (double)pixels / shorter;
        // The transform scales the frame as stored, before the EXIF rotation, so both sides take the same factor.
        var width = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * factor));
        var height = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * factor));
        var transform = new Windows.Graphics.Imaging.BitmapTransform
        {
            ScaledWidth = width,
            ScaledHeight = height,
            InterpolationMode = factor < 1 ? Windows.Graphics.Imaging.BitmapInterpolationMode.Fant
                : Windows.Graphics.Imaging.BitmapInterpolationMode.Cubic,
        };
        var data = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Straight, transform,
            Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb);
        var rotated = decoder.OrientedPixelWidth != decoder.PixelWidth;
        var pixelData = data.DetachPixelData();
        if (factor <= 0.5) Sharpen(pixelData, (int)(rotated ? height : width), (int)(rotated ? width : height));
        var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        try
        {
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, output);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                rotated ? height : width, rotated ? width : height, 96, 96, pixelData);
            await encoder.FlushAsync();
            output.Seek(0);
            return output;
        }
        catch { output.Dispose(); throw; }
    }
    // A light unsharp mask after a large reduction, which an area average leaves a little soft: each
    // colour moves away from its 3x3 neighbourhood's mean by SharpenAmount. Alpha is left as it is.
    private const int SharpenAmount = 40; // percent
    private static void Sharpen(byte[] bgra, int width, int height)
    {
        if (width < 3 || height < 3) return;
        var source = (byte[])bgra.Clone();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var channel = 0; channel < 3; channel++)
        {
            var sum = 0;
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var sx = Math.Clamp(x + dx, 0, width - 1);
                var sy = Math.Clamp(y + dy, 0, height - 1);
                sum += source[(sy * width + sx) * 4 + channel];
            }
            var index = (y * width + x) * 4 + channel;
            var value = source[index];
            bgra[index] = (byte)Math.Clamp(value + (value * 9 - sum) * SharpenAmount / 900, 0, 255);
        }
    }
    private static BitmapImage Keep(string picture, string key, string? chatId, string? overrideId, string? sourceUrl, BitmapImage bitmap)
    {
        // Another read for the same picture may have finished while this one waited on storage; keep the first.
        if (PhotoCache.TryGetValue(key, out var raced)) return raced.Bitmap;
        PhotoCache[key] = new(chatId, overrideId, sourceUrl, bitmap);
        NoKeptOwn.Remove(picture);
        PhotoCacheOrder.Enqueue(key);
        while (PhotoCacheOrder.Count > PhotoCacheLimit)
        {
            var evicted = PhotoCacheOrder.Dequeue();
            PhotoCache.Remove(evicted);
            Unchecked.Remove(evicted);
        }
        return bitmap;
    }
    // At launch the list is drawn from its cache and the pictures are asked for before the network is connected, so
    // the first attempt for a conversation can fail for no reason of its own. One later attempt covers that; more
    // than one would be a conversation with no picture asking forever.
    private bool retried;
    // Whether the faces drawn are all the faces there should be. A partial composite is worth one more attempt.
    private bool incomplete;
    private void RetryOnce()
    {
        if (retried) return;
        retried = true;
        var expectedRevision = revision;
        _ = RetryAsync();
        async Task RetryAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(6));
            if (expectedRevision == revision && (!hasPhoto || incomplete)) QueueRefresh(retry: true);
        }
    }

    // Why an avatar drew as initials. Switching the chat-list filter has left Messenger avatars blank without the
    // helper being asked for them at all, and nothing else on this path says whether it was asked to fetch, what it had
    // to fetch from, or what came back. Ids only — the chat tag is one-way and no url is written. The tag is a SHA-256
    // and the member list is two more strings, so the log is asked whether it wants the line before either is built on
    // the interface thread, and only Messenger conversations are recorded, which is all this log is for.
    private void Note(string what)
    {
        if (!MessageLink.App.Services.AppPreferences.RecordDiagnostics) return;
        if (ChatId is not { } chat || !MessageLink.App.Services.Messenger.MessengerModels.Owns(chat)) return;
        var faces = FacesOf(Members).Replace("\n", "", StringComparison.Ordinal).Length > 0;
        MessageLink.App.Services.Messenger.MessengerLog.Write(
            $"avatar {what} chat={MessageLink.App.Services.Messenger.MessengerLog.Tag(chat)} " +
            $"source={SourceUrl is { Length: > 0 }} members={faces} photo={hasPhoto}");
    }

    private async Task RefreshAsync()
    {
        MessageLink.Presentation.Services.UiActivity.Avatar();
        // Elapsed rather than time the thread was held: reading a picture waits on storage. What it answers is how much
        // of a typing session goes on pictures for a list nobody is looking at.
        var reading = MessageLink.Presentation.Services.UiActivity.Start();
        loading?.Cancel();
        using var request = new CancellationTokenSource(); loading = request;
        ownPending = false;
        // Read before anything is asked, so a service that connects while this is asking is not missed (WaitForConnect).
        var asked = Waiting.Stamp;
        var pass = new RefreshPass();
        try
        {
            var identity = (ChatId, OverrideId, SourceUrl, FacesOf(Members), IsGroup);
            bool Current() => identity == (ChatId, OverrideId, SourceUrl, FacesOf(Members), IsGroup);
            var pixels = OwnPixels;
            var bitmap = await ReadKeptPhotoAsync(ChatId, OverrideId, SourceUrl, pixels, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!Current()) return;
            // A conversation with no picture of its own kept draws its members' kept faces now, before its own picture
            // is asked of a service that may not have connected yet; waiting for that answer would make group pictures
            // the last thing to arrive at a launch.
            if (bitmap is null && (!hasPhoto || incomplete) && await TryComposeMembersAsync(request.Token, pass, keptOnly: true))
                Note("composed from kept faces");
            request.Token.ThrowIfCancellationRequested();
            if (!Current()) return;
            bitmap ??= pass.Took(await FetchPhotoAsync(ChatId, OverrideId, SourceUrl, pixels, request.Token));
            request.Token.ThrowIfCancellationRequested();
            if (!Current()) return;
            if (bitmap is null)
            {
                // A transient refresh must not erase a photo for the same identity. A service that had not connected is
                // waited for rather than given the one delayed retry, which would only find it still connecting.
                if ((!hasPhoto || incomplete) && !await TryComposeMembersAsync(request.Token, pass) && pass.WaitingFor is null) RetryOnce();
                if (pass.WaitingFor is { } service && (!hasPhoto || incomplete)) WaitForConnect(service, asked);
                Note(hasPhoto ? "composed from members" : pass.WaitingFor is null ? "drew nothing" : "waits for its service");
                return;
            }
            DrawOwn(bitmap);
            Note("drew its own picture");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception) { RetryOnce(); Note("read or decode failed"); }
        finally
        {
            if (ReferenceEquals(loading, request)) loading = null;
            MessageLink.Presentation.Services.UiActivity.AvatarRead(reading);
        }
    }
}
