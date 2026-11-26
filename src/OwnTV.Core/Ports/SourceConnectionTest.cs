namespace OwnTV.Core.Ports;

/// <summary>Result of a one-shot reachability and subscription check on a provider.</summary>
public abstract record SourceTestResult
{
    /// <summary>The host answered and accepted the credentials. Provider-supplied fields are optional.</summary>
    public sealed record Ok(
        long? ExpiryMs = null,
        string? ExpiryText = null,
        string? Status = null,
        bool Trial = false,
        int ActiveConnections = -1,
        int MaxConnections = 0) : SourceTestResult;

    /// <summary>The host answered but refused the credentials.</summary>
    public sealed record AuthFailed : SourceTestResult;

    /// <summary>The host answered, but the subscription itself has run out.</summary>
    public sealed record Expired(long? ExpiryMs) : SourceTestResult;

    /// <summary>The host could not be reached; the detail is technical and belongs in the log.</summary>
    public sealed record Unreachable(string? Detail) : SourceTestResult;

    /// <summary>This build has no client for the provider type.</summary>
    public sealed record Unsupported(string Detail) : SourceTestResult;
}

/// <summary>The remembered stream ceiling of one source, plus the user's override.</summary>
public sealed record ConnectionLimitInfo(
    int Streams = 0,
    DateTimeOffset? MeasuredAtUtc = null,
    bool AtLeast = false,
    bool Ignore = false)
{
    public bool IsKnown => Streams > 0;
}

/// <summary>Which stream and attempt the connection measurement is on.</summary>
public sealed record ProbeProgress(int Stream, int Attempt, int MaxStreams);

public enum ProbeOutcome
{
    Flowing,
    NeverStarted,
    EarlierStreamDied
}

public abstract record ConnectionProbeResult
{
    public sealed record Limit(int Streams, bool AtLeast) : ConnectionProbeResult;

    public sealed record Unknown : ConnectionProbeResult;
}

public abstract record ProbeStep
{
    public sealed record OpenStream(int Slot, int Attempt) : ProbeStep;

    public sealed record Finished(ConnectionProbeResult Result) : ProbeStep;
}

/// <summary>
/// Decides how many simultaneous streams survived without touching the network. Four slots are
/// opened in turn; an early stream dying when a newcomer starts reveals the provider's ceiling.
/// </summary>
public sealed class ConnectionProbeRun
{
    public const int MaxStreams = 4;
    public const int AttemptsPerSlot = 2;

    private int _flowing;
    private int _attempt = 1;
    private ConnectionProbeResult? _result;

    public ProbeStep Next() => _result is not null
        ? new ProbeStep.Finished(_result)
        : new ProbeStep.OpenStream(_flowing + 1, _attempt);

    public void Record(ProbeOutcome outcome)
    {
        if (_result is not null)
        {
            return;
        }

        if (outcome == ProbeOutcome.Flowing)
        {
            _flowing++;
            _attempt = 1;
            if (_flowing >= MaxStreams)
            {
                _result = new ConnectionProbeResult.Limit(_flowing, AtLeast: true);
            }

            return;
        }

        if (_attempt < AttemptsPerSlot)
        {
            _attempt++;
            return;
        }

        _result = _flowing == 0
            ? new ConnectionProbeResult.Unknown()
            : new ConnectionProbeResult.Limit(_flowing, AtLeast: false);
    }

    /// <summary>Ends the probe when the deadline or the candidate list runs out.</summary>
    public ConnectionProbeResult Confirm() =>
        _result ?? (_flowing > 0
            ? new ConnectionProbeResult.Limit(_flowing, AtLeast: true)
            : new ConnectionProbeResult.Unknown());

    public void Finish(ConnectionProbeResult result) => _result ??= result;
}

/// <summary>Per-source connection limit and ignore flag, stored in the settings table.</summary>
public interface ISourceConnectionTestStore
{
    Task<ConnectionLimitInfo> LoadAsync(long sourceId, CancellationToken ct = default);

    Task SaveAsync(long sourceId, ConnectionLimitInfo info, CancellationToken ct = default);

    Task RemoveSourceAsync(long sourceId, CancellationToken ct = default);
}
