using OwnTV.Core.Ports;

namespace OwnTV.Core.Tests;

public sealed class GeneralSettingsValuesTests
{
    [Fact]
    public void CategoryOrderKeepsIdsAndIgnoresInvalidParts()
    {
        var order = GeneralSettingsValues.ParseCategoryOrder("5|2|invalid| |9");

        Assert.Equal(new long[] { 5, 2, 9 }, order);
    }

    [Fact]
    public void CategoryOrderOfEmptyPreferenceIsEmpty()
    {
        Assert.Empty(GeneralSettingsValues.ParseCategoryOrder(string.Empty));
    }
}
