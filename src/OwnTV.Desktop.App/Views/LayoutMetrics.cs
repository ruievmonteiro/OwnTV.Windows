using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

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
