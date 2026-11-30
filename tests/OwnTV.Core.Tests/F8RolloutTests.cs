using OwnTV.Core.Ports;

namespace OwnTV.Core.Tests;

/// <summary>F8 keeps the 1.0.72 contract pinned while rollout flags hide surfaces additively.</summary>
public sealed class F8RolloutTests
{
    private static string RepositoryRoot => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void RolloutFlagsDefaultOnAndAreAdditive()
    {
        var defaults = new GeneralSettings();
        Assert.Equal(6, FeatureFlags.All.Count);
        Assert.All(FeatureFlags.All, feature => Assert.True(FeatureFlags.IsEnabled(defaults, feature)));

        var disabled = defaults.With(FeatureFlags.Key(RolloutFeature.F7), false);
        Assert.False(FeatureFlags.IsEnabled(disabled, RolloutFeature.F7));
        Assert.True(FeatureFlags.IsEnabled(disabled, RolloutFeature.F6));
        Assert.Equal("true", new GeneralSettings().Get(FeatureFlags.Key(RolloutFeature.F7)));
    }

    [Fact]
    public void FlagsOnlyHideTheirOwnedSurfaces()
    {
        var defaults = new GeneralSettings();
        Assert.True(FeatureVisibility.Group("app", defaults));
        Assert.True(FeatureVisibility.Leaf("sports-alerts", defaults));

        var off = defaults
            .With(FeatureFlags.Key(RolloutFeature.F2), false)
            .With(FeatureFlags.Key(RolloutFeature.F5), false)
            .With(FeatureFlags.Key(RolloutFeature.F7), false);

        Assert.False(FeatureVisibility.Group("sources", off));
        Assert.False(FeatureVisibility.Leaf("playlists", off));
        Assert.False(FeatureVisibility.Row("advanced_sources", off));
        Assert.False(FeatureVisibility.Group("watching", off));
        Assert.False(FeatureVisibility.Leaf("recordings", off));
        Assert.False(FeatureVisibility.Row("download_connections", off));
        Assert.False(FeatureVisibility.Leaf("sports-alerts", off));
        Assert.False(FeatureVisibility.Row("sports", off));

        // The switch page itself and the baseline phases stay reachable.
        Assert.True(FeatureVisibility.Group("app", off));
        Assert.True(FeatureVisibility.Row("feature.f7", off));
        Assert.True(FeatureVisibility.Leaf("app-info", off));
        Assert.True(FeatureVisibility.Leaf("subtitle-appearance", off));
    }

    [Fact]
    public void SettingsCatalogExposesEveryRolloutSwitch()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src", "OwnTV.Desktop.App", "Views", "SettingsCatalog.cs"));
        foreach (var feature in FeatureFlags.All)
        {
            Assert.Contains("RolloutFeature." + feature, source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DocumentationPinsSupportedVersionAndValidationMatrix()
    {
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot, "README.md"));
        Assert.Contains("Core 1.0.72", readme, StringComparison.Ordinal);
        Assert.Contains("payload=21", readme, StringComparison.Ordinal);
        Assert.Contains("v28", readme, StringComparison.Ordinal);
        Assert.Contains("migrações 1–14", readme, StringComparison.Ordinal);
        Assert.Contains("1.0.73", readme, StringComparison.Ordinal);
        Assert.Contains("F8 · Validação/rollout | Windows × Mobile 1.0.72", readme, StringComparison.Ordinal);
        Assert.Contains("## Validação e rollout (F8)", readme, StringComparison.Ordinal);
        Assert.Contains("### Matriz de interoperabilidade", readme, StringComparison.Ordinal);
        Assert.Contains("### Checklist manual", readme, StringComparison.Ordinal);

        var notices = File.ReadAllText(Path.Combine(RepositoryRoot, "THIRD_PARTY_NOTICES.md"));
        Assert.Contains("2f5ff5368fd9218511a7632f44a3a97847aca359", notices, StringComparison.Ordinal);
        Assert.Contains("F8", notices, StringComparison.Ordinal);
    }
}
