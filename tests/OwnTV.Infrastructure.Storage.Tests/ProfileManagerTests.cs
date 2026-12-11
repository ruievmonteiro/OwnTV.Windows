using OwnTV.Application.Profiles;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class ProfileManagerTests
{
    [Fact]
    public async Task ProfilesRoundTripSwitchAndProtectTheLastOne()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var manager = new ProfileManager(new SqliteProfileRepository(temp.Database));
        var main = await manager.CurrentAsync(ct);
        Assert.NotNull(main);

        var kid = await manager.CreateAsync("Kids", true, "1234", ct);
        Assert.True(kid.IsKids);
        Assert.True(await manager.VerifyAsync(kid.Id, "1234", ct));
        Assert.False(await manager.VerifyAsync(kid.Id, "0000", ct));
        Assert.False(await manager.SwitchAsync(kid.Id, "0000", ct));
        Assert.True(await manager.SwitchAsync(kid.Id, "1234", ct));
        Assert.Equal(kid.Id, (await manager.CurrentAsync(ct))!.Id);

        await manager.UpdateAsync(kid.Id, "Kids 2", false, null, true, ct);
        Assert.False(await manager.VerifyAsync(kid.Id, "1234", ct));
        Assert.Contains(await manager.ListAsync(ct), profile =>
            profile.Id == kid.Id && profile.Name == "Kids 2");

        await manager.DeleteAsync(kid.Id, ct);
        Assert.Single(await manager.ListAsync(ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.DeleteAsync(main.Id, ct));
    }

    [Fact]
    public async Task DeletingAnotherProfileKeepsTheActiveOne()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var manager = new ProfileManager(new SqliteProfileRepository(temp.Database));
        var main = await manager.CurrentAsync(ct);
        var guest = await manager.CreateAsync("Guest", false, null, ct);

        await manager.DeleteAsync(guest.Id, ct);

        Assert.Equal(main!.Id, (await manager.CurrentAsync(ct))!.Id);
    }

    [Fact]
    public async Task LegacyPlainPinStillVerifiesAfterMigration()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var manager = new ProfileManager(new SqliteProfileRepository(temp.Database));
        var current = (await manager.CurrentAsync(ct))!;

        await using (var connection = await temp.Database.OpenAsync(ct))
        await using (var command = connection.Command("UPDATE profiles SET `pinHash` = $pin WHERE id = $id;"))
        {
            command.Parameters.AddWithValue("$pin", "1234");
            command.Parameters.AddWithValue("$id", current.Id);
            await command.ExecuteNonQueryAsync(ct);
        }

        Assert.True(await manager.VerifyAsync(current.Id, "1234", ct));
        Assert.False(await manager.VerifyAsync(current.Id, "0000", ct));
    }
}
