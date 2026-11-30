using AwesomeAssertions;
using Tide.Application.Articles;
using Tide.Application.History;
using Tide.Application.Metrics;
using Tide.Application.Org;

namespace Tide.UnitTests;

/// <summary>A day read from an address or a date box (AddressDay): only days with a day before and after them to step to.</summary>
public class AddressDayTests
{
    [Theory]
    [InlineData("2026-10-01", true)]
    [InlineData(" 2026-10-01 ", true)]
    [InlineData("1900-01-01", true)]
    [InlineData("9998-12-31", true)]
    [InlineData("9999-12-31", false)]
    [InlineData("0001-01-01", false)]
    [InlineData("1899-12-31", false)]
    [InlineData("2026-13-01", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryParse_ReadsOnlyDaysPagesCanStepFrom(string? text, bool read) =>
        AddressDay.TryParse(text, out _).Should().Be(read);

    [Fact]
    public void FiltersAndRanges_LeaveOutTheEndsOfTheCalendar()
    {
        string? Get(string name) => name is "from" ? "0001-01-01" : name is "to" ? "9999-12-31" : null;
        ArticleFilter.FromQuery(Get).Should().Match<ArticleFilter>(f => f.From == null && f.To == null);
        AuditFilter.FromQuery(Get).Should().Match<AuditFilter>(f => f.From == null && f.To == null);
        var today = new DateOnly(2026, 11, 20);
        MetricHistoryRange.Parse("0001-01-01", "9999-12-31", today).Should().Be(MetricHistoryRange.Last(MetricHistoryRange.DefaultDays, today));
    }
}
