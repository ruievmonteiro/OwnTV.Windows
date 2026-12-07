using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace OwnTV.Desktop.App.Views;

/// <summary>Live shell dimensions used by proportional layout bindings.</summary>
public sealed class ShellMetrics : INotifyPropertyChanged
{
    private double _width = 1280;
    private double _height = 800;

    public double Width
    {
        get => _width;
        set => Set(ref _width, value, nameof(Width));
    }

    public double Height
    {
        get => _height;
        set => Set(ref _height, value, nameof(Height));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref double field, double value, string name)
    {
        if (Math.Abs(field - value) < 0.5)
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Converts a shell dimension to a fraction, optionally as a right Thickness.</summary>
public sealed class FractionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double size)
        {
            return DependencyProperty.UnsetValue;
        }

        var fraction = parameter is string text &&
                       double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 1d;

        var result = Math.Max(0, size * fraction);
        return targetType == typeof(Thickness)
            ? new Thickness(0, 0, result, 0)
            : result;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

/// <summary>Converts a shell dimension to a proportional CornerRadius.</summary>
public sealed class FractionCornerRadiusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double size)
        {
            return new CornerRadius(0);
        }

        var fraction = parameter is string text &&
                       double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 1d;

        return new CornerRadius(Math.Max(0, size * fraction));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

/// <summary>Builds a Thickness where horizontal sides use width and vertical sides use height.</summary>
public sealed class RatioMarginConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not double width || values[1] is not double height)
        {
            return new Thickness(0);
        }

        double left = 0, top = 0, right = 0, bottom = 0;
        var text = parameter as string ?? string.Empty;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split(':', 2);
            if (pair.Length != 2 ||
                !double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
            {
                continue;
            }

            var horizontal = Math.Max(0, width * fraction);
            var vertical = Math.Max(0, height * fraction);
            switch (pair[0].Trim().ToLowerInvariant())
            {
                case "left": left = horizontal; break;
                case "right": right = horizontal; break;
                case "top": top = vertical; break;
                case "bottom": bottom = vertical; break;
            }
        }

        return new Thickness(left, top, right, bottom);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [System.Windows.Data.Binding.DoNothing, System.Windows.Data.Binding.DoNothing];
}

/// <summary>Positions a fixed-width horizontal scroll thumb along its track.</summary>
public sealed class ScrollThumbConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 || values[0] is not double value || values[1] is not double maximum ||
            values[2] is not double trackWidth || values[3] is not double thumbWidth || maximum <= 0)
        {
            return new Thickness(0);
        }

        var usable = Math.Max(0, trackWidth - thumbWidth);
        var offset = Math.Min(usable, Math.Max(0, value / maximum * usable));
        return new Thickness(offset, 0, 0, 0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [System.Windows.Data.Binding.DoNothing, System.Windows.Data.Binding.DoNothing];
}


/// <summary>Truncates text to a pixel width, adding an ellipsis when needed.</summary>
public sealed class EllipsisWidthConverter : IValueConverter
{
    private const string Ellipsis = "...";
    private const double DefaultFontSizeFactor = 0.0122222;

    public double FontSizeFactor { get; set; } = DefaultFontSizeFactor;

    public System.Windows.FontWeight FontWeight { get; set; } = System.Windows.FontWeights.Normal;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var maxWidth = 120d;
        if (parameter is string widthText &&
            double.TryParse(widthText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedWidth) &&
            parsedWidth > 0)
        {
            maxWidth = parsedWidth;
        }

        var fontSize = Math.Max(1d, 1080d * FontSizeFactor);
        var fontFamily = System.Windows.Application.Current?.TryFindResource("UiFontFamily") as System.Windows.Media.FontFamily
            ?? System.Windows.SystemFonts.MessageFontFamily;
        var typeface = new System.Windows.Media.Typeface(
            fontFamily,
            System.Windows.FontStyles.Normal,
            FontWeight,
            System.Windows.FontStretches.Normal);

        // Leave a small margin so rendered fonts never overflow the 120 px slot.
        var targetWidth = Math.Max(1d, maxWidth - 1d);
        if (Fits(text, typeface, fontSize, targetWidth, culture))
        {
            return text;
        }

        var low = 0;
        var high = text.Length - 1;
        var best = Ellipsis;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var candidate = text[..middle].TrimEnd() + Ellipsis;
            if (Fits(candidate, typeface, fontSize, targetWidth, culture))
            {
                best = candidate;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return best;
    }

    private static bool Fits(string text, Typeface typeface, double fontSize, double maxWidth, CultureInfo culture)
    {
        var formatted = new FormattedText(
            text,
            culture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            fontSize,
            System.Windows.Media.Brushes.Black,
            1.0);
        return formatted.Width <= maxWidth;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}
