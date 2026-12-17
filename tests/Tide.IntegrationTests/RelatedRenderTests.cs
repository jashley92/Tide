using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Intake;
using Tide.Application.Search;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>
/// Related work, drawn: the editor's Similar articles (with Mention and Same story), folded under the story picker, which is out of Details, "Add a
/// report link", and Triage's "Attach to…" picker and follow-up line.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public class RelatedRenderTests(TideApp app) : IClassFixture<TideApp>
{
    // Two articles about one CVE: the earlier one has an open action and a closed one.
    private async Task<(Guid Me, Guid Earlier, int Open)> Seed(string key)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var cve = "CVE-2026-" + Random.Shared.Next(10000, 99999);
        async Task<Guid> Make(string title)
        {
            var id = await articles.CreateAsync(title, "Vendor", null, TlpLevel.Clear);
            var form = ArticleForm.From((await articles.GetAsync(id))!);
            form.Cves = [cve];
            await articles.SaveAsync(form);
            return id;
        }
        var earlier = await Make($"related-{key} earlier article");
        var me = await Make($"related-{key} this article");
        var team = await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync($"Team {key}", null, null);
        var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
        var open = await actions.CreateAsync(new ActionForm { Title = $"related-{key} patch", Kind = ActionKind.PatchRemediate, TeamId = team, ArticleId = earlier });
        return (me, earlier, open);
    }

    private async Task<ArticleEditorPanel.State> StateOf(Guid id, TlpLevel why = TlpLevel.Amber)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var article = (await scope.ServiceProvider.GetRequiredService<ArticleService>().GetAsync(id))!;
        var form = ArticleForm.From(article);
        form.WhyItMattersTlp = why;
        return new ArticleEditorPanel.State(article, form, [], [], false);
    }

    [Fact]
    public async Task TheEditor_HasSimilarArticlesWithACount_UnderTheStoryPickerInView_AndAddAReportLink()
    {
        var (me, _, _) = await Seed("page");
        var html = await app.CreateClient().GetStringAsync($"/articles/{me}");

        html.Should().Contain("role=\"group\" aria-label=\"Show\"")
            .And.NotContain("title=\"Related articles and their open actions\">Related")
            .And.Contain("Similar articles (1)")
            .And.Contain("Add a report link");
        var picker = html.IndexOf("for=\"story-pick\">Threat story", StringComparison.Ordinal);
        picker.Should().BePositive();
        picker.Should().BeGreaterThan(html.IndexOf("id=\"reader-panel\"", StringComparison.Ordinal), "the story picker is on the Preview tab, open at first");
    }

    [Fact]
    public async Task SimilarArticles_ListsTheArticle_ItsOpenAction_AndMentionAndSameStory()
    {
        var (me, earlier, open) = await Seed("tab");
        await using var r = await ComponentHarness.RenderAsync<ReaderPreview>(app, $"/articles/{me}", new()
        {
            ["State"] = await StateOf(me),
        });
        (await r.Html()).Should().NotContain("tide-related-list", "Similar articles is folded at first");

        await r.Click(p => { p.ShowRelated(); return Task.CompletedTask; });
        var html = await r.Html();

        html.Should().Contain("aria-pressed=\"true\" aria-keyshortcuts", "the edition stays shown beside it")
            .And.Contain($"href=\"articles/{earlier}\">related-tab earlier article</a>")
            .And.Contain($"href=\"actions/{open}\"").And.Contain("related-tab patch")
            .And.Contain($"aria-label=\"Mention A-{open} in why it matters\"")
            .And.Contain("Start a story with this article and &#x201C;related-tab earlier article&#x201D;")
            .And.Contain("Not briefed yet")
            .And.Contain("Similar articles (1)");
        html.Should().NotContain(RelatedPanel.MentionOff[..40]);
    }

    [Fact]
    public async Task MoreThanAreShown_SaysHowManyInAll_AndTheSearchItsLinkOpens_NotThatTheSearchHasThemAll()
    {
        var shown = Enumerable.Range(1, 5).Select(i => new RelatedArticle(Guid.NewGuid(), $"related-more note {i}", ArticleStatus.Ready, "Robin",
            DateTimeOffset.UtcNow.AddDays(-i), [], null, null, ["CVE-2026-0101"], [])).ToList();
        await using var r = await ComponentHarness.RenderAsync<RelatedPanel>(app, "/", new()
        {
            ["Work"] = new RelatedWork(shown, 9, "CVE-2026-0101"),
        });

        var html = await r.Html();

        html.Should().Contain("9 related in all; the newest 5 are shown.")
            .And.Contain("href=\"search?q=CVE-2026-0101\">Search for CVE-2026-0101</a>")
            .And.NotContain("Open in Search", "the search finds those sharing that CVE, not all nine (a link or the story may relate the rest)");
    }

    [Fact]
    public async Task Mention_IsOff_WhileWhyItMattersIsBelowAmber()
    {
        var (me, _, _) = await Seed("green");
        await using var r = await ComponentHarness.RenderAsync<ReaderPreview>(app, $"/articles/{me}", new() { ["State"] = await StateOf(me, TlpLevel.Green) });
        await r.Click(p => { p.ShowRelated(); return Task.CompletedTask; });

        var html = await r.Html();
        html.Should().Contain(RelatedPanel.MentionOff[..40]).And.Contain("disabled");
    }

    [Fact]
    public async Task AttachPicker_OpensAComboboxOfRecentArticles_AndEnterPicksTheHighlightedOne()
    {
        await Seed("attach");
        AttachTarget? picked = null;
        await using var r = await ComponentHarness.RenderAsync<AttachPicker>(app, "/triage", new()
        {
            ["OnPick"] = EventCallback.Factory.Create<AttachTarget>(this, t => picked = t),
        });
        var closed = await r.Html();
        closed.Should().Contain("aria-expanded=\"false\"").And.Contain("Attach to&hellip;").And.NotContain("role=\"listbox\"");

        await r.Click(p => p.Toggle());
        var html = await r.Html();
        html.Should().Contain("role=\"combobox\"").And.Contain("role=\"listbox\"").And.Contain("aria-expanded=\"true\"")
            .And.Contain("aria-selected=\"true\"").And.Contain("related-attach this article");

        var first = r.Component.Shown[0];
        await r.Click(p => p.OnKey(new KeyboardEventArgs { Key = "ArrowDown" }));
        await r.Click(p => p.OnKey(new KeyboardEventArgs { Key = "ArrowUp" }));
        await r.Click(p => p.OnKey(new KeyboardEventArgs { Key = "Enter" }));
        picked.Should().Be(first);
        (await r.Html()).Should().NotContain("role=\"listbox\"", "picking closes it");
    }

    [Fact]
    public async Task Triage_OffersAttachTo_OnANewRow()
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var source = new Source { Name = "Attach source", Url = "https://attach.example/feed", DefaultTlp = TlpLevel.Clear };
            db.Add(source);
            var at = DateTimeOffset.UtcNow.AddMinutes(30);
            db.Add(new FeedItem { Source = source, Title = "attach-row: new outlet on the story", Url = "https://attach.example/1", UrlHash = "attach-row-1", PublishedAtUtc = at, FetchedAtUtc = at });
            await db.SaveChangesAsync();
        }
        await using var r = await ComponentHarness.RenderAsync<Triage>(app, "/triage");
        var html = await r.HtmlOnce("attach-row: new outlet");
        html.Should().Contain("class=\"tide-attach\"").And.Contain("Attach to&hellip;");
    }

    [Fact]
    public void FollowUp_NamesTheFirstBriefAndTheOpenActions()
    {
        var item = new FeedItem { Title = "x", Url = "https://x.example/" };
        var source = new Source { Name = "s" };
        var a = Guid.NewGuid();
        var row = new InboxRow(item, source, null, [
            new Coverage("CVE-2026-1", a, "Later", new DateOnly(2026, 10, 27)) { OpenActions = [14] },
            new Coverage("Same link", Guid.NewGuid(), "First", new DateOnly(2026, 10, 22)) { OpenActions = [13, 14] },
        ]);

        Triage.FollowUp(row).Should().Be("Follow-up to Thu Oct 22: A-13, A-14 open");
        Triage.FollowUp(new InboxRow(item, source, null, [new Coverage("CVE-2026-1", a, "Draft", null)])).Should().BeNull("never briefed");
        Triage.FollowUp(new InboxRow(item, source, null, [new Coverage("CVE-2026-1", a, "Done", new DateOnly(2026, 10, 22))]))
            .Should().Be("Follow-up to Thu Oct 22: no actions open");
    }
}
