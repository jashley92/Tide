using System.Net;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Intake;
using Tide.Application.Org;
using Tide.Application.Preferences;
using Tide.Application.Search;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

[Trait(Areas.Trait, Areas.Search)]
public class SearchServiceTests : IDisposable
{
    // A working day's clock: a brief's meeting is held on its day, and on a weekend today's brief is Monday's.
    private readonly TestDb _db = new(time: new WeekdayClock());

    public SearchServiceTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private SearchService Search() => new(_db, _db.User);

    private async Task<Guid> Article(string title, string bluf = "Summary.", IEnumerable<string>? bullets = null,
        IEnumerable<(IndicatorType Type, string Value)>? indicators = null, IEnumerable<string>? cves = null, IEnumerable<string>? techniques = null)
    {
        var svc = _db.Articles();
        var id = await svc.CreateAsync(title, "Vendor", null, TlpLevel.Clear);
        var form = ArticleForm.From((await svc.GetAsync(id))!);
        form.Bluf = bluf;
        form.Bullets = (bullets ?? []).Select(b => new BulletForm { Text = b }).ToList();
        form.Indicators = (indicators ?? []).Select(i => new IndicatorForm { Type = i.Type, Value = i.Value }).ToList();
        form.Cves = (cves ?? []).ToList();
        form.TechniqueIds = (techniques ?? []).ToList();
        await svc.SaveAsync(form);
        return id;
    }

    [Fact]
    public async Task Text_EveryTermMustMatch_InAnyPart_TitleMatchesFirst()
    {
        var inBullet = await Article("Quarterly roundup", bullets: ["The **ransomware** crew moved to edge VPN appliances."]);
        var inTitle = await Article("Ransomware hits edge VPN vendor");
        await Article("Ransomware in healthcare", bullets: ["No appliances involved."]);

        var r = await Search().SearchAsync("ransomware vpn");

        r.Articles.Items.Select(a => a.Id).Should().Equal(inTitle, inBullet);
        r.Articles.Items[1].Snippet.Should().Contain("ransomware crew moved to edge VPN", "the snippet is the bullet, Markdown taken out");
        r.Indicator.Should().BeNull("two words aren't an indicator");
    }

    [Fact]
    public async Task Text_DefangedAndLiveFormsFindEachOther_AndWildcardsAreLiteral()
    {
        var live = await Article("Phishing kit", indicators: [(IndicatorType.Domain, "login-portal.example.net")]);
        var prose = await Article("Follow-up", bullets: ["Still resolving: login-portal[.]example[.]org"]);
        await Article("Discount", bluf: "Half off for 100 days.");

        var byIndicator = (await Search().SearchAsync("login-portal[.]example[.]net")).Articles.Items;
        byIndicator.Select(a => a.Id).Should().Equal(live);
        byIndicator[0].Snippet.Should().Be("login-portal[.]example[.]net", "an indicator in a snippet is shown defanged");
        (await Search().SearchAsync("login-portal.example.org")).Articles.Items.Select(a => a.Id).Should().Equal(prose);
        (await Search().SearchAsync("100%")).Articles.Items.Should().BeEmpty("% is a character to find, not a wildcard");
        (await Search().SearchAsync("_")).Terms.Should().BeEmpty("a single character isn't searched");
    }

    [Fact]
    public async Task Text_ATechniqueNameFindsTaggedArticles()
    {
        var tagged = await Article("Invoice lure wave", techniques: ["T1566.001"]);
        await Article("Patch Tuesday");

        (await Search().SearchAsync("spearphishing")).Articles.Items.Select(a => a.Id).Should().Equal(tagged);
    }

    // More techniques are called "… Discovery" than a type-ahead lists; T1680 is the last of them by id.
    [Fact]
    public async Task Text_AWordInManyTechniquesNames_FindsArticlesTaggedWithAnyOfThem()
    {
        var tagged = await Article("Quiet reconnaissance", techniques: ["T1680"]);
        await Article("Patch Tuesday");

        (await Search().SearchAsync("discovery")).Articles.Items.Select(a => a.Id).Should().Equal(tagged);
    }

    [Fact]
    public async Task Actions_ByNumber_ByComment_AndStories()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var first = await _db.Actions().CreateAsync(new ActionForm { Title = "Block the domain", Kind = ActionKind.Block, TeamId = team });
        var second = await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the firewall", Kind = ActionKind.PatchRemediate, TeamId = team });
        await _db.Actions().AddCommentAsync((await _db.Actions().GetAsync(second))!.Action.Id, "Waiting on the change board.");
        var story = await _db.Stories().CreateAsync("Edge device campaign", "Appliance exploitation across vendors.");

        (await Search().SearchAsync($"A-{first}")).Actions.Items.Select(a => a.Number).Should().Equal(first);
        (await Search().SearchAsync("change board")).Actions.Items.Select(a => a.Number).Should().Equal(second);
        (await Search().SearchAsync("\"change board\"")).Actions.Items.Should().ContainSingle();
        var s = (await Search().SearchAsync("appliance")).Stories.Items.Single();
        s.Id.Should().Be(story);
        s.Snippet.Should().Contain("Appliance exploitation");
    }

    [Fact]
    public async Task ALoneDigit_FindsThatActionOnly()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var numbers = new List<int>();
        for (var i = 0; i < 2; i++) numbers.Add(await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep 1 for APT29", Kind = ActionKind.IocSweep, TeamId = team }));
        await Article("Scattered Spider 1 note");

        var r = await Search().SearchAsync($"{numbers[0]}");

        r.Actions.Items.Select(a => a.Number).Should().Equal(numbers[0]);
        r.Articles.Items.Should().BeEmpty("a digit is looked for as an action's number, not in the text");
    }

    [Fact]
    public async Task Text_SaysHowManyMatchInAll_AndPagesEachKind()
    {
        for (var i = 0; i < 3; i++) await Article($"Zebrafish lure {i}");
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        for (var i = 0; i < 3; i++) await _db.Actions().CreateAsync(new ActionForm { Title = $"Zebrafish sweep {i}", Kind = ActionKind.IocSweep, TeamId = team });
        for (var i = 0; i < 3; i++) await _db.Stories().CreateAsync($"Zebrafish wave {i}", null);

        var first = await Search().SearchAsync("zebrafish", new SearchPages(Size: 2));
        (first.Articles.Items.Count, first.Articles.Total, first.Articles.More).Should().Be((2, 3, true));
        (first.Actions.Items.Count, first.Actions.Total).Should().Be((2, 3));
        (first.Stories.Items.Count, first.Stories.Total).Should().Be((2, 3));

        var second = await Search().SearchAsync("zebrafish", new SearchPages(Articles: 2, Actions: 2, Stories: 9, Size: 2));
        second.Articles.Items.Should().ContainSingle();
        first.Articles.Items.Select(a => a.Id).Should().NotContain(second.Articles.Items[0].Id, "each page has its own hits");
        second.Actions.Items.Should().ContainSingle();
        first.Actions.Items.Select(a => a.Id).Should().NotContain(second.Actions.Items[0].Id);
        second.Stories.Items.Should().BeEmpty("there's no ninth page");
        second.Articles.Total.Should().Be(3, "the count is of every hit, whatever the page");
        (await Search().SearchAsync("zebrafish", new SearchPages(Size: 0))).Articles.Items.Should().ContainSingle("a page holds at least one");
        (await Search().SearchAsync("zebrafish")).Articles.Items.Should().HaveCount(3);
    }

    // Articles with the word in their title, a minute apart: their ids, newest first.
    private async Task<List<Guid>> Many(string word, int count)
    {
        var now = DateTimeOffset.UtcNow;
        var made = Enumerable.Range(0, count).Select(i => new Article
        {
            Title = $"{word} {i}", Bluf = "Summary.", AuthorId = "S-1-5-21-TEST-1", AuthorName = "Test Analyst", CreatedAtUtc = now.AddMinutes(-i),
        }).ToList();
        await using var db = _db.PlainContext();
        db.Articles.AddRange(made);
        await db.SaveChangesAsync();
        return made.Select(a => a.Id).ToList();
    }

    [Fact]
    public async Task Text_LeavesOutAnArticleDeleted_BetweenFindingTheMatchesAndReadingThem()
    {
        var kept = await Article("Wombat sighting, kept");
        var deleted = await Article("Wombat sighting, deleted");
        // The read of the picked articles in full: the matches were found by id and title alone.
        _db.Held.Arm("\"Classification\"");
        var search = Search().SearchAsync("wombat");
        (await Task.WhenAny(_db.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(_db.Held.Reached);
        try { await _db.Articles().DeleteAsync(deleted); }
        finally { _db.Held.Release(); }

        var r = await search.WaitAsync(TimeSpan.FromSeconds(30));

        r.Articles.Items.Select(a => a.Id).Should().Equal(kept);
    }

    [Theory]
    [InlineData(SearchService.MaxTake - 1, SearchService.MaxTake - 1, false)]
    [InlineData(SearchService.MaxTake, SearchService.MaxTake, false)]
    [InlineData(SearchService.MaxTake + 1, SearchService.MaxTake, true)]
    public async Task Text_CountsArticlesExactly_UpToWhereThePagesGo_AndPastItOnlySaysThereAreMore(int matching, int total, bool more)
    {
        var newest = await Many("Wombat", matching);

        var first = await Search().SearchAsync("wombat");
        (first.Articles.Total, first.Articles.AtLeast, first.Articles.Beyond, first.Articles.More).Should().Be((total, more, more, true));
        first.Articles.Items.Select(a => a.Id).Should().Equal(newest.Take(SearchService.MaxHits), "the newest first, as before");

        var last = await Search().SearchAsync("wombat", new SearchPages(Articles: 99));
        last.Articles.Items.Select(a => a.Id).Should().Equal(newest.Take(SearchService.MaxTake).Skip(SearchService.MaxTake - SearchService.MaxHits),
            "the last page ends at the newest 1,000, whatever lies beyond");
        (last.Articles.Total, last.Articles.AtLeast).Should().Be((total, more), "the count is the same whatever the page");
    }

    [Fact]
    public async Task Lookup_Ip_ListsEveryArticle_AndWhatWasDone()
    {
        var a = await Article("Edge VPN zero-day", indicators: [(IndicatorType.IpAddress, "203.0.113.45")]);
        var b = await Article("Same infrastructure, new lure", indicators: [(IndicatorType.IpAddress, "203.0.113.45"), (IndicatorType.IpAddress, "203.0.113.46")]);
        await Article("Unrelated", indicators: [(IndicatorType.IpAddress, "198.51.100.7")]);
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = a });
        var hunt = await _db.Actions().GenerateHuntAsync((await _db.Actions().GetAsync(number))!.Action.Id, QueryDialects.All[0].Key);
        await _db.Actions().RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, "Clean.", null);

        var r = await Search().SearchAsync("203.0.113[.]45");

        var ind = r.Indicator!;
        ind.Type.Should().Be(IndicatorType.IpAddress);
        ind.Value.Should().Be("203.0.113.45");
        ind.Sightings.Items.Where(s => !s.Related).Select(s => s.ArticleId).Should().BeEquivalentTo([a, b]);
        ind.Sightings.Items.Should().NotContain(s => s.Value == "203.0.113.46", "another address isn't the same host");
        ind.Actions.Items.Single().Hunted.Should().Be(HuntResult.NoHits);
        r.Articles.Items.Select(x => x.Id).Should().BeEquivalentTo([a, b]);
    }

    [Theory]
    [InlineData(IndicatorType.Host, "dc01.corp.local")]
    [InlineData(IndicatorType.Process, "mimikatz.exe")]
    public async Task Lookup_FindsAHostOrProcess_TypedAsSuch_ThoughItsValueReadsAsADomainOrFileName(IndicatorType type, string value)
    {
        var a = await Article("Lateral movement", indicators: [(type, value)]);

        var r = await Search().SearchAsync(value);

        r.Indicator!.Sightings.Items.Where(s => !s.Related).Select(s => s.ArticleId).Should().Equal(a);
        r.Articles.Items.Select(x => x.Id).Should().Equal(a);
    }

    [Fact]
    public async Task Lookup_Domain_FindsSubdomainsUrlsAndEmailOnIt_AsRelated()
    {
        var exact = await Article("C2 domain", indicators: [(IndicatorType.Domain, "bad.example.net")]);
        var sub = await Article("Subdomain", indicators: [(IndicatorType.Domain, "cdn.bad.example.net")]);
        var url = await Article("Payload URL", indicators: [(IndicatorType.Url, "https://bad.example.net/payload.bin")]);
        var mail = await Article("Lure sender", indicators: [(IndicatorType.EmailAddress, "billing@bad.example.net")]);
        await Article("Lookalike", indicators: [(IndicatorType.Domain, "notbad.example.net")]);

        var ind = (await Search().SearchAsync("BAD.example.net")).Indicator!;

        ind.Host.Should().Be("bad.example.net");
        ind.Sightings.Items.Where(s => !s.Related).Select(s => s.ArticleId).Should().Equal(exact);
        ind.Sightings.Items.Where(s => s.Related).Select(s => s.ArticleId).Should().BeEquivalentTo([sub, url, mail]);
    }

    // Phishing and tracking URLs run long, and are kept whole up to 2,000 characters: a lookup asks for the whole one.
    [Fact]
    public async Task Lookup_AUrlLongerThanASearchTerm_FindsTheArticleCarryingIt_AndNotOneThatOnlyStartsTheSame()
    {
        var start = "https://lure.example.net/login?session=" + new string('a', SearchText.MaxTermLength);
        var a = await Article("Long lure", indicators: [(IndicatorType.Url, start + "&id=1")]);
        var other = await Article("Another long lure", indicators: [(IndicatorType.Url, start + "&id=2")]);

        var ind = (await Search().SearchAsync((start + "&id=1").Replace("https", "hxxps").Replace(".net", "[.]net"))).Indicator!;

        ind.Value.Should().Be(start + "&id=1");
        ind.Sightings.Items.Where(s => !s.Related).Select(s => s.ArticleId).Should().Equal(a);
        ind.Sightings.Items.Where(s => s.Related).Select(s => s.ArticleId).Should().Equal(other);
        ind.Summary.Articles.Should().Be(1);

        (await Search().SearchAsync($"{start}&id=1 {start}&id=2")).Indicator.Should().BeNull("two URLs are two terms, however alike they start");
        (await Search().SearchAsync(start + new string('b', 2000))).Indicator.Should().BeNull("no indicator is kept that long");
    }

    [Fact]
    public async Task Lookup_Cve_ShowsTheRecordAndArticleCount()
    {
        await Article("Firewall bug", cves: ["CVE-2026-12345"]);
        await using (var db = _db.Context())
        {
            db.CveRecords.Add(new CveRecord { CveId = "CVE-2026-12345", CvssScore = 9.8m, IsKev = true });
            await db.SaveChangesAsync();
        }

        var r = await Search().SearchAsync("cve-2026-12345");

        r.Cve!.CveId.Should().Be("CVE-2026-12345");
        r.Cve.Record!.IsKev.Should().BeTrue();
        r.Cve.Articles.Total.Should().Be(1);
        r.Articles.Items.Should().ContainSingle();
    }

    // ---- The lookup's first line, its one list of articles, "Seen with" and who is sweeping ----

    private static readonly SearchPages Once = SearchPages.First with { LookupOnce = true };

    [Fact]
    public async Task Lookup_Summary_SaysWhereItIs_WhenItWasBriefed_AndWhoIsOnIt()
    {
        var a = await Article("Edge VPN zero-day", indicators: [(IndicatorType.IpAddress, "203.0.113.45")]);
        var brief = await _db.Briefs().GetOrStartAsync(_db.Clock.CurrentBriefDate);
        await _db.Briefs().AddArticleAsync(brief.Id, a);
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var sweep = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = a });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Block", Kind = ActionKind.Block, TeamId = team, ArticleId = a });

        var ind = (await Search().SearchAsync("203.0.113.45")).Indicator!;

        ind.Summary.Should().Be(new LookupSummary(1, null, _db.Clock.CurrentBriefDate, 2, 2, HuntResult.NotRun, 0), "a brief still being written hasn't briefed anyone");
        ind.Summary.Unseen.Should().BeFalse();
        ind.Sweeping.Select(x => x.Number).Should().Equal([sweep], "the block isn't a sweep");

        await _db.Briefs().MarkPresentedAsync(brief.Id);
        var after = (await Search().SearchAsync("203.0.113.45")).Indicator!;
        after.Summary.Should().Be(new LookupSummary(1, _db.Clock.CurrentBriefDate, null, 2, 2, HuntResult.NotRun, 0), "the meeting was held");
        after.Sightings.Items[0].Article.Briefs.Should().Equal(new LookupBrief(_db.Clock.CurrentBriefDate, true));
    }

    [Fact]
    public async Task Lookup_Summary_NeverSeen_AndWrittenButNotBriefed_AndAHuntThatCameBack()
    {
        (await Search().SearchAsync("198.51.100.99")).Indicator!.Summary.Should().Be(new LookupSummary(0, null, null, 0, 0, null, 0));
        (await Search().SearchAsync("198.51.100.99")).Indicator!.Summary.Unseen.Should().BeTrue();

        var a = await Article("Draft only", indicators: [(IndicatorType.Domain, "draft-only.example.net")]);
        (await Search().SearchAsync("draft-only.example.net")).Indicator!.Summary.Should().Be(new LookupSummary(1, null, null, 0, 0, null, 0));

        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = a });
        var hunt = await _db.Actions().GenerateHuntAsync((await _db.Actions().GetAsync(number))!.Action.Id, QueryDialects.All[0].Key);
        await _db.Actions().RecordHuntResultAsync(hunt.Id, HuntResult.Hits, 3, "Two hosts.", null);
        (await Search().SearchAsync("draft-only.example.net")).Indicator!.Summary.Hunted.Should().Be(HuntResult.Hits);
    }

    [Fact]
    public async Task Lookup_Summary_CountsOnlyWhatWasDoneAboutTheIndicatorItself_NotARelatedHost()
    {
        await Article("C2 domain", indicators: [(IndicatorType.Domain, "evil.example.net")]);
        var sub = await Article("Subdomain", indicators: [(IndicatorType.Domain, "cdn.evil.example.net")]);
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep the CDN", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = sub });
        var hunt = await _db.Actions().GenerateHuntAsync((await _db.Actions().GetAsync(number))!.Action.Id, QueryDialects.All[0].Key);
        await _db.Actions().RecordHuntResultAsync(hunt.Id, HuntResult.Hits, 3, "Two hosts.", null);

        var ind = (await Search().SearchAsync("evil.example.net")).Indicator!;

        ind.Actions.Items.Select(x => x.Number).Should().Equal([number], "the full list still names what was done about the host");
        ind.Summary.Should().Be(new LookupSummary(1, null, null, 0, 0, null, 0), "a sweep for cdn.evil.example.net didn't hunt for evil.example.net");
    }

    [Fact]
    public async Task Lookup_AnOpenActionCarryingTheIndicatorItself_IsSweepingForIt_AClosedOneIsNot()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var own = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep from a phone call", Kind = ActionKind.IocSweep, TeamId = team });
        await _db.Actions().AddIndicatorsAsync((await _db.Actions().GetAsync(own))!.Action.Id, [new IndicatorForm { Type = IndicatorType.Domain, Value = "phoned-in.example.net" }]);
        var other = await _db.Actions().CreateAsync(new ActionForm { Title = "Another sweep", Kind = ActionKind.IocSweep, TeamId = team });
        await _db.Actions().AddIndicatorsAsync((await _db.Actions().GetAsync(other))!.Action.Id, [new IndicatorForm { Type = IndicatorType.Domain, Value = "elsewhere.example.net" }]);

        var ind = (await Search().SearchAsync("phoned-in[.]example[.]net")).Indicator!;

        ind.Sweeping.Select(x => x.Number).Should().Equal(own);
        ind.Actions.Items.Select(x => x.Number).Should().Equal([own], "an action that carries the indicator is what was done about it");
        ind.Summary.Should().Be(new LookupSummary(0, null, null, 1, 1, HuntResult.NotRun, 0));
        ind.Summary.Unseen.Should().BeFalse("someone is on it, though no article has it");

        await using (var db = _db.Context())
        {
            (await db.Actions.SingleAsync(x => x.Number == own)).Status = ActionStatus.Done;
            await db.SaveChangesAsync();
        }
        (await Search().SearchAsync("phoned-in.example.net")).Indicator!.Sweeping.Should().BeEmpty("a closed sweep isn't sweeping");
    }

    [Fact]
    public async Task Lookup_ListsEachArticleOnce_WithItsBadges_AndLeavesItOutOfTheTextHits()
    {
        var a = await Article("C2 domain", indicators: [(IndicatorType.Domain, "bad.example.net")]);
        var sub = await Article("Subdomain", indicators: [(IndicatorType.Domain, "cdn.bad.example.net")]);
        var prose = await Article("Follow-up", bullets: ["Still resolving: bad[.]example[.]net"]);

        var r = await Search().SearchAsync("bad.example.net", Once);

        r.Indicator!.Sightings.Items.Select(s => s.ArticleId).Should().Equal(a, sub);
        var first = r.Indicator.Sightings.Items[0].Article;
        (first.Title, first.Tlp, first.Classification, first.Status).Should().Be(("C2 domain", TlpLevel.Clear, Classification.Informational, ArticleStatus.Draft));
        r.Articles.Items.Select(x => x.Id).Should().Equal([prose], "the lookup's articles are listed with the lookup");
        r.Articles.Total.Should().Be(1);
        (await Search().SearchAsync("bad.example.net")).Articles.Items.Should().HaveCount(3, "anything else that searches still gets every hit");
        (await Search().SearchAsync("resolving", Once)).Articles.Items.Select(x => x.Id).Should().Equal([prose], "a search for words is as it was");
    }

    [Fact]
    public async Task Lookup_SeenWith_NamesWhatElseIsOnTheSameArticles()
    {
        var a = await Article("Campaign", indicators: [(IndicatorType.Domain, "bad.example.net"), (IndicatorType.IpAddress, "203.0.113.45"), (IndicatorType.FileHash, new string('a', 64))],
            cves: ["CVE-2026-12345"], techniques: ["T1566.001"]);
        await Article("Unrelated", indicators: [(IndicatorType.IpAddress, "198.51.100.7")], cves: ["CVE-2026-99999"]);
        var story = await _db.Stories().CreateAsync("Edge device campaign", null);
        await _db.Stories().LinkAsync(a, story);

        var seen = (await Search().SearchAsync("bad.example.net")).Indicator!.SeenWith;

        seen.Indicators.Select(i => i.Value).Should().BeEquivalentTo(["203.0.113.45", new string('a', 64)], "not the indicator looked up, nor another article's");
        seen.Cves.Should().Equal("CVE-2026-12345");
        seen.Techniques.Should().Equal("T1566.001");
        seen.Stories.Should().Equal(new SeenStory(story, "Edge device campaign"));

        var cve = (await Search().SearchAsync("CVE-2026-12345")).Cve!;
        cve.SeenWith.Cves.Should().BeEmpty("the CVE looked up isn't seen with itself");
        cve.SeenWith.Indicators.Should().HaveCount(3);
        (await Search().SearchAsync("198.51.100.200")).Indicator!.SeenWith.Any.Should().BeFalse();
    }

    [Fact]
    public async Task Lookup_Cve_OnMoreArticlesThanItLists_CountsThemAll_AndTheTriageInboxByTheExactId()
    {
        const string cve = "CVE-2026-1234";
        var many = SearchService.MaxSightings + 2;
        var start = DateTimeOffset.UtcNow.AddDays(-400);
        await using (var db = _db.Context())
        {
            var articles = Enumerable.Range(0, many).Select(i => new Article
            {
                Title = $"Advisory {i}", AuthorId = "x", AuthorName = "X", CreatedAtUtc = start.AddHours(i),
            }).ToList();
            db.Articles.AddRange(articles);
            db.ArticleCves.AddRange(articles.Select(a => new ArticleCve { ArticleId = a.Id, CveId = cve }));
            // The oldest, beyond the newest the list shows, is the one that was briefed.
            db.Briefs.Add(new Brief { BriefDate = new DateOnly(2025, 3, 3), Status = BriefStatus.Presented, Items = { new BriefItem { ArticleId = articles[0].Id } } });
            var feed = new Source { Name = "Lookup feed", Url = "https://feed.example.net/rss" };
            FeedItem Item(int i, string cves) => new()
            {
                Source = feed, Title = $"Item {i}", Url = $"https://item{i}.example.net/", UrlHash = $"hash-{cves}-{i}", Cves = cves,
                Status = FeedItemStatus.New, PublishedAtUtc = start, FetchedAtUtc = start,
            };
            // A longer id that starts with this one, newer than the item that names it.
            db.FeedItems.AddRange(Enumerable.Range(0, SearchService.MaxSightings).Select(i => Item(i, cve + "5")));
            db.FeedItems.Add(Item(-1, "CVE-2020-0001," + cve));
            await db.SaveChangesAsync();
        }

        var summary = (await Search().SearchAsync(cve, Once)).Cve!.Summary;

        summary.Articles.Should().Be(many, "every article about it, not only the newest listed");
        summary.LastBriefed.Should().Be(new DateOnly(2025, 3, 3));
        summary.NewInTriage.Should().Be(1, "items naming a longer id don't use up the count");
        (await Search().SearchAsync(cve, Once)).Cve!.InTriage.Select(i => (i.Title, i.Source)).Should().Equal(("Item -1", "Lookup feed"));
    }

    [Fact]
    public async Task Lookup_Cve_TriageCount_MatchesTheTriageSearchItLinksTo_NotItemsAboutALongerId()
    {
        const string cve = "CVE-2024-1234";
        var now = DateTimeOffset.UtcNow;
        await using (var db = _db.Context())
        {
            var feed = new Source { Name = "Advisories", Url = "https://advisories.example.net/rss" };
            FeedItem Item(string title, string cves) => new()
            {
                Source = feed, Title = title, Url = $"https://{cves.ToLowerInvariant()}.example.net/{title.Length}", UrlHash = $"h-{title}", Cves = cves,
                Status = FeedItemStatus.New, PublishedAtUtc = now, FetchedAtUtc = now,
            };
            db.FeedItems.AddRange(
                Item($"Patch for {cve}", cve),
                Item("Patch for CVE-2024-12345", "CVE-2024-12345"),
                Item("Exploit for CVE-2024-12345 seen", "CVE-2024-12345"));
            await db.SaveChangesAsync();
        }

        var summary = (await Search().SearchAsync(cve, Once)).Cve!.Summary;
        var linked = await _db.Intake().InboxPageAsync(new InboxFilter(Search: cve, Older: summary.NewInTriageOlder));

        summary.NewInTriage.Should().Be(1);
        linked.Total.Should().Be(summary.NewInTriage, "Triage's search for a CVE id lists the items the count is of");
        linked.Rows.Select(r => r.Item.Title).Should().Equal($"Patch for {cve}");
    }

    [Fact]
    public async Task Lookup_Cve_ListsTheNewestTriageItems_ForSomeoneWhoTriages_AndTheProductsWeRun()
    {
        const string cve = "CVE-2026-4242";
        var start = DateTimeOffset.UtcNow.AddHours(-30);
        await using (var db = _db.Context())
        {
            db.CveRecords.Add(new CveRecord { CveId = cve, Vendor = "Ivanti", Product = "connect_secure" });   // not on KEV, so its old items can age
            db.StackProducts.AddRange(
                new StackProduct { Name = "Connect Secure", OtherNames = "Pulse Secure" },
                new StackProduct { Name = "Secure Access Client" },             // not named by the record
                new StackProduct { Name = "Ivanti EPMM", IsRetired = true });  // no longer run
            var feed = new Source { Name = "Advisories", Url = "https://advisories.example.net/rss" };
            db.FeedItems.AddRange(Enumerable.Range(0, SearchService.MaxTriageShown + 2).Select(i => new FeedItem
            {
                Source = feed, Title = $"Report {i}", Url = $"https://r{i}.example.net/", UrlHash = $"r-{i}", Cves = cve,
                Status = FeedItemStatus.New, PublishedAtUtc = start.AddHours(i), FetchedAtUtc = start,
            }));
            // Aged into Older (untouched past Intake:AgeDays), though published later: not in the New tab the count is of.
            db.FeedItems.AddRange(Enumerable.Range(0, 2).Select(i => new FeedItem
            {
                Source = feed, Title = $"Old report {i}", Url = $"https://o{i}.example.net/", UrlHash = $"o-{i}", Cves = cve,
                Status = FeedItemStatus.New, PublishedAtUtc = start.AddDays(1), FetchedAtUtc = start.AddDays(-10),
            }));
            db.FeedItems.Add(new FeedItem
            {
                Source = feed, Title = "Dismissed", Url = "https://d.example.net/", UrlHash = "d", Cves = cve,
                Status = FeedItemStatus.Dismissed, PublishedAtUtc = start.AddDays(1), FetchedAtUtc = start,
            });
            await db.SaveChangesAsync();
        }

        var lookup = (await Search().SearchAsync(cve, Once)).Cve!;

        lookup.Summary.NewInTriage.Should().Be(SearchService.MaxTriageShown + 2);
        lookup.InTriage.Select(i => i.Title).Should().Equal(
            Enumerable.Range(2, SearchService.MaxTriageShown).Reverse().Select(i => $"Report {i}"), "the newest in New, not aged or dismissed ones");
        lookup.WeRun.Select(p => p.Name).Should().Equal("Connect Secure");

        _db.User.Roles = new HashSet<AppRole> { AppRole.Viewer };
        lookup = (await Search().SearchAsync(cve, Once)).Cve!;
        lookup.InTriage.Should().BeEmpty("a Viewer doesn't triage, and is told nothing of it");
        lookup.WeRun.Should().ContainSingle("Our stack is open to the team, as search is");
    }

    [Fact]
    public async Task Lookup_Indicator_OnMoreArticlesThanItLists_CountsThemAll_AndListsTheNewest()
    {
        const string domain = "shared-c2.example.com";
        var many = SearchService.MaxSightings + 50;
        var start = DateTimeOffset.UtcNow.AddDays(-400);
        List<Article> articles;
        await using (var db = _db.PlainContext())   // plain: the audit stamp would give every article the same time
        {
            articles = Enumerable.Range(0, many).Select(i => new Article
            {
                Title = $"Campaign {i}", AuthorId = "x", AuthorName = "X", CreatedAtUtc = start.AddHours(i),
            }).ToList();
            db.Articles.AddRange(articles);
            db.ArticleIndicators.AddRange(articles.Select(a => new ArticleIndicator { ArticleId = a.Id, Type = IndicatorType.Domain, Value = domain }));
            // The oldest, beyond the newest the list shows, is the one that was briefed and swept for it.
            db.Briefs.Add(new Brief { BriefDate = new DateOnly(2025, 3, 3), Status = BriefStatus.Presented, Items = { new BriefItem { ArticleId = articles[0].Id } } });
            await db.SaveChangesAsync();
        }
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = articles[0].Id });

        var lookup = (await Search().SearchAsync(domain, Once)).Indicator!;

        lookup.Summary.Articles.Should().Be(many, "every article carrying it, not only the rows read for the list");
        lookup.Summary.LastBriefed.Should().Be(new DateOnly(2025, 3, 3));
        lookup.Summary.Actions.Should().Be(1);
        lookup.Sweeping.Should().ContainSingle();
        lookup.Sightings.Items.Should().NotContain(s => s.Related, "its own rows on articles not listed aren't another on its host");
        lookup.Sightings.Total.Should().Be(many);
        lookup.Sightings.Items.Select(s => s.Article.Id).Should().BeEquivalentTo(
            articles.OrderByDescending(a => a.CreatedAtUtc).Take(SearchService.MaxSightings).Select(a => a.Id), "the newest are listed");
    }

    [Fact]
    public async Task NothingMatching_CountsTheNewTriageItems_TriagesOwnSearchWouldFind_ForSomeoneWhoTriages()
    {
        await Article("Quarterly roundup");
        await using (var db = _db.Context())
        {
            var feed = new Source { Name = "Words feed", Url = "https://words.example.net/rss" };
            var retired = new Source { Name = "Old feed", Url = "https://old.example.net/rss", IsRetired = true };
            var now = DateTimeOffset.UtcNow;
            FeedItem Item(Source s, string title, FeedItemStatus status) => new()
            {
                Source = s, Title = title, Url = $"https://{Guid.NewGuid():N}.example.net/", UrlHash = Guid.NewGuid().ToString("N"),
                Status = status, PublishedAtUtc = now, FetchedAtUtc = now,
            };
            db.FeedItems.AddRange(Item(feed, "Loader hides in signed drivers", FeedItemStatus.New),
                Item(feed, "Signed drivers abused again", FeedItemStatus.New),
                Item(feed, "Loader hides in signed drivers, dismissed", FeedItemStatus.Dismissed),
                Item(retired, "Loader hides in signed drivers, old feed", FeedItemStatus.New));
            await db.SaveChangesAsync();
        }

        (await Search().SearchAsync("hides in signed")).InTriage.Should().Be(1, "the whole words, as Triage's box matches them, in new items of a source still read");
        (await Search().SearchAsync("nothing like this")).InTriage.Should().Be(0);
        (await Search().SearchAsync("roundup")).InTriage.Should().BeNull("something matched, so Triage isn't counted");

        _db.User.Roles = new HashSet<AppRole> { AppRole.Viewer };
        (await Search().SearchAsync("hides in signed")).InTriage.Should().BeNull("a Viewer doesn't triage, and is told nothing of it");
    }

    [Fact]
    public async Task NothingMatching_TheTriageCount_IsWhatItsLinkToTriagesNewTabShows_WhenTheItemAgedIntoOlder()
    {
        await using (var db = _db.Context())
        {
            var feed = new Source { Name = "Words feed", Url = "https://words.example.net/rss" };
            var aged = DateTimeOffset.UtcNow.AddDays(-10);   // untouched past Intake:AgeDays, so it's in Older
            db.FeedItems.Add(new FeedItem
            {
                Source = feed, Title = "Loader hides in signed drivers", Url = "https://aged.example.net/", UrlHash = Guid.NewGuid().ToString("N"),
                Status = FeedItemStatus.New, PublishedAtUtc = aged, FetchedAtUtc = aged,
            });
            await db.SaveChangesAsync();
        }

        var r = await Search().SearchAsync("hides in signed");
        // Search's "Look in Triage" opens triage?q=<words>, with older=true when InTriageOlder says the items are there.
        var shown = (await _db.Intake().InboxPageAsync(new InboxFilter(Search: "hides in signed", Older: r.InTriageOlder))).Total;

        r.InTriageOlder.Should().BeTrue("the one item for the words aged into Older");
        r.InTriage.Should().Be(1).And.Be(shown, "the new items Search says Triage has for the words are the ones its link shows");
    }

    [Fact]
    public async Task NothingMatching_TheTriageCount_IsOfTheNewTab_WhenSomeItemsAreStillInIt()
    {
        await using (var db = _db.Context())
        {
            var feed = new Source { Name = "Words feed", Url = "https://words.example.net/rss" };
            FeedItem Item(string url, int daysAgo) => new()
            {
                Source = feed, Title = "Loader hides in signed drivers", Url = url, UrlHash = Guid.NewGuid().ToString("N"),
                Status = FeedItemStatus.New, PublishedAtUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo), FetchedAtUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo),
            };
            db.FeedItems.AddRange(Item("https://aged.example.net/", 10), Item("https://fresh.example.net/", 0));
            await db.SaveChangesAsync();
        }

        var r = await Search().SearchAsync("hides in signed");

        r.InTriageOlder.Should().BeFalse("one item for the words is still in New, where the link goes");
        r.InTriage.Should().Be(1).And.Be((await _db.Intake().InboxPageAsync(new InboxFilter(Search: "hides in signed"))).Total);
    }

    [Fact]
    public async Task Lookup_Cve_ListsItsArticles_AndSaysWhoIsOnIt()
    {
        var a = await Article("Firewall bug", cves: ["CVE-2026-12345"]);
        await Article("Firewall bug, exploited", cves: ["CVE-2026-12345"]);
        var team = await _db.Teams().AddAsync("Network", null, null);
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, TeamId = team, ArticleId = a });

        var r = await Search().SearchAsync("CVE-2026-12345", Once);

        r.Cve!.Articles.Items.Select(x => x.Title).Should().BeEquivalentTo("Firewall bug, exploited", "Firewall bug");
        r.Cve.Summary.Should().Be(new LookupSummary(2, null, null, 1, 1, null, 0));
        r.Articles.Items.Should().BeEmpty("both are listed with the CVE");
        (await Search().SearchAsync("CVE-2026-00001")).Cve!.Summary.Unseen.Should().BeTrue();
    }

    [Fact]
    public async Task Lookup_Cve_ClaimsNoHuntResult_ButNamesTheSweepOfItsArticlesIndicators()
    {
        var a = await Article("Firewall bug", indicators: [(IndicatorType.IpAddress, "203.0.113.45")], cves: ["CVE-2026-12345"]);
        var team = await _db.Teams().AddAsync("Cyber Defense", null, null);
        var sweep = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = a });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, TeamId = team, ArticleId = a });
        var hunt = await _db.Actions().GenerateHuntAsync((await _db.Actions().GetAsync(sweep))!.Action.Id, QueryDialects.All[0].Key);
        await _db.Actions().RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, "Clean.", null);

        var cve = (await Search().SearchAsync("CVE-2026-12345")).Cve!;

        cve.Summary.Hunted.Should().BeNull("a hunt searches for indicators, not for a CVE");
        cve.Sweeps.Select(x => (x.Number, x.Hunted)).Should().Equal((sweep, HuntResult.NoHits));
        (await Search().SearchAsync("203.0.113.45")).Indicator!.Summary.Hunted.Should().Be(HuntResult.NoHits, "the indicator was hunted for");
    }

    [Fact]
    public async Task Lookup_AsksTheDatabaseTheSameNumberOfTimes_HoweverManyArticlesTheIndicatorIsOn()
    {
        await Article("First", indicators: [(IndicatorType.IpAddress, "203.0.113.45")], cves: ["CVE-2026-12345"]);
        _db.Commands.Reset();
        await Search().SearchAsync("203.0.113.45", Once);
        var one = _db.Commands.Sql.Count;

        for (var i = 0; i < 6; i++) await Article($"More {i}", indicators: [(IndicatorType.IpAddress, "203.0.113.45"), (IndicatorType.Domain, $"more{i}.example.net")], cves: [$"CVE-2026-1000{i}"]);
        _db.Commands.Reset();
        await Search().SearchAsync("203.0.113.45", Once);

        _db.Commands.Sql.Count.Should().Be(one, "the summary, the list and Seen with are read for all the articles at once");
    }

    [Fact]
    public async Task Readers_CantSearch()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        await FluentActions.Awaiting(() => Search().SearchAsync("anything")).Should().ThrowAsync<ForbiddenException>();
    }
}

/// <summary>The search page's article count at and past where its pages go, on an app of its own (it adds two thousand articles).</summary>
[Trait(Areas.Trait, Areas.Search)]
public class SearchCapPageTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task Many(string word, int count)
    {
        var now = DateTimeOffset.UtcNow;
        await using var scope = SignedIn(app, SignIn.Analyst);
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        for (var i = 0; i < count; i++)
            db.Articles.Add(new Article { Title = $"{word} {i}", Bluf = "Summary.", AuthorId = SignIn.Analyst.UserId, AuthorName = SignIn.Analyst.Name, CreatedAtUtc = now.AddMinutes(-i) });
        await db.SaveChangesAsync();
    }

    private async Task<string> Page(string q)
    {
        await using var r = await RenderAsync<Search>(app, "/search?q=" + Uri.EscapeDataString(q));
        return WebUtility.HtmlDecode(await r.Html());
    }

    [Fact]
    public async Task TheCount_IsExact_UpToWhereThePagesGo_AndPastItReads1000Plus()
    {
        await Many("Numbat", SearchService.MaxTake);
        await Many("Bilby", SearchService.MaxTake + 1);

        var at = await Page("numbat");
        at.Should().Contain("(1–50 of 1,000)").And.NotContain("1,000+").And.NotContain("add a word to find the rest");

        var over = await Page("bilby");
        over.Should().Contain("(1–50 of 1,000+)").And.Contain("The pages go to the first 1,000; add a word to find the rest.");
    }
}

/// <summary>
/// The Search page on a lookup: its first line says whether the indicator or CVE is known and whether anyone is on it,
/// each article is listed once, the hunt query is there on the first render in the language the person used last (and
/// looking at it saves nothing), "Seen with" links to the other values, and nobody below the team edition gets any of it.
/// </summary>
[Trait(Areas.Trait, Areas.Search)]
public partial class SearchLookupPageTests(TideApp app) : IClassFixture<TideApp>
{
    // Each test signs in as its own person, so a saved query language can't reach another test.
    private static SignIn Person(string role = "Analyst") => new($"dev:lookup-{Guid.NewGuid():N}", "Lookup tester", role);

    // Values of each test's own, so tests sharing the database don't see each other's.
    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    private static string NewCve() => $"CVE-2031-{Random.Shared.Next(100000, 999999)}";

    private OrgClock Clock => app.Services.GetRequiredService<OrgClock>();

    private DateOnly Today => Clock.CurrentBriefDate;

    // A working day before today, a brief of this test's own.
    private DateOnly Past(int days)
    {
        var day = Today;
        for (var i = 0; i < days; i++) day = WorkingDays.Weekdays.Previous(day);
        return day;
    }

    // How the first line names a brief that hasn't been presented.
    private string NotPresented(DateOnly day) => day == Clock.CurrentBriefDate ? "on today's brief, not presented yet" : $"on the brief for {Day(day)}, not presented yet";

    // A brief's day as the page names it: with its year when that isn't this year (41 working days back can be last year's).
    private string Day(DateOnly day) => Tide.Web.Components.Shared.Ui.ShortDay(day, Clock.Today);

    private async Task<Guid> Article(string title, IEnumerable<(IndicatorType Type, string Value)> indicators, IEnumerable<string>? cves = null,
        IEnumerable<string>? techniques = null, DateOnly? brief = null, bool presented = false)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var svc = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var id = await svc.CreateAsync(title, "Vendor", null, TlpLevel.Amber);
        var form = ArticleForm.From((await svc.GetAsync(id))!);
        form.Bluf = "Summary.";
        form.Indicators = indicators.Select(i => new IndicatorForm { Type = i.Type, Value = i.Value }).ToList();
        form.Cves = (cves ?? []).ToList();
        form.TechniqueIds = (techniques ?? []).ToList();
        await svc.SaveAsync(form);
        if (brief is { } day)
        {
            var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
            var on = (await briefs.GetOrStartAsync(day)).Id;
            await briefs.AddArticleAsync(on, id);
            if (presented) await briefs.MarkPresentedAsync(on);
        }
        return id;
    }

    private async Task<int> Action(string title, ActionKind kind, Guid articleId)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var team = await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync(Unique("Lookup team"), null, null);
        return await scope.ServiceProvider.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = title, Kind = kind, TeamId = team, ArticleId = articleId });
    }

    private async Task<string> Page(string q, SignIn? who = null)
    {
        await using var r = await RenderAsync<Search>(app, "/search?q=" + Uri.EscapeDataString(q), @as: who ?? Person());
        return await r.Html();
    }

    // One element's content by its id, as it reads: decoded, with the markup taken out.
    private static string Text(string html, string id) => WebUtility.HtmlDecode(Tags().Replace(Inside(html, id), " ")).Trim();

    private static string Inside(string html, string id)
    {
        var m = Regex.Match(html, $"<(\\w+)[^>]*id=\"{id}\"[^>]*>(.*?)</\\1>", RegexOptions.Singleline);
        m.Success.Should().BeTrue($"the page has #{id}");
        return m.Groups[2].Value;
    }

    // The hunt query's tools, from the language control to Copy's status (the control has boxes of its own inside).
    private static string QueryTools(string html)
    {
        var at = html.IndexOf("id=\"lookup-query-tools\"", StringComparison.Ordinal);
        at.Should().BePositive("the page has the query's tools");
        return html[at..html.IndexOf("id=\"lookup-query-status\"", at, StringComparison.Ordinal)];
    }

    // The first line as it reads: a link's words run on into the comma after it.
    private static string Summary(string html) =>
        Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(Inside(html, "lookup-summary"), "")), " ").Trim();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static int Count(string html, string what) => html.Split(what).Length - 1;

    [Fact]
    public async Task TheFirstLine_SaysItsKnown_WhenItWasBriefed_AndWhoIsOnIt()
    {
        var domain = Unique("briefed") + ".example.net";
        var day = Past(41);
        var id = await Article("Lookup briefed article", [(IndicatorType.Domain, domain)], brief: day, presented: true);
        var sweep = await Action("Lookup sweep for it", ActionKind.IocSweep, id);
        await Action("Lookup block for it", ActionKind.Block, id);

        var html = await Page(domain);

        Summary(html).Should().Be($"On 1 article · briefed {Day(day)} · 2 actions open · no hunt result yet");
        Inside(html, "lookup-summary").Should().Contain($"href=\"briefs/{day:yyyy-MM-dd}\"");
        var sweeping = Inside(html, "lookup-sweeping");
        sweeping.Should().Contain("Lookup sweep for it").And.NotContain("Lookup block for it").And.Contain($"href=\"actions/{sweep}\"");
        // In the context rail: nobody has it and it hasn't run, so nobody has swept for it yet.
        WebUtility.HtmlDecode(Tags().Replace(Inside(html, "lookup-sweeps-h"), "")).Should().Be("Nobody has swept for it yet");
        WebUtility.HtmlDecode(Tags().Replace(sweeping, " ")).Should().MatchRegex(@"\bno owner\b", "who has it is said");
    }

    [Fact]
    public async Task ABriefThatHasntBeenPresented_IsntCalledBriefed()
    {
        var today = Unique("today") + ".example.net";
        var id = await Article("Lookup on today's brief", [(IndicatorType.Domain, today)], brief: Today);
        var html = await Page(today);
        Summary(html).Should().Be($"On 1 article · {NotPresented(Today)} · no action raised");
        var row = html[html.IndexOf($"href=\"articles/{id}\"", StringComparison.Ordinal)..];
        row = WebUtility.HtmlDecode(Tags().Replace(row[..row.IndexOf("</tr>", StringComparison.Ordinal)], " "));
        row.Should().Contain("On the brief for").And.Contain("not presented yet").And.NotContain("Briefed");

        var earlier = Unique("earlier") + ".example.net";
        var day = Past(43);
        await Article("Lookup on an unpresented brief", [(IndicatorType.Domain, earlier)], brief: day);
        Summary(await Page(earlier)).Should().Be($"On 1 article · on the brief for {Day(day)}, not presented yet · no action raised");
    }

    [Fact]
    public async Task ABriefFromAnEarlierYear_IsNamedWithItsYear()
    {
        var domain = Unique("lastyear") + ".example.net";
        var day = new DateOnly(2025, 9, 16);
        var id = await Article("Lookup briefed in 2025", [(IndicatorType.Domain, domain)], brief: day, presented: true);

        var html = await Page(domain);

        Summary(html).Should().Be("On 1 article · briefed Tue Sep 16, 2025 · no action raised");
        var row = html[html.IndexOf($"href=\"articles/{id}\"", StringComparison.Ordinal)..];
        WebUtility.HtmlDecode(row[..row.IndexOf("</tr>", StringComparison.Ordinal)]).Should().Contain(">Tue Sep 16, 2025</a>");
    }

    [Fact]
    public async Task ACveLookup_ClaimsNoHuntResult_AndNamesTheSweepOfItsArticlesIndicators()
    {
        var cve = NewCve();
        var id = await Article("Lookup CVE with a sweep", [(IndicatorType.Domain, Unique("cvesweep") + ".example.net")], cves: [cve]);
        var sweep = await Action("Lookup CVE article sweep", ActionKind.IocSweep, id);
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
            var hunt = await actions.GenerateHuntAsync((await actions.GetAsync(sweep))!.Action.Id, QueryDialects.All[0].Key);
            await actions.RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, "Clean.", null);
        }

        var html = await Page(cve);

        Summary(html).Should().Be("On 1 article · not on a brief yet · 1 action open");
        var swept = Inside(html, "lookup-swept");
        swept.Should().Contain("Lookup CVE article sweep").And.Contain($"href=\"actions/{sweep}\"");
        WebUtility.HtmlDecode(Tags().Replace(swept, " ")).Should().Contain("no hits", "how its hunt went");
        WebUtility.HtmlDecode(html).Should().Contain("A hunt doesn't search for a CVE. These sweep the indicators on its articles.");
    }

    [Fact]
    public async Task ALanguageWithNoQueryForTheValue_SaysSo_AndOffersNoCopy()
    {
        var url = $"https://{Unique("nofql")}.example.net/payload.bin";
        await Article("Lookup URL no Falcon query", [(IndicatorType.Url, url)]);
        var who = Person();
        QueryTools(await Page(url, who)).Should().NotContain("disabled");
        await using (var scope = SignedIn(app, who))
            await scope.ServiceProvider.GetRequiredService<UserPreferenceService>().SetAsync(UserPreferences.HuntDialect, "fql");

        var html = await Page(url, who);

        QueryTools(html).Should().MatchRegex("<button[^>]*data-copy-target=\"lookup-query\"[^>]*disabled", "there's nothing to run");
        Text(html, "lookup-query-none").Should().Contain("can't search for this kind of value");
    }

    [Fact]
    public async Task TheFirstLine_SaysNotSeenBefore_AndNotBriefedYet()
    {
        Summary(await Page(Unique("never") + ".example.net")).Should().Be("Not seen before");

        var domain = Unique("written") + ".example.net";
        await Article("Lookup written, not briefed", [(IndicatorType.Domain, domain)]);
        Summary(await Page(domain)).Should().Be("On 1 article · not on a brief yet · no action raised");

        var cve = NewCve();
        Summary(await Page(cve)).Should().Be("Not seen before");
        await Article("Lookup CVE article", [], cves: [cve]);
        Summary(await Page(cve)).Should().Be("On 1 article · not on a brief yet · no action raised");
    }

    // A CVE TIDE has no NVD data for (on no article, or only on KEV) says why, and an analyst can look it up then and there.
    [Fact]
    public async Task ACveNotEnriched_SaysWhatTideRefreshes_AndOffersAnAnalystLookUpNow()
    {
        var cve = NewCve();

        var html = await Page(cve);
        Text(html, "cve-lookup").Should().Contain("Not enriched yet: TIDE refreshes the CVEs on articles and recent feed items.")
            .And.Contain("Look up now");

        Text(await Page(cve, Person("Viewer")), "cve-lookup").Should().NotContain("Look up now", "looking up is an analyst's");
    }

    [Fact]
    public async Task TheArticle_IsListedOnce_WithItsBadges_WhatMatched_AndWhen()
    {
        var domain = Unique("once") + ".example.net";
        var day = Past(42);
        var id = await Article("Lookup listed once", [(IndicatorType.Domain, domain)], brief: day, presented: true);

        var html = await Page(domain);

        Count(html, $"href=\"articles/{id}\"").Should().Be(1, "the article is in one list, not two");
        html.Should().MatchRegex("<table class=\"tide-table tide-lookup-articles\">\\s*<thead><tr><th scope=\"col\">Article</th><th scope=\"col\">Indicator</th><th scope=\"col\">Briefed</th><th scope=\"col\">Written</th></tr></thead>",
            "the article is a row of a table: what matched, when it was briefed and when it was written each a column");
        var row = html[html.IndexOf($"href=\"articles/{id}\"", StringComparison.Ordinal)..];
        row = WebUtility.HtmlDecode(row[..row.IndexOf("</tr>", StringComparison.Ordinal)]);
        row.Should().Contain("TLP:AMBER").And.Contain("Informational").And.Contain("This indicator")
            .And.Contain(Day(day)).And.Contain("</td><td");
        html.Should().Contain("<h3 class=\"tide-card-title\">Actions raised</h3>", "the card's heading starts at its top, with no band above it");

        var cve = NewCve();
        var about = await Article("Lookup CVE listed once", [], cves: [cve]);
        Count(await Page(cve), $"href=\"articles/{about}\"").Should().Be(1);
    }

    [Fact]
    public async Task TheHuntQuery_IsThereOnTheFirstRender_InTheLanguageUsedLast_AndLookingSavesNothing()
    {
        var domain = Unique("query") + ".example.net";
        var id = await Article("Lookup query article", [(IndicatorType.Domain, domain)]);
        await Action("Lookup query sweep", ActionKind.IocSweep, id);
        var who = Person();
        async Task<(int Hunts, int Events, int Preferences)> Rows()
        {
            await using var scope = SignedIn(app, SignIn.Analyst);
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            return (await db.HuntQueries.CountAsync(), await db.ActionEvents.CountAsync(), await db.UserPreferences.CountAsync(p => p.UserId == who.UserId));
        }
        var before = await Rows();

        var html = await Page(domain, who);

        var query = Text(html, "lookup-query");
        query.Should().Contain($"\"{domain}\"").And.Contain("dataset = xdr_data", "XQL is the first language, until one is chosen");
        html.Should().Contain("data-copy-target=\"lookup-query\"").And.Contain("aria-label=\"Query language\"").And.NotContain("Build query");
        (await Rows()).Should().Be(before, "looking a value up writes no hunt, no history and no preference");

        await using (var scope = SignedIn(app, who))
            await scope.ServiceProvider.GetRequiredService<UserPreferenceService>().SetAsync(UserPreferences.HuntDialect, "kql");
        var again = await Page(domain, who);
        Text(again, "lookup-query").Should().Contain("DeviceNetworkEvents").And.NotContain("dataset = xdr_data");
        again.Should().MatchRegex("(?s)role=\"group\" aria-label=\"Query language\">.*?aria-pressed=\"true\">\\s*<span>KQL</span>", "the language is a segmented control, as on an action").And.NotContain("<option value=\"kql\"");
    }

    [Fact]
    public async Task ChoosingALanguage_RebuildsTheQuery_AndIsRememberedForThatPersonOnly()
    {
        var domain = Unique("choose") + ".example.net";
        await Article("Lookup choose article", [(IndicatorType.Domain, domain)]);
        var who = Person("Viewer");
        await using var r = await RenderAsync<Search>(app, "/search?q=" + Uri.EscapeDataString(domain), @as: who);

        // The selector's change, then the render the event would be followed by.
        await r.Click(async p =>
        {
            await p.ChooseDialect("fql");
            await p.SetParametersAsync(ParameterView.Empty);
        });

        Text(await r.Html(), "lookup-query").Should().Contain("#event_simpleName=DnsRequest");
        await using (var scope = SignedIn(app, who))
            (await scope.ServiceProvider.GetRequiredService<UserPreferenceService>().GetAsync(UserPreferences.HuntDialect)).Should().Be("fql");
        await using (var scope = SignedIn(app, Person()))
            (await scope.ServiceProvider.GetRequiredService<UserPreferenceService>().GetAsync(UserPreferences.HuntDialect)).Should().Be("xql");
    }

    [Fact]
    public async Task AValueWithQuotesAndBackslashes_IsEscapedInTheQuery_AndEncodedOnThePage()
    {
        var host = Unique("quote") + ".example.net";
        var url = $"https://{host}/a\"b\\c<script>alert(1)</script>";
        await Article("Lookup quoted URL", [(IndicatorType.Url, url)]);

        var html = await Page(url);

        html.Should().NotContain("<script>alert(1)").And.NotContain("a\"b\\c<");
        WebUtility.HtmlDecode(Inside(html, "lookup-query"))
            .Should().Contain($"\"https://{host}/a\\\"b\\\\c<script>alert(1)</script>\"", "the quote and the backslash are escaped inside the string literal");
        Summary(html).Should().StartWith("On 1 article");
    }

    [Fact]
    public async Task SeenWith_LinksToALookupOfEachOtherValue_Encoded()
    {
        var domain = Unique("seen") + ".example.net";
        var other = "https://" + Unique("other") + ".example.net/a?b=1&c=<x>";
        var cve = NewCve();
        var id = await Article("Lookup seen with", [(IndicatorType.Domain, domain), (IndicatorType.Url, other)], cves: [cve], techniques: ["T1566.001"]);
        Guid story;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var stories = scope.ServiceProvider.GetRequiredService<StoryService>();
            story = await stories.CreateAsync("Lookup story " + Unique("s"), null);
            await stories.LinkAsync(id, story);
        }

        var seen = Inside(await Page(domain), "lookup-seen-with");

        seen.Should().Contain($"href=\"search?q={Uri.EscapeDataString(other)}\"").And.Contain($"href=\"search?q={cve}\"")
            .And.Contain("href=\"search?q=T1566.001\"").And.Contain($"href=\"stories/{story}\"");
        seen.Should().NotContain("<x>").And.NotContain(Uri.EscapeDataString(domain), "the value looked up isn't seen with itself");
        WebUtility.HtmlDecode(seen).Should().Contain("hxxps://", "an indicator is shown defanged");
    }

    // A new item in Triage's inbox naming the CVE (and one already dismissed, and one naming a longer id), on no article.
    private async Task InTriage(string cve)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
        var feed = new Source { Name = Unique("Lookup feed"), Url = $"https://{Unique("feed")}.example.net/rss" };
        var now = DateTimeOffset.UtcNow;
        FeedItem Item(string title, string cves, FeedItemStatus status) => new()
        {
            Source = feed, Title = title, Url = $"https://{Unique("item")}.example.net/", UrlHash = Unique("hash"), Cves = cves,
            Status = status, PublishedAtUtc = now, FetchedAtUtc = now,
        };
        db.AddRange(Item($"Advisory for {cve}", $"CVE-2020-0001,{cve}", FeedItemStatus.New),
            Item($"Old note on {cve}", cve, FeedItemStatus.Dismissed), Item("A longer id", cve + "1", FeedItemStatus.New));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ACveInTheTriageInbox_IsNotCalledUnseen_AndTriageIsNamedToThoseWhoTriage()
    {
        var cve = NewCve();
        await InTriage(cve);

        var analyst = await Page(cve);
        Summary(analyst).Should().Be("Not on any article yet · no action raised · 1 new in triage");
        Inside(analyst, "lookup-summary").Should().Contain($"href=\"triage?q={cve}\"");

        // A viewer doesn't see Triage: nothing of it is named, and nothing is called unseen that someone might have.
        Summary(await Page(cve, Person("Viewer"))).Should().Be("Not on any article yet · no action raised");
    }

    [Fact]
    public async Task NothingMatching_SaysWhatToTryNext_AndLinksTriage_WhenItHasTheWords()
    {
        var words = Unique("zebrafish");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var feed = new Source { Name = Unique("Words feed"), Url = $"https://{Unique("feed")}.example.net/rss" };
            var now = DateTimeOffset.UtcNow;
            db.FeedItems.Add(new FeedItem
            {
                Source = feed, Title = $"Campaign {words} returns", Url = $"https://{Unique("item")}.example.net/", UrlHash = Unique("hash"),
                Status = FeedItemStatus.New, PublishedAtUtc = now, FetchedAtUtc = now,
            });
            await db.SaveChangesAsync();
        }

        var analyst = Nothing(await Page(words));
        analyst.Should().Contain("1 new item in Triage has it in the title or CVEs")
            .And.Contain($"href=\"triage?q={Uri.EscapeDataString(words)}\"").And.NotContain("Every word must match", "one word");
        var two = Nothing(await Page(words + " qqqq"));
        two.Should().Contain("Every word must match").And.Contain("Nothing new in Triage has it either").And.NotContain("search-in-triage");

        var viewer = Nothing(await Page(words, Person("Viewer")));
        viewer.Should().NotContain("Triage", "a Viewer doesn't triage");
    }

    [Fact]
    public async Task NothingMatching_LinksTriagesOlder_WhenTheItemsWithTheWordsAgedIntoIt()
    {
        var words = Unique("lungfish");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var feed = new Source { Name = Unique("Words feed"), Url = $"https://{Unique("feed")}.example.net/rss" };
            var aged = DateTimeOffset.UtcNow.AddDays(-10);   // untouched past Intake:AgeDays
            db.FeedItems.Add(new FeedItem
            {
                Source = feed, Title = $"Campaign {words} returns", Url = $"https://{Unique("item")}.example.net/", UrlHash = Unique("hash"),
                Status = FeedItemStatus.New, PublishedAtUtc = aged, FetchedAtUtc = aged,
            });
            await db.SaveChangesAsync();
        }

        Nothing(await Page(words)).Should().Contain("1 new item in Triage has it in the title or CVEs, untouched long enough to be in Older")
            .And.Contain($"href=\"triage?q={Uri.EscapeDataString(words)}&older=true\"");
    }

    // The "Nothing matches" card and what follows it, as it reads.
    private static string Nothing(string html)
    {
        var at = html.IndexOf("id=\"search-nothing\"", StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, "the page says nothing matches");
        return WebUtility.HtmlDecode(html[at..]);
    }

    [Fact]
    public async Task SomeoneBelowTheTeamEdition_GetsNothingOfTheLookup()
    {
        var domain = Unique("reader") + ".example.net";
        var cve = NewCve();
        var id = await Article("Lookup restricted article", [(IndicatorType.Domain, domain)], cves: [cve], brief: Today);
        await Action("Lookup restricted sweep", ActionKind.IocSweep, id);

        foreach (var role in new[] { "Reader", "Visitor" })
            foreach (var q in new[] { domain, cve })
            {
                var html = await Page(q, Person(role));
                html.Should().NotContain("lookup-summary", role).And.NotContain("Lookup restricted").And.NotContain("lookup-query")
                    .And.NotContain("lookup-seen-with").And.NotContain("On 1 article").And.NotContain("Not seen before");
            }
        await using var scope = SignedIn(app, Person("Reader"));
        await FluentActions.Awaiting(() => scope.ServiceProvider.GetRequiredService<UserPreferenceService>().GetAsync(UserPreferences.HuntDialect))
            .Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task ASearchForWords_ListsItsArticlesAsBefore_WithNoLookup()
    {
        var word = Unique("zylophone");
        var id = await Article($"Lookup {word} words", [(IndicatorType.Domain, Unique("words") + ".example.net")]);

        var html = await Page(word);

        Count(html, $"href=\"articles/{id}\"").Should().Be(1);
        html.Should().Contain("Articles <span class=\"tide-count tide-muted fw-normal\">(1)</span>").And.NotContain("lookup-summary").And.NotContain("lookup-query");
    }
}
