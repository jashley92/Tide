using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>Every review-round test says which area it pins (<see cref="Areas"/>), so <c>--filter Area=…</c> finds it.</summary>
public class AreaTraitTests
{
    [Fact]
    public void EveryRoundNamedTest_CarriesAnArea_OneTheListNames()
    {
        var tests = Areas.Tests(typeof(AreaTraitTests).Assembly).ToList();
        tests.Where(t => Areas.RoundNamed().IsMatch(t.DeclaringType!.Name) && !Areas.Of(t).Any()).Select(Areas.Name)
            .Should().BeEmpty("a test named after a review round says which area it pins, with [Trait(\"Area\", Areas.…)]");
        tests.SelectMany(t => Areas.Of(t).Where(a => !Areas.All.Contains(a)).Select(a => $"{Areas.Name(t)}: {a}")).Should().BeEmpty();
    }
}
