using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using OwnTV.Core.Domain;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;

namespace OwnTV.Desktop.App.Views;

/// <summary>Handed to the shell to open the shared player for a movie or episode.</summary>
public sealed record VodPlaybackRequest(
    ResolvedPlayback Playback,
    string Title,
    string ItemKey,
    long StartSeconds,
    Action<VodPlaybackSnapshot> Progress,
    Func<CancellationToken, Task<ResolvedPlayback>>? Refresh,
    Func<CancellationToken, Task<bool>>? Next = null,
    bool ForceInternalPlayer = false,
    /// <summary>Stable track-memory key (Core pin-key shape; series-level for episodes),
    /// or null to derive one from <see cref="ItemKey"/> in the player.</summary>
    string? TrackKey = null);

/// <summary>Binding-friendly card for the Movies/Series grid and list.</summary>
public sealed class VodCard : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private Visibility _selectedVisible = Visibility.Collapsed;

    /// <summary>
    /// Android selected marker (`.pc.sel` poster ring / `.srow.selbar` row bar): visible on
    /// the card currently presented in the detail pane. Set by MoviesView.ShowPreview.
    /// </summary>
    public Visibility SelectedVisible
    {
        get => _selectedVisible;
        internal set
        {
            if (_selectedVisible == value)
            {
                return;
            }

            _selectedVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedVisible)));
        }
    }

    public VodCard(VodTitle title, bool favorite, VodProgress? progress)
    {
        Title = title;
        var ratio = progress is { DurationMs: > 0 } && progress.PositionMs < progress.DurationMs * 0.95
            ? (double)progress.PositionMs / progress.DurationMs
            : 0;
        Progress = Math.Clamp(ratio * 100, 0, 100);
        ProgressVisible = Progress > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        RatingText = title.Rating is { } rating && rating > 0
            ? rating.ToString("0.0", CultureInfo.CurrentCulture)
            : string.Empty;
        RatingVisible = string.IsNullOrEmpty(RatingText) ? Visibility.Collapsed : Visibility.Visible;
        FavoriteVisible = favorite ? Visibility.Visible : Visibility.Collapsed;
        Meta = BuildMeta(title);
    }

    public VodTitle Title { get; }
    public string Name => Title.Name;
    public string? PosterUrl => Title.PosterUrl;
    public string Category => Title.CategoryName;
    public string Meta { get; }
    public double Progress { get; }
    public Visibility ProgressVisible { get; }
    public string RatingText { get; }
    public Visibility RatingVisible { get; }
    public Visibility FavoriteVisible { get; }

    private static string BuildMeta(VodTitle title)
    {
        var parts = new List<string>();
        if (title.Year is { } year)
        {
            parts.Add(year.ToString(CultureInfo.CurrentCulture));
        }

        // No duration on the card: at poster-column width "2019 · 35:05" always ellipsized
        // mid-number in captures, presenting incomplete data as if meaningful. The full
        // duration stays in the detail pane meta (MoviesView preview), matching Android's
        // title-only grid cards (LibraryScreen StagePoster passes no subtitle).
        var genres = ParseGenres(title.GenresJson);
        if (genres.Count > 0)
        {
            parts.Add(string.Join(" · ", genres.Take(2)));
        }

        return string.Join(" · ", parts);
    }

    public static IReadOnlyList<string> ParseGenres(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json);
            return values is null ? [] : values.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<string> ParseCast(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json);
            return values is null ? [] : values.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
