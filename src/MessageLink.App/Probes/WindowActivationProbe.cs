using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// Runs before account/DI startup. Exercises the same ownership and activation wiring
// used by MediaWindow, with unrelated synthetic windows standing in for another app.
internal sealed class WindowActivationProbe : App
{
    private readonly System.Text.StringBuilder report = new();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var root = new Grid();
        var harness = new Window { Title = "Message Link synthetic photo activation checks", Content = root };
        root.Loaded += async (_, _) =>
        {
            try
            {
                foreach (var context in new[] { "main window", "conversation window" }) await CheckAsync(context);
            }
            catch (Exception error) { Environment.ExitCode = 1; report.AppendLine("FAIL " + error); }
            finally
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "window-activation-probe-result.txt"), report.ToString());
                harness.Close(); Exit();
            }
        };
        harness.Activate();
    }

    private async Task CheckAsync(string context)
    {
        var controls = new Button { Content = "Synthetic conversation controls", IsEnabled = false };
        var owner = new Window { Title = "Synthetic " + context, Content = controls };
        var photo = new Window { Title = "Synthetic photo", Content = new TextBlock { Text = "Generated viewer stand-in" } };
        var other = new Window { Title = "Synthetic unrelated window", Content = new TextBlock { Text = "No accounts or network" } };
        var photoClosed = false;
        photo.Closed += (_, _) => { photoClosed = true; controls.IsEnabled = true; };
        using var ownership = new OwnedWindowActivation(owner, photo);
        var ownerHandle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        var photoHandle = WinRT.Interop.WindowNative.GetWindowHandle(photo);
        var otherHandle = WinRT.Interop.WindowNative.GetWindowHandle(other);
        try
        {
            owner.Activate(); photo.Activate(); await Task.Delay(250);
            EstablishSyntheticForeground(photo);
            await WaitAsync(() => GetForegroundWindow() == photoHandle);
            Check(GetWindow(photoHandle, 4) == ownerHandle, "photo has its native owner"); // GW_OWNER
            Check((GetWindowLongPtr(photoHandle, -20).ToInt64() & 8) == 0, "photo is not globally topmost");
            WindowActivation.BringToFront(other); await Task.Delay(100);
            var foreground = GetForegroundWindow();
            Check(foreground == otherHandle, $"another window can take focus (actual={(foreground == ownerHandle ? "owner" : foreground == photoHandle ? "photo" : foreground == otherHandle ? "other" : "outside fixture")})");
            WindowActivation.BringToFront(owner); await WaitAsync(() => GetForegroundWindow() == photoHandle);
            Check(!controls.IsEnabled && Above(photoHandle, ownerHandle), "returning to the blocked owner reveals and focuses its photo");

            ((OverlappedPresenter)photo.AppWindow.Presenter).Minimize();
            WindowActivation.BringToFront(other); await Task.Delay(100);
            WindowActivation.BringToFront(owner);
            await WaitAsync(() => GetForegroundWindow() == photoHandle && !IsIconic(photoHandle));
            Check(true, "returning restores an independently minimized photo");

            ((OverlappedPresenter)owner.AppWindow.Presenter).Minimize(); await Task.Delay(150);
            Check(!IsWindowVisible(photoHandle), "minimizing the owner also hides its photo");
            WindowActivation.BringToFront(owner);
            await WaitAsync(() => GetForegroundWindow() == photoHandle && IsWindowVisible(photoHandle));
            Check(true, "restoring the owner restores its photo");

            WindowActivation.BringToFront(owner);
            WindowActivation.BringToFront(other); await Task.Delay(250);
            Check(GetForegroundWindow() == otherHandle, "a queued callback does not steal focus after switching away again");

            WindowActivation.BringToFront(owner);
            photo.Close(); await Task.Delay(150);
            WindowActivation.BringToFront(owner); await Task.Delay(150);
            Check(photoClosed && controls.IsEnabled && GetForegroundWindow() == ownerHandle,
                "closing the photo releases controls and detaches activation forwarding");
        }
        finally
        {
            if (!photoClosed) photo.Close();
            other.Close(); owner.Close();
            await Task.Delay(100);
        }

        void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(context + ": " + description);
            report.AppendLine("PASS " + context + ": " + description);
        }
    }

    private static async Task WaitAsync(Func<bool> ready)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && start.ElapsedMilliseconds < 2000) await Task.Delay(20);
        if (!ready()) throw new InvalidOperationException("Synthetic foreground/restore did not settle.");
    }
    private static bool Above(nint photo, nint owner)
    {
        for (var next = GetWindow(photo, 2); next != 0; next = GetWindow(next, 2)) // GW_HWNDNEXT
            if (next == owner) return true;
        return false;
    }
    private static void EstablishSyntheticForeground(Window window)
    {
        // Automation starts in the background, without the foreground grant a real
        // taskbar click supplies. Establish that starting condition once for the test;
        // every tested transition thereafter uses the unmodified production helper.
        var current = GetCurrentThreadId();
        var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var attached = foreground != 0 && foreground != current && AttachThreadInput(current, foreground, true);
        try { WindowActivation.BringToFront(window); }
        finally { if (attached) AttachThreadInput(current, foreground, false); }
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
}
