using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Views;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _searchTimer;
    private CancellationTokenSource? _reload;
    private bool _suppressFilterEvents;
    private bool _loadedOnce;

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += OnSearchTimerTick;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private long? SelectedSourceId => (SourceFilter.SelectedItem as SourceOption)?.Id;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        AutoSyncMenu.IsChecked = _services.Preferences.AutoSyncEnabled;
        await LoadSourcesAsync();
        await ReloadAsync();
    }

    private async Task LoadSourcesAsync()
    {
        var current = SelectedSourceId;
        var sources = await _services.Sources.ListAsync(CancellationToken.None);

        var options = new List<SourceOption> { new(null, "Todas as fontes") };
        options.AddRange(sources.Select(source => new SourceOption(source.Id, source.Name)));

        _suppressFilterEvents = true;
        try
        {
            SourceFilter.ItemsSource = options;
            SourceFilter.SelectedItem = options.FirstOrDefault(option => option.Id == current) ?? options[0];
        }        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private async Task ReloadAsync()
    {
        _reload?.Cancel();
        _reload?.Dispose();
        var cts = new CancellationTokenSource();
        _reload = cts;
        var ct = cts.Token;

        var sourceId = SelectedSourceId;
        var search = SearchBox.Text;

        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = "A carregar canais…";
        StatusText.Text = "A consultar a base de dados…";

        try
        {
            var stopwatch = Stopwatch.StartNew();

            var rows = await Task.Run(
                async () =>
                {
                    var categories = await _services.Categories.ListAsync(sourceId, ct).ConfigureAwait(false);
                    var lookup = categories.ToDictionary(category => category.Id, category => category.Name);

                    var list = new List<ChannelListItem>(4096);
                    var filter = new ChannelFilter(sourceId, null, search, PageSize: 2000);

                    await foreach (var channel in _services.Channels.StreamAsync(filter, ct).ConfigureAwait(false))
                    {
                        list.Add(new ChannelListItem(
                            channel,
                            lookup.GetValueOrDefault(channel.CategoryId, "—")));
                    }

                    return list;
                },
                ct).ConfigureAwait(true);

            ct.ThrowIfCancellationRequested();
            stopwatch.Stop();

            ChannelList.ItemsSource = rows;
            CountText.Text = $"{rows.Count:N0} canais";
            TimingText.Text = $"{stopwatch.ElapsedMilliseconds:N0} ms";
            StatusText.Text = rows.Count == 0
                ? "Sem canais para este filtro."
                : $"Pronto · {rows.Count:N0} canais";
            EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query.
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Erro: {ex.Message}";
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

    private async void OnSourceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || !_loadedOnce)
        {
            return;
        }

        await ReloadAsync();
    }

    private async void OnImportPlaylist(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar playlist M3U",
            Filter = "Playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8|Todos os ficheiros (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await RunImportAsync(new PlaylistImportRequest(
            Path.GetFileName(dialog.FileName),
            FilePath: dialog.FileName));
    }

    private async void OnImportStalkerChannels(object sender, RoutedEventArgs e)
    {
        var credentials = new StalkerCredentialsWindow(_services) { Owner = this };
        if (credentials.ShowDialog() != true)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = "A importar canais do Stalker…";
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = "A contactar o portal Stalker…";
        try
        {
            if (credentials.ClearChannels)
            {
                StatusText.Text = "A limpar canais existentes…";
                LoadingText.Text = "A limpar canais existentes…";
                await Task.Run(() => _services.ClearChannelsAsync(CancellationToken.None));
            }

            var result = await Task.Run(
                () => _services.ImportStalkerChannelsAsync("Stalker", CancellationToken.None));
            await LoadSourcesAsync();
            await ReloadAsync();

            var counts = await _services.Stats.GetCountsAsync(CancellationToken.None);
            CountText.Text = $"{counts.Channels:N0} canais";
            StatusText.Text =
                $"Stalker: {result.Channels} canais, {result.Categories} categorias.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao importar canais Stalker", ex);
            StatusText.Text = $"Falha ao importar canais Stalker: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha no portal Stalker", MessageBoxButton.OK, MessageBoxImage.Error);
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
            "Vais apagar todos os canais, categorias e fontes do catálogo local. Continuar?",
            "Limpar canais existentes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = "A limpar canais…";
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = "A limpar canais…";
        try
        {
            var removed = await Task.Run(() => _services.ClearChannelsAsync(CancellationToken.None));
            await LoadSourcesAsync();
            await ReloadAsync();

            CountText.Text = "0 canais";
            StatusText.Text = $"Removidos {removed:N0} canais do catálogo local.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao limpar canais", ex);
            StatusText.Text = $"Falha ao limpar canais: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha ao limpar canais", MessageBoxButton.OK, MessageBoxImage.Error);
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
            Title = "Importar backup OwnTV",
            Filter = "Backups OwnTV (*.own)|*.own|Todos os ficheiros (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        IsEnabled = false;
        StatusText.Text = "A ler backup…";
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

            StatusText.Text =
                $"Backup importado: {result.Facts} factos, {result.Assets} assets ({result.Format}).";
            MessageBox.Show(
                this,
                $"Importados {result.Facts} factos e {result.Assets} assets.",
                "Backup .own",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao importar backup", ex);
            StatusText.Text = $"Falha ao importar backup: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha no backup", MessageBoxButton.OK, MessageBoxImage.Error);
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
            Title = "Exportar backup OwnTV",
            Filter = "Backups OwnTV (*.own)|*.own",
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
        StatusText.Text = "A exportar backup…";
        try
        {
            await Task.Run(() => _services.ExportBackupAsync(
                dialog.FileName, prompt.EffectivePassword, CancellationToken.None));
            StatusText.Text = $"Backup exportado: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao exportar backup", ex);
            StatusText.Text = $"Falha ao exportar backup: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha no backup", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnImportSynthetic(object sender, RoutedEventArgs e)
    {
        var playlist = SyntheticPlaylist.Build(50_000);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(playlist));

        await RunImportAsync(new PlaylistImportRequest("Sintético 50k", Content: content));
    }

    private async Task RunImportAsync(PlaylistImportRequest request)
    {
        IsEnabled = false;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = "A importar playlist…";

        try
        {
            var progress = new Progress<PlaylistImportProgress>(value =>
                StatusText.Text = $"A importar: {value.EntriesParsed:N0} canais… {value.CurrentName}");

            var result = await Task.Run(
                () => _services.Importer.ImportAsync(request, progress, CancellationToken.None));

            await LoadSourcesAsync();
            await ReloadAsync();

            var counts = await _services.Stats.GetCountsAsync(CancellationToken.None);
            CountText.Text = $"{counts.Channels:N0} canais";
            StatusText.Text =
                $"Importados {result.Channels:N0} canais em {result.Categories} categorias " +
                $"({result.Duration.TotalSeconds:0.00} s) · fonte #{result.SourceId}";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha na importação de playlist", ex);
            StatusText.Text = $"Falha na importação: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha na importação", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            LoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnChannelActivated(object sender, MouseButtonEventArgs e)
    {
        if (ChannelList.SelectedItem is not ChannelListItem item)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(ChannelList, source) is null)
        {
            // Double-click on the header or on empty space.
            return;
        }

        try
        {
            var playback = await Task.Run(
                () => _services.PlaybackResolver.ResolveAsync(item.Channel, CancellationToken.None));
            var player = new PlayerWindow(playback, $"{item.Name} · {item.Category}")
            {
                Owner = this
            };

            player.ShowForeground();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao resolver stream Stalker", ex);
            StatusText.Text = $"Falha ao resolver stream: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha de reprodução", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenSpike(object sender, RoutedEventArgs e)
    {
        new MpvSpikeWindow { Owner = this }.Show();
    }

    private void OnOpenGuide(object sender, RoutedEventArgs e) =>
        new GuideWindow(_services) { Owner = this }.Show();

    private void OnCheckUpdates(object sender, RoutedEventArgs e) =>
        new UpdateWindow(_services) { Owner = this }.Show();

    private void OnAbout(object sender, RoutedEventArgs e) =>
        MessageBox.Show(
            this,
            $"OwnTV {_services.CurrentVersion}\nCliente IPTV nativo para Windows com mpv, SQLite e sincronização local.",
            "Acerca do OwnTV",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

    private void OnPairDevice(object sender, RoutedEventArgs e) =>
        new PairDeviceWindow(_services) { Owner = this }.Show();

    private void OnManageDevices(object sender, RoutedEventArgs e) =>
        new SyncDevicesWindow(_services) { Owner = this }.Show();

    private async void OnSyncNow(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "A sincronizar…";
        try
        {
            var report = await _services.RunSyncAsync();
            StatusText.Text = report.Success
                ? $"Sincronizado: {report.AppliedChanges} alterações, {report.Conflicts} conflitos."
                : $"Falha na sincronização: {report.Error}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Falha na sincronização: {ex.Message}";
        }
    }

    private async void OnToggleAutoSync(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = await _services.SetAutoSyncAsync(AutoSyncMenu.IsChecked);
            StatusText.Text = enabled
                ? "Auto-sync ativado. O OwnTV continua em segundo plano."
                : "Auto-sync desativado.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Falha ao alterar auto-sync: {ex.Message}";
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

    private void OnClosed(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        _reload?.Cancel();
        _reload?.Dispose();
        _reload = null;
    }
}
