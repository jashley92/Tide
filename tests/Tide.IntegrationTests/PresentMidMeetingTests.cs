using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Application.Stack;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The app, with its live meetings on a clock a test moves on (a presenter's grace period, without the wait), and its
/// timers held: present mode hears a change elsewhere only when a test hands it over (<c>OnChangedElsewhere</c>), never
/// on its own after the reload pause, so "the page hasn't heard yet" holds however slow the run is. The hold is the
/// whole app's <see cref="TimeProvider"/> timers (its time of day is still the system's): anything else here that waits
/// on one, such as CVE enrichment's pacing or the triage page's tick, would wait for good, so test those elsewhere.
/// </summary>
public sealed class MeetingClockApp : TideApp
{
    public TestClock Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton(_ => new LiveMeetings(Clock));
            s.AddSingleton<TimeProvider>(new ManualClock());
        });
    }
}

/// <summary>
/// A meeting while things change under it: the meeting handed on or taken over with a card open, the presenter's page
/// reloaded, a follower's page reading the brief again, the brief put back to ready as the meeting ends, and a product
/// edited on Our stack while its card is open.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentMidMeetingTests(MeetingClockApp app) : IClassFixture<MeetingClockApp>
{
    private static readonly SignIn Robin = new("dev:midmeeting-robin", "Robin Analyst", "Analyst");
    private static readonly SignIn Owner = new("dev:midmeeting-owner", "Olive Owner", "ActionOwner");

    // Read once: a test that straddles midnight mustn't see two days.
    private DateOnly Today { get; } = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;
    private LiveMeetings Meetings => app.Services.GetRequiredService<LiveMeetings>();

    private sealed record Setup(DateOnly Day, Guid Brief, Guid First, Guid Product, string Name);

    // A past day's brief with two articles, the first tagged with a product we run.
    private async Task<Setup> Brief(int daysBack)
    {
        var day = Today;
        for (var i = 0; i < daysBack; i++) day = WorkingDays.Weekdays.Previous(day);
        await using var scope = SignedIn(app, SignIn.Analyst);
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
        var stack = scope.ServiceProvider.GetRequiredService<StackService>();
        var brief = await briefs.GetOrStartAsync(day);
        var first = await articles.CreateAsync($"Mid-meeting first {daysBack}", "Vendor", null, TlpLevel.Clear);
        var second = await articles.CreateAsync($"Mid-meeting second {daysBack}", "Vendor", null, TlpLevel.Clear);
        await briefs.AddArticleAsync(brief.Id, first);
        await briefs.AddArticleAsync(brief.Id, second);
        var name = $"Northwind Edge Router {daysBack}";
        var product = await stack.SaveAsync(new StackForm { Name = name, Versions = "4.2", Notes = "Two in the branch offices." });
        await stack.TagArticleAsync(first, product);
        return new Setup(day, brief.Id, first, product, name);
    }

    private static async Task FirstArticle(Rendered<Present> r)
    {
        await r.Click(p => p.OnPresentKey("last"));
        await r.Click(p => p.OnPresentKey("prev"));
        await r.Click(p => p.OnPresentKey("prev"));
    }

    private static Change Heard(string topic) => new(topic, Robin.UserId, Robin.Name, Guid.NewGuid());

    // A brief service whose saves come from the page's own origin, which its live feed skips: the page hears them only
    // when a test hands them to it (OnChangedElsewhere). Saved from anywhere else, the feed passes them on by itself after
    // its pause (LiveChanges.Pause), which on a slow run lands between a test's steps, and the page knows what the test
    // says it hasn't heard yet.
    private static BriefService Unheard(AsyncServiceScope scope, Rendered<Present> page, IMeetingsInProgress? meetings = null) =>
        ActivatorUtilities.CreateInstance<BriefService>(scope.ServiceProvider,
            page.Scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>(),
            meetings ?? scope.ServiceProvider.GetRequiredService<IMeetingsInProgress>());

    [Fact]
    public async Task HandingOff_WithACardOpenUnderALock_ClosesItOnTheOldPresentersPage()
    {
        var s = await Brief(81);
        await using var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await using var robin = await Open(app, s.Day, Robin);
        await Do(robin, p => p.JoinIfLive());
        await FirstArticle(pat);
        await Do(pat, p => p.ToggleLock());
        await Do(pat, p => p.ShowProduct(s.Product));
        await Do(robin, p => p.Follow());
        (await robin.Html()).Should().Contain("present-product-title");

        await Do(pat, p => p.HandOff(Robin.UserId));
        Meetings.Get(s.Day)!.Should().Match<LiveMeetingView>(v => v.PresenterId == Robin.UserId && v.Card == null && v.Locked);
        (await pat.Html()).Should().NotContain("present-product-title", "the room's card closed with the hand-off, and a lock wouldn't let them close it")
            .And.Contain("is-held");
        PresentFollowPillTests.Heard(await pat.Html()).Should().Be("Following Robin Analyst · locked by the presenter");
        await Do(robin, p => p.Follow());
        (await robin.Html()).Should().NotContain("present-product-title");
        EndMeeting(app, s.Day);
    }

    [Fact]
    public async Task TakingOver_ClosesTheCardTheTakerHadOpen_SoTheyDontThinkTheRoomSeesIt()
    {
        var s = await Brief(82);
        var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await using var robin = await Open(app, s.Day, Robin);
        await Do(robin, p => p.JoinIfLive());
        await FirstArticle(pat);
        await Do(pat, p => p.ShowProduct(s.Product));
        await Do(robin, p => p.Follow());
        (await robin.Html()).Should().Contain("present-product-title").And.Contain("Tester is showing this");

        await pat.DisposeAsync();   // the presenter's tab closed
        app.Clock.Now += LiveMeetings.Grace + TimeSpan.FromSeconds(1);
        await Do(robin, p => p.Follow());
        await Do(robin, p => p.TakeOver());
        Meetings.Get(s.Day)!.Should().Match<LiveMeetingView>(v => v.PresenterId == Robin.UserId && v.Card == null);
        (await robin.Html()).Should().NotContain("present-product-title").And.NotContain("Shown to everyone following");
        EndMeeting(app, s.Day);
    }

    [Fact]
    public async Task ThePresentersReload_ShowsTheCardTheRoomSees_AndOneGoneSinceIsClosedForTheRoom()
    {
        var s = await Brief(83);
        var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await FirstArticle(pat);
        await Do(pat, p => p.ShowProduct(s.Product));
        await pat.DisposeAsync();   // reloaded: the old page goes, the new one comes

        await using var again = await Open(app, s.Day);
        await Do(again, p => p.JoinIfLive());
        Meetings.Get(s.Day)!.Should().Match<LiveMeetingView>(v => v.PresenterId == "dev:tester" && v.Card == MeetingCard.ForProduct(s.Product));
        (await again.Html()).Should().Contain("present-product-title").And.Contain("Shown to everyone following");
        await Do(again, p => p.CloseCard());
        Meetings.Get(s.Day)!.Card.Should().BeNull("they can close it for the room");

        // The presenter's other tab shows a product this page can't read: it isn't left open for the room.
        using (var tab = Meetings.Join(s.Day, "dev:tester", "Tester", true, "", Guid.NewGuid(), Meetings.Get(s.Day)!.Slide)!)
        {
            Meetings.Show(tab, MeetingCard.ForProduct(Guid.NewGuid())).Should().BeTrue();
            await Do(again, p => p.Follow());
            Meetings.Get(s.Day)!.Card.Should().BeNull();
        }
        EndMeeting(app, s.Day);
    }

    [Fact]
    public async Task AFollowerWhosePageCouldntNameThePresentersSlide_GoesToItOnceItReadsTheBrief()
    {
        var s = await Brief(84);
        await using var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await using var owner = await Open(app, s.Day, Owner);
        await Do(owner, p => p.JoinIfLive());

        // A colleague adds a third article; the presenter's page reads it first, and they go to it at once.
        var third = "Mid-meeting third 84";
        await using (var scope = SignedIn(app, Robin))
        {
            var id = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync(third, "Vendor", null, TlpLevel.Clear);
            await scope.ServiceProvider.GetRequiredService<BriefService>().AddArticleAsync(s.Brief, id);
        }
        await Do(pat, p => p.OnChangedElsewhere([Heard(ChangeFeed.Brief(s.Brief))]));
        await pat.Click(p => p.OnPresentKey("last"));
        await pat.Click(p => p.OnPresentKey("prev"));
        (await pat.Html()).Should().Contain($"<h2>{third}</h2>");

        // The follower hears the move before the brief: it lands where it can. Once it reads the brief, it's on theirs.
        await Do(owner, p => p.Follow());
        await Do(owner, p => p.OnChangedElsewhere([Heard(ChangeFeed.Brief(s.Brief))]));
        (await owner.Html()).Should().Contain($"<h2>{third}</h2>").And.Contain("Following Tester");

        // Browsing off (on the second article), a renumbering (the opening note added) moves where the presenter sees them.
        await owner.Click(p => p.OnPresentKey("prev"));
        var off = Meetings.Get(s.Day)!.People.Single(p => p.UserId == Owner.UserId).Slide;
        await using (var scope = SignedIn(app, Robin))
            await scope.ServiceProvider.GetRequiredService<BriefService>().SetTeamNoteAsync(s.Brief, "- Change freeze from Friday");
        await Do(owner, p => p.OnChangedElsewhere([Heard(ChangeFeed.Brief(s.Brief))]));
        (await owner.Html()).Should().Contain("<h2>Mid-meeting second 84</h2>").And.Contain($"aria-label=\"Slide {off + 2} of");
        Meetings.Get(s.Day)!.People.Single(p => p.UserId == Owner.UserId).Slide.Should().Be(off + 1, "the same article, a slide later");
        EndMeeting(app, s.Day);
    }

    [Fact]
    public async Task EndingTheMeeting_AsTheBriefIsPutBackToReady_EndsNothingUntilTheWrapUpIsSeenAgain()
    {
        var s = await Brief(85);
        await using var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await Unheard(scope, pat).MarkPresentedAsync(s.Brief);
        await pat.Click(p => p.OnPresentKey("last"));
        await Do(pat, p => p.OnChangedElsewhere([Heard(ChangeFeed.Brief(s.Brief))]));

        // Put back to ready on the brief page; present mode hasn't heard yet. Back to ready is refused while the meeting
        // runs (BriefService.MeetingLive), so this is one that slipped in as the meeting started: a service that doesn't
        // see it yet.
        await using (var scope = SignedIn(app, Robin))
        {
            var refused = () => scope.ServiceProvider.GetRequiredService<BriefService>().ReopenAsync(s.Brief);
            await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage(BriefService.MeetingLive);
            await Unheard(scope, pat, NoMeetingsInProgress.Instance).ReopenAsync(s.Brief);
        }
        await Task.Delay(LiveChanges.Pause * 2);   // what a slow run's page would have heard by now, had it been told
        await Do(pat, p => p.EndMeeting());
        Meetings.Get(s.Day).Should().NotBeNull("it isn't ended as if the brief were still presented");
        pat.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().Contain(t => t.IsError && t.Message.Contains("put back to ready"));
        (await pat.Html()).Should().Contain("Not marked discussed", "the wrap-up as it is now");

        await Do(pat, p => p.EndMeeting());
        Meetings.Get(s.Day).Should().BeNull();
        await using (var scope = SignedIn(app, SignIn.Analyst))
            (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(s.Day))!.Status.Should().Be(BriefStatus.Presented);
    }

    [Fact]
    public async Task AProductEditedOrRetiredOnOurStack_ShowsOnItsOpenCardAndChip_Quietly()
    {
        var s = await Brief(86);
        await using var pat = await Open(app, s.Day);
        await Do(pat, p => p.StartMeeting());
        await FirstArticle(pat);
        await Do(pat, p => p.ShowProduct(s.Product));
        (await pat.Html()).Should().Contain("Two in the branch offices.");

        await using (var scope = SignedIn(app, Robin))
        {
            var stack = scope.ServiceProvider.GetRequiredService<StackService>();
            await stack.SaveAsync(new StackForm { Id = s.Product, Name = s.Name, Versions = "4.3", Notes = "Replaced in the north office." });
            await stack.SetRetiredAsync(s.Product, true);
        }
        await Do(pat, p => p.OnChangedElsewhere([Heard(ChangeFeed.Stack)]));
        var html = await pat.Html();
        html.Should().Contain("Replaced in the north office.").And.NotContain("Two in the branch offices.")
            .And.Contain(">Retired<").And.Contain($"We run {s.Name} 4.3 (retired)");
        pat.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().NotContain(t => t.Message.StartsWith("Robin"), "quietly");
        EndMeeting(app, s.Day);
    }

    [Fact]
    public async Task APresenterWhoseConnectionComesBackAfterATakeOver_CanNoLongerRunTheMeeting_AndFollowsTheNewPresenter()
    {
        var s = await Brief(87);
        await using var pat = await Open(app, s.Day);
        pat.Scope.ServiceProvider.GetRequiredService<PresenceCircuit>().Opened("reconnect-pat");
        await Do(pat, p => p.StartMeeting());
        await using var robin = await Open(app, s.Day, Robin);
        await Do(robin, p => p.JoinIfLive());
        await FirstArticle(pat);
        await Do(robin, p => p.Follow());

        // Pat's connection drops for longer than the grace period, Robin takes over and moves on, then Pat's comes back.
        Meetings.SetConnected("reconnect-pat", false);
        app.Clock.Now += LiveMeetings.Grace + TimeSpan.FromSeconds(1);
        await Do(robin, p => p.Follow());
        await Do(robin, p => p.TakeOver());
        await Do(robin, p => p.OnPresentKey("prev"));
        var room = Meetings.Get(s.Day)!;
        room.PresenterId.Should().Be(Robin.UserId);
        Meetings.SetConnected("reconnect-pat", true);

        // Back, Pat's page has no presenter's rail, and it's on Robin's slide, following.
        await Do(pat, p => p.Follow());
        var html = await pat.Html();
        html.Should().NotContain("id=\"present-rail\"").And.NotContain("Hand off to");
        PresentFollowPillTests.Heard(html).Should().Be("Following Robin Analyst");
        Meetings.Get(s.Day)!.People.Single(p => p.UserId == "dev:tester").Slide.Should().Be(room.Slide);

        // Nor does anything it sends as presenter (a key, a forged event) take: every step reads the live meeting.
        await Do(pat, p => p.OnPresentKey("next"));
        await Do(pat, p => p.OnPresentKey("discussed"));
        await Do(pat, p => p.QuickAdd(s.First));
        await Do(pat, p => p.ToggleLock());
        await Do(pat, p => p.EndMeeting());
        Meetings.Get(s.Day)!.Should().Match<LiveMeetingView>(v => v.PresenterId == Robin.UserId && v.Slide == room.Slide && !v.Locked);
        await using (var db = await robin.Scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            (await db.Briefs.Include(b => b.Items).SingleAsync(b => b.Id == s.Brief)).Should()
                .Match<Tide.Domain.Entities.Brief>(b => b.Status != BriefStatus.Presented && b.Items.All(i => !i.Discussed));
            (await db.Actions.CountAsync(a => a.ArticleId == s.First)).Should().Be(0);
        }
        EndMeeting(app, s.Day);
    }
}
