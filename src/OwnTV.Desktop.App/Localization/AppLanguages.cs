namespace OwnTV.Desktop.App.Localization;

/// <summary>One interface culture with the endonym shown in language pickers.</summary>
public sealed record AppLanguage(string Culture, string Endonym);

/// <summary>
/// Interface cultures mirrored from Core 1.0.72's shipped Android locales. Unknown values fall back
/// to European Portuguese; the neutral resource is pt-PT and en-US is the complete English fallback.
/// </summary>
public static class AppLanguages
{
    public const string Portuguese = "pt-PT";
    public const string English = "en-US";

    public static IReadOnlyList<AppLanguage> Languages { get; } =
    [
        new(Portuguese, "Português (Portugal)"),
        new(English, "English"),
        new("pt-BR", "Português (Brasil)"),
        new("ar", "العربية"),
        new("bn", "বাংলা"),
        new("ckb", "کوردیی ناوەندی"),
        new("cs", "Čeština"),
        new("da", "Dansk"),
        new("de", "Deutsch"),
        new("es-ES", "Español (España)"),
        new("es-US", "Español (Latinoamérica)"),
        new("eu", "Euskara"),
        new("fr", "Français"),
        new("hi", "हिन्दी"),
        new("hu", "Magyar"),
        new("it", "Italiano"),
        new("ja", "日本語"),
        new("ko", "한국어"),
        new("ml", "മലയാളം"),
        new("nb", "Norsk Bokmål"),
        new("nl", "Nederlands"),
        new("pl", "Polski"),
        new("ru", "Русский"),
        new("sv", "Svenska"),
        new("tr", "Türkçe"),
        new("uk", "Українська"),
        new("zh-CN", "简体中文"),
        new("zh-TW", "繁體中文"),
    ];

    public static IReadOnlyList<string> All { get; } =
        Languages.Select(language => language.Culture).ToArray();

    public static string DisplayName(string culture) =>
        Languages.FirstOrDefault(language =>
            string.Equals(language.Culture, culture, StringComparison.OrdinalIgnoreCase))?.Endonym
        ?? culture;

    public static string Normalize(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return Portuguese;
        }

        var clean = culture.Trim();
        var exact = Languages.FirstOrDefault(language =>
            string.Equals(language.Culture, clean, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.Culture;
        }

        return clean.ToLowerInvariant() switch
        {
            "pt" or "pt-pt" => Portuguese,
            "en" or "en-gb" => English,
            "zh-hans" or "zh-cn" => "zh-CN",
            "zh-hant" or "zh-tw" => "zh-TW",
            "es" or "es-es" => "es-ES",
            "es-419" => "es-US",
            _ => Portuguese,
        };
    }
}
