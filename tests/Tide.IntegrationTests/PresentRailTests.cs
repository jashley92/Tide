using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Metrics;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The presenter's rail: what's theirs to do on each slide, in one place beside the slide (Mark discussed, the hands,
/// everyone's view, the article's actions and a note, the day's loose ends, what's left before ending), and never in a
/// follower's page, whatever the follower may do elsewhere. Its own app, since metrics are global.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentRailTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Owner = new("dev:rail-owner", "Olive Owner", "ActionOwner");
    private static readonly SignIn Robin = new("dev:rail-robin", "Robin Analyst", "Analyst");

    /// <summary>What's only in the rail, by the words or names it uses.</summary>
    private static readonly string[] RailOnly =
    [
        "present-rail", "Mark discussed", "Bring everyone here", "Lock to me", "Hand presenting to", "Change the kind and team",
        "Another action", "tide-present-rail-bar", "Still current", "number missing", "Not raised yet", "Your note", "Clear all", "Take it",
    ];

    private async Task<DateOnly> Day(int daysBack)
    {
        var day = await TwoArticleBrief(app, daysBack, "Rail");
        await using var scope = SignedIn(app, SignIn.Analyst);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var brief = await db.Briefs.Include(b => b.Items).ThenInclude(i => i.Article).SingleAsync(b => b.BriefDate == day);
        brief.TeamNote = "Payroll lures are up again.";
        brief.TeamNoteReviewedAtUtc = null;
        foreach (var item in brief.Items) item.Article!.RecommendedActions = "- Patch the gateways\n- Ask the vendor for the fixed build";
        await db.SaveChangesAsync();
        var metrics = scope.ServiceProvider.GetRequiredService<MetricsService>();
        if (!(await metrics.GetDayAsync(day)).Groups.Any(g => g.Group.Name == "Rail numbers"))
        {
            var g = await metrics.AddGroupAsync("Rail numbers");
            await metrics.SaveMetricAsync(new MetricForm { GroupId = g, Name = "Phish reported", Direction = MetricDirection.LowerIsBetter });
        }
        return day;
    }

    /// <summary>Where the rail's markup is in the page, from its &lt;aside&gt; to its close (null with no rail).</summary>
    private static Range? Rail(string html)
    {
        const string Close = "</aside>";
        var at = html.IndexOf("<aside id=\"present-rail\"", StringComparison.Ordinal);
        return at < 0 ? null : at..(html.IndexOf(Close, at, StringComparison.Ordinal) + Close.Length);
    }

    private static string RailOf(string html)
    {
        var rail = Rail(html);
        rail.Should().NotBeNull("the presenter's rail is open");
        return html[rail!.Value];
    }

    private static string WithoutRail(string html) =>
        Rail(html) is { } rail ? html[..rail.Start] + html[rail.End..] : html;

    [Fact]
    public async Task AFollowersPage_HasNoneOfTheRail_OnAnySlide_EvenForSomeoneWhoCouldPresent()
    {
        var day = await Day(211);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await using var owner = await Open(app, day, Owner);
        await Do(owner, p => p.JoinIfLive());
        await using var robin = await Open(app, day, Robin);
        await Do(robin, p => p.JoinIfLive());
        await Do(owner, p => p.ToggleHand());

        for (var slide = 0; slide < 12; slide++)
        {
            foreach (var follower in new[] { owner, robin })
            {
                await Do(follower, p => p.Follow());
                await Do(follower, p => p.ToggleRail());   // a follower's ] does nothing
                var theirs = await follower.Html();
                foreach (var word in RailOnly) theirs.Should().NotContain(word, $"a follower's page, slide {slide + 1}, has none of the rail");
            }
            var mine = await pat.Html();
            if (mine.Contains("<h2>That's the brief</h2>", StringComparison.Ordinal)) break;
            await pat.Click(p => p.OnPresentKey("next"));
        }
        EndMeeting(app, day);
    }

    [Fact]
    public async Task TheRail_HoldsThePresentersControls_SlideBySlide_AndTheSlideNoneOfThem()
    {
        var day = await Day(212);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());

        // The title: what's not ready, and what comes first. (The window has room: the rail is docked, open.)
        var html = await pat.Html();
        var rail = RailOf(html);
        rail.Should().Contain("before you start").And.Contain("Ready to present?").And.Contain("2 articles in order")
            .And.Contain("Opening note not updated").And.Contain(">Still current</button>").And.Contain("number missing");

        // The opening note: its Still current and Edit, in the rail, not on the slide.
        await pat.Click(p => p.OnPresentKey("next"));
        html = await pat.Html();
        RailOf(html).Should().Contain("The note").And.Contain(">Edit</button>").And.Contain("Up next");
        WithoutRail(html).Should().Contain("Payroll lures are up again.").And.NotContain("Still current");

        // The numbers: the missing one's box.
        await pat.Click(p => p.OnPresentKey("next"));
        html = await pat.Html();
        RailOf(html).Should().Contain("aria-label=\"Phish reported for");
        WithoutRail(html).Should().Contain("Rail numbers").And.NotContain("aria-label=\"Phish reported for");

        // An article: its actions and the lines to raise, the hands, a note, everyone's view, Mark discussed.
        await FirstArticle(pat);
        html = await pat.Html();
        rail = RailOf(html);
        rail.Should().Contain("Actions on this article").And.Contain("aria-label=\"Change the kind and team for: Patch the gateways\"").And.Contain("Another action")
            .And.Contain("Hands").And.Contain("Your note").And.Contain("Everyone").And.Contain("Lock to me").And.Contain("Mark discussed");
        var slide = WithoutRail(html);
        slide.Should().Contain("Patch the gateways", "the room still reads the recommendations").And.NotContain("Mark discussed")
            .And.NotContain("Change the kind and team").And.NotContain("Lock to me").And.NotContain("Another action");

        // The wrap-up: what's left before ending, and End.
        await pat.Click(p => p.OnPresentKey("last"));
        html = await pat.Html();
        RailOf(html).Should().Contain("Before you end").And.Contain("Not raised yet").And.Contain("Not discussed").And.Contain("End the meeting");

        // ] closes it again.
        await pat.Click(p => p.OnPresentKey("rail"));
        (await pat.Html()).Should().NotContain("<aside id=\"present-rail\"");
        EndMeeting(app, day);
    }

    [Fact]
    public async Task OnAnArticle_TheRailIsCompact_UnderABarPinnedAtItsTop_AndEachControlStillSaves()
    {
        var day = await Day(215);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await using var owner = await Open(app, day, Owner);
        await Do(owner, p => p.JoinIfLive());
        await Do(owner, p => p.ToggleHand());
        await FirstArticle(pat);
        var article = (await ArticleIds(day))[0];

        // The bar, first in the rail: Mark discussed with its D, Lock to me (off), the hands' count.
        var rail = RailOf(await pat.Html());
        var bar = rail[rail.IndexOf("class=\"tide-present-rail-bar\"", StringComparison.Ordinal)..rail.IndexOf("Actions on this article", StringComparison.Ordinal)];
        bar.Should().Contain("Mark discussed").And.Contain("<span class=\"tide-kbd\">D</span>").And.Contain("id=\"present-rail-lock\"")
            .And.Contain("Lock to me").And.Contain("aria-label=\"Hands up: 1\"");
        bar.Should().NotContain("Bring everyone here", "everyone's view stays at the bottom");

        // Each recommendation: its line, one Raise, and its kind and team as a chip; the lists only once the chip is pressed.
        rail.Should().Contain("aria-label=\"Change the kind and team for: Patch the gateways\"").And.NotContain("aria-label=\"Kind for: Patch the gateways\"");
        await Do(pat, p => p.EditRaiseChip(article, "Patch the gateways"));
        rail = RailOf(await pat.Html());
        rail.Should().Contain("aria-label=\"Kind for: Patch the gateways\"").And.Contain("aria-label=\"Team for: Patch the gateways\"");
        await Do(pat, p => p.Raise(article, "Patch the gateways"));

        // The quick add: Another action, which opens to its title, then its chip, due date and Add.
        rail = RailOf(await pat.Html());
        rail.Should().Contain("Another action</button>").And.NotContain("aria-label=\"New action title\"");
        await Do(pat, p => p.OpenQuickAdd(article));
        rail = RailOf(await pat.Html());
        rail.Should().Contain("aria-label=\"New action title\"").And.Contain("aria-label=\"Change the kind and team for the new action\"");
        await Do(pat, p => { p.TypeQuickAddTitle(article, "Sweep the proxy logs"); return p.QuickAdd(article); });

        // Both saved through the service, and listed above with their due date and assignee.
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var titles = (await scope.ServiceProvider.GetRequiredService<ActionService>().ListAsync(new ActionFilter())).Select(a => a.Title).ToList();
            titles.Should().Contain("Patch the gateways").And.Contain("Sweep the proxy logs");
            // The toast says what happened: given to the presenter when they're on the team, otherwise left with it.
            var swept = (await scope.ServiceProvider.GetRequiredService<ActionService>().ListAsync(new ActionFilter())).Single(a => a.Title == "Sweep the proxy logs");
            var said = pat.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts[^1].Message;
            said.Should().StartWith($"A-{swept.Number} added and ");
            if (swept.AssigneeId == SignIn.Analyst.UserId) said.Should().EndWith("assigned to you.");
            else said.Should().EndWith("to assign: you're not on it.").And.NotContain("assigned to you");
        }
        rail = RailOf(await pat.Html());
        rail.Should().Contain("aria-label=\"Due date for A-").And.Contain("aria-label=\"Assign A-");

        // The note: one line until it's written in, with Add note beside it.
        rail.Should().Contain("rows=\"1\"").And.Contain("tide-autogrow").And.Contain("class=\"tide-present-rail-note\"");

        // The bar's D, lock and hands still do what they did.
        await pat.Click(p => p.OnPresentKey("discussed"));
        RailOf(await pat.Html()).Should().Contain("aria-pressed=\"true\"").And.Contain("Discussed <span class=\"tide-kbd\">D</span>");
        await Do(pat, p => p.ToggleLock());
        Meetings.Get(day)!.Locked.Should().BeTrue();
        RailOf(await pat.Html()).Should().Contain("id=\"present-rail-lock\"").And.Contain(">On</span>");
        await Do(pat, p => p.ToggleHandsList());
        (await pat.Html()).Should().Contain("id=\"present-hands\"");

        // Up next: one line at the foot.
        RailOf(await pat.Html()).Should().Contain("class=\"tide-present-rail-next\"");
        // None of it on a follower's page.
        await Do(owner, p => p.Follow());
        (await owner.Html()).Should().NotContain("tide-present-rail-bar").And.NotContain("present-rail-lock").And.NotContain("Another action");
        EndMeeting(app, day);
    }

    private LiveMeetings Meetings => app.Services.GetRequiredService<LiveMeetings>();

    private async Task<List<Guid>> ArticleIds(DateOnly day)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.Items.OrderBy(i => i.SortOrder).Select(i => i.ArticleId).ToList();
    }

    [Fact]
    public async Task WithNoMeeting_TheRailIsTheirsWhoCanPresent_AndNotAnActionOwners()
    {
        var day = await Day(213);
        await using var pat = await Open(app, day);
        RailOf(await pat.Html()).Should().Contain("Ready to present?");
        await using var owner = await Open(app, day, Owner);
        await Do(owner, p => p.ToggleRail());
        (await owner.Html()).Should().NotContain("present-rail");
    }

    // The first article's slide: from the title, the first slide that's an article's (the actions that need review, when
    // the app has any by now, come after the articles).
    private static async Task FirstArticle(Rendered<Present> r)
    {
        await r.Click(p => p.OnPresentKey("first"));
        for (var i = 0; i < 8 && !(await r.Html()).Contains("data-slide-key=\"article:", StringComparison.Ordinal); i++)
            await r.Click(p => p.OnPresentKey("next"));
    }

    [Fact]
    public async Task OverTheSlide_TheRailIsModal_BehindAScrim_ThatClosesIt()
    {
        var day = await Day(214);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await pat.Click(p => p.OnRailRoom(false));   // a narrower window: shut, then opened over the slide
        await Do(pat, p => p.ToggleRail());
        var html = await pat.Html();
        RailOf(html).Should().Contain("role=\"dialog\"").And.Contain("aria-modal=\"true\"");
        html.Should().Contain("class=\"tide-present-scrim\"");
        html.Should().Contain("<header class=\"tide-present-top\" inert").And.Contain("<footer class=\"tide-present-bottom\" inert");
        html.Should().MatchRegex("<section class=\"tide-slide\"[^>]* inert");

        await Do(pat, p => p.CloseRailFromScrim());
        html = await pat.Html();
        html.Should().NotContain("<aside id=\"present-rail\"").And.NotContain("tide-present-scrim").And.NotContain(" inert");

        // Docked, nothing is held: the page beside it works as ever.
        await pat.Click(p => p.OnRailRoom(true));
        html = await pat.Html();
        RailOf(html).Should().NotContain("aria-modal");
        html.Should().NotContain("tide-present-scrim").And.NotContain(" inert");
        EndMeeting(app, day);
    }

    [Fact]
    public async Task Assign_OffersOnlyTheTeamsMembers_WhomTheServiceTakes_AndSaysSoWhenItHasNone()
    {
        var day = await Day(215);
        int withMembers, without;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<IUserDirectory>().TouchAsync("dev:rail-bo", "Bo Outsider", null, null, "ActionOwner");
            var teams = sp.GetRequiredService<TeamService>();
            var staffed = await teams.AddAsync("Rail staffed team", null, null);
            await teams.AddMemberAsync(staffed, "dev:rail-asa", "Asa Assignee");
            var empty = await teams.AddAsync("Rail empty team", null, null);
            var first = (await sp.GetRequiredService<BriefService>().GetAsync(day))!.Items.OrderBy(i => i.SortOrder).First().ArticleId;
            var actions = sp.GetRequiredService<ActionService>();
            withMembers = (await actions.QuickAddAsync(first, "Rail assign staffed", ActionKind.IocSweep, staffed, null, day)).Number;
            without = (await actions.QuickAddAsync(first, "Rail assign empty", ActionKind.IocSweep, empty, null, day)).Number;
        }
        await using var pat = await Open(app, day);
        await FirstArticle(pat);
        var rail = RailOf(await pat.Html());
        var staffedRow = rail[rail.IndexOf($"aria-label=\"Assign A-{withMembers}\"", StringComparison.Ordinal)..];
        staffedRow = staffedRow[..staffedRow.IndexOf("</select>", StringComparison.Ordinal)];
        staffedRow.Should().Contain(">Asa Assignee</option>").And.NotContain("Bo Outsider", "AssignAsync takes only the team's members")
            .And.NotContain("Everyone else");
        rail.Should().Contain("No one is on Rail empty team yet").And.Contain("href=\"admin/teams?item=", "an administrator can add them, on the team's own inspector");

        // What it offers, the service takes.
        ActionItem a;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            a = (await scope.ServiceProvider.GetRequiredService<ActionService>().GetAsync(withMembers))!.Action;
        await Do(pat, p => p.Assign(new EditionAction(a.Number, a.Title, a.Team!.Name, a.DueDate, a.Status, a.Id, a.TeamId), "dev:rail-asa"));
        await using (var scope = SignedIn(app, SignIn.Analyst))
            (await scope.ServiceProvider.GetRequiredService<ActionService>().GetAsync(withMembers))!.Action.AssigneeName.Should().Be("Asa Assignee");
        rail.Should().Contain($"aria-label=\"Assign A-{without}\"");
    }

    [Fact]
    public async Task AClosedAction_ShowsItsStatus_OnTheSlide_AndTheRailOffersNoDueDateOrAssignee()
    {
        var day = await Day(216);
        int open, closed;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sp = scope.ServiceProvider;
            var team = await sp.GetRequiredService<TeamService>().AddAsync("Rail closed team", null, null);
            var first = (await sp.GetRequiredService<BriefService>().GetAsync(day))!.Items.OrderBy(i => i.SortOrder).First().ArticleId;
            var actions = sp.GetRequiredService<ActionService>();
            open = (await actions.QuickAddAsync(first, "Rail still open", ActionKind.IocSweep, team, null, day)).Number;
            closed = (await actions.QuickAddAsync(first, "Rail already done", ActionKind.Other, team, null, day)).Number;
            var id = (await actions.GetAsync(closed))!.Action.Id;
            await actions.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Other, "Not exposed.");
        }
        await using var pat = await Open(app, day);
        await FirstArticle(pat);
        var html = await pat.Html();

        // The room reads what's become of it, not a due date it no longer has to meet.
        var slide = WithoutRail(html);
        var line = slide[slide.IndexOf("Rail already done", StringComparison.Ordinal)..];
        line = line[..line.IndexOf("</li>", StringComparison.Ordinal)];
        line.Should().Contain("Done").And.NotContain("due ");
        var openLine = slide[slide.IndexOf("Rail still open", StringComparison.Ordinal)..];
        openLine[..openLine.IndexOf("</li>", StringComparison.Ordinal)].Should().Contain("Open").And.Contain("due ");

        // Nothing to schedule or hand on: the rail says it's closed instead.
        var rail = RailOf(html);
        rail.Should().NotContain($"aria-label=\"Due date for A-{closed}\"").And.NotContain($"aria-label=\"Assign A-{closed}\"")
            .And.Contain($"aria-label=\"Due date for A-{open}\"");
        var row = rail[rail.IndexOf("Rail already done", StringComparison.Ordinal)..];
        var end = row.IndexOf("tide-present-rail-action", StringComparison.Ordinal);
        (end > 0 ? row[..end] : row).Should().Contain("Done");
    }

    [Fact]
    public async Task TheWrapUp_HasOneEnd_InTheRail()
    {
        var day = await Day(216);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await pat.Click(p => p.OnPresentKey("last"));
        var rail = RailOf(await pat.Html());
        rail.Should().Contain("End the meeting</button>", Exactly.Once());
        EndMeeting(app, day);
    }

    [Fact]
    public async Task TopBarEnd_WithTheRailShut_OpensItOnTheWrapUp_AndNeverEndsUnseen()
    {
        var day = await Day(219);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await pat.Click(p => p.OnRailRoom(false));   // a laptop below the docking width: the rail is shut

        // Articles not discussed yet: End brings the wrap-up's choices forward, in the rail, and ends nothing.
        await Do(pat, p => p.EndFromTop());
        var rail = RailOf(await pat.Html());
        rail.Should().Contain("Not discussed (2)").And.Contain("End the meeting</button>");
        app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day).Should().NotBeNull("nothing was ended");

        // Shut again on the wrap-up: End opens it again rather than ending past choices no one can see.
        await Do(pat, p => p.ToggleRail());
        (await pat.Html()).Should().NotContain("<aside id=\"present-rail\"");
        await Do(pat, p => p.EndFromTop());
        RailOf(await pat.Html()).Should().Contain("End the meeting</button>");
        app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day).Should().NotBeNull("the choices weren't on screen");

        // With them on screen, End ends the meeting as the rail's own End does.
        await Do(pat, p => p.EndFromTop());
        app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day).Should().BeNull();
    }

    [Fact]
    public async Task TheNote_EditedFromTheRail_NeverOverwritesAColleaguesNewerOne()
    {
        var day = await Day(220);
        await using var pat = await Open(app, day);
        await pat.Click(p => p.OnPresentKey("next"));
        await Do(pat, p => p.EditOpeningNote());
        Guid briefId;
        await using (var scope = SignedIn(app, Robin))
        {
            var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
            briefId = (await briefs.GetAsync(day))!.Id;
            await briefs.SetTeamNoteAsync(briefId, "Robin's newer note.");
        }
        await Do(pat, p => p.OnChangedElsewhere([new Change(ChangeFeed.Brief(briefId), Robin.UserId, Robin.Name, Guid.NewGuid())]));
        RailOf(await pat.Html()).Should().Contain("Robin Analyst saved this team&#x27;s opening note while you were editing.");

        await Do(pat, p => p.SaveOpeningNote("The presenter's older edit."));
        await using (var scope = SignedIn(app, SignIn.Analyst))
            (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.TeamNote.Should().Be("Robin's newer note.", "the save is refused");

        // Reload: theirs in the box, and saving from it goes through.
        await Do(pat, p => p.EditOpeningNote());
        RailOf(await pat.Html()).Should().Contain("Robin&#x27;s newer note.</textarea>").And.NotContain("while you were editing");
        await Do(pat, p => p.SaveOpeningNote("Robin's newer note, and one more line."));
        await using (var scope = SignedIn(app, SignIn.Analyst))
            (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.TeamNote.Should().Be("Robin's newer note, and one more line.");
    }

    [Fact]
    public async Task TheNote_KeepsAnEdit_OnceCurrent_AndTheNumbers_SayNothing_OnceNoneIsMissing()
    {
        var day = await Day(217);
        await using var pat = await Open(app, day);
        await pat.Click(p => p.OnPresentKey("next"));
        await Do(pat, p => p.KeepOpeningNote());
        RailOf(await pat.Html()).Should().Contain(">Edit</button>", "the note can still be changed once it's current").And.NotContain("Still current");

        await pat.Click(p => p.OnPresentKey("next"));
        RailOf(await pat.Html()).Should().Contain("rail-numbers-h");
        Guid metric;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            metric = (await scope.ServiceProvider.GetRequiredService<MetricsService>().GetDayAsync(day)).Groups
                .Single(g => g.Group.Name == "Rail numbers").Tiles.Single().Metric.Id;
        await Do(pat, p => p.EnterMissingNumber(metric, "4"));
        RailOf(await pat.Html()).Should().NotContain("rail-numbers-h", "no empty heading with nothing to enter");
    }

    [Fact]
    public async Task HandOff_WaitsForItsButton()
    {
        var day = await Day(218);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await using var robin = await Open(app, day, Robin);
        await Do(robin, p => p.JoinIfLive());
        await Do(pat, p => p.ChooseHandOff(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = Robin.UserId }));
        app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day)!.PresenterName.Should().Be("Tester", "choosing isn't handing off");
        RailOf(await pat.Html()).Should().Contain(">Hand off</button>");
        await Do(pat, p => p.ConfirmHandOff());
        app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day)!.PresenterName.Should().Be("Robin Analyst");
        EndMeeting(app, day);
    }
}
