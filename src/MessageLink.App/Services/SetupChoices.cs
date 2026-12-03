using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// What the setup pages after the first sign-in (MainWindow.Setup) show, and what each choice writes. Three steps, a few choices each
// : how Message Link looks (theme, service icons), notifications (on or off, what they show, the sender's photo, one
// sound), and whether it starts with Windows. Everything else stays in Settings only. Every choice is a setting Settings already has,
// changed through the call Settings makes for it (ISetupWrites, which the window implements). The first two steps apply a choice as it is
// made, as Settings does; the startup switch opens on and is written by Done, so Skip setup changes nothing there.
// No WinUI types, so the contract harness links this file.
//
// StartWithWindows is null where the pages cannot change it: a development copy or the sample (StartupRegistration.CanRegister), and a
// startup entry turned off in Windows' own Startup apps. The startup step is then left out.
internal sealed record SetupChoices(
    string Theme, bool ServiceIcons,
    bool Notifications, NotificationDetail Detail, bool SenderPhoto, NotificationSound? Sound,
    bool? StartWithWindows)
{
    public const string ThemeSystem = "system";
    public static readonly IReadOnlyList<string> Themes = ["light", "dark", ThemeSystem];

    // The startup switch as the step opens: on, since without it nothing runs after a restart and no notification arrives until
    // Message Link is opened. It is only a selection until Done.
    public static bool? RecommendedStart(bool? current) => current is null ? null : true;

    // The theme applies only as Message Link starts (AppPreferences.AppTheme), so the pages preview it on their own window and, if the
    // choice differs from the one this run started with, start Message Link again as they close. The last step says so beside Done.
    public static bool RestartsForTheme(string chosen, string atStart) => !string.Equals(chosen, atStart, StringComparison.Ordinal);

    // How many settings differ between the pages opening and closing: the log's changed=, whichever way they closed.
    public static int Differences(SetupChoices before, SetupChoices after) =>
        new[]
        {
            before.Theme != after.Theme, before.ServiceIcons != after.ServiceIcons,
            before.Notifications != after.Notifications, before.Detail != after.Detail, before.SenderPhoto != after.SenderPhoto, before.Sound != after.Sound,
            before.StartWithWindows != after.StartWithWindows,
        }.Count(differs => differs);

    // ---- One sound for every service ----

    // Settings keeps a sound per service, and per Google Voice account. The pages offer one: it is given to the three services kept by
    // name whether or not they are connected yet, and to each Voice account connected now. A Voice account added later starts with the
    // default sound.
    public static readonly IReadOnlyList<string> NamedSoundKeys = ["Google Messages", "Messenger", "Instagram"];

    public static IReadOnlyList<string> SoundKeys(IEnumerable<string> connectedKeys) =>
        [.. NamedSoundKeys.Concat(connectedKeys.Where(NotificationOptions.IsValidKey)).Distinct(StringComparer.Ordinal)];

    // The sound they all have, or null when they differ or one is the person's own file, which only Settings chooses.
    public static NotificationSound? SharedSound(NotificationOptions options, IReadOnlyList<string> keys) =>
        keys.Select(options.SoundFor).Distinct().ToArray() is [var sound] && sound != NotificationSound.Custom ? sound : null;

    public static NotificationOptions WithSound(NotificationOptions options, IReadOnlyList<string> keys, NotificationSound sound) =>
        keys.Aggregate(options, (changed, key) => changed.WithSound(key, sound));

    // ---- The log ----

    public const string ShownLine = "setup wizard shown";

    // via: done (Done on the last step), skipped (Skip or Esc) or closed (the window closing with them open).
    public static string DoneLine(string via, int changed, bool restart) =>
        $"setup wizard done via={via} changed={changed} restart={(restart ? "yes" : "no")}";
}

// Each setting's own change, as Settings makes it (MainWindow.Setup).
internal interface ISetupWrites
{
    void Theme(string theme);
    void ServiceIcons(bool on);
    void Notifications(bool on);
    void Detail(NotificationDetail detail);
    void SenderPhoto(bool on);
    void Sound(NotificationSound sound);
    Task StartWithWindows(bool on);
}
