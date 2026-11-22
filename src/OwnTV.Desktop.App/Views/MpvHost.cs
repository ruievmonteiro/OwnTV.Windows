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

    private const int SwHide = 0;
    private const int SwShow = 5;

    private readonly IPlaybackService _playback;
    private nint _hwnd;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Rect rect);

    public event EventHandler? HostCreated;

    public MpvHost(IPlaybackService playback)
    {
        _playback = playback;
    }

    /// <summary>True once WPF has given the embedded window a usable rendering area.</summary>
    public bool HasClientArea =>
        _hwnd != 0 &&
        GetClientRect(_hwnd, out var rect) &&
        rect.Right - rect.Left > 16 &&
        rect.Bottom - rect.Top > 16;

    /// <summary>Keeps the native child from painting over WPF content when the player is closed.</summary>
    public void SetVisible(bool visible)
    {
        if (_hwnd != 0)
        {
            NativeMethods.ShowWindow(_hwnd, visible ? SwShow : SwHide);
        }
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

        _hwnd = hwnd;
        _playback.HostHandle = hwnd;
        HostCreated?.Invoke(this, EventArgs.Empty);
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _hwnd = 0;
        _playback.HostHandle = 0;
        NativeMethods.DestroyWindow(hwnd.Handle);
    }
}
