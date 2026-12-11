using OwnTV.Sync.Local;

namespace OwnTV.Sync.Local.Tests;

/// <summary>
/// PairingState lifecycle: PIN validity window, attempt burning, expiry and stop semantics
/// (Wave 6 verification; protocol code and behavior unchanged).
/// </summary>
public sealed class PairingStateTests
{
    [Fact]
    public void CorrectPinValidatesWithinWindow()
    {
        var state = new PairingState();
        var pin = state.Begin();

        Assert.True(state.IsActive);
        Assert.Equal(pin, state.ActivePin);
        Assert.True(state.Validate(pin));
        Assert.False(string.IsNullOrEmpty(state.SessionSecret));
    }

    [Fact]
    public void FiveWrongPinsCloseTheWindow()
    {
        var state = new PairingState();
        var pin = state.Begin();
        var wrong = pin == "000000" ? "111111" : "000000";

        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False(state.Validate(wrong));
        }

        Assert.False(state.IsActive);
        Assert.False(state.Validate(pin)); // even the correct PIN is rejected once burned
        Assert.Null(state.ActivePin);
        Assert.Equal(string.Empty, state.SessionSecret);
    }

    [Fact]
    public async Task ExpiredWindowRejectsPin()
    {
        var state = new PairingState();
        var pin = state.Begin(TimeSpan.FromMilliseconds(30));

        await Task.Delay(90, TestContext.Current.CancellationToken);

        Assert.False(state.IsActive);
        Assert.False(state.Validate(pin));
    }

    [Fact]
    public void StopClearsPinAndSession()
    {
        var state = new PairingState();
        var pin = state.Begin();

        state.Stop();

        Assert.False(state.IsActive);
        Assert.Null(state.ActivePin);
        Assert.Equal(string.Empty, state.SessionSecret);
        Assert.False(state.Validate(pin));
    }
}
