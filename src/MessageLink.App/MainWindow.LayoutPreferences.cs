using Microsoft.UI.Xaml;
using MessageLink.App.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    // A first run's size, in device-independent pixels: wide enough for the list beside a conversation (800) at any scale.
    private const int FirstRunWidth = 1240, FirstRunHeight = 840;
    private bool windowLayoutRestored;
    private int savedWindowWidth = FirstRunWidth, savedWindowHeight = FirstRunHeight;
    private readonly MessageLink.Presentation.Services.DebouncedAsyncWriter<ShellLayout> layoutWriter =
        new(ShellLayoutStore.SaveAsync, TimeSpan.FromMilliseconds(300));

    // Called from the constructor, before the window is first shown, so it opens at its saved size. Resizing and moving a
    // window that has never been shown leaves it hidden; only a maximize would show it (DeferMaximize).
    private void RestoreLayout()
    {
        var value = ShellLayoutStore.Load();
        BeginWindowRestore(value.ConversationWindows);
        threadListWidth = value.ThreadWidth;
        threadListCollapsed = value.ThreadListCollapsed;
        WindowPlacement.Log ??= AppLog.Write;
        if (value.WindowWidth is { } width && value.WindowHeight is { } height)
        {
            // Saved in physical pixels, the unit every saved layout uses. Its place is Windows' own.
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
            savedWindowWidth = Math.Clamp(width, Math.Min(640, area.Width), area.Width);
            savedWindowHeight = Math.Clamp(height, Math.Min(480, area.Height), area.Height);
            AppWindow.Resize(new Windows.Graphics.SizeInt32(savedWindowWidth, savedWindowHeight));
        }
        else
        {
            // Nothing saved yet: the first-run size at the scale of the display it opens on, no larger than that display's
            // work area (so never under the taskbar), centred.
            var placed = WindowPlacement.CenterOnDisplay(AppWindow, FirstRunWidth, FirstRunHeight, 0, 0, "main_first_run");
            savedWindowWidth = placed.Width; savedWindowHeight = placed.Height;
        }
        if (value.Maximized && !DeferMaximize() && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.Maximize();
        windowLayoutRestored = true;
        AppWindow.Changed += (_, _) => QueueWindowSizeSave();
        UpdateLayoutMode();
    }

    private void SaveLayout()
    {
        layoutWriter.Schedule(new(1, false, threadListWidth, false, "Teal" /* unused chat color field */, savedWindowWidth, savedWindowHeight,
            AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized },
            ThreadListCollapsed: threadListCollapsed));
    }

    private void QueueWindowSizeSave()
    {
        if (!windowLayoutRestored || closed || AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter ||
            presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) return;
        if (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Restored)
        { savedWindowWidth = AppWindow.Size.Width; savedWindowHeight = AppWindow.Size.Height; }
        SaveLayout();
    }
}
