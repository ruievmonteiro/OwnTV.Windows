using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using OwnTV.Application.Files;
using OwnTV.Core.Files;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Device-folder browser (plan D.7): navigates with a breadcrumb stack over
/// <see cref="OwnTV.Application.Files.LocalFilesService"/> listings, opens folders in place and
/// files through the shell's existing local-file playback seam (progress/resume/Next included).
/// Sort choice persists through the general settings document; everything else is view state.
/// </summary>
public sealed partial class FilesView : UserControl
{
    private sealed class FileRow(LocalFile file, string metaText, string resumeText)
    {
        public LocalFile File { get; } = file;
        public string Title { get; } = file.Name;
        public string MetaText { get; } = metaText;
        public string ResumeText { get; } = resumeText;
    }

    private readonly AppServices _services;
    private FilesNavigationState? _state;
    private FileListing? _listing;
    private IReadOnlyList<LocalFile> _visible = [];
    private FileSort _sort = FileSort.Name;
    private bool _descending;
    private CancellationTokenSource? _loadCts;
    private int _loadGeneration;
    private bool _sortReady;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler<LocalFilesService.PlaybackSession>? PlaybackRequested;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? BackRequested;

    public FilesView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        LoadSortFromSettings();
        BuildSortItems();
        T.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) =>
        {
            T.LanguageChanged -= OnLanguageChanged;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
        };
    }

    /// <summary>Shown by the shell when the Files section becomes active (and on profile change).</summary>
    public void Show()
    {
        _state ??= new FilesNavigationState(DefaultRoot());
        _ = LoadCurrentFolderAsync();
        Dispatcher.BeginInvoke(new Action(() => Items.Focus()));
    }

    /// <summary>Reloads the current folder (profile switch refreshes resume badges).</summary>
    public void Refresh() => _ = LoadCurrentFolderAsync();

    private string DefaultRoot() =>
        Directory.Exists(_services.DownloadsDirectory) ? _services.DownloadsDirectory : _services.DataRoot;

    private void LoadSortFromSettings()
    {
        _sort = _services.GeneralSettings.Get("files_sort") switch
        {
            "date" => FileSort.Date,
            "size" => FileSort.Size,
            "type" => FileSort.Type,
            _ => FileSort.Name,
        };
        _descending = _services.GeneralSettings.GetBool("files_sort_descending");
    }

    private void BuildSortItems()
    {
        var previous = _sortReady;
        _sortReady = false;
        SortBox.Items.Clear();
        foreach (var sort in new[] { FileSort.Name, FileSort.Date, FileSort.Size, FileSort.Type })
        {
            var item = new ComboBoxItem
            {
                Content = T.Get("Files.Sort." + sort),
                Tag = sort,
            };
            SortBox.Items.Add(item);
            if (sort == _sort)
            {
                SortBox.SelectedItem = item;
            }
        }

        UpdateSortChrome(previous);
        _sortReady = true;
    }

    private void UpdateSortChrome(bool persist)
    {
        DescButton.Content = _descending ? "↓" : "↑";
        DescButton.ToolTip = T.Get("Files.Descending");
        BackButton.IsEnabled = _state?.CanGoBack == true;
        if (persist)
        {
            _ = PersistSortAsync();
        }
    }

    private async Task PersistSortAsync()
    {
        try
        {
            await _services.SaveGeneralSettingAsync("files_sort", _sort.ToString().ToLowerInvariant())
                .ConfigureAwait(true);
            await _services.SaveGeneralSettingAsync("files_sort_descending", _descending).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save files sort.", ex);
        }
    }

    private async Task LoadCurrentFolderAsync()
    {
        if (_state is null)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        var generation = ++_loadGeneration;
        var folder = _state.CurrentPath;
        SetStatus(T.Get("Files.Loading"), showRetry: false);
        try
        {
            var listing = await _services.LocalFiles.ListAsync(folder, ct).ConfigureAwait(true);
            var progress = await _services.LocalFiles
                .ObserveProgressAsync(_services.VodLibrary.ProfileId, ct).ConfigureAwait(true);
            if (generation != _loadGeneration || ct.IsCancellationRequested)
            {
                return;
            }

            _listing = listing;
            RenderBreadcrumbs();
            RenderRows(progress);
            SetStatus(listing.ItemCount() == 0 ? T.Get("Files.Empty") : null, showRetry: false);
            UpdateSortChrome(persist: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded by a newer navigation; that load owns the UI now.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            _listing = null;
            _visible = [];
            Items.ItemsSource = null;
            RenderBreadcrumbs();
            SetStatus(T.Get("Common.Error", ex.Message), showRetry: true);
        }
    }

    private void RenderRows(IReadOnlyDictionary<string, LocalFileProgress> progress)
    {
        if (_listing is null)
        {
            return;
        }

        _visible = _listing.Visible(_sort, _descending);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Items.ItemsSource = _visible.Select(file => new FileRow(
            file,
            MetaFor(file),
            ResumeTextFor(file, progress, now))).ToArray();
        if (Items.SelectedIndex < 0 && Items.Items.Count > 0)
        {
            Items.SelectedIndex = 0;
        }
    }

    private static string MetaFor(LocalFile file) => file.Kind switch
    {
        LocalFileKind.Folder => string.Empty,
        _ => file.SizeBytes is { } size
            ? $"{FormatBytes(size)}{(file.ModifiedAtMs is { } modified ? " · " + DateTimeOffset.FromUnixTimeMilliseconds(modified).ToString("d", CultureInfo.CurrentCulture) : string.Empty)}"
            : string.Empty,
    };

    private string ResumeTextFor(LocalFile file, IReadOnlyDictionary<string, LocalFileProgress> progress, long nowMs)
    {
        if (file.Kind is not (LocalFileKind.Audio or LocalFileKind.Video) || file.SizeBytes is not { } size)
        {
            return string.Empty;
        }

        var resumeMs = LocalFileResume.ResumePosition(progress, file.Location, size, nowMs);
        return resumeMs is { } position && position > 0
            ? T.Get("Files.Resume", TimeSpan.FromMilliseconds(position).ToString(@"mm\:ss", CultureInfo.CurrentCulture))
            : string.Empty;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_073_741_824 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / 1073741824.0),
        >= 1_048_576 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB", bytes / 1048576.0),
        >= 1024 => string.Format(CultureInfo.CurrentCulture, "{0:0} KB", bytes / 1024.0),
        _ => string.Format(CultureInfo.CurrentCulture, "{0} B", bytes),
    };

    private void RenderBreadcrumbs()
    {
        BreadcrumbPanel.Children.Clear();
        if (_state is null)
        {
            return;
        }

        var crumbs = _state.Breadcrumbs;
        for (var i = 0; i < crumbs.Count; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = FilesNavigationState.LabelFor(crumbs[i]),
                Tag = index,
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(6, 2, 6, 2),
            };
            button.Click += OnBreadcrumbClick;
            BreadcrumbPanel.Children.Add(button);
            if (i < crumbs.Count - 1)
            {
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0),
                });
            }
        }

        BackButton.IsEnabled = _state.CanGoBack;
    }

    private void SetStatus(string? message, bool showRetry)
    {
        StatusPanel.Visibility = string.IsNullOrEmpty(message) && !showRetry
            ? Visibility.Collapsed
            : Visibility.Visible;
        StatusText.Text = message ?? string.Empty;
        RetryButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRetry(object sender, RoutedEventArgs e) => _ = LoadCurrentFolderAsync();

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_state is not null && _state.Back())
        {
            _ = LoadCurrentFolderAsync();
        }
        else
        {
            BackRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (_state is null || (sender as FrameworkElement)?.Tag is not int index)
        {
            return;
        }

        _state.JumpTo(index);
        _ = LoadCurrentFolderAsync();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = T.Get("Files.OpenFolder"),
            InitialDirectory = _state?.CurrentPath,
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _state ??= new FilesNavigationState(DefaultRoot());
            _state.Reset(dialog.FolderName);
            _ = LoadCurrentFolderAsync();
        }
    }

    private void OnSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_sortReady || SortBox.SelectedItem is not ComboBoxItem { Tag: FileSort sort })
        {
            return;
        }

        _sort = sort;
        UpdateSortChrome(persist: true);
        _ = LoadCurrentFolderAsync();
    }

    private void OnToggleDescending(object sender, RoutedEventArgs e)
    {
        _descending = !_descending;
        UpdateSortChrome(persist: true);
        _ = LoadCurrentFolderAsync();
    }

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e) =>
        OpenSelected();

    private void OnItemsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OpenSelected();
            e.Handled = true;
        }
        else if (e.Key == Key.Back)
        {
            OnBack(sender, e);
            e.Handled = true;
        }
    }

    private void OpenSelected()
    {
        if (Items.SelectedItem is not FileRow row || _state is null)
        {
            return;
        }

        if (row.File.Kind == LocalFileKind.Folder)
        {
            _state.Enter(row.File.Location);
            _ = LoadCurrentFolderAsync();
            return;
        }

        _ = OpenMediaAsync(row.File);
    }

    private async Task OpenMediaAsync(LocalFile file)
    {
        try
        {
            var session = await _services.LocalFiles.OpenAsync(
                _visible, file, _services.VodLibrary.ProfileId).ConfigureAwait(true);
            PlaybackRequested?.Invoke(this, session);
        }
        catch (FileNotFoundException)
        {
            StatusMessage?.Invoke(this, T.Get("Files.Unavailable"));
            _ = LoadCurrentFolderAsync();
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, T.Get("Common.Error", ex.Message));
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        BuildSortItems();
        _ = LoadCurrentFolderAsync();
    }
}
