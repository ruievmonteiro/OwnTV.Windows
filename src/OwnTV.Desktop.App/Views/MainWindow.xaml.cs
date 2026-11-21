using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _searchTimer;
    private CancellationTokenSource? _reload;
    private bool _loadedOnce;

    private static TranslationSource T => TranslationSource.Instance;

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        CountText.Text = T.Get("Main.ChannelsCount", 0);
        StatusText.Text = T.Get("Common.Ready");

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += OnSearchTimerTick;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        _services.CatalogChanged += OnCatalogChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        AutoSyncMenu.IsChecked = _services.Preferences.AutoSyncEnabled;
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        _reload?.Cancel();
        _reload?.Dispose();
        var cts = new CancellationTokenSource();
        _reload = cts;
        var ct = cts.Token;

        var search = SearchBox.Text;

        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = T.Get("Main.Loading");
        StatusText.Text = T.Get("Main.QueryingDatabase");

        try
        {
            var stopwatch = Stopwatch.StartNew();

            var (providers, count) = await Task.Run(
                async () =>
                {
                    var sources = await _services.Sources.ListAsync(ct).ConfigureAwait(false);
                    var categories = await _services.Categories.ListAsync(null, ct).ConfigureAwait(false);
                    var names = categories.ToDictionary(category => category.Id, category => category.Name);

                    var providerIndex = sources
                        .OrderBy(source => source.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(source => new ProviderNode(source.Id, source.Name))
                        .ToDictionary(node => node.Id);
                    var providers = providerIndex.Values.ToList();

                    var categoryIndex = new Dictionary<long, CategoryNode>();
                    foreach (var category in categories)
                    {
                        if (!providerIndex.TryGetValue(category.SourceId, out var provider))
                        {
                            provider = new ProviderNode(
                                category.SourceId,
                                T.Get("Main.UnknownProvider", category.SourceId));
                            providerIndex[category.SourceId] = provider;
                            providers.Add(provider);
                        }

                        var node = new CategoryNode(category.Id, category.Name);
                        provider.Categories.Add(node);
                        categoryIndex[category.Id] = node;
                    }

                    var filter = new ChannelFilter(null, null, search, PageSize: 2000);
                    var total = 0;
                    await foreach (var channel in _services.Channels.StreamAsync(filter, ct).ConfigureAwait(false))
                    {
                        if (!providerIndex.TryGetValue(channel.Id.SourceId, out var provider))
                        {
                            provider = new ProviderNode(
                                channel.Id.SourceId,
                                T.Get("Main.UnknownProvider", channel.Id.SourceId));
                            providerIndex[channel.Id.SourceId] = provider;
                            providers.Add(provider);
                        }

                        if (!categoryIndex.TryGetValue(channel.CategoryId, out var category))
                        {
                            category = new CategoryNode(
                                channel.CategoryId,
                                names.GetValueOrDefault(channel.CategoryId, "—"));
                            categoryIndex[channel.CategoryId] = category;
                            provider.Categories.Add(category);
                        }

                        category.Channels.Add(new ChannelNode(channel, category.Name));
                        provider.ChannelCount++;
                        total++;
                    }

                    return (providers, total);
                },
                ct).ConfigureAwait(true);

            ct.ThrowIfCancellationRequested();
            stopwatch.Stop();

            CatalogTree.ItemsSource = providers;
            CountText.Text = T.Get("Main.ChannelsCount", count);
            TimingText.Text = $"{stopwatch.ElapsedMilliseconds:N0} ms";
            StatusText.Text = count == 0
                ? T.Get("Main.NoChannelsFilter")
                : T.Get("Main.ReadyChannels", count);
            EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query.
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_reload, cts))
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void OnSearchTimerTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        await ReloadAsync();
    }

    private async void OnImportStalkerChannels(object sender, RoutedEventArgs e)
    {
        var credentials = new StalkerCredentialsWindow(_services) { Owner = this };
        if (credentials.ShowDialog() != true)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = T.Get("Main.ImportingStalker");
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = T.Get("Main.ContactingPortal");
        try
        {
            if (credentials.ClearChannels)
            {
                StatusText.Text = T.Get("Main.ClearingExisting");
                LoadingText.Text = T.Get("Main.ClearingExisting");
                await Task.Run(() => _services.ClearChannelsAsync(CancellationToken.None));
            }

            var provider = string.IsNullOrWhiteSpace(credentials.ProviderName)
                ? credentials.PortalUrl
                : credentials.ProviderName;

            var result = await Task.Run(
                () => _services.ImportStalkerChannelsAsync(provider, CancellationToken.None));
            await ReloadAsync();

            var counts = await _services.Stats.GetCountsAsync(CancellationToken.None);
            CountText.Text = T.Get("Main.ChannelsCount", counts.Channels);
            StatusText.Text = T.Get("Main.StalkerResult", result.Channels, result.Categories);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.StalkerImportFailed", ex.Message);
            AppLogger.Log(message, ex);
            StatusText.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.StalkerPortalErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            LoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnClearChannels(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this,
            T.Get("Main.ClearConfirm"),
            T.Get("Main.ClearTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = T.Get("Main.Clearing");
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = T.Get("Main.Clearing");
        try
        {
            var removed = await Task.Run(() => _services.ClearChannelsAsync(CancellationToken.None));
            await ReloadAsync();

            CountText.Text = T.Get("Main.ChannelsCount", 0);
            StatusText.Text = T.Get("Main.RemovedChannels", removed);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.ClearFailed", ex.Message);
            AppLogger.Log(message, ex);
            StatusText.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.ClearErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            LoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnImportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = T.Get("Main.ImportBackupTitle"),
            Filter = T.Get("Main.BackupFilter"),
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = T.Get("Main.ReadingBackup");
        try
        {
            var format = await _services.ProbeBackupAsync(dialog.FileName);
            string? password = null;
            if (format == BackupFormat.EncryptedContainer)
            {
                var prompt = new BackupPasswordWindow(
                    requirePassword: true, allowNoPassword: false) { Owner = this };
                if (prompt.ShowDialog() != true)
                {
                    return;
                }

                password = prompt.EffectivePassword;
            }

            var result = await Task.Run(
                () => _services.ImportBackupAsync(dialog.FileName, password, CancellationToken.None));

            StatusText.Text = T.Get(
                "Main.BackupImported",
                result.Facts,
                result.Assets,
                result.Format);
            MessageBox.Show(
                this,
                T.Get("Main.BackupImportedBody", result.Facts, result.Assets),
                T.Get("Main.BackupTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.BackupImportFailed", ex.Message);
            AppLogger.Log(message, ex);
            StatusText.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.BackupErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnExportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = T.Get("Main.ExportBackupTitle"),
            Filter = T.Get("Main.BackupExportFilter"),
            FileName = $"owntv-{DateTime.UtcNow:yyyyMMdd-HHmm}.own"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var prompt = new BackupPasswordWindow(
            requirePassword: false, allowNoPassword: true) { Owner = this };
        if (prompt.ShowDialog() != true)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = T.Get("Main.ExportingBackup");
        try
        {
            await Task.Run(() => _services.ExportBackupAsync(
                dialog.FileName, prompt.EffectivePassword, CancellationToken.None));
            StatusText.Text = T.Get("Main.BackupExported", dialog.FileName);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.BackupExportFailed", ex.Message);
            AppLogger.Log(message, ex);
            StatusText.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.BackupErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnChannelActivated(object sender, MouseButtonEventArgs e)
    {
        if (CatalogTree.SelectedItem is not ChannelNode item)
        {
            return;
        }

        try
        {
            var playback = await Task.Run(
                () => _services.PlaybackResolver.ResolveAsync(item.Channel, CancellationToken.None));
            var player = new PlayerWindow(
                playback,
                $"{item.Name} · {item.Category}",
                item.Channel.LogoUrl,
                _services.OverlaySettings,
                ct => _services.PlaybackResolver.ResolveAsync(item.Channel, ct))
            {
                Owner = this
            };

            player.ShowForeground();
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.ResolveFailed", ex.Message);
            AppLogger.Log(message, ex);
            StatusText.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.PlaybackErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnOpenGuide(object sender, RoutedEventArgs e) =>
        new GuideWindow(_services) { Owner = this }.Show();

    private void OnOpenSettings(object sender, RoutedEventArgs e) =>
        new SettingsWindow(_services) { Owner = this }.Show();

    private void OnCheckUpdates(object sender, RoutedEventArgs e) =>
        new UpdateWindow(_services) { Owner = this }.Show();

    private void OnAbout(object sender, RoutedEventArgs e) =>
        MessageBox.Show(
            this,
            T.Get("Main.AboutBody", _services.CurrentVersion),
            T.Get("Main.AboutTitle"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);

    private void OnPairDevice(object sender, RoutedEventArgs e) =>
        new PairDeviceWindow(_services) { Owner = this }.Show();

    private void OnManageDevices(object sender, RoutedEventArgs e) =>
        new SyncDevicesWindow(_services) { Owner = this }.Show();

    private async void OnSyncNow(object sender, RoutedEventArgs e)
    {
        StatusText.Text = T.Get("Main.Syncing");
        try
        {
            var report = await _services.RunSyncAsync();
            StatusText.Text = report.Success
                ? T.Get("Main.SyncResult", report.AppliedChanges, report.Conflicts)
                : T.Get("Main.SyncFailed", report.Error ?? T.Get("Common.UnknownError"));
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Main.SyncFailed", ex.Message);
        }
    }

    private async void OnToggleAutoSync(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = await _services.SetAutoSyncAsync(AutoSyncMenu.IsChecked);
            StatusText.Text = enabled
                ? T.Get("Main.AutoSyncOn")
                : T.Get("Main.AutoSyncOff");
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Main.AutoSyncFailed", ex.Message);
        }
    }

    private void OnExit(object sender, RoutedEventArgs e)
    {
        _services.IsExiting = true;
        System.Windows.Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_services.IsExiting)
        {
            return;
        }

        // The tray keeps the process alive so auto-sync survives window close.
        e.Cancel = true;
        Hide();
    }

    private async void OnCatalogChanged(object? sender, EventArgs e) => await ReloadAsync();

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (IsLoaded)
        {
            _ = ReloadAsync();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        _services.CatalogChanged -= OnCatalogChanged;
        _searchTimer.Stop();
        _reload?.Cancel();
        _reload?.Dispose();
        _reload = null;
    }
}
