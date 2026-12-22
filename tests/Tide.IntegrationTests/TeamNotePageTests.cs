using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Metrics;
using Tide.Application.Org;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The team's opening note on the pages: its own slide in present mode, after the title and before the numbers, on the
/// team edition only and only when it isn't blank; a meeting's followers landing on it by its key; a colleague's edit
/// showing on the slides and the brief page as it lands. Its own app, since metrics are global.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public partial class TeamNotePageTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Owner = new("dev:note-owner", "Olive Owner", "ActionOwner");
    private static readonly SignIn Robin = new("dev:note-robin", "Robin Analyst", "Analyst");

    private const string Note = "Phishing trends this week\n\n- Invoice lures are up\n  - Most spoof a payroll vendor\n- Patch window on Thursday";

    private DateOnly Today => app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;
    private LiveMeetings Meetings => app.Services.GetRequiredService<LiveMeetings>();

    private static DateOnly Before(DateOnly day, int n)
    {
        for (var i = 0; i < n; i++) day = WorkingDays.Weekdays.Previous(day);
        return day;
    }

    // One metric group with a value on every day, so a metrics slide follows the note's (made once).
    private static readonly SemaphoreSlim Once = new(1, 1);
    private static bool _numbers;

    private async Task Numbers()
    {
        await Once.WaitAsync();
        try
        {
            if (_numbers) return;
            await using var scope = SignedIn(app, SignIn.Analyst);
            var svc = scope.ServiceProvider.GetRequiredService<MetricsService>();
            var g = await svc.AddGroupAsync("Note test numbers");
            await svc.SaveMetricAsync(new MetricForm { GroupId = g, Name = "Waiting", Direction = MetricDirection.LowerIsBetter });
            _numbers = true;
        }
        finally { Once.Release(); }
    }

    // A past day's brief with one article and the note given (set either way: a new brief starts with the one before's).
    private async Task<(DateOnly Day, Guid Brief)> Brief(int daysBack, string? note)
    {
        await Numbers();
        var day = Before(Today, daysBack);
        await using var scope = SignedIn(app, SignIn.Analyst);
        var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
        var brief = await briefs.GetOrStartAsync(day);
        await briefs.AddArticleAsync(brief.Id, await scope.ServiceProvider.GetRequiredService<ArticleService>()
            .CreateAsync($"Note test article {daysBack}", "Vendor", null, TlpLevel.Clear));
        await briefs.SetTeamNoteAsync(brief.Id, note);
        return (day, brief.Id);
    }

    private async Task SaveAs(SignIn who, Guid brief, string? note)
    {
        await using var scope = SignedIn(app, who);
        await scope.ServiceProvider.GetRequiredService<BriefService>().SetTeamNoteAsync(brief, note);
    }

    private static Task Edition(Rendered<Present> r, Edition edition) => r.Click(p =>
    {
        p.SetEdition(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = edition.ToString() });
        return p.OnPresentKey("render");
    });

    // The slides' titles in order, as the progress bar lists them.
    private static List<string> Titles(string html) =>
        ProgressNav().Matches(html).Single().Value
            .Split("title=\"").Skip(1).Select(t => System.Net.WebUtility.HtmlDecode(t[..t.IndexOf('"')])).ToList();

    [Fact]
    public async Task TheNote_IsTheSlideAfterTheTitle_BeforeTheNumbers_InLargeType_WithItsBulletsNested()
    {
        var (day, _) = await Brief(60, Note);
        await using var r = await Open(app, day);
        var titles = Titles(await r.Html());
        titles.Take(3).Should().Equal("Title", "Opening note", "Numbers: Note test numbers");
        titles.Should().ContainSingle(t => t == "Opening note");

        await r.Click(p => p.OnPresentKey("next"));
        var html = await r.Html();
        html.Should().Contain("class=\"tide-slide-note\"").And.Contain("tabindex=\"-1\">Before we start</h2>").And.Contain("team edition only")
            .And.Contain("Slide 2 of").And.Contain(": Opening note");
        NestedList().IsMatch(html)
            .Should().BeTrue("the sub-bullet is a list inside its bullet");

        await r.Click(p => p.OnPresentKey("next"));
        (await r.Html()).Should().Contain("tabindex=\"-1\">Note test numbers</h2>", "the numbers follow the note");
    }

    [Fact]
    public async Task ABlankNote_HasNoSlide()
    {
        var (day, _) = await Brief(62, "  ");
        await using var r = await Open(app, day);
        var html = await r.Html();
        Titles(html).Should().NotContain("Opening note").And.HaveElementAt(1, "Numbers: Note test numbers");
        html.Should().NotContain("tide-slide-note");
    }

    [Fact]
    public async Task TheCompanyWideEdition_HasNoNoteSlide_AndSwitchingEditionsKeepsTheSlideShown()
    {
        var (day, _) = await Brief(64, Note);
        await using var r = await Open(app, day);
        await r.Click(p => p.OnPresentKey("next"));   // the note's slide

        await Edition(r, Domain.Enums.Edition.Public);
        var html = await r.Html();
        Titles(html).Should().NotContain("Opening note").And.NotContain(t => t.StartsWith("Numbers"));
        html.Should().Contain("Slide 1 of", "the note's slide gave way to the title").And.NotContain("Invoice lures").And.NotContain("payroll vendor");

        // On the article's slide, the edition switched either way stays on that article.
        await r.Click(p => p.OnPresentKey("next"));
        (await r.Html()).Should().Contain("<h2>Note test article 64</h2>");
        await Edition(r, Domain.Enums.Edition.Team);
        html = await r.Html();
        html.Should().Contain("<h2>Note test article 64</h2>").And.Contain("Opening note");
        await r.Click(p => p.OnPresentKey("first"));
        await r.Click(p => p.OnPresentKey("next"));
        (await r.Html()).Should().Contain("Invoice lures are up", "the note's slide is back on the team edition");
    }

    [Fact]
    public async Task SwitchingToTheCompanyWideEdition_OnTheNumbers_ShowsTheSlideInTheirPlace_NotTheOneWithTheirNumber()
    {
        var (day, _) = await Brief(65, Note);
        await using var r = await Open(app, day);
        await r.Click(p => p.OnPresentKey("next"));
        await r.Click(p => p.OnPresentKey("next"));
        (await r.Html()).Should().Contain("tabindex=\"-1\">Note test numbers</h2>");

        await Edition(r, Domain.Enums.Edition.Public);
        (await r.Html()).Should().Contain("Slide 2 of 3").And.Contain("<h2>Note test article 65</h2>", "the first article, where the numbers were, not the wrap-up at slide 3");
    }

    [Fact]
    public async Task AFollower_LandsOnTheNote_ByItsKey()
    {
        var (day, _) = await Brief(66, Note);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        try
        {
            await pat.Click(p => p.OnPresentKey("next"));
            Meetings.Get(day)!.Should().Match<LiveMeetingView>(v => v.Slide == 1 && v.SlideKey == Present.NoteKey);

            await using var owner = await Open(app, day, Owner);
            await Do(owner, p => p.JoinIfLive());
            (await owner.Html()).Should().Contain("tabindex=\"-1\">Before we start</h2>").And.Contain("Invoice lures are up").And.Contain("Following Tester");

            await pat.Click(p => p.OnPresentKey("next"));
            Meetings.Get(day)!.SlideKey.Should().StartWith(MetricSlides.KeyPrefix, "the numbers come after the note");
            await Do(owner, p => p.Follow());
            (await owner.Html()).Should().Contain("tabindex=\"-1\">Note test numbers</h2>");
        }
        finally { await Do(pat, p => p.EndMeeting()); }
    }

    [Fact]
    public async Task AColleaguesEdit_ShowsOnTheSlide_AndClearingTheNoteTakesTheSlideAway()
    {
        var (day, brief) = await Brief(68, Note);
        await using var r = await Open(app, day);
        await r.Click(p => p.OnPresentKey("next"));

        await SaveAs(Robin, brief, "- Payroll lure wave\n  - Report it with the button");
        (await r.HtmlOnce("Payroll lure wave")).Should().Contain("Report it with the button").And.Contain("tabindex=\"-1\">Before we start</h2>")
            .And.NotContain("Invoice lures");

        await SaveAs(Robin, brief, null);
        string html = "";
        for (var i = 0; i < 50 && (html = await r.Html()).Contains("tide-slide-note"); i++) await Task.Delay(100);
        html.Should().NotContain("tide-slide-note").And.Contain("Slide 1 of", "the slide shown went away: the title, where it was");
        Titles(html).Should().NotContain("Opening note");
    }

    [Fact]
    public async Task TheBriefPage_EditsTheNote_ForAnalysts_ShowsItToOthers_AndHearsAColleaguesEdit()
    {
        var (day, brief) = await Brief(70, Note);
        var path = $"/briefs/{day:yyyy-MM-dd}";
        await using var page = await RenderAsync<BriefPage>(app, path, new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        var html = await page.Html();
        // Read first, under the running order; Edit opens the editor.
        html.Should().Contain("id=\"team-note-h\"").And.Contain("Invoice lures are up").And.Contain(">Edit</button>")
            .And.NotContain("id=\"team-note\"").And.NotContain("Save note");
        html.IndexOf("id=\"team-note-h\"", StringComparison.Ordinal).Should().BeGreaterThan(html.IndexOf("id=\"running-order-h\"", StringComparison.Ordinal));
        await page.Click(p => p.EditTeamNote());
        (await page.Html()).Should().Contain("id=\"team-note\"").And.Contain("Save note");

        await using (var owner = await RenderAsync<BriefPage>(app, path, new() { ["Day"] = $"{day:yyyy-MM-dd}" }, Owner))
        {
            var theirs = await owner.Html();
            theirs.Should().Contain("id=\"team-note-h\"").And.NotContain("id=\"team-note\"", "an action owner reads it, and can't edit it");
            NestedListStart().IsMatch(theirs).Should().BeTrue();
        }

        await SaveAs(Robin, brief, "- Tabletop exercise on Friday");
        (await page.HtmlOnce("Tabletop exercise on Friday")).Should().Contain("Tabletop exercise on Friday").And.NotContain("Invoice lures", "the page read the note again");
    }

    [Fact]
    public async Task TheBriefPage_FlagsANoteCarriedOverFromTheLastBrief_UntilItsKeptOrChanged()
    {
        var (before, _) = await Brief(75, Note);
        var day = Before(Today, 74);
        Guid brief;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            brief = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetOrStartAsync(day)).Id;   // starts with the note from the day before
        before.Should().BeBefore(day);

        await using var page = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        var html = System.Net.WebUtility.HtmlDecode(await page.Html());
        html.Should().Contain("Not updated").And.Contain("Still current</button>").And.Contain(">Edit</button>");
        await using (var owner = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" }, Owner))
            (await owner.Html()).Should().NotContain("Not updated", "only those who can update it are asked to");

        // Still current: saved as it is (as the button does), the page hearing it.
        await SaveAs(Robin, brief, Note);
        for (var i = 0; i < 50 && (html = await page.Html()).Contains("Not updated"); i++) await Task.Delay(100);
        html.Should().NotContain("Not updated").And.NotContain("Still current").And.Contain("Invoice lures are up", "kept as it was");
    }

    [Fact]
    public async Task TheBriefPage_ANoteTypedAndNotSaved_IsGuarded_AndSaveAndLeaveSavesIt()
    {
        var (day, _) = await Brief(72, Note);
        await using var page = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        page.Component.Unsaved.Should().BeFalse("nothing typed yet");

        var typed = typeof(BriefPage).GetField("_teamNote", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await page.Click(p => { typed.SetValue(p, "- Typed and not saved"); return Task.CompletedTask; });
        page.Component.Unsaved.Should().BeTrue("leaving now would lose the note");

        await page.Click(async p => (await p.SaveUnsaved()).Should().BeTrue());
        await using var scope = SignedIn(app, SignIn.Analyst);
        (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.TeamNote.Should().Be("- Typed and not saved");
    }

    [Fact]
    public async Task TheBriefPage_YourOwnActions_KeepTheNoteAndTheMeetingsLine_AsTypedAndNotSaved()
    {
        var (day, _) = await Brief(76, Note);
        await using var page = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var note = typeof(BriefPage).GetField("_teamNote", Private)!;
        var line = typeof(BriefPage).GetField("_intro", Private)!;
        var brief = typeof(BriefPage).GetField("_brief", Private)!;
        await page.Click(p => p.EditTeamNote());
        await page.Click(p => { note.SetValue(p, "- Typed and not saved"); line.SetValue(p, "A line typed and not saved"); return Task.CompletedTask; });

        // Taking the article off the brief (and putting it back) reads the brief again: what's typed stays.
        var item = ((Tide.Domain.Entities.Brief)brief.GetValue(page.Component)!).Items.Single();
        await page.Click(p => p.Remove(item));
        note.GetValue(page.Component).Should().Be("- Typed and not saved");
        line.GetValue(page.Component).Should().Be("A line typed and not saved");
        page.Component.Unsaved.Should().BeTrue("leaving would still lose them");

        // Saving the note keeps the line as typed, and the note is the one saved.
        await page.Click(p => (Task)typeof(BriefPage).GetMethod("SaveTeamNote", Private)!.Invoke(p, null)!);
        note.GetValue(page.Component).Should().Be("- Typed and not saved");
        line.GetValue(page.Component).Should().Be("A line typed and not saved", "saving the note isn't saving the meeting's line");
        await using var scope = SignedIn(app, SignIn.Analyst);
        var saved = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!;
        saved.TeamNote.Should().Be("- Typed and not saved");
        saved.Intro.Should().NotBe("A line typed and not saved");
    }

    [Fact]
    public async Task TheBriefPage_ANoteAColleagueChangedToo_StaysFlagged_AfterYourOwnActions()
    {
        var (day, brief) = await Brief(77, Note);
        await using var page = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        await page.Set(p => typeof(BriefPage).GetField("_teamNote", Private)!.SetValue(p, "- Typed and not saved"));
        const string Flag = "Saving now would replace theirs.";
        await SaveAs(Robin, brief, "- Robin's note");
        (await page.HtmlOnce(Flag)).Should().Contain(Flag);

        var item = ((Tide.Domain.Entities.Brief)typeof(BriefPage).GetField("_brief", Private)!.GetValue(page.Component)!).Items.Single();
        await page.Click(p => p.Remove(item));
        await page.Click(p => p.EditTeamNote());   // drawn again
        (await page.Html()).Should().Contain(Flag, "the note is still as typed, and saving it would still replace Robin's");
    }

    [GeneratedRegex(@"<li>Invoice lures are up\s*<ul>\s*<li>Most spoof a payroll vendor</li>\s*</ul>\s*</li>")]
    private static partial Regex NestedList();

    [GeneratedRegex(@"<li>Invoice lures are up\s*<ul>\s*<li>Most spoof a payroll vendor</li>")]
    private static partial Regex NestedListStart();

    [GeneratedRegex("<nav class=\"tide-progress\"[\\s\\S]*?</nav>")]
    private static partial Regex ProgressNav();
}
