namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Versioned migrations for the Mobile-parity database, applied after the Room v57 baseline.
/// Version 1 is the complete Room v57 schema created by <see cref="MobileDatabase.MigrateAsync"/>;
/// only Windows-owned additions or forward Room-reference updates belong here.
/// </summary>
public static class MobileMigrations
{
    public static IReadOnlyList<MobileMigration> All { get; } = [];
}
