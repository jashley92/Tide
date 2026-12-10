using AwesomeAssertions;

namespace Tide.IntegrationTests;

/// <summary>Every review-round test says which area it pins (<see cref="Areas"/>), so <c>--filter Area=…</c> finds it.</summary>
public class AreaTraitTests
{
    private static readonly System.Reflection.Assembly Assembly = typeof(AreaTraitTests).Assembly;

    [Fact]
    public void EveryRoundNamedTest_CarriesAnArea_OneTheListNames()
    {
        Areas.UntaggedRoundTests(Assembly).Should().BeEmpty("a test named after a review round says which area it pins, with [Trait(Areas.Trait, Areas.…)]");
        Areas.UnknownAreas(Assembly).Should().BeEmpty("an area is one of Areas' constants, so a filter by it finds every test");
    }

    [Fact]
    public void TheDistributionArea_HoldsItsFeatureFile_AndItsRoundTests()
    {
        Areas.Tests(Assembly).Where(t => Areas.Of(t).Contains(Areas.Distribution)).Select(t => t.DeclaringType!.Name)
            .Should().Contain(nameof(DistributionTests)).And.Contain(nameof(GettingItOutBugTests));
    }
}
