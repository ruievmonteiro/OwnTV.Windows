using Microsoft.Win32.SafeHandles;

namespace OwnTV.Player.Mpv.Native;

internal sealed class MpvHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal MpvHandle()
        : base(ownsHandle: true)
    {
    }

    internal void Assign(IntPtr handle) => SetHandle(handle);

    protected override bool ReleaseHandle()
    {
        if (!IsInvalid)
        {
            MpvNative.TerminateDestroy(handle);
        }

        return true;
    }
}
