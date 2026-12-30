namespace OwnTV.Core.Tests;

/// <summary>Core 1.0.73 GuideIdVariants parity (guide-id quality-tag folding).</summary>
public sealed class GuideIdVariantsTests
{
    private static readonly HashSet<string> Wanted = new(StringComparer.Ordinal)
    {
        "3sat.de@sd", "3sat.de@hd", "ard.de", "srf1.ch@schweiz", "zdf.de@sd", "arte.de@4k",
    };

    private static Dictionary<string, List<string>> ByBase => GuideIdVariants.ByBase(Wanted);

    private static IReadOnlyList<string> Targets(string key, IReadOnlySet<string>? listed = null) =>
        GuideIdVariants.Targets(key, Wanted, ByBase, listed ?? new HashSet<string>(StringComparer.Ordinal));

    [Fact]
    public void GuideIdWithoutQualityTagFillsEveryTaggedChannel()
    {
        Assert.Equal(["3sat.de@sd", "3sat.de@hd"], Targets("3sat.de"));
        Assert.Equal(["arte.de@4k"], Targets("arte.de"));
    }

    [Fact]
    public void RegionalTagIsNeverFilledFromItsBase()
    {
        Assert.Empty(Targets("srf1.ch"));
        Assert.Equal(["srf1.ch@schweiz"], Targets("srf1.ch@schweiz"));
    }

    [Fact]
    public void TaggedIdListedByGuideKeepsItsOwnProgrammes()
    {
        var listed = new HashSet<string>(StringComparer.Ordinal) { "zdf.de", "zdf.de@sd" };
        Assert.Equal(["zdf.de@sd"], GuideIdVariants.Targets("zdf.de@sd", Wanted, ByBase, listed));
        Assert.Empty(GuideIdVariants.Targets("zdf.de", Wanted, ByBase, listed));
    }

    [Fact]
    public void ExactIdsAndUnwantedIdsAreUnchanged()
    {
        Assert.Equal(["ard.de"], Targets("ard.de"));
        Assert.Empty(Targets("kika.de"));
        Assert.Equal(["kika.de"],
            GuideIdVariants.Targets("kika.de", null, ByBase, new HashSet<string>(StringComparer.Ordinal)));
    }

    [Fact]
    public void BaseWantedByItselfIsKeptAlongsideItsVariants()
    {
        var both = new HashSet<string>(StringComparer.Ordinal) { "3sat.de", "3sat.de@sd" };
        Assert.Equal(
            ["3sat.de", "3sat.de@sd"],
            GuideIdVariants.Targets("3sat.de", both, GuideIdVariants.ByBase(both),
                new HashSet<string>(StringComparer.Ordinal)));
    }
}
