namespace OwnTV.Backup.Own;

/// <summary>
/// Byte-level constants of the .own container. Data contract only;
/// codec logic belongs to a later milestone.
/// </summary>
public static class FormatConstants
{
    public const string Magic = "OWNTVBK1";
    public const string BackupEntry = "backup.json";
    public const string WallpaperPrefix = "wallpaper/";
    public const string SubtitlesPrefix = "subtitles/";
    public const string AvatarsPrefix = "avatars/";
    public const int HeaderLengthSize = 4;
}
