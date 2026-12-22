using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>Which articles can be deleted: a draft or ready one that was never presented or sent, off the briefs it's on.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ArticleDeleteTests : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateOnly Day = new(2026, 10, 26);

    public ArticleDeleteTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private async Task<Guid> New(string title, ArticleStatus status = ArticleStatus.Draft)
    {
        var id = await _db.Articles().CreateAsync(title, "Vendor", null, TlpLevel.Clear);
        if (status != ArticleStatus.Draft) Change(c => c.Articles.Single(a => a.Id == id).Status = status);
        return id;
    }

    private void Change(Action<AppDbContext> change)
    {
        using var db = _db.PlainContext();
        change(db);
        db.SaveChanges();
    }

    private async Task<Brief> OnBrief(DateOnly day, params Guid[] ids)
    {
        var briefs = _db.Briefs();
        var brief = await briefs.GetOrStartAsync(day);
        foreach (var id in ids) await briefs.AddArticleAsync(brief.Id, id);
        return (await briefs.GetAsync(day))!;
    }

    private async Task Kept(Guid id, string why)
    {
        var articles = _db.Articles();
        (await articles.DeletionAsync(id))!.Kept.Should().Be(why);
        var delete = () => articles.DeleteAsync(id, [Day]);
        (await delete.Should().ThrowAsync<InvalidOperationException>()).WithMessage(why);
        (await articles.GetAsync(id)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(ArticleStatus.Draft)]
    [InlineData(ArticleStatus.Ready)]
    public async Task OnBriefsNotPresentedYet_ItComesOffThem_AndTheirOrderClosesUp(ArticleStatus status)
    {
        Guid first = await New("First"), gone = await New("Going", status), last = await New("Last");
        await OnBrief(Day, first, gone, last);
        await OnBrief(Day.AddDays(1), gone);
        var articles = _db.Articles();

        var deletion = (await articles.DeletionAsync(gone))!;
        deletion.Kept.Should().BeNull();
        deletion.Briefs.Should().Equal(Day, Day.AddDays(1));
        await articles.DeleteAsync(gone, deletion.Briefs);

        (await articles.GetAsync(gone)).Should().BeNull();
        (await _db.Briefs().GetAsync(Day))!.Items.OrderBy(i => i.SortOrder).Select(i => (i.ArticleId, i.SortOrder)).Should().Equal((first, 0), (last, 1));
        (await _db.Briefs().GetAsync(Day.AddDays(1)))!.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task PutOnABriefTheyWerentToldOf_ItsKept_AndTheDayIsNamed()
    {
        var id = await New("Taken since");
        await OnBrief(Day, id);
        await OnBrief(Day.AddDays(1), id);

        var delete = () => _db.Articles().DeleteAsync(id, [Day]);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).WithMessage("It's on the brief for Oct 27, so it wasn't deleted.*");
        (await _db.Briefs().GetAsync(Day))!.Items.Should().ContainSingle("nothing was changed");
    }

    [Fact]
    public async Task Presented_OrOnABriefThatWas_ItsKept()
    {
        Guid shown = await New("Shown"), carried = await New("Carried on");
        var brief = await OnBrief(Day, shown, carried);
        await _db.Briefs().MarkPresentedAsync(brief.Id, carry: [carried]);

        await Kept(shown, "It was presented, so it's kept.");
        await Kept(carried, "It was on a brief that was presented or sent, so it's kept.");
    }

    [Theory]
    [InlineData(SendStatus.Sending, false, true)]
    [InlineData(SendStatus.Sent, false, true)]
    [InlineData(SendStatus.Unknown, false, true)]
    [InlineData(SendStatus.Failed, false, false)]
    [InlineData(SendStatus.Sent, true, false)]
    public async Task OnABriefWithASend_OrFlashed_ItsKept_UnlessNothingWentToReaders(SendStatus status, bool test, bool kept)
    {
        Guid briefed = await New("Sent on a brief"), flashed = await New("Flashed");
        var brief = await OnBrief(Day, briefed);
        Change(c => c.BriefSends.AddRange(
            new BriefSend { BriefId = brief.Id, BriefDate = Day, Status = status, IsTest = test },
            new BriefSend { FlashArticleId = flashed, BriefDate = Day, Status = status, IsTest = test }));

        if (kept)
        {
            await Kept(briefed, "It was on a brief that was presented or sent, so it's kept.");
            await Kept(flashed, "It was sent as a flash, so it's kept.");
            return;
        }
        await _db.Articles().DeleteAsync(briefed, [Day]);
        await _db.Articles().DeleteAsync(flashed);
        (await _db.Articles().GetAsync(briefed)).Should().BeNull();
        (await _db.Articles().GetAsync(flashed)).Should().BeNull();
    }

    [Fact]
    public async Task DiscussedOrNotedAtAMeetingUnderWay_OrWithADeletedAction_ItsKept()
    {
        Guid discussed = await New("Ticked off"), noted = await New("Noted"), acted = await New("Acted on");
        var brief = await OnBrief(Day, discussed, noted);
        await _db.Briefs().SetDiscussedAsync(brief.Items.Single(i => i.ArticleId == discussed).Id, true);
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        Change(c =>
        {
            c.MeetingNotes.Add(new MeetingNote { BriefId = brief.Id, ArticleId = noted, Text = "Check the gateways" });
            c.Actions.Add(new ActionItem { Title = "Sweep", TeamId = team, ArticleId = acted, Number = 9001, DeletedAtUtc = DateTimeOffset.UtcNow });
        });

        await Kept(discussed, "It was on a brief that was presented or sent, so it's kept.");
        await Kept(noted, "It has meeting notes, so it's kept.");
        await Kept(acted, "Actions were raised from it, so it's kept.");
    }

    [Fact]
    public async Task PresentedAsItsDeleted_ItsKept_AndSaysSo()
    {
        var id = await New("Shown just now");
        var brief = await OnBrief(Day, id);
        // The delete checked nothing was presented; the meeting ends before it's saved.
        _db.BeforeSave = _ =>
        {
            _db.BeforeSave = null;
            Change(c =>
            {
                var b = c.Briefs.Single(x => x.Id == brief.Id);
                (b.Status, b.EditVersion) = (BriefStatus.Presented, Guid.NewGuid());
            });
        };

        var delete = () => _db.Articles().DeleteAsync(id, [Day]);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).WithMessage("It was on a brief that was presented or sent, so it's kept.");
        (await _db.Briefs().GetAsync(Day))!.Items.Should().ContainSingle(i => i.ArticleId == id);
    }
}

/// <summary>The editor's Delete: offered on a ready article too, naming the brief it comes off, and saying why when it can't.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ArticleDeleteButtonTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<Guid> NewArticle(string title, ArticleStatus status)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var a = new Article { Title = title, AuthorId = "x", AuthorName = "X", Bluf = "Exploited in the wild.", Status = status };
        db.Articles.Add(a);
        await db.SaveChangesAsync();
        return a.Id;
    }

    private Task<ComponentHarness.Rendered<ArticleEditorPanel>> Editor(Guid id) =>
        ComponentHarness.RenderAsync<ArticleEditorPanel>(app, $"/articles/{id}", new() { ["Id"] = id });

    [Fact]
    public async Task AReadyArticleOnTodaysBrief_IsDeletedOffIt_OnceTheQuestionIsAnswered()
    {
        var id = await NewArticle("Ready, not wanted", ArticleStatus.Ready);
        await using var r = await Editor(id);
        await r.Click(p => p.AddToTodaysBrief());
        (await r.Html()).Should().Contain("Delete article").And.NotContain("so it's kept");

        await r.Press(p => p.Delete());
        (await r.Until(p => p.Confirm.IsOpen)).Should().BeTrue("it asks first");
        var today = r.Scope.ServiceProvider.GetRequiredService<BriefService>().CurrentDate;
        (await r.Html()).Should().Contain("Delete this article?").And.Contain($"It comes off the brief for {Ui.ShortDay(today)}.");
        // Not r.Click, which signs in again and drops the sign-in the delete waiting on the answer has.
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Confirm.Confirm());
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await r.Until(_ => !db.Articles.Any(a => a.Id == id))).Should().BeTrue("it's deleted once that's answered ({0})", string.Join(" / ", r.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Select(t => t.Message)));
        db.BriefItems.Any(i => i.ArticleId == id).Should().BeFalse();
    }

    [Fact]
    public async Task APresentedArticle_SaysWhyItsKept_BesideTheDisabledButton()
    {
        var id = await NewArticle("Presented", ArticleStatus.Presented);
        await using var r = await Editor(id);

        var html = await r.Html();
        html.Should().MatchRegex("<span id=\"(kept[^\"]*)\"[^>]*>It was presented, so it(&#x27;|&#39;|')s kept\\.</span>\\s*<button[^>]*disabled[^>]*aria-describedby=\"\\1\"[^>]*>Delete article</button>");
    }
}
