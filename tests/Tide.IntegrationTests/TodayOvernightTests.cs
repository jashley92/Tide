using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Org;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The app on a clock a test moves on, timers and all: ten to midnight on a Wednesday in the org's zone (New York,
/// EST in November).</summary>
public sealed class OvernightApp : TideApp
{
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 11, 4, 23, 50, 0, TimeSpan.FromHours(-5)));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock));
    }
}

/// <summary>Today left open overnight moves on to the new brief day, so what's done there is done to that day's brief.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class TodayOvernightTests(OvernightApp app) : IClassFixture<OvernightApp>
{
    [Fact]
    public async Task TodayLeftOpenPastMidnight_MovesOnToTheNewDay_AndAddStartsThatDaysBrief()
    {
        var wednesday = new DateOnly(2026, 11, 4);
        var thursday = wednesday.AddDays(1);
        app.Services.GetRequiredService<OrgClock>().CurrentBriefDate.Should().Be(wednesday);
        Guid ready;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            ready = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Overnight ready advisory", "Vendor", null, TlpLevel.Clear);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            (await db.Articles.SingleAsync(a => a.Id == ready)).Status = ArticleStatus.Ready;
            await db.SaveChangesAsync();
        }

        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{wednesday:yyyy-MM-dd}", ["AsToday"] = true });
        // Signed in as a circuit is: the move runs from the page's timer, not from a click carrying the request's sign-in.
        if (r.Scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>() is IHostEnvironmentAuthenticationStateProvider circuit)
            circuit.SetAuthenticationState(Task.FromResult(new AuthenticationState(r.Signedin.User)));
        WebUtility.HtmlDecode(await r.Html()).Should().Contain("Today, Wednesday, November 4, 2026");

        app.Clock.Advance(TimeSpan.FromMinutes(20));   // ten past midnight: Thursday's brief day

        WebUtility.HtmlDecode(await r.HtmlOnce("Today, Thursday, November 5, 2026"))
            .Should().Contain("Today, Thursday, November 5, 2026", "the page moves on to the new brief day").And.NotContain("Today, Wednesday");
        await r.Click(p => p.AddFromCard(p.NotYetBriefed.Single(c => c.Id == ready)));
        await using var check = app.Services.CreateAsyncScope();
        await using var db2 = await check.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        var on = await db2.BriefItems.Where(i => i.ArticleId == ready).Select(i => db2.Briefs.Single(b => b.Id == i.BriefId).BriefDate).ToListAsync();
        on.Should().Equal([thursday], "Add starts Thursday's brief, not Wednesday's");
    }
}
