using AwesomeAssertions;

namespace Tide.IntegrationTests;

/// <summary>Every review-round test says which area it pins (<see cref="Areas"/>), so <c>--filter Area=…</c> finds it.</summary>
public class AreaTraitTests
{
    [Fact]
    public void EveryRoundNamedTest_CarriesAnArea()
    {
        Areas.Tests(typeof(AreaTraitTests).Assembly).Where(t => Areas.RoundNamed().IsMatch(t.DeclaringType!.Name) && !Areas.Of(t).Any())
            .Select(Areas.Name).Should().BeEmpty("a test named after a review round says which area it pins, with [Trait(\"Area\", Areas.…)]");
    }

    [Fact]
    public void EveryArea_IsOneTheListNames()
    {
        Areas.Tests(typeof(AreaTraitTests).Assembly).SelectMany(t => Areas.Of(t).Where(a => !Areas.All.Contains(a)).Select(a => $"{Areas.Name(t)}: {a}"))
            .Should().BeEmpty("an area is one of Areas' constants, so a filter by it finds every test");
    }

    [Fact]
    public void TheDistributionArea_HoldsItsFeatureFile_AndItsRoundTests()
    {
        var distribution = Areas.Tests(typeof(AreaTraitTests).Assembly).Where(t => Areas.Of(t).Contains(Areas.Distribution)).Select(t => t.DeclaringType!.Name).ToHashSet();
        distribution.Should().Contain(nameof(DistributionTests)).And.Contain(nameof(GettingItOutBugTests));
    }
}
