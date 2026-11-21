namespace OwnTV.Desktop.App.Localization;

/// <summary>Supported interface cultures and the fallback used for unknown values.</summary>
public static class AppLanguages
{
    public const string Portuguese = "pt-PT";
    public const string English = "en-US";

    public static IReadOnlyList<string> All { get; } = [Portuguese, English];

    public static string Normalize(string? culture) => culture switch
    {
        "en" or "en-GB" or English => English,
        _ => Portuguese
    };
}
