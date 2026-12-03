using Windows.ApplicationModel;

namespace MessageLink.App.Services;

// "Start with Windows" for the Store package. A package's registry writes are its own (MSIX registry virtualization), so a
// Run value it wrote would never be seen by Windows at sign-in; it has the startup task its manifest declares instead
// (installer\Package.appxmanifest, TaskId below). Windows starts that with no arguments and activation kind StartupTask,
// which App treats as --background. The user's Startup apps page writes the same task's state, so DisabledByUser is
// Windows' "turned off" and cannot be undone from here (RequestEnableAsync leaves it as it is).
internal static class PackagedStartup
{
    internal const string TaskId = "MessagesStartup";

    public static bool Applies => AppPaths.IsPackaged && !AppPaths.IsIsolated;

    private static StartupTask Task() => StartupTask.GetAsync(TaskId).AsTask().GetAwaiter().GetResult();

    public static StartupState Read() => Of(Task().State);

    // enabled | disabled | unknown, as StartupRegistration.Approval says it for the Run value.
    public static string Approval()
    {
        try { return Task().State switch { StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => "enabled", StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy => "disabled", _ => "unknown" }; }
        catch (Exception) { return "unknown"; }
    }

    // set | removed | unchanged | failed, as StartupRegistration.Set.
    public static string Set(bool on, out string? error)
    {
        error = null;
        try
        {
            var task = Task();
            if (on)
            {
                if (task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy) return "unchanged";
                if (task.State != StartupTaskState.Disabled) return "unchanged";
                var state = task.RequestEnableAsync().AsTask().GetAwaiter().GetResult();
                return state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy ? "set" : "unchanged";
            }
            if (task.State != StartupTaskState.Enabled) return "unchanged";
            task.Disable();
            return "removed";
        }
        catch (Exception failure)
        {
            error = failure.GetType().Name;
            return "failed";
        }
    }

    private static StartupState Of(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => StartupState.On,
        StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy => StartupState.DisabledByWindows,
        _ => StartupState.Off,
    };
}
