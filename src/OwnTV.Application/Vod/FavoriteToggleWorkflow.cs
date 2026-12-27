using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>
/// Immutable snapshot of the effective profile context at one instant. <see cref="Version"/>
/// is monotonic: it changes every time the effective (profile, kids) pair changes, including
/// A → B → A transitions, so equality of two snapshots means "same effective context epoch".
/// </summary>
public readonly record struct ProfileContext(long ProfileId, long Version, bool KidsOnly);

/// <summary>Outcome of a favorite toggle executed by <see cref="FavoriteToggleWorkflow"/>.</summary>
public enum FavoriteToggleStatus
{
    /// <summary>Persisted and confirmed in the captured context; reload may be requested.</summary>
    Succeeded,

    /// <summary>Another toggle for the same resolved title and profile is in flight.</summary>
    AlreadyInProgress,

    /// <summary>The item does not resolve to exactly one visible title (missing, ambiguous, incomplete or kids-filtered).</summary>
    TargetNotFound,

    /// <summary>Profile context changed before persistence started; nothing was written.</summary>
    AbortedStaleContext,

    /// <summary>Persistence landed on the captured profile, but the context changed during/after the write; no reload/navigation may follow.</summary>
    PersistedStaleContext,

    /// <summary>Post-write confirmation disagreed with the intended state; no reload follows.</summary>
    VerificationFailed,

    /// <summary>Persistence (or resolution/read) failed with an exception.</summary>
    Failed,

    /// <summary>The operation was cancelled by the caller.</summary>
    Cancelled
}

/// <summary>
/// Result of a favorite toggle. <see cref="Context"/> is the profile context captured at the
/// start; callers must re-check it against the current context before touching UI or navigation.
/// </summary>
public sealed record FavoriteToggleResult(
    FavoriteToggleStatus Status,
    ProfileContext Context,
    VodTitle? Title = null,
    bool? NewFavoriteState = null,
    string? ErrorMessage = null);

/// <summary>
/// Testable favorite-toggle workflow: captures the profile context, resolves the target with
/// <see cref="VodTargetResolver"/> (episodes target their parent series), serializes toggles per
/// (profile, resolved title), reads state, revalidates the context before writing, persists and
/// confirms under the captured profile, revalidates again, and only then reports success — the
/// single point from which a navigation capture / Home reload may be requested. A stale operation
/// never redirects its write and never triggers the success callback.
/// </summary>
public sealed class FavoriteToggleWorkflow
{
    private readonly VodLibraryService _library;
    private readonly VodTargetResolver _resolver;
    private readonly Func<ProfileContext> _captureContext;
    private readonly Action<FavoriteToggleResult>? _onConfirmedSuccess;
    private readonly HashSet<(long ProfileId, string TitleKey)> _inFlight = [];
    private readonly object _gate = new();

    public FavoriteToggleWorkflow(
        VodLibraryService library,
        IVodQuery query,
        Func<ProfileContext> captureContext,
        Action<FavoriteToggleResult>? onConfirmedSuccess = null)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _resolver = new VodTargetResolver(query ?? throw new ArgumentNullException(nameof(query)));
        _captureContext = captureContext ?? throw new ArgumentNullException(nameof(captureContext));
        _onConfirmedSuccess = onConfirmedSuccess;
    }

    public async Task<FavoriteToggleResult> ToggleAsync(string itemKey, CancellationToken ct = default)
    {
        var result = await ToggleCoreAsync(itemKey, ct).ConfigureAwait(false);
        if (result.Status == FavoriteToggleStatus.Succeeded)
        {
            _onConfirmedSuccess?.Invoke(result);
        }

        return result;
    }

    private async Task<FavoriteToggleResult> ToggleCoreAsync(string itemKey, CancellationToken ct)
    {
        var captured = _captureContext();
        (long ProfileId, string TitleKey)? guardKey = null;
        try
        {
            var target = await _resolver.ResolveAsync(itemKey, ct).ConfigureAwait(false);
            if (!target.IsResolved || target.Title is null ||
                !AdultCategoryClassifier.Allows(captured.KidsOnly, target.Title.CategoryName))
            {
                return new FavoriteToggleResult(FavoriteToggleStatus.TargetNotFound, captured);
            }

            var title = target.Title;
            guardKey = (captured.ProfileId, title.Key.Value);
            lock (_gate)
            {
                if (!_inFlight.Add(guardKey.Value))
                {
                    return new FavoriteToggleResult(
                        FavoriteToggleStatus.AlreadyInProgress, captured, title);
                }
            }

            var isFavorite = await _library
                .IsFavoriteAsync(title.Key, captured.ProfileId, ct)
                .ConfigureAwait(false);
            var newState = !isFavorite;

            if (_captureContext() != captured)
            {
                return new FavoriteToggleResult(
                    FavoriteToggleStatus.AbortedStaleContext, captured, title, newState);
            }

            await _library
                .SetFavoriteAsync(title, newState, captured.ProfileId, ct)
                .ConfigureAwait(false);

            var confirmed = await _library
                .IsFavoriteAsync(title.Key, captured.ProfileId, ct)
                .ConfigureAwait(false);
            if (confirmed != newState)
            {
                return new FavoriteToggleResult(
                    FavoriteToggleStatus.VerificationFailed, captured, title, newState);
            }

            if (_captureContext() != captured)
            {
                return new FavoriteToggleResult(
                    FavoriteToggleStatus.PersistedStaleContext, captured, title, newState);
            }

            return new FavoriteToggleResult(FavoriteToggleStatus.Succeeded, captured, title, newState);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new FavoriteToggleResult(FavoriteToggleStatus.Cancelled, captured);
        }
        catch (Exception ex)
        {
            return new FavoriteToggleResult(FavoriteToggleStatus.Failed, captured, ErrorMessage: ex.Message);
        }
        finally
        {
            if (guardKey is { } key)
            {
                lock (_gate)
                {
                    _inFlight.Remove(key);
                }
            }
        }
    }
}
