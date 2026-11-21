namespace OwnTV.Backup.Own;

/// <summary>
/// Byte-level constants of the .own container. The plain magic is kept byte-for-byte
/// compatible with the M2 sync wire format; the encrypted magic is new in M3.
/// </summary>
public static class FormatConstants
{
    public const string Magic = "OWNTVBK1";
    public const string EncryptedMagic = "OWNTVENC1";
    public const string BackupEntry = "backup.json";
    public const string WallpaperPrefix = "wallpaper/";
    public const string SubtitlesPrefix = "subtitles/";
    public const string AvatarsPrefix = "avatars/";
    public const int HeaderLengthSize = 4;
    public const int MaxBodyBytes = 256 * 1024 * 1024;
}
