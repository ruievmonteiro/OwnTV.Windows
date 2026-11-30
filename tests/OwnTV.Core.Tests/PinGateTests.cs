using OwnTV.Core.Ports;

namespace OwnTV.Core.Tests;

public sealed class PinGateTests
{
    [Fact]
    public void WrongEntries_LockOneDoorOnlyUntilTheClockAdvances()
    {
        var now = 0L;
        var gate = new PinGate(() => now);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False(gate.Verify(PinDoor.Settings, "0000", "1234").Accepted);
        }

        var refused = gate.Verify(PinDoor.Settings, "1234", "1234");
        Assert.False(refused.Accepted);
        Assert.Equal(30, refused.WaitSeconds);
        Assert.True(gate.Verify(PinDoor.Category, "1234", "1234").Accepted);

        now = 30_001L;
        Assert.True(gate.Verify(PinDoor.Settings, "1234", "1234").Accepted);
        Assert.Equal(0, gate.WaitSeconds(PinDoor.Settings));
    }

    [Fact]
    public void CorrectEntry_ResetsFailureCount()
    {
        var gate = new PinGate(() => 0);
        gate.Verify(PinDoor.Profile, "0000", "1234");
        gate.Verify(PinDoor.Profile, "0000", "1234");
        Assert.True(gate.Verify(PinDoor.Profile, "1234", "1234").Accepted);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.False(gate.Verify(PinDoor.Profile, "0000", "1234").Accepted);
        }

        Assert.True(gate.Verify(PinDoor.Profile, "1234", "1234").Accepted);
    }

    [Fact]
    public void AnyStoredHash_CanOpenTheDoor()
    {
        var gate = new PinGate();
        Assert.True(gate.Verify(PinDoor.Settings, "2222", "1111", "2222").Accepted);
        Assert.False(gate.Verify(PinDoor.Settings, "3333", "1111", "2222").Accepted);
    }
}
