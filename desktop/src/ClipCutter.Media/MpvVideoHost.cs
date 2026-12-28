using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace ClipCutter.Media;

public sealed partial class MpvVideoHost : NativeControlHost
{
    public static readonly StyledProperty<MpvPlayerController?> ControllerProperty =
        AvaloniaProperty.Register<MpvVideoHost, MpvPlayerController?>(nameof(Controller));

    public MpvPlayerController? Controller
    {
        get => GetValue(ControllerProperty);
        set => SetValue(ControllerProperty, value);
    }

    private nint _childHwnd;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ControllerProperty && _childHwnd != nint.Zero && Controller is not null)
        {
            Controller.AttachToHandle(_childHwnd);
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint wsChild = 0x40000000;
            const uint wsVisible = 0x10000000;
            const uint wsClipSiblings = 0x04000000;
            const uint wsClipChildren = 0x02000000;

            _childHwnd = CreateWindowExW(
                0,
                "STATIC",
                string.Empty,
                wsChild | wsVisible | wsClipSiblings | wsClipChildren,
                0, 0, 100, 100,
                parent.Handle,
                nint.Zero,
                nint.Zero,
                nint.Zero);

            if (_childHwnd != nint.Zero)
            {
                Controller?.AttachToHandle(_childHwnd);
                return new PlatformHandle(_childHwnd, "HWND");
            }
        }

        return base.CreateNativeControlCore(parent);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Controller?.Detach();
        if (_childHwnd != nint.Zero && OperatingSystem.IsWindows())
        {
            DestroyWindow(_childHwnd);
            _childHwnd = nint.Zero;
        }
        else
        {
            base.DestroyNativeControlCore(control);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);
}
