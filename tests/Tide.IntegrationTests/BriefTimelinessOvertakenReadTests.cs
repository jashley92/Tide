using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Org;
using Tide.Application.Trends;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Reports › Brief timeliness moved on (another analyst, Everyone, Week or Month) while it's still reading the last view: the
/// read it moved on from is dropped, so the page shows the view in the address.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefTimelinessOvertakenReadTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private static readonly SignIn Lee = new("dev:lee", "Lee", "Manager");

    private async Task Seed()
    {
        var clock = app.Services.GetRequiredService<OrgClock>();
        var robinDay = clock.Days.Previous(clock.Today);
        var patDay = clock.Days.Previous(robinDay);
        await using var scope = app.Services.CreateAsyncScope();
        await using var c = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        if (c.Briefs.Any(b => b.BriefDate == patDay)) return;
        foreach (var (day, who, name) in new[] { (patDay, "dev:pat", "Pat"), (robinDay, "dev:robin", "Robin") })
        {
            var article = new Article { Title = "Overtaken timeliness " + name, Tlp = TlpLevel.Clear, AuthorId = who, AuthorName = name };
            var brief = new Brief { BriefDate = day, AnalystId = who, AnalystName = name, Status = BriefStatus.Sent };
            brief.Items.Add(new BriefItem { ArticleId = article.Id, Article = article });
            c.Articles.Add(article);
            c.Briefs.Add(brief);
            var at = OrgClock.At(clock.Zone, day, clock.SentBy).AddMinutes(-20);
            foreach (var e in new[] { Edition.Team, Edition.Public })
                c.BriefSends.Add(new BriefSend { BriefId = brief.Id, BriefDate = day, Edition = e, Status = SendStatus.Sent, SentAtUtc = at });
        }
        await c.SaveChangesAsync();
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // The link's address arriving, as the router hands the page the new query when the browser follows it.
    private static Task Arrive(BriefTimeliness p, string? who)
    {
        p.WhoParam = who;
        return (Task)typeof(ComponentBase).GetMethod("OnParametersSetAsync", Private)!.Invoke(p, null)!;
    }

    [Fact]
    public async Task PickingEveryone_WhileOneAnalystsDaysAreStillReading_ShowsEveryonesDays()
    {
        await Seed();
        await using var r = await RenderAsync<BriefTimeliness>(app, "/reports/timeliness", @as: Lee);

        app.Held.Arm("\"RotationOverrides\"");
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(p => Arrive(p, "dev:pat")); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        try { await r.Click(p => Arrive(p, null)).WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { app.Held.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        var report = (TimelinessReport)typeof(BriefTimeliness).GetField("_report", Private)!.GetValue(r.Component)!;
        report.AnalystId.Should().BeNull("the page shows Everyone, as the address says, not Pat's days it moved on from");
        report.Days.Select(d => d.AnalystName).Should().Contain("Robin");
    }
}
