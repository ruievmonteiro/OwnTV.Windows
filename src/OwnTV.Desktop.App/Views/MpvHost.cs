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

    private readonly IPlaybackService _playback;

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

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _playback.HostHandle = 0;
        NativeMethods.DestroyWindow(hwnd.Handle);
    }
}
