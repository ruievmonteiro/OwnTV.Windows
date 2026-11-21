using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

public interface IProfileRepository
{
    Task<Profile?> CurrentAsync(CancellationToken ct);
    Task<Profile> GetAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct);
}

public interface ISourceRepository
{
    Task<IReadOnlyList<Source>> ListAsync(CancellationToken ct);
    Task<Source?> GetAsync(long id, CancellationToken ct);
    Task SetCategoryRegexAsync(long sourceId, string regex, CancellationToken ct = default);
}
