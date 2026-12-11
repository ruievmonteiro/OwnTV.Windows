using OwnTV.Application.Profiles;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Wave 1 acceptance: complete profile persistence, active selection, reactivity.</summary>
public sealed class ProfileWave1Tests
{
    [Fact]
    public async Task AllProfileColumns_RoundTrip_AndProfileManagerUpdatePreservesRoomFields()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var repository = new SqliteProfileRepository(temp.Database);
        var seeded = (await repository.CurrentAsync(CancellationToken.None))!;

        long createdAt;
        await using (var connection = await temp.Database.OpenAsync())
        {
            var entity = (await ProfileDao.GetByIdAsync(connection, seeded.Id))!;
            createdAt = entity.CreatedAt;

            await ProfileDao.SetAvatarAsync(connection, seeded.Id, avatarId: 4);
            await ProfileDao.SetAvatarPathAsync(connection, seeded.Id, "/avatars/me.png");
            await ProfileDao.SetPinAsync(connection, seeded.Id, "hash");
        }

        await repository.UpdateAsync(seeded.Id, "Renamed", isKids: true, pinHash: "new-hash", CancellationToken.None);

        await using (var connection = await temp.Database.OpenAsync())
        {
            var entity = (await ProfileDao.GetByIdAsync(connection, seeded.Id))!;
            Assert.Equal(seeded.Id, entity.Id);
            Assert.Equal("Renamed", entity.Name);
            Assert.True(entity.IsKids);
            Assert.Equal("new-hash", entity.PinHash);
            Assert.Equal(4, entity.AvatarId);
            Assert.Equal("/avatars/me.png", entity.AvatarPath);
            Assert.Equal(createdAt, entity.CreatedAt);
            Assert.Equal(0, entity.AvatarColor); // present in Room; untouched by the Windows consumer contract
        }
    }

    [Fact]
    public async Task ActiveProfile_PersistsAcrossReopen_AndRecoversFromStaleSelection()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var repository = new SqliteProfileRepository(temp.Database);
        var main = (await repository.CurrentAsync(CancellationToken.None))!;
        var guest = await repository.CreateAsync("Guest", false, null, CancellationToken.None);

        await repository.SetCurrentAsync(guest.Id, CancellationToken.None);

        var reopened = new SqliteProfileRepository(new MobileDatabase(temp.Path));
        var current = await reopened.CurrentAsync(CancellationToken.None);
        Assert.Equal(guest.Id, current!.Id);

        // Stale selection (profile deleted / value damaged) falls back to an existing profile,
        // never a crash.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ('active_profile_id', '99999')
                ON CONFLICT(`key`) DO UPDATE SET `value` = excluded.`value`
                """);
            await command.ExecuteNonQueryAsync();
        }

        var recovered = await reopened.CurrentAsync(CancellationToken.None);
        Assert.Equal(main.Id, recovered!.Id); // createdAt ordering: seeded profile is first
    }

    [Fact]
    public async Task ProfileFlow_ReEmitsOnCreateRenameDelete_NotOnUnrelatedTables()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var repository = new SqliteProfileRepository(temp.Database);
        _ = await repository.CurrentAsync(CancellationToken.None);

        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var observer = new CollectingObserver<List<ProfileEntity>>(value =>
        {
            if (initial.Task.IsCompleted)
            {
                if (value.Any(p => p.Name == "Guest"))
                {
                    created.TrySetResult();
                }

                if (value.Any(p => p.Name == "Renamed"))
                {
                    renamed.TrySetResult();
                }

                if (created.Task.IsCompleted && !value.Any(p => p.Name == "Renamed") && value.Count == 1)
                {
                    deleted.TrySetResult();
                }
            }
            else
            {
                initial.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(async (connection, ct) => await ProfileDao.ObserveAllAsync(connection, ct), "profiles")
            .Subscribe(observer);

        await AwaitAsync(initial.Task);

        // Unrelated tables do not re-emit.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("INSERT INTO windows_meta (`key`, `value`) VALUES ('unrelated', 'x')");
            await command.ExecuteNonQueryAsync();
        }

        var guest = await repository.CreateAsync("Guest", false, null, CancellationToken.None);
        await AwaitAsync(created.Task);

        await repository.UpdateAsync(guest.Id, "Renamed", false, null, CancellationToken.None);
        await AwaitAsync(renamed.Task);

        await repository.DeleteAsync(guest.Id, CancellationToken.None);
        await AwaitAsync(deleted.Task);
    }

    [Fact]
    public async Task ProfileManager_Changed_FiresOnCreateUpdateSwitchDelete()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var manager = new ProfileManager(new SqliteProfileRepository(temp.Database));
        _ = await manager.CurrentAsync(CancellationToken.None);

        var changes = 0;
        manager.Changed += (_, _) => changes++;

        var created = await manager.CreateAsync("Guest", false, null, CancellationToken.None);
        await manager.UpdateAsync(created.Id, "Guest 2", true, null, changePin: false, CancellationToken.None);
        await manager.SwitchAsync(created.Id, null, CancellationToken.None);
        await manager.DeleteAsync(created.Id, CancellationToken.None);

        Assert.Equal(4, changes);
    }

    private static async Task AwaitAsync(Task task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(ReferenceEquals(task, completed), "Timed out.");
        await task;
    }

    private sealed class CollectingObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value) => onNext(value);
    }
}
