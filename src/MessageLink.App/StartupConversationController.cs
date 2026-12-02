using System.ComponentModel;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Owns the native startup wiring as well as the one-shot policy, so the same wiring
// can be exercised with an account-free ListView and delayed synthetic inbox.
internal sealed class StartupConversationController : IDisposable
{
    private readonly StartupConversationSelection selection = new();
    private readonly FrameworkElement root;
    private readonly ListView list;
    private readonly ChatListViewModel chats;
    private readonly ConnectionViewModel connection;
    private readonly Func<bool> visibleAndActive, blocked, hasConversation;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private readonly PointerEventHandler pointerPressed;
    private readonly KeyEventHandler keyDown;
    private readonly Func<string, bool>? passOver;
    private bool disposed;

    // passOver: conversations that are, or are about to be, in a window of their own (reopened after a restart), which
    // the first conversation is not chosen from.
    internal StartupConversationController(FrameworkElement root, ListView list, ChatListViewModel chats,
        ConnectionViewModel connection, Func<bool> visibleAndActive, Func<bool> blocked, Func<bool> hasConversation,
        Func<string, bool>? passOver = null)
    {
        this.root = root; this.list = list; this.chats = chats; this.connection = connection;
        this.visibleAndActive = visibleAndActive; this.blocked = blocked; this.hasConversation = hasConversation;
        this.passOver = passOver;
        timer = root.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200); timer.IsRepeating = false;
        timer.Tick += Tick;
        pointerPressed = (_, args) => NavigationRequested(args.OriginalSource as DependencyObject);
        keyDown = (_, _) => Cancel();
        root.AddHandler(UIElement.PointerPressedEvent, pointerPressed, true);
        root.AddHandler(UIElement.KeyDownEvent, keyDown, true);
        chats.Chats.CollectionChanged += RowsChanged;
        chats.PropertyChanged += StateChanged;
        connection.PropertyChanged += StateChanged;
    }

    internal bool Pending => selection.Pending;
    // Raised when startup will not open a conversation after all: cancelled, or an inbox with nothing to open.
    internal event Action? NothingToOpen;
    internal void Enable() { selection.Enable(); Schedule(); }
    internal void Cancel()
    {
        var was = selection.Pending;
        selection.Cancel(); timer.Stop();
        if (was) NothingToOpen?.Invoke();
    }
    internal void InitialLoadCompleted() { selection.InitialLoadCompleted(); Schedule(); }
    internal void Schedule()
    {
        if (disposed || !selection.Pending) return;
        timer.Stop(); timer.Start();
    }

    internal void NavigationRequested(DependencyObject? target)
    {
        // Clicking the blank shell/title bar to activate a loading window is not
        // navigation. Counted as one, that ordinary focus click would permanently
        // cancel opening the first thread, though the user chose nothing else.
        for (var current = target; current is not null && current != root; current = VisualTreeHelper.GetParent(current))
            if (current == list || current is ButtonBase or Selector or TextBox or PasswordBox or AutoSuggestBox)
            { Cancel(); return; }
    }

    private void RowsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Schedule();
    private void StateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ChatListViewModel.IsBusy)) Schedule();
    }

    private void Tick(object? sender, object args)
    {
        if (disposed || !selection.Pending) return;
        if (hasConversation() || list.SelectedItem is not null) { Cancel(); return; }
        if (!visibleAndActive()) return; // Activation schedules the next attempt.
        if (!list.IsLoaded || chats.IsBusy || blocked())
        { Schedule(); return; }
        // A usable inbox is ready even when another service is still restoring.
        // Waiting for every provider's connection would leave an empty conversation
        // pane behind a fully populated list. Its pinned ordering was loaded before
        // ChatListViewModel completed this refresh.
        if (chats.Chats.Any(row => row.IsRealChat)) selection.InitialLoadCompleted();
        var first = selection.TakeFirst(chats.Chats.Where(row => row.IsRealChat && passOver?.Invoke(row.Chat.Id) != true).Select(row => row.Chat.Id), true, false, false);
        if (first is null) { if (!selection.Pending) NothingToOpen?.Invoke(); return; }
        var row = chats.Chats.FirstOrDefault(item => item.Chat.Id == first);
        if (row is null) { NothingToOpen?.Invoke(); return; }
        // SelectionChanged remains the ordinary opening path; startup must not
        // silently select a row without loading its conversation on the right.
        Opening = true;
        try { list.SelectedItem = row; list.ScrollIntoView(row); }
        finally { Opening = false; }
    }

    // While the first conversation is being selected: the shell opens it without the motion a person's choice gets.
    internal bool Opening { get; private set; }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; Cancel(); timer.Tick -= Tick;
        root.RemoveHandler(UIElement.PointerPressedEvent, pointerPressed);
        root.RemoveHandler(UIElement.KeyDownEvent, keyDown);
        chats.Chats.CollectionChanged -= RowsChanged;
        chats.PropertyChanged -= StateChanged;
        connection.PropertyChanged -= StateChanged;
    }
}
