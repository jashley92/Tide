using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Today's "Not on a brief yet", for whoever writes the brief: the ready articles (anyone's) that have never been on a
/// brief, each with Add, whether or not today's brief is started (Add starts it). No drafts, nothing presented. Its own
/// app, so adding to today's brief reaches no other test.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class TodayNotYetBriefedTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Analyst = SignIn.Analyst;

    private DateOnly Today => app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;

    private async Task<Guid> Article(string title, SignIn who, ArticleStatus status = ArticleStatus.Draft, TlpLevel tlp = TlpLevel.Clear)
    {
        Guid id;
        await using (var scope = SignedIn(app, who))
            id = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync(title, "Vendor", null, tlp);
        if (status != ArticleStatus.Draft)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            (await db.Articles.SingleAsync(a => a.Id == id)).Status = status;
            await db.SaveChangesAsync();
        }
        return id;
    }

    // Today's brief moved to a long-gone day: today has none.
    private async Task NoBriefToday()
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        var years = 7 + await db.Briefs.CountAsync();   // one brief a day, so not onto the last one moved
        foreach (var b in await db.Briefs.Where(b => b.BriefDate == Today).ToListAsync()) b.BriefDate = b.BriefDate.AddYears(-years);
        await db.SaveChangesAsync();
    }

    // Gone without a word on the change feed, as when the page hasn't heard of the delete yet.
    private async Task Gone(Guid article)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        (await db.Articles.Where(a => a.Id == article).ExecuteDeleteAsync()).Should().Be(1);
    }

    private static T Private<T>(object of, string field) =>
        (T)of.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(of)!;

    [Fact]
    public async Task OnlyReadyArticles_NotOnAnyBrief_AreListed_AndAddPutsOneOnTodaysBrief()
    {
        var ready = await Article("NYB ready vendor advisory", Analyst, ArticleStatus.Ready);
        var later = await Article("NYB ready, later", Analyst, ArticleStatus.Ready);
        await Article("NYB my draft", Analyst);
        await Article("NYB presented already", Analyst, ArticleStatus.Presented);

        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var html = WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain("Not on a brief yet").And.NotContain("Recently written");
        var listed = r.Component.NotYetBriefed.Select(c => c.Title).ToList();
        listed.Should().Contain(["NYB ready vendor advisory", "NYB ready, later"])
            .And.NotContain("NYB my draft", "no drafts").And.NotContain("NYB presented already", "nothing presented");
        r.Component.NotYetBriefed.Should().OnlyContain(c => c.LastBriefed == null && c.Available && c.Status == ArticleStatus.Ready);
        html.Should().Contain("aria-label=\"Add NYB ready vendor advisory to today's brief\"");

        await r.Click(c => c.AddFromCard(c.NotYetBriefed.Single(x => x.Id == ready)));
        r.Component.NotYetBriefed.Select(c => c.Id).Should().NotContain(ready, "it's on today's brief now").And.Contain(later);
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        (await db.BriefItems.AnyAsync(i => i.ArticleId == ready && db.Briefs.Any(b => b.Id == i.BriefId && b.BriefDate == Today))).Should().BeTrue();
    }

    [Fact]
    public async Task WithNoBriefYet_ItsStillListed_AndAddStartsTheBriefWithIt()
    {
        var ready = await Article("NYB ready before the brief", Analyst, ArticleStatus.Ready);
        await NoBriefToday();

        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var html = WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain("Start the brief").And.Contain("Not on a brief yet").And.NotContain("Recently written")
            .And.Contain("aria-label=\"Add NYB ready before the brief to today's brief\"");

        await r.Click(c => c.AddFromCard(c.NotYetBriefed.Single(x => x.Id == ready)));
        await using var check = app.Services.CreateAsyncScope();
        await using var db2 = await check.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        (await db2.BriefItems.AnyAsync(i => i.ArticleId == ready && db2.Briefs.Any(b => b.Id == i.BriefId && b.BriefDate == Today)))
            .Should().BeTrue("Add started today's brief, with the article on it");
    }

    [Fact]
    public async Task PickedArticles_OneOfThemDeletedMeanwhile_TheOthersAreAddedAndShown_AndItIsNamed()
    {
        await NoBriefToday();
        Guid[] picked = [await Article("NYB picked one", Analyst), await Article("NYB picked two", Analyst), await Article("NYB picked three", Analyst)];
        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });

        await r.Press(p => (Task)typeof(BriefPage).GetMethod("AskAdd", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, null)!);
        var add = Private<AddArticlesDialog>(r.Component, "_add");
        await Gone(picked[1]);
        // On the page's thread, but not through Click: the adding carries on in the flow that asked, with its sign-in.
        await r.Renderer.Dispatcher.InvokeAsync(() =>
        {
            Private<HashSet<Guid>>(add, "_picked").UnionWith(picked);
            return Private<ConfirmDialog>(add, "_dialog").Confirm();
        });

        var toasts = r.Scope.ServiceProvider.GetRequiredService<ToastService>();
        (await r.Until(_ => toasts.Toasts.Count > 0)).Should().BeTrue();
        var brief = Private<Brief?>(r.Component, "_brief");
        brief.Should().NotBeNull("Add started the brief, so the page shows it");
        brief.Items.Select(i => i.ArticleId).Should().BeEquivalentTo([picked[0], picked[2]]);
        var toast = toasts.Toasts.Should().ContainSingle().Subject;
        toast.IsWarning.Should().BeTrue("it worked in part");
        toast.Message.Should().Be("Added 2 of 3 articles to the end of the running order. “NYB picked two” wasn't added: That article no longer exists.");
    }

    [Fact]
    public async Task WithNoBriefYet_AddingAnArticleDeletedMeanwhile_ShowsTheBriefItStarted()
    {
        await NoBriefToday();
        var ready = await Article("NYB ready, then gone", Analyst, ArticleStatus.Ready);
        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true });
        var card = r.Component.NotYetBriefed.Single(c => c.Id == ready);
        await Gone(ready);

        await r.Click(c => c.AddFromCard(card));

        Private<Brief?>(r.Component, "_brief").Should().NotBeNull();
        var toast = r.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().ContainSingle().Subject;
        toast.IsError.Should().BeTrue();
        toast.Message.Should().Be("“NYB ready, then gone” wasn't added: That article no longer exists.");
    }

    [Theory]
    [InlineData("ActionOwner")]
    [InlineData("Viewer")]
    public async Task SomeoneWhoDoesntWriteTheBrief_GetsWhatsBeenPresented_AtEveryMarking_ButNoDraft(string role)
    {
        await Article("NYB presented to all", Analyst, ArticleStatus.Presented);
        await Article($"NYB presented, red, for {role}", Analyst, ArticleStatus.Presented, TlpLevel.Red);
        await Article($"NYB presented, strict, for {role}", Analyst, ArticleStatus.Presented, TlpLevel.AmberStrict);
        await Article("NYB a draft readers can't see", Analyst);

        await using var r = await RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{Today:yyyy-MM-dd}", ["AsToday"] = true }, new SignIn($"dev:nyb-{role}", "Robin", role));
        var html = WebUtility.HtmlDecode(await r.Html());
        html.Should().NotContain("Not on a brief yet", "they don't write the brief").And.Contain("Recently presented")
            .And.Contain("NYB presented to all")
            .And.Contain($"NYB presented, red, for {role}", "a team edition's reader reads every marking in the app, as Today's brief beside it names them")
            .And.Contain($"NYB presented, strict, for {role}")
            .And.NotContain("NYB a draft readers can't see", "a draft's title isn't theirs to see");
    }
}
