using OwnTV.Application.Vod;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Navigation restoration requested together with a Home load (e.g. after a confirmed
/// favorite toggle). The coordinator binds it to exactly one generation and the profile
/// context captured when that load begins; a context mismatch drops the restoration.
/// </summary>
public sealed record PendingHomeNavigationRequest<TNavigation>(
    ProfileContext Context,
    TNavigation Navigation);

/// <summary>Pending navigation owned by exactly one load generation and profile context.</summary>
public sealed record PendingHomeNavigation<TNavigation>(
    int Generation,
    ProfileContext Context,
    TNavigation Navigation);

/// <summary>UI callbacks for a coordinator-driven load. Invoked only for the current, valid load.</summary>
public sealed record HomeLoadCallbacks<TNavigation, TResult>(
    Action? OnStarted = null,
    Action<TResult, PendingHomeNavigation<TNavigation>?>? OnSuccess = null,
    Action<Exception>? OnError = null);

/// <summary>Presentation payload produced by one Home load (trending heroes + library rows).</summary>
public sealed record HomeLoadData(IReadOnlyList<HomeHeroItem> Heroes, HomeContentRows ContentRows);

/// <summary>
/// Owns the Home load lifecycle extracted from MainWindow: generation counter,
/// CancellationTokenSource lifecycle, current-load ownership, pending navigation state,
/// profile-context validation, stale-result rejection, error reporting and
/// profile-change invalidation. Only the latest generation whose captured
/// <see cref="ProfileContext"/> is still current may apply content or report errors;
/// a stale completion can never clear a newer load's pending navigation.
/// </summary>
public sealed class HomeLoadCoordinator<TNavigation, TResult>
{
    private readonly Func<ProfileContext> _captureContext;
    private readonly Func<CancellationToken, int, Task<TResult>> _load;
    private readonly HomeLoadCallbacks<TNavigation, TResult> _callbacks;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private int _generation;
    private ProfileContext _currentContext;
    private PendingHomeNavigation<TNavigation>? _pending;
    private Task? _currentTask;
    private bool _isShutdown;

    public HomeLoadCoordinator(
        Func<ProfileContext> captureContext,
        Func<CancellationToken, int, Task<TResult>> load,
        HomeLoadCallbacks<TNavigation, TResult>? callbacks = null)
    {
        _captureContext = captureContext ?? throw new ArgumentNullException(nameof(captureContext));
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _callbacks = callbacks ?? new HomeLoadCallbacks<TNavigation, TResult>();
    }

    public int CurrentGeneration
    {
        get { lock (_gate) { return _generation; } }
    }

    public ProfileContext CurrentContext
    {
        get { lock (_gate) { return _currentContext; } }
    }

    public PendingHomeNavigation<TNavigation>? PendingNavigation
    {
        get { lock (_gate) { return _pending; } }
    }

    public Task? CurrentTask
    {
        get { lock (_gate) { return _currentTask; } }
    }

    /// <summary>True after <see cref="Shutdown"/>: terminal — no load may begin or apply afterwards.</summary>
    public bool IsShutdown
    {
        get { lock (_gate) { return _isShutdown; } }
    }

    /// <summary>
    /// Cancels any previous load, increments the generation, captures the current profile
    /// context, registers the supplied pending navigation for this generation only (a load
    /// without one never reuses an older pending state) and starts the load.
    /// </summary>
    /// <returns>The new load generation.</returns>
    public int BeginLoad(PendingHomeNavigationRequest<TNavigation>? pendingRequest = null)
    {
        int generation;
        CancellationToken token;
        ProfileContext context;
        lock (_gate)
        {
            if (_isShutdown)
            {
                // Terminal shutdown: reject safely without starting work or burning a generation.
                return _generation;
            }

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            generation = ++_generation;
            context = _captureContext();
            _currentContext = context;
            _pending = pendingRequest is not null && pendingRequest.Context == context
                ? new PendingHomeNavigation<TNavigation>(
                    generation, context, pendingRequest.Navigation)
                : null;
        }

        var task = RunLoadAsync(generation, context, token);
        lock (_gate)
        {
            // A reentrant BeginLoad/Invalidate from a synchronous callback may already have
            // superseded this generation; only claim ownership if still current.
            if (_generation == generation)
            {
                _currentTask = task;
            }
        }

        return generation;
    }

    /// <summary>
    /// Invalidates the current load for a profile change: cancels the token, burns a
    /// generation so in-flight completions are stale even if they ignore cancellation,
    /// clears pending restoration and re-anchors the current context. Starts no load;
    /// callers start a new load only when Home is active (then the then-current context
    /// is captured by <see cref="BeginLoad"/>).
    /// </summary>
    public void InvalidateForProfileChange()
    {
        lock (_gate)
        {
            if (_isShutdown)
            {
                return; // Already terminal; invalidation must never revive a shut-down coordinator.
            }

            InvalidateLocked(_captureContext());
        }
    }

    /// <summary>
    /// Profile-change entry point for notifications that may not have changed the effective
    /// context (profile rename, create/update/delete of a non-active profile). Captures the
    /// effective context and compares it — ProfileId, Version and KidsOnly — against the
    /// context this coordinator currently owns. When unchanged, the current generation, load
    /// and pending navigation are preserved untouched and <c>false</c> is returned. When
    /// changed, the current load is invalidated exactly like
    /// <see cref="InvalidateForProfileChange"/> and <c>true</c> is returned so the caller may
    /// start a fresh load (only when Home is active). Ordinary invalidation is not terminal:
    /// a later <see cref="BeginLoad"/> still works.
    /// </summary>
    public bool InvalidateForProfileChangeIfContextChanged()
    {
        lock (_gate)
        {
            if (_isShutdown)
            {
                return false;
            }

            var captured = _captureContext();
            if (captured == _currentContext)
            {
                return false;
            }

            InvalidateLocked(captured);
            return true;
        }
    }

    /// <summary>
    /// Terminal shutdown, distinct from ordinary generation invalidation: cancels and releases
    /// the current load, burns a generation so in-flight completions are stale, clears pending
    /// navigation and permanently rejects subsequent <see cref="BeginLoad"/> calls (they return
    /// the current generation without starting work). Idempotent — repeated calls are safe.
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            if (_isShutdown)
            {
                return;
            }

            _isShutdown = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _generation++;
            _pending = null;
            _currentTask = null;
        }
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void InvalidateLocked(ProfileContext context)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _generation++;
        _pending = null;
        _currentTask = null;
        _currentContext = context;
    }

    /// <summary>
    /// True when <paramref name="generation"/> is still the current load generation for
    /// <paramref name="context"/> and that context is still the active profile context.
    /// Used to revalidate deferred callbacks after pending ownership has been released.
    /// </summary>
    public bool IsCurrent(int generation, ProfileContext context)
    {
        lock (_gate)
        {
            return !_isShutdown &&
                   generation == _generation &&
                   _currentContext == context &&
                   _captureContext() == context;
        }
    }

    private async Task RunLoadAsync(int generation, ProfileContext context, CancellationToken token)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(generation, context, token))
            {
                return; // Superseded or shut down before the load even started: no callbacks.
            }
        }

        _callbacks.OnStarted?.Invoke();
        TResult result;
        try
        {
            result = await _load(token, generation).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Expected on supersede/shutdown/profile change: never an error, never clears
            // replacement state.
            return;
        }
        catch (Exception ex)
        {
            PendingHomeNavigation<TNavigation>? ownedPending;
            lock (_gate)
            {
                if (!IsCurrentLocked(generation, context, token))
                {
                    return;
                }

                ownedPending = _pending;
                if (ownedPending is not null &&
                    ownedPending.Generation == generation &&
                    ownedPending.Context == context)
                {
                    _pending = null;
                }
            }

            _callbacks.OnError?.Invoke(ex);
            return;
        }

        PendingHomeNavigation<TNavigation>? pendingForApply;
        lock (_gate)
        {
            if (!IsCurrentLocked(generation, context, token))
            {
                return;
            }

            pendingForApply = _pending is { } pending &&
                              pending.Generation == generation &&
                              pending.Context == context
                ? pending
                : null;
        }

        _callbacks.OnSuccess?.Invoke(result, pendingForApply);

        lock (_gate)
        {
            // Clear only the pending state this generation consumed; a newer load's
            // pending state (registered reentrantly during the callback) is untouched.
            if (pendingForApply is not null &&
                _pending?.Generation == pendingForApply.Generation &&
                _pending.Context == pendingForApply.Context)
            {
                _pending = null;
            }
        }
    }

    /// <summary>Caller holds <see cref="_gate"/>. Current means: not shut down, latest generation, not cancelled, same profile context.</summary>
    private bool IsCurrentLocked(int generation, ProfileContext context, CancellationToken token) =>
        !_isShutdown &&
        generation == _generation &&
        !token.IsCancellationRequested &&
        _captureContext() == context;
}
