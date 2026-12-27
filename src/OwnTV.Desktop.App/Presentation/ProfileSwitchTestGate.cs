using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Step 11B.7E opt-in test gate for deterministic SHUTDOWN-04 validation on the real
/// MainWindow. Strictly disabled unless <see cref="EnvironmentVariableName"/> is set to a
/// valid absolute directory AND <see cref="PointEnvironmentVariableName"/> selects the
/// supported <c>post-persist</c> point (the harness sets these only on the shutdown-04
/// child process). When disabled every entry point is a no-op: no file I/O, no waiting,
/// no behavior change, and <see cref="WrapRepository(IProfileRepository)"/> returns the
/// original repository instance unwrapped.
///
/// The wrapper sits between <c>ProfileManager</c> and the real
/// <c>SqliteProfileRepository</c>: it awaits the real <c>SetCurrentAsync</c> (SQLite
/// commit of <c>active_profile_id</c>) first, records <c>persistence-committed</c>, then
/// holds the return of <c>SetCurrentAsync</c> — and therefore the
/// <c>ProfileManager.Changed</c> invocation that follows it — until the harness publishes
/// the matching release file. The wrapper never invokes <c>Changed</c> itself and never
/// touches SQLite directly. <c>ProfileManager</c>, persistence semantics and schema are
/// unchanged.
/// </summary>
internal static class ProfileSwitchTestGate
{
    internal const string EnvironmentVariableName = "OWNTV_PROFILE_SWITCH_GATE_DIR";
    internal const string PointEnvironmentVariableName = "OWNTV_PROFILE_SWITCH_GATE_POINT";

    /// <summary>The only supported synchronization point in this step.</summary>
    internal const string SupportedPoint = "post-persist";

    /// <summary>Per-operation bound; expiry records <c>timeout</c> and throws (fail loud).</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

    private static readonly object EventsLock = new();
    private static long _operationSequence;
    private static volatile string? _lastOperationId;
    private static readonly ConcurrentDictionary<long, string> LastOperationByProfile = new();

    /// <summary>
    /// Resolves the gate directory from the environment. Absent/empty = disabled (null).
    /// Present but not fully-qualified = explicit configuration error.
    /// </summary>
    internal static string? ResolveGateDirectory()
    {
        var value = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(value))
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariableName} must be a fully-qualified absolute directory path, got '{value}'.");
        }

        return Path.GetFullPath(value);
    }

    internal static string ResolvePoint() =>
        ResolvePoint(Environment.GetEnvironmentVariable(PointEnvironmentVariableName));

    /// <summary>Unset/blank selects the supported default point; anything else is explicit.</summary>
    internal static string ResolvePoint(string? value) =>
        string.IsNullOrWhiteSpace(value) ? SupportedPoint : value.Trim();

    internal static bool IsSupportedPoint(string? value) =>
        string.Equals(ResolvePoint(value), SupportedPoint, StringComparison.Ordinal);

    /// <summary>
    /// Production composition entry point. Returns <paramref name="inner"/> unwrapped when
    /// the gate is disabled (no directory configured, or an unsupported point selected).
    /// </summary>
    internal static IProfileRepository WrapRepository(IProfileRepository inner) =>
        WrapRepository(inner, ResolveGateDirectory(), ResolvePoint(), DefaultTimeout);

    /// <summary>
    /// Test-visible overload with explicit configuration. Disabled (null directory or
    /// unsupported point) returns <paramref name="inner"/> itself; a relative directory
    /// is an explicit configuration error.
    /// </summary>
    internal static IProfileRepository WrapRepository(
        IProfileRepository inner, string? gateDirectory, string? point, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (gateDirectory is null || !IsSupportedPoint(point))
        {
            return inner;
        }

        if (!Path.IsPathFullyQualified(gateDirectory))
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariableName} must be a fully-qualified absolute directory path, got '{gateDirectory}'.");
        }

        return new ProfileSwitchTestRepository(inner, Path.GetFullPath(gateDirectory), timeout ?? DefaultTimeout);
    }

    internal static string BuildOperationId(int processId, long sequence, long targetProfileId) =>
        $"pid{processId}-switch{sequence}-p{targetProfileId}";

    internal static string ReachFileName(string operationId) => $"reach-{operationId}.json";

    internal static string ReleaseFileName(string operationId) => $"release-{operationId}.go";

    internal static long NextSequence() => Interlocked.Increment(ref _operationSequence);

    internal static string? LastOperationId => _lastOperationId;

    internal static void NoteOperationStarted(string operationId, long targetProfileId)
    {
        _lastOperationId = operationId;
        LastOperationByProfile[targetProfileId] = operationId;
    }

    /// <summary>
    /// Records <c>switch-started</c> from the wrapper before the real persistence call.
    /// Contained: instrumentation failures never escape into the switch path; a missing
    /// event makes the harness classify the run NOT VERIFIED rather than passing.
    /// </summary>
    internal static void RecordSwitchStarted(string operationId, long targetProfileId, string phase, string gateDirectory)
    {
        NoteOperationStarted(operationId, targetProfileId);
        TryAppendEvent(gateDirectory, Event("switch-started", operationId, targetProfileId, phase));
    }

    internal static void RecordPersistenceCommitted(string operationId, long targetProfileId, string phase, string gateDirectory) =>
        TryAppendEvent(gateDirectory, Event("persistence-committed", operationId, targetProfileId, phase, new Dictionary<string, object?>
        {
            ["committed"] = true,
            ["innerResult"] = "completed",
        }));

    internal static void RecordBarrierReached(string operationId, long targetProfileId, string phase, string gateDirectory, TimeSpan timeout)
    {
        PublishReach(gateDirectory, operationId);
        TryAppendEvent(gateDirectory, Event("barrier-reached", operationId, targetProfileId, phase, new Dictionary<string, object?>
        {
            ["committed"] = true,
            ["timeoutSeconds"] = timeout.TotalSeconds,
        }));
    }

    internal static void RecordBarrierReleased(string operationId, long targetProfileId, string phase, string gateDirectory, TimeSpan elapsed) =>
        TryAppendEvent(gateDirectory, Event("barrier-released", operationId, targetProfileId, phase, new Dictionary<string, object?>
        {
            ["elapsedMs"] = elapsed.TotalMilliseconds,
        }));

    internal static void RecordTimeout(string operationId, long targetProfileId, string phase, string gateDirectory, TimeSpan timeout) =>
        TryAppendEvent(gateDirectory, Event("timeout", operationId, targetProfileId, phase, new Dictionary<string, object?>
        {
            ["timeoutSeconds"] = timeout.TotalSeconds,
            ["detail"] = $"gate release not published within {timeout.TotalSeconds:F0}s",
        }));

    /// <summary>
    /// Optional direct observation from <c>SettingsView.SwitchProfileAsync</c>: recorded
    /// only after the real <c>SwitchAsync</c> await actually returned. Strict no-op when
    /// disabled; never throws.
    /// </summary>
    internal static void RecordSwitchReturned(long targetProfileId, bool result)
    {
        try
        {
            var gateDirectory = ResolveGateDirectory();
            if (gateDirectory is null || !IsSupportedPoint(ResolvePoint()))
            {
                return;
            }

            LastOperationByProfile.TryGetValue(targetProfileId, out var operationId);
            TryAppendEvent(gateDirectory, Event(
                "switch-returned", operationId, targetProfileId, SupportedPoint,
                new Dictionary<string, object?> { ["result"] = result }));
        }
        catch
        {
            // Instrumentation must never introduce failures into production/UI paths.
        }
    }

    /// <summary>
    /// Optional direct observation from <c>MainWindow.OnClosed</c>: recorded only when
    /// <c>OnClosed</c> actually executes. Strict no-op when disabled; never throws; does
    /// not imply any task or cleanup completed.
    /// </summary>
    internal static void RecordShutdownObserved()
    {
        try
        {
            var gateDirectory = ResolveGateDirectory();
            if (gateDirectory is null || !IsSupportedPoint(ResolvePoint()))
            {
                return;
            }

            TryAppendEvent(gateDirectory, Event("shutdown-observed", _lastOperationId, null, SupportedPoint, new Dictionary<string, object?>
            {
                ["wasClosedState"] = true,
            }));
        }
        catch
        {
            // Instrumentation must never introduce failures during shutdown.
        }
    }

    private static Dictionary<string, object?> Event(
        string eventName, string? operationId, long? targetProfileId, string phase,
        Dictionary<string, object?>? extra = null)
    {
        var evt = new Dictionary<string, object?>
        {
            ["event"] = eventName,
            ["operationId"] = operationId,
            ["pid"] = Environment.ProcessId,
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["targetProfileId"] = targetProfileId,
            ["phase"] = phase,
            ["gate"] = "profile-switch",
        };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                evt[pair.Key] = pair.Value;
            }
        }

        return evt;
    }

    private static void PublishReach(string gateDirectory, string operationId)
    {
        try
        {
            Directory.CreateDirectory(gateDirectory);
            var reachPath = Path.Combine(gateDirectory, ReachFileName(operationId));
            var tmpPath = reachPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["operationId"] = operationId,
                ["pid"] = Environment.ProcessId,
                ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            });
            File.WriteAllText(tmpPath, payload + "\n", Encoding.UTF8);
            try
            {
                File.Move(tmpPath, reachPath);
            }
            catch (IOException) when (File.Exists(reachPath))
            {
                // Duplicate publication for the same operation: reach evidence already exists.
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
        }
        catch
        {
            // Contained: the barrier-reached event remains the mandatory evidence.
        }
    }

    private static void TryAppendEvent(string gateDirectory, Dictionary<string, object?> evt)
    {
        try
        {
            Directory.CreateDirectory(gateDirectory);
            var line = JsonSerializer.Serialize(evt);
            lock (EventsLock)
            {
                File.AppendAllText(Path.Combine(gateDirectory, "events.jsonl"), line + "\n", Encoding.UTF8);
            }
        }
        catch
        {
            // Contained: instrumentation failures never escape; missing mandatory evidence
            // is classified NOT VERIFIED by the harness, never treated as PASS.
        }
    }
}

/// <summary>
/// Opt-in <see cref="IProfileRepository"/> wrapper for SHUTDOWN-04. Every method passes
/// through to the real repository unchanged except <see cref="SetCurrentAsync"/>, which
/// awaits the real persistence first and then holds its return (still before
/// <c>ProfileManager.Changed</c>) until the harness publishes the release file.
/// </summary>
internal sealed class ProfileSwitchTestRepository(
    IProfileRepository inner, string gateDirectory, TimeSpan timeout) : IProfileRepository
{
    internal const string Phase = "post-persist-pre-changed";

    public Task<Profile?> CurrentAsync(CancellationToken ct) => inner.CurrentAsync(ct);

    public Task<Profile> GetAsync(long id, CancellationToken ct) => inner.GetAsync(id, ct);

    public Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct) => inner.ListAsync(ct);

    public Task<Profile> CreateAsync(string name, bool isKids, string? pinHash, CancellationToken ct) =>
        inner.CreateAsync(name, isKids, pinHash, ct);

    public Task UpdateAsync(long id, string name, bool isKids, string? pinHash, CancellationToken ct) =>
        inner.UpdateAsync(id, name, isKids, pinHash, ct);

    public Task DeleteAsync(long id, CancellationToken ct) => inner.DeleteAsync(id, ct);

    public async Task SetCurrentAsync(long id, CancellationToken ct)
    {
        var operationId = ProfileSwitchTestGate.BuildOperationId(
            Environment.ProcessId, ProfileSwitchTestGate.NextSequence(), id);
        ProfileSwitchTestGate.RecordSwitchStarted(operationId, id, Phase, gateDirectory);

        // Real persistence first, with the original token/arguments unchanged. If the
        // inner call fails, no commit event is recorded and the exception propagates
        // exactly as the unwrapped repository would.
        await inner.SetCurrentAsync(id, ct).ConfigureAwait(false);

        ProfileSwitchTestGate.RecordPersistenceCommitted(operationId, id, Phase, gateDirectory);
        ProfileSwitchTestGate.RecordBarrierReached(operationId, id, Phase, gateDirectory, timeout);

        var releasePath = Path.Combine(gateDirectory, ProfileSwitchTestGate.ReleaseFileName(operationId));
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt + timeout;
        while (!File.Exists(releasePath))
        {
            if (DateTime.UtcNow >= deadline)
            {
                ProfileSwitchTestGate.RecordTimeout(operationId, id, Phase, gateDirectory, timeout);
                throw new TimeoutException(
                    $"ProfileSwitchTestGate timed out after {timeout.TotalSeconds:F0}s waiting for '{releasePath}'.");
            }

            await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
        }

        ProfileSwitchTestGate.RecordBarrierReleased(operationId, id, Phase, gateDirectory, DateTime.UtcNow - startedAt);
    }
}
