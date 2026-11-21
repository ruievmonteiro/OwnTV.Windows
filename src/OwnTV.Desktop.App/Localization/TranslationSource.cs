using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace OwnTV.Desktop.App.Localization;

/// <summary>
/// Single source for localized UI text. XAML binds to the indexer and code uses
/// <see cref="Get"/>, so changing the culture updates every bound label immediately.
/// </summary>
public sealed class TranslationSource : INotifyPropertyChanged
{
    private static readonly ResourceManager Resources = new(
        "OwnTV.Desktop.App.Resources.Strings",
        typeof(TranslationSource).Assembly);

    private CultureInfo _culture = CultureInfo.GetCultureInfo(AppLanguages.Portuguese);

    public static TranslationSource Instance { get; } = new();

    public CultureInfo Culture => _culture;

    public string this[string key] => Get(key);

    public string Get(string key, params object[] args)
    {
        var value = Resources.GetString(key, _culture)
                    ?? Resources.GetString(key, CultureInfo.GetCultureInfo(AppLanguages.Portuguese))
                    ?? key;
        return args.Length == 0 ? value : string.Format(_culture, value, args);
    }

    public void SetCulture(string culture)
    {
        var next = CultureInfo.GetCultureInfo(AppLanguages.Normalize(culture));
        CultureInfo.DefaultThreadCurrentCulture = next;
        CultureInfo.DefaultThreadCurrentUICulture = next;
        CultureInfo.CurrentCulture = next;
        CultureInfo.CurrentUICulture = next;

        if (string.Equals(next.Name, _culture.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _culture = next;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;
}
