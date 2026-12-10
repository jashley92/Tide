using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Org;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>The rotation calendar's first and last rows, which run into the months either side.</summary>
[Trait(Areas.Trait, Areas.Rotation)]
public partial class RotationCalendarEdgeTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task TheLastWeeksDaysAfterTheMonthsEnd_ShowWhoPresents_AsTheFirstWeeksDaysBeforeItDo()
    {
        var clock = app.Services.GetRequiredService<OrgClock>();
        await using var r = await ComponentHarness.RenderAsync<RotationPage>(app, "/rotation");
        var month = typeof(RotationPage).GetMethod("Month", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Page on to a month that ends Monday to Thursday, with a working day straight after it inside that last week.
        var first = new DateOnly(clock.Today.Year, clock.Today.Month, 1);
        DateOnly after = default;
        for (var i = 0; i < 24; i++, first = first.AddMonths(1))
        {
            var end = first.AddMonths(1).AddDays(-1);
            if (end.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Thursday && clock.Days.IsWorkingDay(end.AddDays(1)))
            {
                after = end.AddDays(1);
                break;
            }
            await r.Click(c => (Task)month.Invoke(c, [1])!);
        }
        after.Should().NotBe(default(DateOnly), "some month in two years ends midweek");

        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        var rows = Row().Matches(html).Select(m => m.Groups[1].Value).ToList();
        var cells = Cell().Matches(rows[^1]).ToList();
        var cell = cells[(int)after.DayOfWeek - 1];

        cell.Groups[1].Value.Should().NotContain("tide-rota-out", $"{after} is a working day in the calendar's last row, so it shows who presents");
        cell.Groups[2].Value.Should().Contain($">{after.Day}</div>");
    }

    [GeneratedRegex("<tr class=\"[^\"]*\">(.*?)</tr>", RegexOptions.Singleline)]
    private static partial Regex Row();

    [GeneratedRegex("<td class=\"([^\"]*)\">(.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex Cell();
}
