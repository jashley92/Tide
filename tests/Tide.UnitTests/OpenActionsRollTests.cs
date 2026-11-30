using AwesomeAssertions;
using Tide.Application.Actions;

namespace Tide.UnitTests;

/// <summary>When the meeting goes through the rest of its open actions (Org:OpenActionsReview), as stored and read back.</summary>
public class OpenActionsRollTests
{
    private static readonly DateOnly Monday = new(2026, 11, 30), Thursday = new(2026, 12, 3);

    [Theory]
    [InlineData("Off", "Off")]
    [InlineData("", "Off")]
    [InlineData("every", "Every")]
    [InlineData("thursday, Monday", "Monday,Thursday")]
    [InlineData("Monday,Monday", "Monday")]
    public void ItsStored_InOneForm(string given, string stored) => OpenActionsRoll.Normalize(given).Should().Be(stored);

    [Theory]
    [InlineData("Someday")]
    [InlineData("1")]
    [InlineData("Monday,7")]
    public void AnythingElse_IsRefused(string given) =>
        FluentActions.Invoking(() => OpenActionsRoll.Normalize(given)).Should().Throw<ArgumentException>().WithMessage("*Off, Every, or weekdays*");

    [Fact]
    public void ItsOnForTheDaysChosen_EveryDayForEvery_AndNoDayWhenOff()
    {
        var days = OpenActionsRoll.Parse("Thursday");
        (days.On(Monday), days.On(Thursday)).Should().Be((false, true));
        OpenActionsRoll.Parse("Every").On(Monday).Should().BeTrue();
        OpenActionsRoll.Off.On(Thursday).Should().BeFalse();
        OpenActionsRoll.Parse("a typo on the server").Should().Be(OpenActionsRoll.Off, "a value that isn't one reads as off");
    }
}
