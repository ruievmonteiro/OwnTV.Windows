using OwnTV.Core.Ports;
using OwnTV.Sync.Local;

namespace OwnTV.Sync.Local.Tests;

/// <summary>Defaults that used to be Windows-only, pinned to the canonical Core 1.0.72 values.</summary>
public sealed class CoreContractAlignmentTests
{
    [Fact]
    public void DefaultPreferencesMatchCore()
    {
        var defaults = SyncPreferences.Default;

        Assert.Equal(SyncProtocol.CoreManualPort, defaults.Port);
        Assert.Equal(6 * 60 * 60_000L, defaults.GapMs);
        Assert.Equal(SyncPreferences.CoreDefaultSections, defaults.Sections);
        Assert.Equal(SyncProtocolMode.Core, defaults.Protocol);
    }

    [Fact]
    public void AgreementIsDueAfterSuccessGapOrFailureBackoff()
    {
        var gap = 6 * 60 * 60_000L;
        var failed = new AutoSyncAgreement(
            DeviceId: "phone",
            Sections: SyncPreferences.CoreDefaultSections.Select(SyncProtocol.ToCoreSectionName).ToHashSet(StringComparer.Ordinal),
            LocalProfileId: 1,
            TheirProfileName: "Pixel",
            GapMs: gap,
            LastAttemptAtUtcMs: 1_000,
            LastSuccessAtUtcMs: 0,
            Failures: 1);

        Assert.Equal(15 * 60_000L, failed.BackoffMs());
        Assert.False(failed.IsDue(1_000 + 15 * 60_000L - 1));
        Assert.True(failed.IsDue(1_000 + 15 * 60_000L));

        var twice = failed with { Failures = 2 };
        Assert.Equal(30 * 60_000L, twice.BackoffMs());

        var healthy = failed with { LastSuccessAtUtcMs = 1_000, Failures = 0 };
        Assert.False(healthy.IsDue(1_000 + gap - 1));
        Assert.True(healthy.IsDue(1_000 + gap));
    }

    [Fact]
    public void PairingKeysAre64LowerHexCharacters()
    {
        var pairing = new PairingState();
        pairing.Begin();

        Assert.Matches("^[0-9a-f]{64}$", pairing.SessionSecret);
        Assert.Matches("^[0-9a-f]{64}$", pairing.HostingSecret);
    }

    [Fact]
    public void BodyLimitsMatchCore()
    {
        Assert.Equal(16 * 1024 * 1024, SyncProtocol.MaxBodyBytes);
        Assert.Equal(64 * 1024, SyncProtocol.MaxFormBodyBytes);
    }
}
