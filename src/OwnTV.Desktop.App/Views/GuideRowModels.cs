using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Channels sharing one EPG key. Raw names stay for search and tooltips; the guide shows the
/// shortest cleaned variant name and the first variant carrying a logo.
/// </summary>
public sealed class GuideGroup : INotifyPropertyChanged
{
    private readonly GuideChannel _logoChannel;
    private bool _logosVisible = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public GuideGroup(IReadOnlyList<GuideChannel> variants)
    {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count == 0)
        {
            throw new ArgumentException("A guide group needs at least one channel.", nameof(variants));
        }

        Variants = variants;
        _logoChannel = variants.FirstOrDefault(channel => !string.IsNullOrWhiteSpace(channel.LogoUrl))
            ?? variants[0];
        // Numeric channel identification for the 74-wide Mobile column: the provider
        // number is the native_id prefix before '#' (same source LiveView uses);
        // empty when the id carries no number (Mobile hides the number then).
        var prefix = Representative.Id.NativeId.Split('#')[0].Trim();
        NumberText = long.TryParse(prefix, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        DisplayName = ChannelDisplayName.ShortestClean(variants.Select(channel => channel.Name));
        if (DisplayName.Length == 0)
        {
            DisplayName = Representative.Name.Trim();
        }
    }

    public IReadOnlyList<GuideChannel> Variants { get; }

    public GuideChannel Representative => Variants[0];

    public string EpgKey => Representative.EpgKey;

    public string Name => Representative.Name;

    public string DisplayName { get; }

    /// <summary>Provider channel number for the column (empty when the id has none).</summary>
    public string NumberText { get; }

    public string? LogoUrl => _logoChannel.LogoUrl;

    public bool LogosVisible
    {
        get => _logosVisible;
        set
        {
            if (_logosVisible == value)
            {
                return;
            }

            _logosVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LogosVisible)));
        }
    }

    public bool IsRadio => Representative.IsRadio;

    public LogoRequest Logo => new(LogosVisible ? LogoUrl : null, DisplayName);

    public string VariantCountText => Variants.Count > 1
        ? string.Concat("×", Variants.Count.ToString(CultureInfo.InvariantCulture))
        : string.Empty;

    public string ToolTip => Variants.Count == 1
        ? Name
        : string.Join(
            Environment.NewLine,
            Variants.Select(channel =>
                $"{ProviderOf(channel)} · {CategoryOf(channel)} · {channel.Name}"));

    internal static string ProviderOf(GuideChannel channel) =>
        string.IsNullOrWhiteSpace(channel.ProviderName)
            ? string.Concat("#", channel.Id.SourceId.ToString(CultureInfo.InvariantCulture))
            : channel.ProviderName.Trim();

    internal static string CategoryOf(GuideChannel channel) =>
        string.IsNullOrWhiteSpace(channel.CategoryName)
            ? string.Concat("#", channel.CategoryId.ToString(CultureInfo.InvariantCulture))
            : channel.CategoryName.Trim();
}

/// <summary>One drawn cell of a guide row: a programme or an empty stretch of the day.</summary>
public sealed class GuideCell : INotifyPropertyChanged
{
    public required GuideGroup Group { get; init; }

    public double X { get; init; }

    public double Width { get; init; }

    public Programme? Programme { get; init; }

    public bool IsNow { get; init; }

    public bool IsPast { get; init; }

    public bool IsMatch { get; init; }

    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public bool IsGap => Programme is null;

    public string? Title => Programme?.Title;

    public string TimeRange => Programme is null
        ? string.Empty
        : $"{Programme.StartUtc.ToLocalTime():HH:mm}–{Programme.EndUtc.ToLocalTime():HH:mm}";
}

/// <summary>A channel group and the cells drawn across the selected window.</summary>
public sealed class GuideRow
{
    public required GuideGroup Group { get; init; }

    public required double CanvasWidth { get; init; }

    public IReadOnlyList<GuideCell> Cells { get; init; } = [];
}
