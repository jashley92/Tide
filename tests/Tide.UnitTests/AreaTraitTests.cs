using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>Every review-round test says which area it pins (<see cref="Areas"/>), so <c>--filter Area=…</c> finds it.</summary>
public class AreaTraitTests
{
    [Fact]
    public void EveryRoundNamedTest_CarriesAnArea_OneTheListNames()
    {
        var assembly = typeof(AreaTraitTests).Assembly;
        Areas.UntaggedRoundTests(assembly).Should().BeEmpty("a test named after a review round says which area it pins, with [Trait(Areas.Trait, Areas.…)]");
        Areas.UnknownAreas(assembly).Should().BeEmpty("an area is one of Areas' constants, so a filter by it finds every test");
    }
}
