using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Api;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// A webhook's own ceiling (06.1), its Teams and Slack formats (06.2) and its team filter (06.3). The receivers other
/// teams wire up (a Teams channel, a partner's queue, a cloud SOAR) are often wider than the team edition's list, so
/// each hook says what it may carry, and below that it gets a post that names the event without its content, or none.
/// </summary>
[Trait(Areas.Trait, Areas.Api)]
public class WebhookCeilingTests : IDisposable
{
    private const string Url = "https://hooks.example.org/tide";
    private TestDb _db = new();

    public WebhookCeilingTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private static readonly string[] All = [WebhookService.ActionRaised, WebhookService.ActionOverdue, WebhookService.BriefSent];

    private Task Deliver() => _db.Webhooks(new ShiftedClock(WebhookService.SettleDelay)).DeliverDueAsync();

    private List<(string Url, string Event, JsonElement Body)> Posts() =>
        _db.Posts.Posted.Select(p => (p.Url, p.Headers["X-Tide-Event"], JsonElement.Parse(p.Body))).ToList();

    // A brief sent now, of the edition and marking given, with a subject a redacted post mustn't carry.
    private async Task<Guid> BriefSent(TlpLevel marking, string subject, Edition edition = Edition.Team)
    {
        await using var db = _db.Context();
        var brief = new Brief { BriefDate = _db.Clock.Today, AnalystName = "Robin" };
        var send = new BriefSend
        {
            BriefId = brief.Id, BriefDate = brief.BriefDate, Edition = edition, Marking = marking, Subject = subject, Status = SendStatus.Sent,
            SentAtUtc = DateTimeOffset.UtcNow, EmailHtml = "x", WebHtml = "x",
        };
        db.AddRange(brief, send);
        await db.SaveChangesAsync();
        return send.Id;
    }

    // --- 06.1: a hook's own ceiling ---

    [Fact]
    public async Task ANewHook_DefaultsToGreen_AndCanBeSetNoHigherThanTheTeamEdition_AndNeverRed()
    {
        await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised]);
        var row = (await _db.Webhooks().ListAsync()).Single();
        (row.Ceiling, row.CeilingCarriedOver, row.SkipAboveCeiling, row.Format).Should().Be((TlpLevel.Green, false, false, WebhookFormat.Json));

        await _db.Webhooks().AddAsync(Url + "/strict", [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.AmberStrict));
        await FluentActions.Invoking(() => _db.Webhooks().AddAsync(Url + "/red", [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.Red)))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*RED*");
        await FluentActions.Invoking(() => _db.Webhooks().AddAsync(Url + "/odd", [WebhookService.ActionRaised], new WebhookSetup((TlpLevel)9)))
            .Should().ThrowAsync<ArgumentException>();

        // The team edition lowered to AMBER: a hook can't be set above it, on adding or changing.
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Amber);
        await FluentActions.Invoking(() => _db.Webhooks().AddAsync(Url + "/wide", [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.AmberStrict)))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*team edition*");
        await FluentActions.Invoking(() => _db.Webhooks().UpdateAsync(row.Id, new WebhookSetup(TlpLevel.AmberStrict)))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*team edition*");
        await _db.Webhooks().UpdateAsync(row.Id, new WebhookSetup(TlpLevel.Amber, SkipAboveCeiling: true));
        (await _db.Webhooks().ListAsync()).Single(h => h.Id == row.Id).Should().Match<WebhookRow>(h => h.Ceiling == TlpLevel.Amber && h.SkipAboveCeiling);

        // The one set at AMBER+STRICT before the team edition was lowered is shown, and held, at the team edition's.
        (await _db.Webhooks().ListAsync()).Single(h => h.Url.EndsWith("/strict", StringComparison.Ordinal)).Ceiling.Should().Be(TlpLevel.Amber);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        await FluentActions.Invoking(() => _db.Webhooks().UpdateAsync(row.Id, new WebhookSetup())).Should().ThrowAsync<ForbiddenException>();
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task AHookAtGreen_PostsAnAmberAction_WithoutItsTitle_OrNotAtAll_AsItsSet(string provider)
    {
        _db = _db.On(provider);
        await _db.Webhooks().AddAsync(Url + "/redacted", [WebhookService.ActionRaised, WebhookService.ActionOverdue]);
        await _db.Webhooks().AddAsync(Url + "/quiet", [WebhookService.ActionRaised, WebhookService.ActionOverdue], new WebhookSetup(SkipAboveCeiling: true));
        var network = await _db.Teams().AddAsync("Network", null, null);
        var amber = await _db.Articles().CreateAsync("ISAC note", "ISAC", null, TlpLevel.Amber);
        var green = await _db.Articles().CreateAsync("Vendor advisory", "Vendor", null, TlpLevel.Green);
        var yesterday = _db.Clock.Today.AddDays(-1);
        var secret = await _db.Actions().CreateAsync(new ActionForm { Title = "Reset the partner's keys", TeamId = network, ArticleId = amber, DueDate = yesterday });
        var open = await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the gateways", TeamId = network, ArticleId = green });

        _db.User.Roles = new HashSet<AppRole>();
        await Deliver();

        var redacted = Posts().Where(p => p.Url.EndsWith("/redacted", StringComparison.Ordinal)).ToList();
        redacted.Should().HaveCount(3, "the AMBER one raised and overdue, the GREEN one raised");
        _db.Posts.Posted.Should().NotContain(p => p.Body.Contains("partner"), "the title is above both hooks' ceiling");
        var raised = redacted.Single(p => p.Event == WebhookService.ActionRaised && p.Body.GetProperty("data").GetProperty("number").GetInt32() == secret).Body;
        raised.GetProperty("summary").GetString().Should().Be($"A-{secret} raised for Network, marked AMBER: open TIDE");
        var data = raised.GetProperty("data");
        (data.GetProperty("redacted").GetBoolean(), data.GetProperty("team").GetString(), data.GetProperty("marking").GetString())
            .Should().Be((true, "Network", "TLP:AMBER"));
        data.GetProperty("url").GetString().Should().Be($"https://tide.example.org/actions/{secret}");
        data.TryGetProperty("title", out _).Should().BeFalse();
        data.TryGetProperty("priority", out _).Should().BeFalse();
        redacted.Single(p => p.Event == WebhookService.ActionOverdue).Body.GetProperty("summary").GetString()
            .Should().Be($"A-{secret} for Network is overdue, marked AMBER: open TIDE");
        var whole = redacted.Single(p => p.Body.GetProperty("data").GetProperty("number").GetInt32() == open).Body;
        (whole.GetProperty("data").GetProperty("title").GetString(), whole.GetProperty("data").GetProperty("redacted").GetBoolean()).Should().Be(("Patch the gateways", false));
        whole.GetProperty("summary").GetString().Should().Be($"A-{open} raised for Network: Patch the gateways");

        Posts().Where(p => p.Url.EndsWith("/quiet", StringComparison.Ordinal)).Select(p => p.Body.GetProperty("data").GetProperty("number").GetInt32())
            .Should().Equal([open], "a hook set to send nothing above its ceiling leaves the AMBER one out");
    }

    [Fact]
    public async Task ABriefSentAboveTheHooksCeiling_NamesTheDayAndEdition_WithoutItsSubject()
    {
        await _db.Webhooks().AddAsync(Url, [WebhookService.BriefSent]);
        var send = await BriefSent(TlpLevel.AmberStrict, "Daily brief: the partner's breach");

        await Deliver();

        var body = Posts().Single().Body;
        body.GetProperty("summary").GetString().Should().Be($"The security team edition of the {_db.Clock.Today:yyyy-MM-dd} brief was sent, marked AMBER+STRICT: open TIDE");
        var data = body.GetProperty("data");
        (data.GetProperty("briefDate").GetString(), data.GetProperty("edition").GetString(), data.GetProperty("redacted").GetBoolean())
            .Should().Be((_db.Clock.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "Team", true));
        data.TryGetProperty("subject", out _).Should().BeFalse();
        data.GetProperty("url").GetString().Should().Be($"https://tide.example.org/briefs/{_db.Clock.Today:yyyy-MM-dd}");
        _db.Posts.Posted.Single().Body.Should().NotContain("breach").And.Contain(send.ToString());
    }

    /// <summary>
    /// The leak table: every event, at every ceiling a hook can have, in every format. Each event is about an AMBER
    /// item; its title or subject is in the post exactly when AMBER is within the hook's ceiling, and a hook set to send
    /// nothing above its ceiling posts nothing at all for it.
    /// </summary>
    [Theory]
    [MemberData(nameof(LeakCases))]
    public async Task AnAmberItem_IsInAPost_OnlyWhereTheHooksCeilingAllowsIt(string @event, TlpLevel ceiling, WebhookFormat format, bool skip)
    {
        await _db.Webhooks().AddAsync(Url, [@event], new WebhookSetup(ceiling, skip, format));
        var network = await _db.Teams().AddAsync("Network", null, null);
        var amber = await _db.Articles().CreateAsync("ISAC note", "ISAC", null, TlpLevel.Amber);
        const string Content = "Reset the partner's keys";
        await _db.Actions().CreateAsync(new ActionForm { Title = Content, TeamId = network, ArticleId = amber, DueDate = _db.Clock.Today.AddDays(-1) });
        await BriefSent(TlpLevel.Amber, Content);

        _db.User.Roles = new HashSet<AppRole>();
        await Deliver();

        var within = TlpLevel.Amber.Within(ceiling);
        if (!within && skip) _db.Posts.Posted.Should().BeEmpty();
        else
        {
            var body = _db.Posts.Posted.Should().ContainSingle().Which.Body;
            body.Contains("partner").Should().Be(within, $"{@event} at {ceiling} as {format}");
            body.Should().Contain("AMBER");
        }
    }

    public static TheoryData<string, TlpLevel, WebhookFormat, bool> LeakCases()
    {
        var cases = new TheoryData<string, TlpLevel, WebhookFormat, bool>();
        foreach (var e in All)
        foreach (var c in new[] { TlpLevel.Clear, TlpLevel.Green, TlpLevel.Amber, TlpLevel.AmberStrict })
        foreach (var f in Enum.GetValues<WebhookFormat>())
        foreach (var skip in new[] { false, true })
            cases.Add(e, c, f, skip);
        return cases;
    }

    // --- 06.2: Teams and Slack ---

    [Fact]
    public async Task ATeamsHook_PostsAnAdaptiveCard_ThatLinksBack_AndIsStillSigned()
    {
        var added = await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Format: WebhookFormat.Teams));
        var network = await _db.Teams().AddAsync("Network", null, null);
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the gateways", TeamId = network, Priority = Priority.P1 });

        await Deliver();

        var (_, body, headers) = _db.Posts.Posted.Single();
        headers["X-Tide-Signature"].Should().Be(WebhookService.Sign(added.Secret, headers["X-Tide-Timestamp"], body));
        var json = JsonElement.Parse(body);
        json.GetProperty("type").GetString().Should().Be("message");
        var attachment = json.GetProperty("attachments").EnumerateArray().Single();
        attachment.GetProperty("contentType").GetString().Should().Be("application/vnd.microsoft.card.adaptive");
        var card = attachment.GetProperty("content");
        (card.GetProperty("type").GetString(), card.GetProperty("version").GetString()).Should().Be(("AdaptiveCard", "1.4"));
        card.GetProperty("body").EnumerateArray().Select(b => b.GetProperty("text").GetString())
            .Should().Contain($"A-{number} raised for Network: Patch the gateways");
        var open = card.GetProperty("actions").EnumerateArray().Single();
        (open.GetProperty("type").GetString(), open.GetProperty("url").GetString())
            .Should().Be(("Action.OpenUrl", $"https://tide.example.org/actions/{number}"));
    }

    [Fact]
    public async Task ASlackHook_PostsBlocks_WithTheSameContent_EscapedForSlack()
    {
        await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Format: WebhookFormat.Slack));
        var network = await _db.Teams().AddAsync("Network", null, null);
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = "Block <evil> & friends", TeamId = network });

        await Deliver();

        var json = JsonElement.Parse(_db.Posts.Posted.Single().Body);
        json.GetProperty("text").GetString().Should().Be($"A-{number} raised for Network: Block &lt;evil&gt; &amp; friends");
        var blocks = json.GetProperty("blocks").EnumerateArray().ToList();
        blocks[0].GetProperty("text").GetProperty("text").GetString().Should().Contain("Block &lt;evil&gt; &amp; friends");
        var button = blocks.Single(b => b.GetProperty("type").GetString() == "actions").GetProperty("elements").EnumerateArray().Single();
        button.GetProperty("url").GetString().Should().Be($"https://tide.example.org/actions/{number}");
    }

    [Fact]
    public async Task ATestPost_IsInTheHooksFormat()
    {
        var teams = await _db.Webhooks().AddAsync(Url + "/teams", [WebhookService.BriefSent], new WebhookSetup(Format: WebhookFormat.Teams));
        var slack = await _db.Webhooks().AddAsync(Url + "/slack", [WebhookService.BriefSent], new WebhookSetup(Format: WebhookFormat.Slack));
        await _db.Webhooks().TestAsync(teams.Id);
        await _db.Webhooks().TestAsync(slack.Id);

        JsonElement.Parse(_db.Posts.Posted[0].Body).GetProperty("type").GetString().Should().Be("message");
        JsonElement.Parse(_db.Posts.Posted[1].Body).GetProperty("text").GetString().Should().Be("A test from TIDE.");
    }

    // --- 06.3: a team filter per hook ---

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task AHookFilteredToNetwork_FiresOnlyForNetwork_AndOneWithNoFilter_ForEveryTeam(string provider)
    {
        _db = _db.On(provider);
        var network = await _db.Teams().AddAsync("Network", null, null);
        var identity = await _db.Teams().AddAsync("Identity", null, null);
        await _db.Webhooks().AddAsync(Url + "/network", [WebhookService.ActionRaised, WebhookService.ActionOverdue, WebhookService.BriefSent],
            new WebhookSetup(TlpLevel.AmberStrict, Teams: [network]));
        await _db.Webhooks().AddAsync(Url + "/all", [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.AmberStrict));
        var yesterday = _db.Clock.Today.AddDays(-1);
        var ours = await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the gateways", TeamId = network, DueDate = yesterday });
        var theirs = await _db.Actions().CreateAsync(new ActionForm { Title = "Reset the service accounts", TeamId = identity, DueDate = yesterday });
        await BriefSent(TlpLevel.AmberStrict, "Daily brief");

        await Deliver();

        var filtered = Posts().Where(p => p.Url.EndsWith("/network", StringComparison.Ordinal)).ToList();
        filtered.Where(p => p.Event != WebhookService.BriefSent).Select(p => p.Body.GetProperty("data").GetProperty("number").GetInt32())
            .Should().Equal([ours, ours], "raised and overdue, for Network only");
        filtered.Should().ContainSingle(p => p.Event == WebhookService.BriefSent, "a brief isn't any one team's");
        Posts().Where(p => p.Url.EndsWith("/all", StringComparison.Ordinal)).Select(p => p.Body.GetProperty("data").GetProperty("number").GetInt32())
            .Should().BeEquivalentTo([ours, theirs]);
        (await _db.Webhooks().ListAsync()).Single(h => h.Url.EndsWith("/network", StringComparison.Ordinal)).Teams.Should().Equal([network]);
    }

    [Fact]
    public async Task ATeamFilter_NamesTeamsThatExist()
    {
        await FluentActions.Invoking(() => _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Teams: [Guid.NewGuid()])))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*team*");
    }

    // --- upgrade: a hook made before this change ---

    [Fact]
    public async Task AHookCarriedOverFromBeforeTheCeiling_IsSaidToNeedReview_UntilItsSettingsAreSaved()
    {
        var hook = await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.AmberStrict));
        await using (var db = _db.Context())
            await db.Webhooks.ExecuteUpdateAsync(u => u.SetProperty(w => w.CeilingCarriedOver, true));
        (await _db.Webhooks().ListAsync()).Single().CeilingCarriedOver.Should().BeTrue();

        await _db.Webhooks().UpdateAsync(hook.Id, new WebhookSetup(TlpLevel.AmberStrict));

        (await _db.Webhooks().ListAsync()).Single().Should().Match<WebhookRow>(h => !h.CeilingCarriedOver && h.Ceiling == TlpLevel.AmberStrict);
    }

    // --- a team ceiling lowered later, and the filter's limits ---

    [Fact]
    public async Task ATeamCeilingLoweredAfterTheHookWasMade_HoldsTheHookToIt()
    {
        await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.AmberStrict));
        var network = await _db.Teams().AddAsync("Network", null, null);
        var strict = await _db.Articles().CreateAsync("Partner note", "Partner", null, TlpLevel.AmberStrict);
        var amber = await _db.Articles().CreateAsync("ISAC note", "ISAC", null, TlpLevel.Amber);
        await _db.Actions().CreateAsync(new ActionForm { Title = "Reset the partner's keys", TeamId = network, ArticleId = strict });
        var shared = await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the gateways", TeamId = network, ArticleId = amber });
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Amber);
        (await _db.Webhooks().ListAsync()).Single().Ceiling.Should().Be(TlpLevel.Amber, "the page shows the ceiling it's held to");

        _db.User.Roles = new HashSet<AppRole>();
        await Deliver();

        // The AMBER+STRICT one is now above the team edition, so it isn't posted at all; the AMBER one goes whole.
        var data = JsonElement.Parse(_db.Posts.Posted.Single().Body).GetProperty("data");
        (data.GetProperty("number").GetInt32(), data.GetProperty("redacted").GetBoolean()).Should().Be((shared, false));
        _db.Posts.Posted.Single().Body.Should().NotContain("partner");
    }

    [Fact]
    public async Task MoreThanThirtyTeams_AreRefused()
    {
        var teams = Enumerable.Range(0, Webhook.MaxTeams + 1).Select(_ => Guid.NewGuid()).ToList();
        await FluentActions.Invoking(() => _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Teams: teams)))
            .Should().ThrowAsync<ArgumentException>().WithMessage($"*at most {Webhook.MaxTeams} teams*");
    }

    [Fact]
    public async Task ATeamAWebhookIsFilteredTo_IsRetiredNotDeleted_AndTheHookStillSaves()
    {
        var network = await _db.Teams().AddAsync("Network", null, null);
        var spare = await _db.Teams().AddAsync("Spare", null, null);
        var hook = await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Teams: [network]));

        await _db.Teams().SetRetiredAsync(network, true);
        await _db.Teams().SetRetiredAsync(spare, true);

        await using (var db = _db.Context())
        {
            (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == network)).IsRetired.Should().BeTrue("a webhook's filter names it");
            (await db.Teams.AnyAsync(t => t.Id == spare)).Should().BeFalse("nothing names it, so it's deleted, as before");
        }
        await _db.Webhooks().UpdateAsync(hook.Id, new WebhookSetup(Teams: [network]));
        (await _db.Webhooks().ListAsync()).Single().Teams.Should().Equal([network]);
    }

    [Fact]
    public async Task ATeamsCard_ShowsMarkdownInATitle_AsWritten()
    {
        await _db.Webhooks().AddAsync(Url, [WebhookService.ActionRaised], new WebhookSetup(Format: WebhookFormat.Teams));
        var number = await _db.Actions().CreateAsync(new ActionForm { Title = @"Block [this](https://evil.example) *now* _a\b_", TeamId = await _db.Teams().AddAsync("Network", null, null) });

        await Deliver();

        var card = JsonElement.Parse(_db.Posts.Posted.Single().Body).GetProperty("attachments")[0].GetProperty("content");
        card.GetProperty("body")[0].GetProperty("text").GetString()
            .Should().Be($@"A-{number} raised for Network: Block \[this\](https://evil.example) \*now\* \_a\\b\_");
    }
}

/// <summary>The API access page shows each webhook's ceiling and format, and asks for a review of one carried over on upgrade.</summary>
[Trait(Areas.Trait, Areas.Api)]
public class WebhookCeilingPageTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task AHookCarriedOverOnUpgrade_IsShownForReview()
    {
        const string url = "https://hooks.example.org/carried-over";
        AddedWebhook hook;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            hook = await scope.ServiceProvider.GetRequiredService<WebhookService>().AddAsync(url, [WebhookService.ActionRaised],
                new WebhookSetup(TlpLevel.Amber, Format: WebhookFormat.Teams));
            await using var db = await scope.ServiceProvider.GetRequiredService<Tide.Application.Abstractions.IAppDbContextFactory>().CreateAsync();
            await db.Webhooks.Where(w => w.Id == hook.Id).ExecuteUpdateAsync(u => u.SetProperty(w => w.CeilingCarriedOver, true));
        }

        await using (var list = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.Admin.ApiAdmin>(app, "/admin/api"))
            (await list.Html()).Should().Contain("ceiling to review", "its row says so");
        await using var page = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.Admin.ApiAdmin>(app, $"/admin/api?item={hook.Id}");
        var html = await page.Html();
        html.Should().Contain("Ceiling carried over from the team edition: review").And.Contain("Microsoft Teams")
            .And.Contain("Carries up to").And.Contain("Post nothing");
    }

    // The page as drawn now: a method called straight, not from a click, doesn't render it again on its own.
    private static async Task<string> Drawn<T>(ComponentHarness.Rendered<T> r) where T : Microsoft.AspNetCore.Components.ComponentBase
    {
        await r.Renderer.Dispatcher.InvokeAsync(() => typeof(Microsoft.AspNetCore.Components.ComponentBase)
            .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(r.Component, null));
        return await r.Html();
    }

    [Fact]
    public async Task ChangingAHookSetToPostNothing_ShowsPostNothing_InAboveThat()
    {
        var url = $"https://hooks.example.org/post-nothing-{Guid.NewGuid():N}";
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<WebhookService>().AddAsync(url, [WebhookService.ActionRaised],
                new WebhookSetup(TlpLevel.Green, SkipAboveCeiling: true));

        // The form's "Above that" is drawn for a new webhook, and for one chosen in the list (Change fills it).
        await using var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.Admin.ApiAdmin>(app, "/admin/api?item=new-webhook");
        WebhookRow row;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            row = (await scope.ServiceProvider.GetRequiredService<WebhookService>().ListAsync()).Single(h => h.Url == url);
        (await Drawn(r)).Should().MatchRegex("<option value=\"[^\"]*\" selected[^>]*>Post it without its title or subject<",
            "a new hook posts without the title by default");

        await r.Click(c => { c.Change(row); return Task.CompletedTask; });
        (await Drawn(r)).Should().MatchRegex("<option value=\"[^\"]*\" selected[^>]*>Post nothing<",
            "the select shows how the hook is set, not a blank");
    }

    [Fact]
    public async Task AHookFilteredToARetiredOrRemovedTeam_SaysSo_AndOffersItToUntick()
    {
        const string url = "https://hooks.example.org/retired-team";
        var gone = Guid.NewGuid();
        Guid retired;
        AddedWebhook hook;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var teams = scope.ServiceProvider.GetRequiredService<TeamService>();
            retired = await teams.AddAsync("Retired Ops " + Guid.NewGuid().ToString("N")[..6], null, null);
            hook = await scope.ServiceProvider.GetRequiredService<WebhookService>().AddAsync(url, [WebhookService.ActionRaised], new WebhookSetup(Teams: [retired]));
            await teams.SetRetiredAsync(retired, true);
            // A filter that names a team gone some other way (a database from before teams named by a filter were kept).
            await using var db = await scope.ServiceProvider.GetRequiredService<Tide.Application.Abstractions.IAppDbContextFactory>().CreateAsync();
            await db.Webhooks.Where(w => w.Id == hook.Id).ExecuteUpdateAsync(u => u.SetProperty(w => w.Teams, $"{retired} {gone}"));
        }

        await using var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.Admin.ApiAdmin>(app, $"/admin/api?item={hook.Id}");
        WebhookRow row;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            row = (await scope.ServiceProvider.GetRequiredService<WebhookService>().ListAsync()).Single(h => h.Url == url);
        (await r.Html()).Should().Contain("(retired)").And.Contain("a removed team");

        await r.Click(c => { c.Change(row); return Task.CompletedTask; });
        var html = await Drawn(r);
        html.Should().Contain($"id=\"hook-team-{retired:N}\"").And.Contain($"id=\"hook-team-{gone:N}\"",
            "both can be unticked; neither is dropped unseen, which would widen the filter to every team");
    }

    private static void Set<T>(ComponentHarness.Rendered<Tide.Web.Components.Pages.Admin.ApiAdmin> r, string field, T value) =>
        typeof(Tide.Web.Components.Pages.Admin.ApiAdmin).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(r.Component, value);

    [Fact]
    public async Task SavingAHookFromAPageOpenedEarlier_KeepsAColleaguesChangeToTheRest_AndRefusesOneToTheSameSetting()
    {
        const string url = "https://hooks.example.org/stale-setup";
        Guid id, network;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            network = await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync("Network " + Guid.NewGuid().ToString("N")[..6], null, null);
            id = (await scope.ServiceProvider.GetRequiredService<WebhookService>().AddAsync(url, [WebhookService.ActionRaised], new WebhookSetup(TlpLevel.Amber))).Id;
        }
        await using var r = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.Admin.ApiAdmin>(app, "/admin/api");
        WebhookRow row;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var hooks = scope.ServiceProvider.GetRequiredService<WebhookService>();
            row = (await hooks.ListAsync()).Single(h => h.Id == id);
            // A colleague narrows it: the receiver is a partner's channel.
            await hooks.UpdateAsync(id, new WebhookSetup(TlpLevel.Green, SkipAboveCeiling: true, Teams: [network]));
        }

        // This page, still showing AMBER, every team, changes only the format.
        await r.Click(c => { c.Change(row); return Task.CompletedTask; });
        Set(r, "_hookFormat", WebhookFormat.Slack);
        await r.Click(c => c.SaveHook(row));
        WebhookRow now;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            now = (await scope.ServiceProvider.GetRequiredService<WebhookService>().ListAsync()).Single(h => h.Id == id);
        (now.Ceiling, now.SkipAboveCeiling, now.Format, now.Teams.Single()).Should().Be((TlpLevel.Green, true, WebhookFormat.Slack, network),
            "the colleague's narrower setup stands; only the format changed here is saved");

        // A change here to a setting the colleague also changed is refused, not put back over theirs.
        await r.Click(c => { c.Change(row); return Task.CompletedTask; });
        Set(r, "_hookTlp", TlpLevel.Clear);
        await r.Click(c => c.SaveHook(row));
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            (await scope.ServiceProvider.GetRequiredService<WebhookService>().ListAsync()).Single(h => h.Id == id).Ceiling.Should().Be(TlpLevel.Green);
        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Should().Contain(t => t.IsError && t.Message.Contains("Someone else changed"));
    }
}
