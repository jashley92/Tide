using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;
using Tide.TestSupport;
using Tide.Web.Components.Today;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>Polling on at 8:03 on a Wednesday in New York, a clock the test moves, and no scheduled pass of its own.</summary>
public sealed class FeedsNudgeApp : TideApp
{
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 11, 4, 13, 3, 0, TimeSpan.Zero));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Intake:Enabled", "true");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            foreach (var job in s.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(IntakeHostedService)).ToList())
                s.Remove(job);
        });
    }
}

/// <summary>Today's word on the feeds keeps up on a page left open: a poll that brings nothing new is announced to nobody.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public class FeedsNudgeLiveTests(FeedsNudgeApp app) : IClassFixture<FeedsNudgeApp>
{
    private async Task Polled(DateTimeOffset at)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        // As a poll that brought nothing is saved: with nothing published.
        if (await db.Sources.Where(s => s.Name == "Quiet feed").ExecuteUpdateAsync(u => u.SetProperty(s => s.LastPolledAtUtc, at)) > 0) return;
        db.Sources.Add(new Source { Name = "Quiet feed", Url = "https://quiet.example.com/feed", PollMinutes = 60, LastPolledAtUtc = at, LastSuccessAtUtc = at });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AnOpenPage_DropsTheWord_OnceAQuietPollHasTakenTheFeed_AndSaysSoAgainWhenPollingStops()
    {
        await Polled(app.Clock.GetUtcNow().AddHours(-14));
        await using var r = await RenderAsync<FeedsNudge>(app, "/");
        // Moved on as the page: a timer's callback has the test's sign-in only from the flow that fires it.
        Task Later(TimeSpan by) => r.Click(_ =>
        {
            app.Clock.Advance(by);
            return Task.CompletedTask;
        });
        (await r.Html()).Should().Contain("1 of 1 feed not pulled since 8:00 AM");

        await Polled(app.Clock.GetUtcNow().AddHours(-1).AddMinutes(50));   // 7:53, on schedule
        await Later(TimeSpan.FromMinutes(1));
        await r.Until(n => !n.Shown);
        (await r.Html()).Should().NotContain("tide-feeds-nudge");

        await Later(TimeSpan.FromHours(1));   // 9:04: due at 8:53, and past its grace
        (await r.HtmlOnce("tide-feeds-nudge")).Should().Contain("1 of 1 feed not pulled since 8:00 AM");
    }
}
