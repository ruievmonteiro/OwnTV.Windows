using System.Xml.Linq;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Core.Tests;

/// <summary>Checks the desktop-only contracts that do not need a WPF window to run.</summary>
public sealed class DesktopContractTests
{
    private static string RepositoryRoot => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string Resources => Path.Combine(
        RepositoryRoot, "src", "OwnTV.Desktop.App", "Resources");

    [Fact]
    public void Languages_CoverCorePackagedCulturesAndKeepFallbacks()
    {
        Assert.Equal(28, AppLanguages.All.Count);
        Assert.Contains(AppLanguages.Portuguese, AppLanguages.All);
        Assert.Contains(AppLanguages.English, AppLanguages.All);
        Assert.Equal(26, AppLanguages.All.Count(culture =>
            culture is not (AppLanguages.Portuguese or AppLanguages.English)));

        Assert.Equal(AppLanguages.Portuguese, AppLanguages.Normalize(null));
        Assert.Equal(AppLanguages.Portuguese, AppLanguages.Normalize("pt"));
        Assert.Equal(AppLanguages.Portuguese, AppLanguages.Normalize("xx-XX"));
        Assert.Equal(AppLanguages.English, AppLanguages.Normalize("en-GB"));
        Assert.Equal("pt-BR", AppLanguages.Normalize("pt-BR"));
        Assert.Equal("zh-CN", AppLanguages.Normalize("zh-Hans"));
        Assert.Equal("es-ES", AppLanguages.Normalize("es"));
        Assert.Equal("es-US", AppLanguages.Normalize("es-419"));
        Assert.Equal("Français", AppLanguages.DisplayName("fr"));
    }

    [Theory]
    [InlineData("ar", "إلغاء")]
    [InlineData("de", "Abbrechen")]
    [InlineData("fr", "Annuler")]
    [InlineData("ja", "キャンセル")]
    public void Satellites_CarryCoreTranslations(string culture, string expectedCancel)
    {
        Assert.Equal(expectedCancel, Value(Load($"Strings.{culture}.resx"), "Common.Cancel"));
    }

    [Fact]
    public void Satellites_MirrorEveryEnglishKeyForFallback()
    {
        var english = Load("Strings.en-US.resx");
        Assert.Equal(1126, english.Count);
        foreach (var culture in AppLanguages.All.Where(culture =>
                     culture is not (AppLanguages.Portuguese or AppLanguages.English)))
        {
            var satellite = Load($"Strings.{culture}.resx");
            Assert.Equal(english.Keys.Order(), satellite.Keys.Order());
            Assert.False(string.IsNullOrWhiteSpace(Value(satellite, "Common.Cancel")));
            Assert.Equal(
                Value(english, "Settings.Parental.Title"),
                Value(satellite, "Settings.Parental.Title"));
        }
    }

    [Fact]
    public void SettingsCatalog_HasNoPlaceholderLeaves()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src", "OwnTV.Desktop.App", "Views", "SettingsCatalog.cs"));
        Assert.DoesNotContain("N/A", source, StringComparison.Ordinal);
        Assert.Contains("leaf:parental", source, StringComparison.Ordinal);
        Assert.Contains("leaf:schedule", source, StringComparison.Ordinal);
        Assert.DoesNotContain("leaf:live-preview", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"epg_offset\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"guide_days\"", source, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> Load(string name) =>
        XDocument.Load(Path.Combine(Resources, name))
            .Descendants("data")
            .Where(node => node.Attribute("name") is not null)
            .ToDictionary(
                node => node.Attribute("name")!.Value,
                node => node.Element("value")?.Value ?? string.Empty,
                StringComparer.Ordinal);

    private static string Value(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) ? value : string.Empty;
}
