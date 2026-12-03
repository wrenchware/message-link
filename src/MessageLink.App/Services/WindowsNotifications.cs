using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

public sealed class WindowsNotifications(INotificationStore store) : INotificationPresenter, IDisposable
{
    private bool registered;
    public event EventHandler<AppNotificationActivatedEventArgs>? Invoked;
    public string Status { get; private set; } = "Notifications not registered.";
    public bool IsReady => registered;
    private readonly object registering = new();
    // The app registers just after its window appears; a notification wanted before that registers here first, so
    // deferring the registration never loses one. Locked so the two can never both register.
    public void Register()
    {
        lock (registering) { if (!registered) RegisterCore(); }
    }
    private void RegisterCore()
    {
        // Each outcome is logged: tools\Test-StorePackage.ps1 requires one from every run, so a run that never reached this
        // point (an elevated one, where IsSupported is false, or one that crashed first) cannot pass for one that did.
        if (!AppNotificationManager.IsSupported())
        {
            Status = "Windows notifications aren't available here.";
            AppLog.Write("notifications setup outcome=unsupported");
            return;
        }
        // An isolated development copy shares the installed app's notification identity; registering would route clicks there.
        if (AppPaths.IsIsolated)
        {
            Status = SampleMode.Active ? "Notifications are off in sample conversations." : "Notifications are off in this development copy.";
            AppLog.Write("notifications setup outcome=isolated");
            return;
        }
        // A package is known to Windows by its identity, with the name, icon and activator its manifest declares
        // (installer\Package.appxmanifest); the registry identity below is the unpackaged install's alone.
        if (!AppPaths.IsPackaged) AdoptEarlierIdentity();
        AppNotificationManager.Default.NotificationInvoked += NotificationInvoked;
        try
        {
            // Unpackaged apps set the notification name and icon at registration; otherwise Windows keeps the name
            // saved by an earlier registration, which may be an earlier name. A package may not pass them.
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
            if (AppPaths.IsPackaged) AppNotificationManager.Default.Register();
            else if (File.Exists(icon)) AppNotificationManager.Default.Register("Message Link", new Uri(icon));
            else AppNotificationManager.Default.Register();
            registered = true; Status = "Windows notifications are ready.";
            AppLog.Write($"notifications setup outcome=registered packaged={(AppPaths.IsPackaged ? "yes" : "no")}");
        }
        catch (Exception ex)
        {
            AppNotificationManager.Default.NotificationInvoked -= NotificationInvoked;
            Status = "Windows notifications couldn't be turned on. Restart Message Link to try again.";
            // In the log as well as on the Settings card: every notification after this fails silently, and a build can ship
            // with none while app.log says nothing (MessageLink.App.csproj, WindowsAppRuntimeInsights).
            AppLog.Write($"notifications setup outcome=failed hresult=0x{ex.HResult:X8}");
        }
    }
    // Before registering under this program's name: the identity Windows knows the app by is found by the program's path,
    // and the program had an earlier file name (NotificationRegistration.EarlierFileName). Carried over once, so the rename leaves one entry in
    // Windows' notification settings, an activator that starts this program, and the reminders already scheduled.
    private static void AdoptEarlierIdentity()
    {
        if (Environment.ProcessPath is not { Length: > 0 } exe) return;
        var outcome = NotificationRegistration.AdoptEarlierName(Microsoft.Win32.Registry.CurrentUser, exe, out var error);
        if (outcome != "none") AppLog.Write($"notifications identity outcome={outcome}" + (error is null ? "" : $" error={error}"));
    }
    private void NotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) => Invoked?.Invoke(this, args);
    public Task ShowMessageAsync(NotificationContent content)
    {
        if (!registered) Register();
        if (!registered) throw new InvalidOperationException(Status);
        var soundFile = NotificationSoundPlayer.FileToPlay(content);
        var notification = Build(content, soundFile is not null);
        notification.Tag = content.Record.Id; notification.Group = content.Record.GroupId ?? "messages";
        notification.Expiration = DateTimeOffset.UtcNow.AddDays(1);
        notification.SuppressDisplay = content.Silent;
        AppNotificationManager.Default.Show(notification);
        if (soundFile is not null) NotificationSoundPlayer.Play(soundFile);
        return Task.CompletedTask;
    }
    // The notification's XML, for Windows to hold and show at a reminder's moment (WindowsScheduledNotifications): the same
    // text, sound, buttons and arguments as one shown now, so clicking it takes the same path.
    internal string Payload(NotificationContent content) => Build(content, false).Payload;
    private AppNotification Build(NotificationContent content, bool soundPlayedByApp)
    {
        var record = content.Record;
        // Every caller's text, not only the observer's: one character XML cannot hold fails the whole notification (ToastText).
        var builder = new AppNotificationBuilder().AddArgument("action", "open").AddArgument("id", record.Id)
            .AddText(ToastText.XmlSafe(content.Title)).AddText(ToastText.XmlSafe(content.Preview));
        // "Show the sender's photo": the picture NotificationPhotos wrote for this notification, drawn round in place of the
        // app's icon. A file gone meanwhile (the option turned off, a sweep) leaves the app's icon.
        if (content.Photo is { } photo && File.Exists(photo))
            builder.SetAppLogoOverride(new Uri(photo), AppNotificationImageCrop.Circle);
        // The service's sound from Notification options: a Windows sound event, which follows the sound scheme and the
        // per-app sound setting, or none at all. The events are the ones NotificationOptions.SoundUri names. A sound with no
        // event takes the app's own playing (NotificationSoundPlayer), or Text message when that's held back or Windows shows it later.
        if (content.Sound == NotificationSound.None || soundPlayedByApp) builder.MuteAudio();
        else builder.SetAudioEvent(content.Sound switch
        {
            NotificationSound.Mail => AppNotificationSoundEvent.Mail,
            NotificationSound.Reminder => AppNotificationSoundEvent.Reminder,
            NotificationSound.WindowsDefault => AppNotificationSoundEvent.Default,
            _ => AppNotificationSoundEvent.SMS,
        });
        if (record.CanReply)
            builder.AddTextBox("reply", "Reply…", "")
                .AddButton(new AppNotificationButton("Reply").AddArgument("action", "reply").AddArgument("id", record.Id).SetInputId("reply"));
        if (record.CanRead)
            builder.AddButton(new AppNotificationButton("Mark read").AddArgument("action", "read").AddArgument("id", record.Id));
        // Windows has no snooze of its own here: this button holds the conversation quiet and the app raises one
        // reminder when the hour is up. A message reminder is about one message, not the conversation, so it has neither
        // this nor Mute: clicking it opens the message.
        if (!record.IsReminder)
        {
            builder.AddButton(new AppNotificationButton("Remind me in 1 hour").AddArgument("action", "snooze").AddArgument("id", record.Id));
            builder.AddButton(new AppNotificationButton("Mute").AddArgument("action", "mute").AddArgument("id", record.Id));
        }
        builder.SetAttributionText(ToastText.XmlSafe(string.IsNullOrWhiteSpace(content.Attribution) ? content.Network : content.Network + " · " + content.Attribution));
        return builder.BuildNotification();
    }
    public Task ShowResultAsync(NotificationRecord record, string status)
    {
        if (!registered) return Task.CompletedTask;
        var notification = new AppNotificationBuilder().AddArgument("action", "open").AddArgument("id", record.Id)
            .AddText(record.IsTest ? "Notification test" : "Message Link").AddText(status).BuildNotification();
        notification.Tag = record.Id; notification.Group = record.GroupId ?? "messages";
        notification.Expiration = DateTimeOffset.UtcNow.AddDays(1);
        AppNotificationManager.Default.Show(notification);
        return Task.CompletedTask;
    }
    public async Task RemoveAsync(string id)
    {
        Removed?.Invoke(this, id);
        if (!registered) return;
        var record = await store.UpdateAsync(id, prior => (prior, prior));
        await AppNotificationManager.Default.RemoveByTagAndGroupAsync(id, record?.GroupId ?? "messages");
    }
    // A notification taken away by the app (an action finished, a mute), so its sender's photo can go with it.
    public event EventHandler<string>? Removed;
    // The record ids of the notifications Windows still has for this app, for the photo sweep; null when unknown.
    public async Task<IReadOnlyCollection<string>?> LiveIdsAsync()
    {
        if (!registered) return null;
        try { return (await AppNotificationManager.Default.GetAllAsync()).Select(notification => notification.Tag).ToHashSet(StringComparer.Ordinal); }
        catch (Exception) { return null; }
    }
    public async Task ShowTestAsync()
    {
        if (!registered) Register();
        if (!registered) throw new InvalidOperationException(Status);
        var id = NotificationIdentity.Hash(Guid.NewGuid().ToString());
        var record = new NotificationRecord(id, "test", "test", "test", DateTimeOffset.UtcNow, true, true, IsTest: true);
        await store.UpdateAsync(id, _ => (record, true));
        await ShowMessageAsync(new(record, "Notification test", "Try replying here: nothing is sent to anyone.", "Message Link"));
    }
    // The shared parser knows the conversation actions; the one-time tray note's click (MainWindow.FirstRun) is
    // recognised here, so that it reaches the App and opens the window (App.HandleNotificationActionFirst).
    public static (string? Action, string? Id) Parse(string argument) =>
        NotificationActivationArguments.Parse(argument) is { Action: not null } parsed ? parsed
        : argument == FirstUse.TrayHintArgument ? (FirstUse.TrayHintAction, FirstUse.TrayHintAction) : (null, null);

    public void Dispose()
    {
        if (!registered) return;
        registered = false;
        AppNotificationManager.Default.NotificationInvoked -= NotificationInvoked;
        AppNotificationManager.Default.Unregister();
    }
}


