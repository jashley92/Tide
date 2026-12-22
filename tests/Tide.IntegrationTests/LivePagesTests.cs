using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Org;
using Tide.Application.Rotation;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.TestSupport;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>
/// The rotation and the articles list follow a colleague's saves, as the brief and the actions board do: each page is
/// rendered in its own scope (its own circuit), and the colleague saves from another.
/// </summary>
public class LivePagesTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly ComponentHarness.SignIn Robin = new("dev:live-robin", "Robin", "Analyst");
    private static readonly ComponentHarness.SignIn Sam = new("dev:live-sam", "Sam", "Analyst");

    // What the page's circuit has been told in a toast, once it has (the reload waits for a burst to settle).
    private static async Task<IReadOnlyList<string>> ToastsOnce<T>(ComponentHarness.Rendered<T> page, string text)
    {
        var toasts = page.Scope.ServiceProvider.GetRequiredService<ToastService>();
        for (var i = 0; i < 50 && !toasts.Toasts.Any(t => t.Message == text); i++) await Task.Delay(100);
        return toasts.Toasts.Select(t => t.Message).ToList();
    }

    [Fact]
    public async Task TheRotation_ShowsARequestToThePartner_AndItsApprovalToTheRequester_WithoutAReload()
    {
        DateOnly week;
        await using (var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
            await rotation.AddMemberAsync(Robin.UserId, Robin.Name);
            await rotation.AddMemberAsync(Sam.UserId, Sam.Name);
            week = RotationService.WeekStart(rotation.Today).AddDays(14);
            await rotation.SetWeekAsync(week, Robin.UserId);
        }
        await using var sams = await ComponentHarness.RenderAsync<RotationPage>(app, "/rotation", null, Sam);
        await using var robins = await ComponentHarness.RenderAsync<RotationPage>(app, "/rotation", null, Robin);
        (await sams.Html()).Should().NotContain("Waiting for you");

        RotationChange change;
        await using (var robin = ComponentHarness.SignedIn(app, Robin))
        {
            change = await robin.ServiceProvider.GetRequiredService<RotationService>()
                .RequestAsync(new RotationRequest { PartnerId = Sam.UserId, GiveFrom = week, GiveTo = week });
        }

        (await sams.HtmlOnce("Waiting for you")).Should().Contain("Waiting for you").And.Contain(">Approve</button>");
        (await ToastsOnce(sams, "Robin sent you a swap or cover request.")).Should().Contain("Robin sent you a swap or cover request.");
        (await robins.HtmlOnce("Waiting for Sam")).Should().Contain("Waiting for Sam", "Robin's other tab shows the request too");

        await using (var sam = ComponentHarness.SignedIn(app, Sam))
            await sam.ServiceProvider.GetRequiredService<RotationService>().ApproveAsync(change.Id);

        (await ToastsOnce(robins, "Sam approved your request.")).Should().Contain("Sam approved your request.");
        (await robins.Html()).Should().NotContain("Waiting for Sam");
    }

    [Fact]
    public async Task TheTodayPage_SaysARequestWasApprovedOrDeclined_NotJustAnswered()
    {
        var asker = new ComponentHarness.SignIn("dev:today-asker", "Asker", "Analyst");
        var partner = new ComponentHarness.SignIn("dev:today-partner", "Partner", "Analyst");
        DateOnly week;
        await using (var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
            await rotation.AddMemberAsync(asker.UserId, asker.Name);
            await rotation.AddMemberAsync(partner.UserId, partner.Name);
            week = RotationService.WeekStart(rotation.Today).AddDays(49);
            await rotation.SetWeekAsync(week, asker.UserId);
        }
        RotationChange first, second;
        await using (var a = ComponentHarness.SignedIn(app, asker))
        {
            var rotation = a.ServiceProvider.GetRequiredService<RotationService>();
            first = await rotation.RequestAsync(new RotationRequest { PartnerId = partner.UserId, GiveFrom = week, GiveTo = week });
            second = await rotation.RequestAsync(new RotationRequest { PartnerId = partner.UserId, GiveFrom = week.AddDays(1), GiveTo = week.AddDays(1) });
        }
        await using var today = await ComponentHarness.RenderAsync<BriefPage>(app, "/",
            new() { ["Day"] = $"{app.Services.GetRequiredService<OrgClock>().CurrentBriefDate:yyyy-MM-dd}", ["AsToday"] = true }, asker);

        await using (var p = ComponentHarness.SignedIn(app, partner))
            await p.ServiceProvider.GetRequiredService<RotationService>().ApproveAsync(first.Id);
        (await ToastsOnce(today, "Partner approved your request.")).Should().Contain("Partner approved your request.").And.NotContain("Partner answered your request.");

        await using (var p = ComponentHarness.SignedIn(app, partner))
            await p.ServiceProvider.GetRequiredService<RotationService>().DeclineAsync(second.Id);
        (await ToastsOnce(today, "Partner declined your request.")).Should().Contain("Partner declined your request.");
    }

    [Fact]
    public async Task ApprovingOnTheRotationPage_SaysSo_WithoutPromisingTheManagerWasTold()
    {
        var giver = new ComponentHarness.SignIn("dev:toast-giver", "Giver", "Analyst");
        var taker = new ComponentHarness.SignIn("dev:toast-taker", "Taker", "Analyst");
        DateOnly day;
        await using (var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
            await rotation.AddMemberAsync(giver.UserId, giver.Name);
            await rotation.AddMemberAsync(taker.UserId, taker.Name);
            day = RotationService.WeekStart(rotation.Today).AddDays(35);
            await rotation.SetWeekAsync(day, giver.UserId);
        }
        RotationChange change;
        await using (var g = ComponentHarness.SignedIn(app, giver))
            change = await g.ServiceProvider.GetRequiredService<RotationService>().RequestAsync(new RotationRequest { PartnerId = taker.UserId, GiveFrom = day, GiveTo = day });

        await using (var readOnly = await ComponentHarness.RenderAsync<RotationPage>(app, "/rotation", null, taker with { Roles = ["Viewer"] }))
            (await readOnly.Html()).Should().Contain(">Decline</button>").And.NotContain(">Approve</button>", "a read-only role can't take the days on");

        await using var page = await ComponentHarness.RenderAsync<RotationPage>(app, "/rotation", null, taker);
        (await page.Html()).Should().Contain(">Approve</button>");
        await page.Click(c => c.Decide(change.Id, approve: true));

        var toasts = page.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Select(t => t.Message).ToList();
        toasts.Should().Contain("Approved: the rotation is updated.").And.NotContain(t => t.Contains("manager"));
    }

    [Fact]
    public async Task TheArticlesList_ShowsAColleaguesNewArticle_KeepingItsFilter()
    {
        await using var list = await ComponentHarness.RenderAsync<Articles>(app, "/articles?q=Zephyrlive");
        (await list.Html()).Should().NotContain("Zephyrlive outage");

        await using (var robin = ComponentHarness.SignedIn(app, Robin))
        {
            var articles = robin.ServiceProvider.GetRequiredService<ArticleService>();
            await articles.CreateAsync("Zephyrlive outage", "Vendor", null, TlpLevel.Clear);
            await articles.CreateAsync("Live list: another article", "Vendor", null, TlpLevel.Clear);
        }

        var html = await list.HtmlOnce("Zephyrlive outage");
        html.Should().Contain("Zephyrlive outage").And.NotContain("Live list: another article", "the list is still the search's");
        (await ToastsOnce(list, "Robin updated the articles.")).Should().Contain("Robin updated the articles.");
    }
}

public class RotationHeardTests
{
    private static RotationChange Change(RotationChangeStatus status = RotationChangeStatus.Pending) => new() { Status = status };

    private static Upcoming With(IReadOnlyList<RotationChange>? toApprove = null, IReadOnlyList<RotationChange>? mine = null) =>
        new([], toApprove ?? [], mine ?? []);

    [Fact]
    public void ARequestWaitingForThem_IsSaid_OnceEach()
    {
        var old = Change();
        RotationPage.Heard(With([old]), With([old, Change()]), [], "Robin").Should().Be("Robin sent you a swap or cover request.");
        RotationPage.Heard(null, With([Change(), Change()]), [], "Robin").Should().Be("Robin sent you 2 swap or cover requests.");
        RotationPage.Heard(With([old]), With([old]), [], "Robin").Should().BeNull("nothing new is waiting");
    }

    [Theory]
    [InlineData(RotationChangeStatus.Approved, "Sam approved your request.")]
    [InlineData(RotationChangeStatus.Declined, "Sam declined your request.")]
    [InlineData(RotationChangeStatus.Cancelled, "Sam answered your request.")]
    public void AnAnswerToTheirRequest_IsSaid(RotationChangeStatus status, string said)
    {
        var mine = Change();
        var decided = new RotationChange { Id = mine.Id, Status = status };

        RotationPage.Heard(With(mine: [mine]), With(), [decided], "Sam").Should().Be(said);
        RotationPage.Heard(With(mine: [mine]), With(), [], "Sam").Should().Be("Sam answered your request.", "without the change, its status isn't known");
    }
}

/// <summary><see cref="HeldMeetingReadApp"/> on a fixed clock, so the rotation's weeks and the holidays that bound them
/// don't move with the calendar the suite runs on.</summary>
public sealed class HeldMeetingFixedDateApp : HeldMeetingReadApp
{
    // A Wednesday, well clear of holidays two weeks out, so "today" is a working day and the cover week is a clean Mon-Fri.
    protected override TimeProvider? Time { get; } = new TestClock(new DateTimeOffset(2026, 6, 10, 15, 0, 0, TimeSpan.Zero));
}

/// <summary>A rotation decision heard while Today is busy with its own save is shown once the save is done, not lost.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class TodayBusyRotationTests(HeldMeetingFixedDateApp app) : IClassFixture<HeldMeetingFixedDateApp>
{
    [Fact]
    public async Task ACoverRequestApproved_WhileTodayIsAddingAnArticle_IsToldAndShown_OnceTheAddIsDone()
    {
        var asker = new ComponentHarness.SignIn("dev:busy-asker", "Asker", "Analyst");
        var partner = new ComponentHarness.SignIn("dev:busy-partner", "Partner", "Analyst");
        DateOnly week;
        await using (var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
            week = RotationService.WeekStart(rotation.Today).AddDays(14);
            // The asker joins the active cycle well past the weeks this page shows, so the cycle gives them no weeks of
            // their own: the asker presents only the one week set by hand below, which is the whole of what the cover
            // request gives away — so "Coming up for you" shows just that week, then nothing once it's covered. The
            // partner joins now, since a cover's taker must already be in the rotation for the days they take.
            await rotation.AddMemberAsync(asker.UserId, asker.Name, week.AddDays(365));
            await rotation.AddMemberAsync(partner.UserId, partner.Name);
            await rotation.SetWeekAsync(week, asker.UserId);
            // The weeks either side are the partner's: the cycle, which moves with the date, could give the asker one of them,
            // and Today would say the two as one run.
            await rotation.SetWeekAsync(week.AddDays(-7), partner.UserId);
            await rotation.SetWeekAsync(week.AddDays(7), partner.UserId);
        }
        RotationChange cover;
        Guid ready;
        await using (var a = ComponentHarness.SignedIn(app, asker))
        {
            cover = await a.ServiceProvider.GetRequiredService<RotationService>()
                .RequestAsync(new RotationRequest { PartnerId = partner.UserId, GiveFrom = week, GiveTo = week.AddDays(4) });
            ready = await a.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Busy Today ready advisory", "Vendor", null, TlpLevel.Clear);
        }
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            (await db.Articles.SingleAsync(x => x.Id == ready)).Status = ArticleStatus.Ready;
            await db.SaveChangesAsync();
        }
        await using var today = await ComponentHarness.RenderAsync<BriefPage>(app, "/",
            new() { ["Day"] = $"{app.Services.GetRequiredService<OrgClock>().CurrentBriefDate:yyyy-MM-dd}", ["AsToday"] = true }, asker);
        var running = $"You present {Ui.ShortDay(week)} to {Ui.ShortDay(week.AddDays(4))}";
        (await today.Html()).Should().Contain(running);

        // Add from Not on a brief yet, held on its read of the brief while the partner approves the cover.
        app.Held.Arm("FROM \"Briefs\"");
        await today.Press(p => p.AddFromCard(p.NotYetBriefed.Single(c => c.Id == ready)));
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        // The partner's approval runs in a flow of its own: signing them in on this one would end the sign-in the held add
        // still has.
        Task approved;
        using (ExecutionContext.SuppressFlow())
            approved = Task.Run(async () =>
            {
                await using var p = ComponentHarness.SignedIn(app, partner);
                await p.ServiceProvider.GetRequiredService<RotationService>().ApproveAsync(cover.Id);
            });
        await approved;
        await Task.Delay(LiveChanges.Pause + TimeSpan.FromSeconds(1));   // heard while the add is still under way
        app.Held.Release();

        var toasts = today.Scope.ServiceProvider.GetRequiredService<ToastService>();
        for (var i = 0; i < 50 && !toasts.Toasts.Any(t => t.Message == "Partner approved your request."); i++) await Task.Delay(100);
        toasts.Toasts.Select(t => t.Message).Should().Contain("Partner approved your request.", "the decision heard during the add is told once it's done");
        (await today.Html()).Should().NotContain(running, "Coming up for you no longer has the week the partner now covers");
    }
}
