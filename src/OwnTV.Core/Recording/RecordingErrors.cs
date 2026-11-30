namespace OwnTV.Core.Recording;

/// <summary>
/// Stable codes for capture refusals. A code may be followed by '|' and localizable arguments;
/// the shell maps the code to PT-PT/EN-US text without the Application layer owning resources.
/// </summary>
public static class RecordingErrors
{
    public const string ChannelMissing = "Recording.Error.ChannelMissing";
    public const string Drm = "Recording.Error.Drm";
    public const string ProviderLink = "Recording.Error.ProviderLink";
    public const string NoSpace = "Recording.Error.NoSpace";
    public const string NotHttp = "Recording.Error.NotHttp";
    public const string ResolveFailed = "Recording.Error.ResolveFailed";
    public const string TooShort = "Recording.Error.TooShort";
    public const string StoppedEarly = "Recording.Error.StoppedEarly";
    public const string CaptureFailed = "Recording.Error.CaptureFailed";
}
