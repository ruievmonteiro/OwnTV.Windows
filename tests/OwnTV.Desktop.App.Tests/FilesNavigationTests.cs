using System.IO;
using OwnTV.Core.Files;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Files browsing navigation logic (plan D.7): stack push/pop, breadcrumb jumps, root reset and
/// sort application over synthetic temp folders. No window is created.
/// </summary>
public sealed class FilesNavigationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "owntv-files-nav-" + Guid.NewGuid().ToString("N"));

    public FilesNavigationTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Films", "2024"));
        Directory.CreateDirectory(Path.Combine(_root, "Music"));
        File.WriteAllBytes(Path.Combine(_root, "Films", "b.mkv"), new byte[200]);
        File.WriteAllBytes(Path.Combine(_root, "Films", "a.mkv"), new byte[100]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort temp cleanup */ }
    }

    private string In(params string[] parts) => Path.Combine([_root, .. parts]);

    [Fact]
    public void Stack_StartsAtRoot_CannotGoBack()
    {
        var state = new FilesNavigationState(_root + Path.DirectorySeparatorChar);

        Assert.Equal(_root, state.CurrentPath);
        Assert.False(state.CanGoBack);
        Assert.False(state.Back());
        Assert.Equal(_root, state.CurrentPath);
    }

    [Fact]
    public void Enter_PushesAndBack_Pops()
    {
        var state = new FilesNavigationState(_root);
        var films = state.Enter(In("Films"));
        var year = state.Enter(In("Films", "2024"));

        Assert.Equal(3, state.Depth);
        Assert.Equal(year, state.CurrentPath);
        Assert.True(state.CanGoBack);

        Assert.True(state.Back());
        Assert.Equal(films, state.CurrentPath);
        Assert.True(state.Back());
        Assert.Equal(_root, state.CurrentPath);
        Assert.False(state.Back());
    }

    [Fact]
    public void Enter_SameFolder_IsNoOp_AndPathsAreNormalized()
    {
        var state = new FilesNavigationState(_root);
        state.Enter(In("Films") + Path.DirectorySeparatorChar);
        var depth = state.Depth;

        state.Enter(In("Films"));

        Assert.Equal(depth, state.Depth);
        Assert.Equal(In("Films"), state.CurrentPath);
    }

    [Fact]
    public void JumpToBreadcrumb_TruncatesStack()
    {
        var state = new FilesNavigationState(_root);
        state.Enter(In("Films"));
        state.Enter(In("Films", "2024"));

        state.JumpTo(0);

        Assert.Equal(_root, state.CurrentPath);
        Assert.Single(state.Breadcrumbs);
        Assert.Throws<ArgumentOutOfRangeException>(() => state.JumpTo(5));
    }

    [Fact]
    public void Reset_ReplacesRoot()
    {
        var state = new FilesNavigationState(_root);
        state.Enter(In("Films"));

        state.Reset(In("Music"));

        Assert.Equal(In("Music"), state.CurrentPath);
        Assert.Equal(1, state.Depth);
        Assert.False(state.CanGoBack);
    }

    [Fact]
    public void Breadcrumbs_LabelsUseFolderNamesAndRootPath()
    {
        var state = new FilesNavigationState(_root);
        state.Enter(In("Films"));

        var labels = state.Breadcrumbs.Select(FilesNavigationState.LabelFor).ToArray();

        Assert.Equal(2, labels.Length);
        Assert.Equal("Films", labels[1]);
        Assert.False(string.IsNullOrWhiteSpace(labels[0]));
    }

    [Fact]
    public async Task Sort_AppliesToListingFoldersFirstThenSize()
    {
        var state = new FilesNavigationState(_root);
        state.Enter(In("Films"));

        // The view's sort seam: FileListing.Visible consumed with the Files sort/defaults.
        var entries = new List<LocalFile>
        {
            new(In("Films", "b.mkv"), "b.mkv", LocalFileKind.Video, 200),
            new(In("Films", "a.mkv"), "a.mkv", LocalFileKind.Video, 100),
            new(In("Films", "2024"), "2024", LocalFileKind.Folder),
        };
        var listing = new FileListing(entries);

        Assert.Equal(
            ["2024", "a.mkv", "b.mkv"],
            listing.Visible(FileSort.Size, descending: false).Select(file => file.Name).ToArray());
        Assert.Equal(
            ["2024", "b.mkv", "a.mkv"],
            listing.Visible(FileSort.Size, descending: true).Select(file => file.Name).ToArray());
        _ = state.CurrentPath; // navigation state itself stays folder-only
        await Task.CompletedTask;
    }
}
