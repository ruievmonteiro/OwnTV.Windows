using OwnTV.Core.Ports;
using OwnTV.Core.Playback;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Provider lessons (<see cref="IProviderLessonStore"/>) on the existing general-settings
/// document (`general.values` JSON in <c>windows_meta</c>) — no schema change. Saves go
/// through <see cref="MobileGeneralSettingsStore.UpdateAsync"/>'s atomic read-modify-write,
/// so a lesson write cannot clobber a concurrent general-settings edit. Device-local like
/// Core's store: the blob lives outside backups/sync by construction of that document's use.
/// </summary>
public sealed class MobileProviderLessonStore(MobileGeneralSettingsStore general) : IProviderLessonStore
{
    private readonly MobileGeneralSettingsStore _general = general ?? throw new ArgumentNullException(nameof(general));

    public async Task<string?> LoadAsync(CancellationToken ct = default)
    {
        var settings = await _general.LoadAsync(ct).ConfigureAwait(false);
        return settings.Get(ProviderLessonCodec.SettingsKey);
    }

    public async Task SaveAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        await _general.UpdateAsync(current => current.With(ProviderLessonCodec.SettingsKey, text), ct)
            .ConfigureAwait(false);
    }
}
