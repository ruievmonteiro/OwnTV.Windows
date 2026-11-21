using OwnTV.Backup.Own;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Filesystem-backed assets referenced by .own backups. Names are validated by
/// <see cref="AssetPaths"/> before a file is created, so an imported backup cannot
/// write outside the asset root.
/// </summary>
public sealed class AssetFileStore
{
    private readonly string _root;

    public AssetFileStore(string? root = null)
    {
        _root = Path.GetFullPath(root ?? DefaultRoot);
    }

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OwnTV",
        "assets");

    public async Task<IReadOnlyDictionary<string, byte[]>> LoadAsync(CancellationToken ct)
    {
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!Directory.Exists(_root))
        {
            return assets;
        }

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(_root, file).Replace('\\', '/');
            if (!AssetPaths.IsValid(name))
            {
                continue;
            }

            assets[name] = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }

        return assets;
    }

    public async Task<int> ApplyAsync(IReadOnlyDictionary<string, byte[]> assets, CancellationToken ct)
    {
        var count = 0;
        foreach (var (name, bytes) in assets)
        {
            AssetPaths.Validate(name);
            var path = Resolve(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    private string Resolve(string name)
    {
        var path = Path.GetFullPath(Path.Combine(
            _root,
            name.Replace('/', Path.DirectorySeparatorChar)));

        if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Invalid asset path: '{name}'.");
        }

        return path;
    }
}
