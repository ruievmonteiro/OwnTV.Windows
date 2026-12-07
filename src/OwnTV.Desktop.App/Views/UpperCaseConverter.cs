using System.Globalization;
using System.Windows.Data;

namespace OwnTV.Desktop.App.Views;

/// <summary>Converts localized labels to uppercase without changing their localization key.</summary>
public sealed class UpperCaseConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString()?.ToUpper(culture);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
