namespace OwnTV.Player.Mpv.Native;

/// <summary>
/// Native library name resolved by the platform loader.
/// The pinned x64 binary is copied to the output directory by the M0 build step.
/// </summary>
public static class MpvLibrary
{
    public const string DllName = "mpv-2";
}
