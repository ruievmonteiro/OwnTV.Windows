using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Profiles;

/// <summary>Local profile lifecycle: validation, PIN hashing and the active-profile boundary.</summary>
public sealed class ProfileManager(IProfileRepository repository, PinGate? gate = null)
{
    private readonly PinGate _gate = gate ?? new PinGate();

    public event EventHandler? Changed;

    public Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct = default) =>
        repository.ListAsync(ct);

    public Task<Profile?> CurrentAsync(CancellationToken ct = default) =>
        repository.CurrentAsync(ct);

    public async Task<Profile> CreateAsync(
        string name, bool isKids, string? pin, CancellationToken ct = default)
    {
        var clean = ValidateName(name);
        await EnsureUniqueAsync(clean, null, ct).ConfigureAwait(false);
        var created = await repository.CreateAsync(
            clean, isKids, HashPin(pin), ct).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return created;
    }

    public async Task UpdateAsync(
        long id, string name, bool isKids, string? pin, bool changePin, CancellationToken ct = default)
    {
        var existing = await repository.GetAsync(id, ct).ConfigureAwait(false);
        var clean = ValidateName(name);
        await EnsureUniqueAsync(clean, id, ct).ConfigureAwait(false);
        var hash = changePin ? HashPin(pin) : existing.PinHash;
        await repository.UpdateAsync(id, clean, isKids, hash, ct).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> VerifyAsync(long id, string pin, CancellationToken ct = default)
    {
        var profile = await repository.GetAsync(id, ct).ConfigureAwait(false);
        return profile.PinHash is not null && _gate.Verify(PinDoor.Profile, pin, profile.PinHash).Accepted;
    }

    public async Task<bool> SwitchAsync(long id, string? pin, CancellationToken ct = default)
    {
        var profile = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (profile.PinHash is not null &&
            !_gate.Verify(PinDoor.Profile, pin ?? string.Empty, profile.PinHash).Accepted)
        {
            return false;
        }

        await repository.SetCurrentAsync(id, ct).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var profiles = await repository.ListAsync(ct).ConfigureAwait(false);
        if (profiles.Count <= 1)
        {
            throw new InvalidOperationException("At least one profile must remain.");
        }

        var current = await repository.CurrentAsync(ct).ConfigureAwait(false);
        var remaining = profiles.Where(profile => profile.Id != id).ToList();
        if (remaining.Count == profiles.Count)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }

        await repository.DeleteAsync(id, ct).ConfigureAwait(false);
        if (current?.Id == id)
        {
            await repository.SetCurrentAsync(remaining[0].Id, ct).ConfigureAwait(false);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task EnsureUniqueAsync(string name, long? exceptId, CancellationToken ct)
    {
        var profiles = await repository.ListAsync(ct).ConfigureAwait(false);
        if (profiles.Any(profile => profile.Id != exceptId &&
            string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"A profile named '{name}' already exists.");
        }
    }

    private static string? HashPin(string? pin) =>
        string.IsNullOrWhiteSpace(pin) ? null : ProfilePin.Hash(pin.Trim());

    private static string ValidateName(string name)
    {
        var clean = name.Trim();
        if (clean.Length is < 1 or > 32)
        {
            throw new ArgumentException("Profile names must have between 1 and 32 characters.", nameof(name));
        }

        return clean;
    }
}
