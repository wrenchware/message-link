using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Content;
using MessageLink.Presentation.Services;
using Windows.Graphics;

namespace MessageLink.App.Views;

// A transparent, non-activating native host. Only its composition tree changes during animation; the HWND stays
// stationary. Picture placement and rounded clipping share one compositor-owned progress value.
internal sealed class CompositionPhotoTransition : IDisposable
{
    private static readonly WindowProcedure procedure = WindowProc;
    private static ushort windowClass;
    private nint window;
    private readonly Compositor compositor;
    private DesktopChildSiteBridge? bridge;
    private ContentIsland? island;
    private readonly ContainerVisual root;
    private readonly SpriteVisual picture;
    private readonly CompositionVisualSurface surface;
    private readonly CompositionSurfaceBrush brush;
    private readonly CompositionRoundedRectangleGeometry outline;
    private readonly CompositionGeometricClip clip;
    private readonly CompositionPropertySet position;
    private bool disposed;
#if DEBUG
    internal double? ProbeMilliseconds { get; set; }
    internal static int ProbeCompletedAnimations { get; private set; }
#endif

    internal CompositionPhotoTransition(nint owner, Visual source, PhotoRect sourceRect, RectInt32 screenBounds,
        PhotoOpenPlan plan, float scale)
    {
        compositor = source.Compositor;
        root = compositor.CreateContainerVisual();
        picture = compositor.CreateSpriteVisual();
        surface = compositor.CreateVisualSurface();
        brush = compositor.CreateSurfaceBrush(surface);
        outline = compositor.CreateRoundedRectangleGeometry();
        clip = compositor.CreateGeometricClip(outline);
        position = compositor.CreatePropertySet();
        try
        {
            EnsureClass();
            // A tile may straddle the viewer's edge. The transparent host covers both endpoints so its HWND never
            // crops the composition clip, including at negative desktop coordinates and fractional DPI scales.
            var left = Math.Min(0, (int)Math.Floor(plan.Start.X * scale));
            var top = Math.Min(0, (int)Math.Floor(plan.Start.Y * scale));
            var right = Math.Max(screenBounds.Width, (int)Math.Ceiling((plan.Start.X + plan.Start.Width) * scale));
            var bottom = Math.Max(screenBounds.Height, (int)Math.Ceiling((plan.Start.Y + plan.Start.Height) * scale));
            screenBounds = new(screenBounds.X + left, screenBounds.Y + top, right - left, bottom - top);
            PhotoRect Shift(PhotoRect rect) => rect with { X = rect.X - left / scale, Y = rect.Y - top / scale };
            plan = new(Shift(plan.Start), Shift(plan.StartPicture), Shift(plan.Landing));
            // NOREDIRECTIONBITMAP gives the composition island a transparent host, with no black HWND backing.
            // TOOLWINDOW and NOACTIVATE keep the transition out of Alt+Tab and preserve the viewer's keyboard focus.
            window = CreateWindowExW(0x00200000 | 0x00000080 | 0x08000000, "MessageLink.PhotoTransition", "Photo transition",
                0x80000000, screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height, owner, 0, GetModuleHandleW(null), 0);
            if (window == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var disabled = 1u; // DWMNCRP_DISABLED / DWMWCP_DONOTROUND: the composition clip owns the outline.
            DwmSetWindowAttribute(window, 2, ref disabled, 4);
            DwmSetWindowAttribute(window, 33, ref disabled, 4);
            surface.SourceVisual = source;
            surface.SourceOffset = new((float)sourceRect.X, (float)sourceRect.Y);
            surface.SourceSize = new((float)sourceRect.Width, (float)sourceRect.Height);
            brush.Stretch = CompositionStretch.Fill;
            picture.Brush = brush;
            root.Children.InsertAtTop(picture);
            root.Size = new(screenBounds.Width, screenBounds.Height);
            root.Clip = clip;
            outline.CornerRadius = new(8 * scale);
            position.InsertScalar("Progress", 0);
            SetRect("StartPicture", plan.StartPicture, scale);
            SetRect("Landing", plan.Landing, scale);
            SetRect("StartShape", plan.Start, scale);
            Bind(picture, "Offset", "Vector3(Lerp(p.StartPictureOffset.X, p.LandingOffset.X, p.Progress), Lerp(p.StartPictureOffset.Y, p.LandingOffset.Y, p.Progress), 0)");
            Bind(picture, "Size", "Lerp(p.StartPictureSize, p.LandingSize, p.Progress)");
            Bind(outline, "Offset", "Lerp(p.StartShapeOffset, p.LandingOffset, p.Progress)");
            Bind(outline, "Size", "Lerp(p.StartShapeSize, p.LandingSize, p.Progress)");
            island = ContentIsland.Create(root);
            bridge = DesktopChildSiteBridge.Create(compositor, Microsoft.UI.Win32Interop.GetWindowIdFromWindow(window));
            bridge.OverrideScale = 1;
            bridge.Connect(island);
            bridge.MoveAndResize(new RectInt32(0, 0, screenBounds.Width, screenBounds.Height));
            bridge.Show();
        }
        catch { Dispose(); throw; }
    }

    private void SetRect(string name, PhotoRect rectangle, float scale)
    {
        position.InsertVector2(name + "Offset", new((float)rectangle.X * scale, (float)rectangle.Y * scale));
        position.InsertVector2(name + "Size", new((float)rectangle.Width * scale, (float)rectangle.Height * scale));
    }

    private void Bind(CompositionObject target, string property, string expression)
    {
        using var animation = compositor.CreateExpressionAnimation(expression);
        animation.SetReferenceParameter("p", position);
        target.StartAnimation(property, animation);
    }

    internal async Task ShowAsync(bool closing, CancellationToken token)
    {
        position.InsertScalar("Progress", closing ? 1 : 0);
        await CommitAsync(token);
        token.ThrowIfCancellationRequested();
        if (disposed) throw new OperationCanceledException();
        ShowWindow(window, 4); // SW_SHOWNOACTIVATE
        await CommitAsync(token);
        token.ThrowIfCancellationRequested();
    }

    internal Task CommitAsync(CancellationToken token) =>
        compositor.RequestCommitAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(2), token);

    internal async Task AnimateAsync(bool closing, CancellationToken token, double? milliseconds = null)
    {
#if DEBUG
        milliseconds ??= ProbeMilliseconds;
#endif
        ObjectDisposedException.ThrowIf(disposed, this);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        using var ease = compositor.CreateCubicBezierEasingFunction(new(0.65f, 0), new(0.35f, 1));
        animation.InsertKeyFrame(0, closing ? 1 : 0);
        animation.InsertKeyFrame(1, closing ? 0 : 1, ease);
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds ?? (closing ? PhotoOpenTransition.ClosingMilliseconds : PhotoOpenTransition.Milliseconds));
        void Finished(object sender, CompositionBatchCompletedEventArgs args) => completed.TrySetResult();
        batch.Completed += Finished;
        try
        {
            position.StartAnimation("Progress", animation);
            batch.End();
            await completed.Task.WaitAsync(animation.Duration + TimeSpan.FromSeconds(2), token);
#if DEBUG
            ProbeCompletedAnimations++;
#endif
        }
        finally { batch.Completed -= Finished; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (window != 0) ShowWindow(window, 0);
        bridge?.Dispose(); island?.Dispose();
        picture.Dispose(); root.Dispose(); clip.Dispose(); outline.Dispose(); brush.Dispose(); surface.Dispose(); position.Dispose();
        if (window != 0) { DestroyWindow(window); window = 0; }
    }

    private static void EnsureClass()
    {
        if (windowClass != 0) return;
        var registration = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(procedure),
            Instance = GetModuleHandleW(null), ClassName = "MessageLink.PhotoTransition"
        };
        windowClass = RegisterClassExW(ref registration);
        if (windowClass == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    private static nint WindowProc(nint handle, uint message, nint wParam, nint lParam) =>
        message == 0x0084 ? -1 : message == 0x0021 ? 3 : DefWindowProcW(handle, message, wParam, lParam);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Size, Style; public nint Procedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background;
        public string? MenuName; public string ClassName; public nint SmallIcon;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y, int width, int height, nint owner, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint window, int command);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, uint size);
}
