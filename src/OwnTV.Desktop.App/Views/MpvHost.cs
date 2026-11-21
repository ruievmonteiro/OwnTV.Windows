using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using OwnTV.Application.Ports;
using OwnTV.Desktop.App.Interop;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Native child window that receives the mpv video output via the "wid" option.
/// The handle is handed to IPlaybackService and cleared on teardown.
/// </summary>
public sealed class MpvHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int WmLButtonDown = 0x0201;
    private const long DoubleClickMs = 500;

    private readonly IPlaybackService _playback;
    private long _lastClickTick;

    /// <summary>Raised when the native video area receives a double-click.</summary>
    public event EventHandler? VideoDoubleClicked;

    public MpvHost(IPlaybackService playback)
    {
        _playback = playback;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var hwnd = NativeMethods.CreateWindowEx(
            0,
            "STATIC",
            string.Empty,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren,
            0,
            0,
            1,
            1,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the mpv host window");
        }

        _playback.HostHandle = hwnd;
        return new HandleRef(this, hwnd);
    }

    /// <summary>
    /// The native child window owns mouse input over the video, so WPF never sees
    /// double-clicks there. Detect two left presses and notify the player window.
    /// </summary>
    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmLButtonDown)
        {
            var now = Environment.TickCount64;
            if (now - _lastClickTick <= DoubleClickMs)
            {
                _lastClickTick = 0;
                VideoDoubleClicked?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else
            {
                _lastClickTick = now;
            }
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _playback.HostHandle = 0;
        NativeMethods.DestroyWindow(hwnd.Handle);
    }
}
