using System.IO;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Folder navigation stack for the Files browser (plan D.7): the current folder plus every
/// ancestor entered since the root, so Back pops one level and breadcrumbs can jump to any
/// ancestor. Pure logic over normalized paths — no WPF, no IO — so it is unit-testable directly.
/// </summary>
public sealed class FilesNavigationState
{
    private readonly List<string> _stack = [];

    public FilesNavigationState(string rootPath)
    {
        _stack.Add(Normalize(rootPath));
    }

    /// <summary>The folder currently shown (stack top).</summary>
    public string CurrentPath => _stack[^1];

    /// <summary>Stack depth: 1 means the root the user started from.</summary>
    public int Depth => _stack.Count;

    /// <summary>Whether Back stays inside the Files stack (false at the root).</summary>
    public bool CanGoBack => _stack.Count > 1;

    /// <summary>Root-first ancestor paths, for breadcrumbs.</summary>
    public IReadOnlyList<string> Breadcrumbs => _stack.ToList();

    /// <summary>Descends into <paramref name="folderPath"/> (no-op when already current).</summary>
    public string Enter(string folderPath)
    {
        var normalized = Normalize(folderPath);
        if (!string.Equals(normalized, CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            _stack.Add(normalized);
        }

        return CurrentPath;
    }

    /// <summary>Pops one level. Returns false at the root (the shell's Back takes over there).</summary>
    public bool Back()
    {
        if (_stack.Count <= 1)
        {
            return false;
        }

        _stack.RemoveAt(_stack.Count - 1);
        return true;
    }

    /// <summary>Truncates the stack to the breadcrumb at <paramref name="index"/>.</summary>
    public void JumpTo(int index)
    {
        if ((uint)index >= (uint)_stack.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        _stack.RemoveRange(index + 1, _stack.Count - index - 1);
    }

    /// <summary>Restarts navigation at a new root (the folder picker / shell re-entry).</summary>
    public void Reset(string rootPath)
    {
        _stack.Clear();
        _stack.Add(Normalize(rootPath));
    }

    /// <summary>Display label for a breadcrumb: the folder name, or the full path at a drive root.</summary>
    public static string LabelFor(string path)
    {
        var normalized = Normalize(path);
        var name = Path.GetFileName(normalized);
        return string.IsNullOrWhiteSpace(name) ? normalized : name;
    }

    /// <summary>Absolute path without a trailing separator (except the filesystem root itself).</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }
}
