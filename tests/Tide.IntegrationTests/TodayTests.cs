using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>Today, the start page: today's brief as the analyst, action owner and reader each get it, and the other days
/// at /briefs/{day}. The sample data has today's brief with three articles, one of them TLP:AMBER.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public partial class TodayTests(TideApp app) : IClassFixture<TideApp>
{
    private DateOnly Today => app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;

    private static int At(string html, string text)
    {
        var at = html.IndexOf(text, StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"the page should contain {text}");
        return at;
    }

    [Fact]
    public async Task AnAnalyst_GetsTodaysBrief_AsTheStartPage_WithEveryPart()
    {
        var html = await app.CreateClient().GetStringAsync("/");

        html.Should().Contain("<title>Today · TIDE</title>").And.Contain($"Today, {Today:dddd, MMMM d, yyyy}");
        // The step strip, the running order (draggable, with Move up and down, remove and Add article), the numbers'
        // home, the edition check and the meeting, then My actions, the rotation and what was written lately.
        html.Should().Contain("aria-label=\"Brief progress\"").And.Contain("aria-current=\"step\"");
        html.Should().Contain("id=\"running-order-h\"").And.Contain("draggable=\"true\"")
            .And.Contain("data-move=\"up\"").And.Contain("data-move=\"down\"").And.Contain("off this brief")
            .And.Contain("Add article").And.Contain("New article");
        html.Should().Contain("id=\"edition-check-h\"").And.Contain("id=\"meeting-h\"").And.Contain(">Change presenter</button>")
            .And.Contain(">Title slide line</button>").And.Contain("meets at");
        html.Should().NotContain("Presenting analyst", "the meeting's form opens from its buttons");
        html.Should().Contain("id=\"my-actions-h\"").And.Contain("id=\"coming-up-h\"").And.Contain("id=\"recent-h\"");
        html.Should().NotContain("id=\"team-queue-h\"", "an analyst on no team has no team queue");
        // The preview of both editions stays on the brief's own address, linked from here; no tabs on Today.
        html.Should().Contain($"briefs/{Today:yyyy-MM-dd}?tab=preview").And.Contain($"briefs/{Today:yyyy-MM-dd}?tab=team")
            .And.Contain($"briefs/{Today:yyyy-MM-dd}?tab=company").And.NotContain("aria-label=\"Brief\"").And.NotContain("role=\"tabpanel\"");
        html.Should().Contain("Mark ready").And.Contain($"href=\"present/{Today:yyyy-MM-dd}\"").And.Contain("Export indicators");
    }

    [Fact]
    public async Task TheStepStrip_CountsTheFeedAndTheRunningOrder()
    {
        int newItems, onBrief, needWork, ready;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            newItems = await db.FeedItems.CountAsync(i => i.Status == FeedItemStatus.New && !i.Source!.IsRetired);
            var brief = await Tide.Application.Briefs.BriefService.Load(db.Briefs.AsNoTracking()).SingleAsync(b => b.BriefDate == Today);
            onBrief = brief.Items.Count;
            needWork = brief.Items.Count(i => Tide.Application.Articles.ArticleChecks.For(i.Article!).Any(c => c.Blocking));
            ready = brief.Items.Count(i => i.Article!.Status != ArticleStatus.Draft && !Tide.Application.Articles.ArticleChecks.For(i.Article!).Any(c => c.Blocking));
        }
        newItems.Should().BePositive();

        var html = await app.CreateClient().GetStringAsync("/");

        var strip = html[At(html, "aria-label=\"Brief progress\"")..At(html, "id=\"running-order-h\"")];
        strip.Should().Contain($"{newItems} new in the feed").And.Contain("href=\"triage\"");
        strip.Should().Contain(needWork > 0 ? $"{needWork} of {onBrief} need work" : $"{ready} of {onBrief} ready");
        strip.Should().Contain("Not marked ready").And.Contain("Meets ").And.Contain("2 editions");
        strip.Should().Contain("Mark the brief ready", "Order is the button that marks it ready");
    }

    [Fact]
    public async Task TheEditionCheck_LeavesTheAmberArticleOutOfTheCompanyWideEdition()
    {
        var html = await app.CreateClient().GetStringAsync("/");

        var check = html[At(html, "id=\"edition-check-h\"")..At(html, "id=\"meeting-h\"")];
        var team = check[At(check, "?tab=team\">Team")..At(check, "?tab=company\">Company-wide")];
        var company = check[At(check, "?tab=company\">Company-wide")..];
        team.Should().Contain("3 of 3 articles").And.NotContain("The article is TLP:AMBER");
        company.Should().Contain("2 of 3 articles").And.Contain(">Left out<").And.Contain("The article is TLP:AMBER");
    }

    [Fact]
    public async Task TheEditionCheck_ListsOnlyTheExceptions_NotEveryArticleAgain()
    {
        var html = await app.CreateClient().GetStringAsync("/");

        var check = html[At(html, "id=\"edition-check-h\"")..At(html, "id=\"meeting-h\"")];
        var team = check[At(check, "?tab=team\">Team")..At(check, "?tab=company\">Company-wide")];
        var company = check[At(check, "?tab=company\">Company-wide")..];
        team.Should().Contain("3 of 3 articles").And.Contain("All 3 articles go out whole.")
            .And.NotContain("href=\"articles/", "an article that goes out whole is named by the running order, not again here");
        company.Should().Contain("2 of 3 articles").And.NotContain("go out whole")
            .And.NotContain("Never in this edition", "the standing rule is the note under the check");
        ArticleHref().Count(company)
            .Should().BePositive("the AMBER article is left out").And.BeLessThan(3, "only what is cut or warned about is listed");
        Included().Count(company)
            .Should().BeLessThanOrEqualTo(EditorWarning().Count(company), "an article that goes out whole is listed only with a warning");
        check.Should().Contain("never carries the numbers, indicators or actions");
    }

    [Fact]
    public async Task TheTriageStep_CountsTheNewItemsOnKev()
    {
        int expected;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var source = await db.Sources.FirstAsync(s => !s.IsRetired);
            db.CveRecords.Add(new CveRecord { CveId = "CVE-2026-7701", IsKev = true });
            db.FeedItems.Add(new FeedItem { SourceId = source.Id, Title = "Exploited edge device flaw", Url = "https://news.example.com/kev-step", UrlHash = "kev-step", FetchedAtUtc = DateTimeOffset.UtcNow, Cves = "CVE-2026-7701, CVE-2026-7702" });
            db.FeedItems.Add(new FeedItem { SourceId = source.Id, Title = "Same flaw, already dismissed", Url = "https://news.example.com/kev-step-2", UrlHash = "kev-step-2", FetchedAtUtc = DateTimeOffset.UtcNow, Cves = "CVE-2026-7701", Status = FeedItemStatus.Dismissed });
            await db.SaveChangesAsync();
            var kev = (await db.CveRecords.Where(c => c.IsKev).Select(c => c.CveId).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            expected = (await db.FeedItems.Where(i => i.Status == FeedItemStatus.New && !i.Source!.IsRetired).ToListAsync()).Count(i => i.CveList.Any(kev.Contains));
        }
        expected.Should().BePositive();

        var html = await app.CreateClient().GetStringAsync("/");

        var strip = html[At(html, "aria-label=\"Brief progress\"")..At(html, "id=\"running-order-h\"")];
        strip.Should().MatchRegex(@"\d+ new in the <span class=""text-nowrap"">feed<span class=""tide-step-flag-wide"" aria-hidden=""true""><span class=""tide-badge tide-badge-danger tide-step-flag"">"
            + expected + " KEV</span>", "the flag held to the last word");
        // The whole of it, KEV included, in the title and in what the step's link is described by.
        strip.Should().MatchRegex($@"<a href=""triage"" aria-describedby=""step-triage-detail"">Triage</a>")
            .And.MatchRegex($@"id=""step-triage-detail"" title=""\d+ new in the feed &#xB7; {expected} on KEV""")
            .And.Contain($"<span class=\"visually-hidden\"> &#xB7; {expected} on KEV</span>");

        // Another day's brief keeps the feed's count, as it always had, without the KEV count: that is today's work.
        var past = WorkingDays.Weekdays.Previous(WorkingDays.Weekdays.Previous(WorkingDays.Weekdays.Previous(WorkingDays.Weekdays.Previous(Today))));
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<Tide.Application.Briefs.BriefService>().GetOrStartAsync(past);
        html = await app.CreateClient().GetStringAsync($"/briefs/{past:yyyy-MM-dd}");
        strip = html[At(html, "aria-label=\"Brief progress\"")..At(html, "id=\"running-order-h\"")];
        strip.Should().MatchRegex(@"\d+ new in the feed<").And.NotContain(" KEV</span>");
    }

    [Fact]
    public async Task TheMeeting_ShowsWhenAndWhoPresents_AndOpensItsFormFromItsButtons()
    {
        await using var r = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var meeting = Section(await r.Html(), "meeting-h");
        meeting.Should().Contain("<dt>When</dt>").And.Contain("<dt>Presenter</dt>").And.Contain(">Change presenter</button>")
            .And.NotContain("id=\"analyst\"").And.NotContain("id=\"intro\"");

        await r.Click(p => p.OpenMeeting());
        Section(await r.Html(), "meeting-h").Should().Contain("id=\"analyst\"").And.Contain("id=\"intro\"").And.Contain(">Save</button>");
    }

    [Fact]
    public async Task ReviewsMyActionsAndTheMeeting_AreLaidOutAsDesigned()
    {
        await using var r = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true },
            new ComponentHarness.SignIn("dev:layout-analyst", "Layout Analyst", "Analyst"));
        var html = await r.Html();
        Section(html, "reviews-h").Should().Contain("Reviews asked of you").And.Contain("tide-section-empty").And.Contain("None waiting.",
            "the section is there when none are waiting");
        Section(html, "my-actions-h").Should().Contain("tide-section-empty").And.Contain("Nothing assigned to you.")
            .And.NotContain("tide-empty-state", "an empty card says so in a line");
        Section(html, "recent-h").Should().MatchRegex(@"(?s)<h2 id=""recent-h""[^>]*>Not on a brief yet.*href=""articles\?new=1"".*</h2>", "New article is in the heading");
        Section(html, "meeting-h").Should().Contain("<dl class=\"tide-facts tide-facts-side tide-meeting-facts\"><div class=\"tide-fact\"><dt>When</dt>")
            .And.Contain("<div class=\"tide-fact\"><dt>Presenter</dt>").And.Contain("<div class=\"tide-fact tide-fact-wide\">");
    }

    [Fact]
    public async Task TodaysPage_RunsOrderNoteCardsThenNumbers()
    {
        await using var r = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var html = await r.Html();
        var rail = At(html, "<aside id=\"tide-rail\"");
        // The running order, the opening note, then My actions beside Not on a brief yet (the day's numbers after them is
        // the layout check's: this app has no metrics to show).
        new[] { "id=\"running-order-h\"", "id=\"team-note-h\"", "id=\"my-actions-h\"", "id=\"recent-h\"" }
            .Select(h => At(html, h)).Should().BeInAscendingOrder().And.OnlyContain(at => at < rail);
    }

    // The section headed by the heading with this id, whole.
    private static string Section(string html, string headingId)
    {
        var at = html.LastIndexOf("<section", At(html, $"id=\"{headingId}\""), StringComparison.Ordinal);
        return html[at..(html.IndexOf("</section>", at, StringComparison.Ordinal) + "</section>".Length)];
    }

    [Fact]
    public async Task TodaysBriefAddress_RedirectsToToday_ButItsPreviewStays()
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var res = await client.GetAsync($"/briefs/{Today:yyyy-MM-dd}");
        res.StatusCode.Should().Be(HttpStatusCode.Redirect);
        new Uri(new Uri("http://localhost/"), res.Headers.Location!).AbsolutePath.Should().Be("/");

        foreach (var tab in new[] { "preview", "team", "company" })
        {
            var page = await client.GetAsync($"/briefs/{Today:yyyy-MM-dd}?tab={tab}");
            page.StatusCode.Should().Be(HttpStatusCode.OK, $"?tab={tab} stays on the brief's address");
            (await page.Content.ReadAsStringAsync()).Should().Contain("What the security teams see").And.Contain("What the company sees")
                .And.Contain("aria-label=\"Brief\"");
        }
    }

    [Fact]
    public async Task APastDay_KeepsItsAddress_WithTabs_AndASentOneIsReadOnly()
    {
        var sentDay = WorkingDays.Weekdays.Previous(WorkingDays.Weekdays.Previous(Today));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var brief = new Brief { BriefDate = sentDay, AnalystId = "system", AnalystName = "Sample data", Status = BriefStatus.Sent, Intro = "Quiet." };
            brief.Items.Add(new BriefItem { ArticleId = (await db.Articles.FirstAsync()).Id, SortOrder = 0 });
            db.Briefs.Add(brief);
            await db.SaveChangesAsync();
        }
        var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var res = await client.GetAsync($"/briefs/{sentDay:yyyy-MM-dd}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await res.Content.ReadAsStringAsync();
        html.Should().Contain($"Brief for {sentDay:dddd, MMMM d, yyyy}").And.Contain("aria-label=\"Brief\"", "other days keep their tabs")
            .And.Contain("role=\"tabpanel\" id=\"brief-panel\"")
            .And.Contain("This brief has been sent").And.Contain("aria-label=\"Brief progress\"").And.Contain("id=\"edition-check-h\"");
        html.Should().NotContain("data-move=\"up\"").And.NotContain("draggable=\"true\"").And.NotContain("Add article")
            .And.NotContain("Mark ready").And.NotContain("Presenting analyst", "a sent brief's meeting is read, not edited");
        html.Should().Contain("Quiet.").And.Contain("href>Today's</a>", "Today's link goes to the start page");
        html.Should().NotContain("id=\"my-actions-h\"", "My actions and the rotation are Today's");

        var empty = await client.GetAsync($"/briefs/{WorkingDays.Weekdays.Previous(sentDay):yyyy-MM-dd}");
        (await empty.Content.ReadAsStringAsync()).Should().Contain("There&#x27;s no brief for this day yet.").And.Contain("Start the brief");
    }

    [Fact]
    public void MarkReady_AsksFirst_AboutWarningsAndMissingNumbers()
    {
        BriefPage.ReadyWarning(0, 0, false).Should().BeNull();
        BriefPage.ReadyWarning(2, 0, false).Should().Be("2 warnings on the running order.");
        BriefPage.ReadyWarning(1, 1, false).Should().Be("1 warning on the running order and 1 number not entered.");
        BriefPage.ReadyWarning(0, 3, false).Should().Be("3 numbers not entered.");
        BriefPage.ReadyWarning(2, 3, true).Should().BeNull("a blocking gap is refused with its own reason");
    }

    [GeneratedRegex("tide-ed-warn")]
    private static partial Regex EditorWarning();

    [GeneratedRegex("is-included")]
    private static partial Regex Included();

    [GeneratedRegex("href=\"articles/")]
    private static partial Regex ArticleHref();
}

[Trait(Areas.Trait, Areas.Briefs)]
public class ActionOwnerTodayTests(ActionOwnerApp app) : IClassFixture<ActionOwnerApp>
{
    [Fact]
    public async Task AnActionOwner_GetsTheirTeamsQueueFirst_AndTodaysBriefAsAReadOnlySummary()
    {
        var res = await app.CreateClient(new() { AllowAutoRedirect = false }).GetAsync("/");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = System.Net.WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync());
        List<string> titles;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var today = scope.ServiceProvider.GetRequiredService<OrgClock>().CurrentBriefDate;
            var brief = await Tide.Application.Briefs.BriefService.Load(db.Briefs.AsNoTracking()).SingleAsync(b => b.BriefDate == today);
            titles = brief.Items.OrderBy(i => i.SortOrder).Select(i => i.Article!.Title).ToList();
        }

        // The queue leads (this sign-in is on no team, so it says so), then the brief: its state and its headlines.
        html.IndexOf("id=\"team-queue-h\"", StringComparison.Ordinal).Should()
            .BePositive().And.BeLessThan(html.IndexOf("id=\"todays-brief-h\"", StringComparison.Ordinal), "the queue comes first");
        html.Should().Contain("You're not on a team.").And.Contain("href=\"actions?view=myteams\"");
        var summary = html[html.IndexOf("id=\"todays-brief-h\"", StringComparison.Ordinal)..html.IndexOf("id=\"meeting-h\"", StringComparison.Ordinal)];
        summary.Should().Contain("Draft").And.Contain("?tab=preview\">Read it</a>");
        foreach (var t in titles) summary.Should().Contain($"<li>{t}</li>");

        // None of the producers' parts: the steps, the running order, the numbers, the edition check, My actions.
        html.Should().NotContain("aria-label=\"Brief progress\"").And.NotContain("id=\"running-order-h\"")
            .And.NotContain("id=\"edition-check-h\"").And.NotContain("id=\"my-actions-h\"");
        html.Should().NotContain("data-move=\"up\"").And.NotContain("draggable=\"true\"").And.NotContain("off this brief")
            .And.NotContain("Add article").And.NotContain("Mark ready").And.NotContain("Presenting analyst")
            .And.NotContain("href=\"triage\"", "they don't triage");
        html.Should().Contain("id=\"meeting-h\"").And.Contain("id=\"coming-up-h\"").And.Contain("id=\"recent-h\"");
    }
}

/// <summary>
/// Today's team queue, for whoever works actions: the open actions of their teams that are theirs or nobody's, theirs
/// first, with Take it. An action owner gets it first; an analyst on a team keeps the whole brief, with it beside.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class TeamQueueTodayTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly ComponentHarness.SignIn Owner = new("dev:queue-owner", "Queue Owner", "ActionOwner");
    private static readonly ComponentHarness.SignIn Robin = new("dev:queue-robin", "Robin", "Analyst");
    private static readonly ComponentHarness.SignIn Colleague = new("dev:queue-colleague", "Colleague", "ActionOwner");

    private static int At(string html, string text)
    {
        var at = html.IndexOf(text, StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"the page should contain {text}");
        return at;
    }

    // A team with the three of them on it, and its actions: an overdue unassigned one, the owner's, Robin's and the colleague's.
    private async Task<string> TeamWithActions(string name)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var teams = scope.ServiceProvider.GetRequiredService<Tide.Application.Actions.TeamService>();
        var actions = scope.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>();
        var team = await teams.AddAsync(name, null, null);
        foreach (var who in new[] { Owner, Robin, Colleague }) await teams.AddMemberAsync(team, who.UserId, who.Name);
        var today = actions.Today;
        async Task Add(string title, ComponentHarness.SignIn? to, DateOnly? due, ActionKind kind = ActionKind.Block) =>
            await actions.CreateAsync(new Tide.Application.Actions.ActionForm
            {
                Title = $"{name}: {title}", Kind = kind, TeamId = team, AssigneeId = to?.UserId, AssigneeName = to?.Name, DueDate = due,
            });
        await Add("nobody's, overdue", null, today.AddDays(-3), ActionKind.IocSweep);
        await Add("the owner's", Owner, today.AddDays(5));
        await Add("Robin's", Robin, today.AddDays(2));
        await Add("the colleague's", Colleague, today.AddDays(-1));
        return name;
    }

    [Fact]
    public async Task AnActionOwner_GetsTheirTeamsQueueFirst_TheirsThenUnassigned_WithKindLatenessAndTakeIt()
    {
        var team = await TeamWithActions("Queue Team A");

        await using var r = await ComponentHarness.RenderAsync<Home>(app, "/", null, Owner);
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());

        var queue = html[At(html, "id=\"team-queue-h\"")..At(html, "id=\"todays-brief-h\"")];
        At(queue, $"{team}: the owner's").Should().BeLessThan(At(queue, $"{team}: nobody's, overdue"), "theirs come first");
        queue.Should().NotContain($"{team}: the colleague's", "a colleague's is in hand").And.NotContain($"{team}: Robin's");
        // Each row: its title, a row of badges (number, status, priority, how late), then whose it is.
        var row = queue[At(queue, $"{team}: nobody's, overdue")..];
        row = row[..At(row, ">Take it</button>")];
        row.Should().MatchRegex(@"<div class=""tide-queue-badges""><span class=""tide-action-num"">A-\d+</span>")
            .And.Contain(">Open</span>").And.Contain("Overdue").And.Contain("3 days")
            .And.Contain("<div class=\"tide-queue-meta\">Queue Team A · nobody has it</div>");
        queue.Should().Contain(">Take it</button>").And.MatchRegex(@"\d+ yours and \d+ unassigned\.","the other test in this class adds a team the owner is on too")
            .And.Contain("href=\"actions?view=myteams\">My teams</a>").And.Contain("Queue Team A · yours");
        // A row not yet late says when it's due, by its date.
        var theirs = queue[At(queue, $"{team}: the owner's")..];
        theirs[..At(theirs, "tide-queue-meta")].Should().MatchRegex(@">Due (Mon|Tue|Wed|Thu|Fri|Sat|Sun) [A-Z][a-z]{2} \d{1,2}</span>")
            .And.NotContain("On track").And.NotContain("Due soon");
        html.Should().NotContain("aria-label=\"Brief progress\"").And.NotContain("id=\"edition-check-h\"");
    }

    [Fact]
    public async Task TakeIt_OnAnActionAColleagueTookMeanwhile_IsRefused_AndTheQueueIsReadAgain()
    {
        var team = await TeamWithActions("Queue Team C");
        var today = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;
        await using var r = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{today:yyyy-MM-dd}", ["AsToday"] = true }, Robin);
        Tide.Application.Actions.ActionRow shown;
        await using (var asRobin = ComponentHarness.SignedIn(app, Robin))
            shown = (await asRobin.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>().TeamQueueAsync()).Rows
                .Single(x => x.Title == $"{team}: nobody's, overdue");
        await using (var asColleague = ComponentHarness.SignedIn(app, Colleague))
            await asColleague.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>().TakeAsync(shown.Id);

        // Robin's Today still shows it as nobody's: Take it there.
        await r.Click(p => p.Take(shown));

        await using (var check = ComponentHarness.SignedIn(app, Robin))
            (await check.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>().GetAsync(shown.Number))!.Action.AssigneeName
                .Should().Be(Colleague.Name, "the colleague who took it first keeps it");
        var label = Tide.Web.Components.Shared.Ui.ActionLabel(shown.Number);
        var toasts = r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>();
        toasts.Toasts.Should().Contain(t => t.IsError && t.Message == $"{Colleague.Name} took {label} on a moment ago.");
        (await r.Html()).Should().NotContain($"Take it: {label},", "the queue was read again, without it");

        // A colleague's change heard a moment later says so without pushing the refusal out.
        await using (var asColleague = ComponentHarness.SignedIn(app, Colleague))
        {
            var actions = asColleague.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>();
            var theirs = (await actions.ListAsync(new Tide.Application.Actions.ActionFilter(Tide.Application.Actions.ActionView.Mine)))[0];
            await actions.SetDueAsync(theirs.Id, actions.Today.AddDays(9));
        }
        (await r.Until(_ => toasts.Toasts.Any(t => !t.IsError && t.Message.EndsWith("updated an action.", StringComparison.Ordinal)))).Should().BeTrue("the colleague's change is heard");
        toasts.Toasts.Should().Contain(t => t.IsError && t.Message.Contains(label, StringComparison.Ordinal), "a notice doesn't clear an error");
    }

    [Fact]
    public async Task AnAnalystOnATeam_HasMyActionsInThePage_AndTheirTeamsUnownedWorkInTheRail()
    {
        var team = await TeamWithActions("Queue Team B");

        await using var r = await ComponentHarness.RenderAsync<Home>(app, "/", null, Robin);
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        var rail = At(html, "<aside id=\"tide-rail\"");

        html.Should().Contain("aria-label=\"Brief progress\"").And.Contain("id=\"running-order-h\"").And.Contain("Add article")
            .And.NotContain("id=\"todays-brief-h\"").And.NotContain("id=\"actions-card-h\"", "no tabs: each list is shown");
        At(html, "id=\"my-actions-h\"").Should().BeLessThan(rail, "My actions is in the page");
        html[At(html, "id=\"my-actions-h\"")..rail].Should().Contain($"{team}: Robin's");
        // The rail: the edition check, the teams' queue, the meeting, then what's coming up.
        var order = new[] { "edition-check-h", "teams-queue-h", "meeting-h", "coming-up-h" }.Select(h => At(html, $"id=\"{h}\"")).ToList();
        order.Should().BeInAscendingOrder().And.OnlyContain(at => at > rail);
        var queue = html[At(html, "id=\"teams-queue-h\"")..At(html, "id=\"meeting-h\"")];
        queue.Should().Contain($"{team}: nobody's, overdue").And.Contain(">Take it</button>")
            .And.NotContain($"{team}: Robin's", "only the work nobody has").And.NotContain($"{team}: the owner's");
    }

    [Theory]
    [InlineData(5, 3, 0)]   // fewer than the cap: every one listed
    [InlineData(6, 11, 3)]  // more: the first eight, and a link to the rest
    public async Task TheTeamsQueue_ListsItsUnownedWork_UpToTheCap_AndLinksToTheRest(int mine, int unowned, int more)
    {
        var name = $"Queue Cap {mine}-{unowned}";
        var who = new ComponentHarness.SignIn($"dev:cap-{mine}-{unowned}", $"Cap {mine}-{unowned}", "Analyst");
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var teams = scope.ServiceProvider.GetRequiredService<Tide.Application.Actions.TeamService>();
            var actions = scope.ServiceProvider.GetRequiredService<Tide.Application.Actions.ActionService>();
            var team = await teams.AddAsync(name, null, null);
            await teams.AddMemberAsync(team, who.UserId, who.Name);
            for (var i = 0; i < mine + unowned; i++)
                await actions.CreateAsync(new Tide.Application.Actions.ActionForm
                {
                    Title = $"{name}: {i}", Kind = ActionKind.Block, TeamId = team, DueDate = actions.Today.AddDays(i + 1),
                    AssigneeId = i < mine ? who.UserId : null, AssigneeName = i < mine ? who.Name : null,
                });
        }

        await using var r = await ComponentHarness.RenderAsync<Home>(app, "/", null, who);
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        var queue = html[At(html, "id=\"teams-queue-h\"")..At(html, "id=\"meeting-h\"")];

        var listed = queue.Split(">Take it</button>").Length - 1;
        listed.Should().Be(unowned - more);
        queue.Should().Contain($"<span class=\"tide-count\">({unowned})</span>", "the count is every one");
        if (more == 0) queue.Should().NotContain("assignee=none");
        else queue.Should().Contain($"href=\"actions?view=myteams&assignee=none\">{more} more</a>");
    }
}

[Trait(Areas.Trait, Areas.Briefs)]
public class ActionOwnerSendTests(ActionOwnerApp app) : IClassFixture<ActionOwnerApp>
{
    [Fact]
    public async Task AnActionOwner_GetsNoSendButton_AndCantPlanASend()
    {
        var html = await app.CreateClient().GetStringAsync("/");
        html.Should().NotContain("aria-label=\"Brief progress\"", "their Today has no step strip").And.NotContain("Send a test copy, then each edition")
            .And.NotContain("?tab=distribute\">Send<");

        var today = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;
        await using var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Shared.DistributePanel>(app, "/", new() { ["Date"] = today },
            new ComponentHarness.SignIn("dev:owner", "Owner", "ActionOwner"));
        (await r.Html()).Should().NotContain("Send a test copy to me").And.NotContain("bi bi-send-check").And.Contain("Send log");
    }
}

[Trait(Areas.Trait, Areas.Briefs)]
public class ReaderTodayTests(ReaderApp app) : IClassFixture<ReaderApp>
{
    [Fact]
    public async Task AReader_IsSentToThePublishedArchive()
    {
        var res = await app.CreateClient(new() { AllowAutoRedirect = false }).GetAsync("/");
        res.StatusCode.Should().Be(HttpStatusCode.Redirect);
        new Uri(new Uri("http://localhost/"), res.Headers.Location!).AbsolutePath.Should().Be("/published");
    }
}

/// <summary>Today's Send step: the Send dialog, with a test copy first and each edition's own confirmation.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class SendFromTodayTests(TideApp app) : IClassFixture<TideApp>
{
    // A day whose brief can be sent now: today's, or on a weekend the last business day's (a brief isn't sent early).
    private DateOnly Today => TestDb.SendDayFor(app.Services.GetRequiredService<OrgClock>());

    private async Task<ComponentHarness.Rendered<Tide.Web.Components.Shared.DistributePanel>> Dialog()
    {
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst)) await Tide.IntegrationTests.Audit.WebSeed.SendableDayAsync(scope.ServiceProvider);
        var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Shared.DistributePanel>(app, "/", new() { ["Date"] = Today });
        r.Component.SendWithoutMeeting(true);
        return r;
    }

    /// <summary>The panel's distribution service, as the person it rendered for (a test's own flow doesn't carry the sign-in).</summary>
    internal static Tide.Application.Distribution.DistributionService SignedIn<T>(ComponentHarness.Rendered<T> r) where T : Microsoft.AspNetCore.Components.IComponent
    {
        r.Scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext = r.Signedin;
        return r.Scope.ServiceProvider.GetRequiredService<Tide.Application.Distribution.DistributionService>();
    }

    [Fact]
    public async Task TheSendStep_OpensTheDialog_WithTheTestCopyFirst_ThenBothEditionsConfirmations()
    {
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst)) await Tide.IntegrationTests.Audit.WebSeed.SendableDayAsync(scope.ServiceProvider);
        await using var r = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var page = await r.Html();
        page.Should().Contain("title=\"Send a test copy, then each edition\"").And.NotContain("tide-modal");

        await r.Press(p => p.AskSend());
        var html = await r.HtmlOnce("Preview the company-wide edition as readers get it");
        var dialog = html[html.IndexOf("tide-modal-scrim", StringComparison.Ordinal)..];
        dialog.Should().Contain("role=\"dialog\"").And.Contain(">Send the brief</h2>").And.Contain(">Close</button>")
            .And.NotContain("alertdialog").And.NotContain("tide-email-frame", "the dialog previews with the edition, not the email frame");
        var test = dialog.IndexOf("Send a test copy to me", StringComparison.Ordinal);
        var team = dialog.IndexOf("id=\"send-team-h\"", StringComparison.Ordinal);
        var company = dialog.IndexOf("id=\"send-public-h\"", StringComparison.Ordinal);
        test.Should().BePositive().And.BeLessThan(team);
        team.Should().BeLessThan(company);
        foreach (var edition in new[] { dialog[team..company], dialog[company..] })
            edition.Should().Contain("Marked <span").And.Contain("Subject: <strong>").And.Contain("Checked version <span class=\"tide-recipients\"")
                .And.Contain("tide-send-preview").And.Contain("tide-edition-banner").And.Contain("bi bi-send-check");
        dialog[team..company].Should().Contain("Preview the security team edition as readers get it");
    }

    [Fact]
    public async Task TheTestCopy_GoesForBothEditions_ToMe_AndIsLogged()
    {
        await using var r = await Dialog();
        await r.Click(d => d.SendTests());
        var html = await r.Html();
        html.Should().Contain("Test copies of both editions went to tester@example.com.");
        html.Should().Contain("<td>Team <span class=\"tide-badge").And.Contain("<td>Company-wide <span class=\"tide-badge")
            .And.NotContain("Team<span class=\"tide-badge", "the log's edition and its test badge read apart");
        var sends = await SignedIn(r).SendsAsync(Today);
        sends.Where(s => s.IsTest).Select(s => s.Edition).Should().Contain([Edition.Team, Edition.Public]);
        sends.Should().NotContain(s => !s.IsTest, "a test copy isn't a send");
    }

    [Fact]
    public async Task ARefusedSend_ReReadsThePlan_AndSaysSoBesideTheEdition()
    {
        await using var r = await Dialog();
        var distribution = SignedIn(r);
        var stale = (await distribution.PlanAsync(Today, Edition.Team)) with { Fingerprint = "changed since" };

        await r.Click(d => { d.Tick(Edition.Team, true); return Task.CompletedTask; });
        Task<bool>? sent = null;
        await r.Renderer.Dispatcher.InvokeAsync(() => { sent = r.Pressed(d => d.SendNow(stale)) as Task<bool>; });
        (await sent!).Should().BeFalse("a refused send keeps the dialog open");
        var html = await r.Html();
        html.Should().Contain("changed since you confirmed").And.Contain("shown again as it is now");
        (await distribution.SendsAsync(Today)).Should().NotContain(s => !s.IsTest, "nothing went");
        r.Component.Ticked(Edition.Team).Should().BeFalse("the plan was read again, so it's checked again");
    }
}

/// <summary>A real send from Today's dialog, in its own app: the step strip then says one edition is left.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class SendFromTodayRealSendTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task OneEditionSent_LeavesTheOtherToGo_InTheDialogAndTheStrip()
    {
        DateOnly today;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            await scope.ServiceProvider.GetRequiredService<Tide.Application.Settings.DistributionSettings>()
                .SaveRecipientsAsync(Edition.Team, "cti@example.org; soc@example.org");
            today = await Tide.IntegrationTests.Audit.WebSeed.SendableDayAsync(scope.ServiceProvider);
            // The meeting was held: a brief goes after it.
            var briefs = scope.ServiceProvider.GetRequiredService<Tide.Application.Briefs.BriefService>();
            await briefs.MarkPresentedAsync((await briefs.GetOrStartAsync(today)).Id);
        }

        await using (var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Shared.DistributePanel>(app, "/", new() { ["Date"] = today }))
        {
            var plan = await SendFromTodayTests.SignedIn(r).PlanAsync(today, Edition.Team);
            string TeamSend(string html) => html[html.IndexOf("id=\"send-team-h\"", StringComparison.Ordinal)..html.IndexOf("id=\"send-public-h\"", StringComparison.Ordinal)];
            const string held = "class=\"btn btn-primary btn-sm\" disabled";

            // "Send to 2" waits for the tick, which is a labelled checkbox naming the marking and the list.
            var before = TeamSend(await r.Html());
            before.Should().Contain("<label class=\"form-check-label small\" for=\"send-team-checked\">")
                .And.Contain($"I&#x27;ve checked the marking ({Tide.Domain.Enums.Tlp.Label(plan.Marking)}) and the recipients (2 addresses on the security team edition list)")
                .And.Contain(held);
            await r.Click(d => { d.Tick(Edition.Team, true); return Task.CompletedTask; });
            TeamSend(await r.Html()).Should().NotContain(held);

            // A re-read plan clears the tick, so what's confirmed is what's shown now.
            await r.Click(d => d.Replan(Edition.Team));
            r.Component.Ticked(Edition.Team).Should().BeFalse();
            await r.Click(d => { d.Tick(Edition.Team, true); return Task.CompletedTask; });
            Task<bool>? sent = null;
            await r.Renderer.Dispatcher.InvokeAsync(() => { sent = r.Pressed(d => d.SendNow(plan)) as Task<bool>; });
            (await sent!).Should().BeTrue();
            var html = await r.Html();
            html.Should().Contain("Sent to 2 recipients.").And.Contain("Already sent", "the team edition's confirmation now says it went");
            r.Component.Ticked(Edition.Team).Should().BeFalse("a send clears the tick");

            // The edition that went offers neither its tick nor its send: the company-wide edition is the one ready to go,
            // and sending the team edition again is a choice of its own, under its warning.
            TeamSend(html).Should().NotContain("id=\"send-team-checked\"").And.NotContain("Send to 2</button>").And.Contain("id=\"send-team-again\"");
            html.Should().NotContain("id=\"send-both-h\"", "Send both is for when neither edition has gone");
            html.Should().Contain("id=\"send-public-checked\"").And.NotContain("id=\"send-public-again\"");
            await r.Click(d => { d.SendAgain(Edition.Team); return Task.CompletedTask; });
            var again = TeamSend(await r.Html());
            again.Should().Contain("Already sent").And.Contain("Everyone on the list gets it again").And.Contain("id=\"send-team-checked\"")
                .And.Contain(held, "chosen, it still waits for its tick").And.NotContain("id=\"send-team-again\"");
        }

        var page = await app.CreateClient().GetStringAsync($"/briefs/{today:yyyy-MM-dd}");
        page.Should().Contain("1 of 2 sent");
    }
}
