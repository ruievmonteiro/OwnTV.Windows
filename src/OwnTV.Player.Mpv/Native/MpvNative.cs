using System.Runtime.InteropServices;

namespace OwnTV.Player.Mpv.Native;

internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    PlaybackRestart = 21,
    PropertyChange = 22
}

internal enum MpvFormat
{
    None = 0,
    String = 1,
    Flag = 3,
    Int64 = 4,
    Double = 5
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    internal int EventId;
    internal int Error;
    internal ulong ReplyUserData;
    internal IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventProperty
{
    internal IntPtr Name;
    internal int Format;
    internal IntPtr Data;
}

/// <summary><c>mpv_event_log_message</c>: prefix/text are UTF-8 strings owned by libmpv
/// until the next event; copy what is needed while handling the event.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MpvLogMessage
{
    internal IntPtr Prefix;
    internal int Level;
    internal IntPtr Text;
    internal int LogLevel;
}

/// <summary>Minimal libmpv client API surface needed by the M0 embedding spike.</summary>
internal static class MpvNative
{
    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_create")]
    internal static extern IntPtr Create();

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_initialize")]
    internal static extern int Initialize(IntPtr ctx);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_terminate_destroy")]
    internal static extern void TerminateDestroy(IntPtr ctx);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_set_option_string")]
    internal static extern int SetOptionString(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_set_property_string")]
    internal static extern int SetPropertyString(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_get_property_string")]
    internal static extern IntPtr GetPropertyString(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_command")]
    internal static extern int Command(IntPtr ctx, [In] IntPtr[] args);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_observe_property")]
    internal static extern int ObserveProperty(
        IntPtr ctx,
        ulong replyUserData,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_wait_event")]
    internal static extern IntPtr WaitEvent(IntPtr ctx, double timeoutSeconds);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_request_log_messages")]
    internal static extern int RequestLogMessages(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_free")]
    internal static extern void Free(IntPtr ptr);

    [DllImport(MpvLibrary.DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mpv_error_string")]
    internal static extern IntPtr ErrorString(int error);

    internal static string DescribeError(int error)
    {
        var ptr = ErrorString(error);
        return ptr == IntPtr.Zero ? $"mpv error {error}" : Marshal.PtrToStringUTF8(ptr) ?? $"mpv error {error}";
    }
}
