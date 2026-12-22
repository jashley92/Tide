using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Api;
using Tide.Application.Articles;
using Tide.Application.Distribution;
using Tide.Application.Files;
using Tide.Application.Reviews;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.TestSupport;

namespace Tide.IntegrationTests;

/// <summary>
/// Flash alerts (ADR 0032): one ready article sent out of cycle, cut by the editions' own cut, frozen and logged as a
/// brief's send is, to the edition's list and its urgent list; then carried onto the next brief, published on its day,
/// withdrawn by a slip as a brief would be, and counted by Trends in the period of the flash.
/// </summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class FlashTests : IDisposable
{
    private readonly TestDb _db = new();

    public FlashTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private const string Reason = "Exploited in the wild since this morning; patch tonight.";

    // A reason that names an AMBER source: it counts at AMBER, so it's above the company-wide edition.
    private const string AmberReason = "TLP:AMBER a sector partner was hit through it this morning.";

    // What must never reach the company-wide edition: an AMBER bullet, a RED screenshot's caption, an AMBER "why it
    // matters". The RED caption is above the team edition's ceiling too.
    private static readonly string[] AboveGreen = ["ISAC-only bullet", "secret caption", "our exposed gateways"];

    // A ready threat, CLEAR, with a CLEAR and an AMBER bullet, an open and a RED screenshot and an AMBER "why it matters";
    // today's brief already went with another article. Recipients set for both editions.
    private Task<Guid> ReadyArticle(TlpLevel tlp = TlpLevel.Clear, string title = "Edge VPN zero-day exploited") => ReadyArticle(_db, tlp, title);

    // The same, in another database (one on a clock of its own).
    private static async Task<Guid> ReadyArticle(TestDb db, TlpLevel tlp = TlpLevel.Clear, string title = "Edge VPN zero-day exploited")
    {
        var articles = db.Articles();
        var id = await articles.CreateAsync(title, "Vendor", null, tlp);
        var form = ArticleForm.From((await articles.GetAsync(id))!);
        form.Bluf = "Patch the edge VPN now.";
        form.Bullets = [new() { Text = "public bullet" }, new() { Text = "ISAC-only bullet", Tlp = TlpLevel.Amber }];
        form.WhyItMatters = "our exposed gateways";
        form.WhyItMattersTlp = TlpLevel.Amber;
        await articles.SaveAsync(form);
        var shots = await db.Screenshots().AddAsync(id, [new ScreenshotUpload("a.png", TestDb.Png), new ScreenshotUpload("b.png", TestDb.Png)]);
        form = ArticleForm.From((await articles.GetAsync(id))!);
        var open = form.Screenshots.Single(s => s.Id == shots[0].Id);
        open.Caption = "open caption";
        open.Tlp = tlp;
        var secret = form.Screenshots.Single(s => s.Id == shots[1].Id);
        secret.Caption = "secret caption";
        secret.Tlp = TlpLevel.Red;
        await articles.SaveAsync(form);
        await articles.SetStatusAsync(id, ArticleStatus.Ready);
        await db.Settings().SaveRecipientsAsync(Edition.Team, "cti@example.org; soc@example.org");
        await db.Settings().SaveRecipientsAsync(Edition.Public, "everyone@example.org");
        return id;
    }

    private Task<FlashSent> Flash(Guid article, Edition edition, string? reason = Reason) => Flash(_db, article, edition, reason);

    private static async Task<FlashSent> Flash(TestDb db, Guid article, Edition edition, string? reason = Reason)
    {
        var svc = db.Distribution();
        return await svc.SendFlashAsync(await svc.FlashPlanAsync(article, edition), reason);
    }

    // --- 01.1 Flash send of one article ---------------------------------------------------------------------------

    [Fact]
    public async Task AFlash_EmailsOnlyThatArticle_CutToEachEditionsCeiling_InHtmlTextAndImages_AndIsFrozen()
    {
        var id = await ReadyArticle();
        var other = await _db.Articles().CreateAsync("Something else on the brief", "Vendor");

        var pub = await Flash(id, Edition.Public, AmberReason);
        var team = await Flash(id, Edition.Team, AmberReason);

        pub.Send.Status.Should().Be(SendStatus.Sent);
        var pubMail = _db.Email.Sent.Single(m => m.To.Contains("everyone@example.org"));
        pubMail.Subject.Should().Contain("flash").And.Contain("Edge VPN zero-day exploited").And.EndWith("[TLP:CLEAR]");
        foreach (var leak in AboveGreen.Append("Something else on the brief").Append(AmberReason).Append(BriefRenderer.FlashReasonHeading))
        {
            pubMail.Html.Should().NotContain(leak);
            pubMail.Text.Should().NotContain(leak);
            pub.Send.WebHtml.Should().NotContain(leak);
        }
        pubMail.Html.Should().Contain("public bullet").And.Contain("open caption");
        pubMail.Images.Should().ContainSingle("the RED screenshot is left out").Which.Bytes.Should().Equal(TestDb.Png);

        var teamMail = _db.Email.Sent.Single(m => m.To.Contains("cti@example.org"));
        teamMail.Html.Should().Contain("ISAC-only bullet").And.Contain("our exposed gateways").And.Contain(AmberReason).And.NotContain("secret caption");
        teamMail.Text.Should().Contain(AmberReason);
        team.Send.WebHtml.Should().Contain(AmberReason);
        teamMail.Text.Should().NotContain("secret caption");
        teamMail.Images.Should().ContainSingle("RED is above the team edition's ceiling too");
        teamMail.Subject.Should().EndWith("[TLP:AMBER]");
        team.Send.Marking.Should().Be(TlpLevel.Amber);

        await using var ctx = _db.Context();
        var rows = await ctx.BriefSends.Include(s => s.Images).Where(s => s.FlashArticleId == id).ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(s => s.BriefId == null && s.FlashReason == AmberReason && s.BriefDate == _db.Clock.Today);
        rows.Should().OnlyContain(s => s.Images.Count == 1 && s.Images[0].FileId != s.Images[0].SourceFileId && _db.Store.Files.ContainsKey(s.Images[0].FileId),
            "the send is frozen with copies of its images");
        rows.Single(s => s.Edition == Edition.Public).EmailHtml.Should().Be(pubMail.Html);
        (await ctx.Briefs.AnyAsync(b => b.Status == BriefStatus.Sent)).Should().BeFalse("a flash finishes no brief");
        _ = other;
    }

    [Fact]
    public async Task TheReason_IsInEachEditionItsMarkingAllows_Encoded_AndARedOneInNone()
    {
        var id = await ReadyArticle();

        await Flash(id, Edition.Public, "Exploited <b>now</b> & spreading.");
        var pubMail = _db.Email.Sent.Single();
        pubMail.Html.Should().Contain(BriefRenderer.FlashReasonHeading).And.Contain("Exploited &lt;b&gt;now&lt;/b&gt; &amp; spreading.").And.NotContain("<b>now</b>");
        pubMail.Text.Should().Contain("Exploited <b>now</b> & spreading.");
        pubMail.Subject.Should().EndWith("[TLP:CLEAR]", "an unmarked reason counts at the article's TLP");

        var red = await Flash(id, Edition.Team, "[TLP-RED] the victim is named.");
        var teamMail = _db.Email.Sent.Single(m => m.To.Contains("cti@example.org"));
        foreach (var output in new[] { teamMail.Html, teamMail.Text, red.Send.WebHtml })
            output.Should().NotContain("the victim is named").And.NotContain(BriefRenderer.FlashReasonHeading);
        red.Send.FlashReason.Should().Be("[TLP-RED] the victim is named.", "the log keeps it for the team");
    }

    [Fact]
    public async Task EachFlash_LeavesAnAuditRow()
    {
        var id = await ReadyArticle();

        var sent = await Flash(id, Edition.Team);

        await using var ctx = _db.Context();
        (await ctx.AuditLog.CountAsync(a => a.EntityType == nameof(BriefSend) && a.EntityKey == sent.Send.Id.ToString() && a.Action == "Added"))
            .Should().Be(1);
    }

    [Fact]
    public async Task AnArticleAboveTheCompanyCeiling_HasNothingInTheCompanyWideEdition_AndCantBeFlashedThere()
    {
        var id = await ReadyArticle(TlpLevel.Amber);
        var svc = _db.Distribution();

        var plan = await svc.FlashPlanAsync(id, Edition.Public);
        var act = () => svc.SendFlashAsync(plan, Reason);

        plan.InEdition.Should().BeFalse();
        (await svc.FlashEditionToSendAsync(id, Edition.Public, f => f.ToString())).Edition.Articles.Should().BeEmpty();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*above the company-wide edition's ceiling*");
        _db.Email.Sent.Should().BeEmpty();
        (await svc.FlashPlanAsync(id, Edition.Team)).InEdition.Should().BeTrue();
    }

    [Fact]
    public async Task AFlash_NeedsAReason_AReadyArticle_AndTheReviewAnAdministratorRequires()
    {
        var id = await ReadyArticle();
        var svc = _db.Distribution();

        var noReason = () => Flash(id, Edition.Team, "  ");
        await noReason.Should().ThrowAsync<ArgumentException>().WithMessage("*can't wait*");

        await _db.Articles().SetStatusAsync(id, ArticleStatus.Draft);
        (await svc.FlashReadinessAsync(id)).Blocked.Should().Be(DistributionService.FlashDraft);
        var draft = () => Flash(id, Edition.Team);
        await draft.Should().ThrowAsync<InvalidOperationException>().WithMessage(DistributionService.FlashDraft);

        await _db.Articles().SetStatusAsync(id, ArticleStatus.Ready);
        await new ReviewService(_db, _db.User, _db.Rotation(), _db.Clock, TimeProvider.System).SaveRuleAsync(ReviewRule.AmberOrThreats);
        var readiness = await svc.FlashReadinessAsync(id);
        readiness.Blocked.Should().StartWith("Review is required");
        var held = () => Flash(id, Edition.Team);
        await held.Should().ThrowAsync<InvalidOperationException>().WithMessage("Review is required*");
        _db.Email.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task TheReadinessChecks_WarnWhenWhyItMattersWouldReachEveryone()
    {
        var id = await ReadyArticle();
        await using (var ctx = _db.Context())
            await ctx.Articles.Where(a => a.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Classification, Classification.Threat).SetProperty(a => a.Priority, Priority.P1)
                .SetProperty(a => a.WhyItMattersTlp, TlpLevel.Clear));

        var readiness = await _db.Distribution().FlashReadinessAsync(id);

        readiness.Checks.Should().Contain(c => c.Part == ArticlePart.WhyItMatters && c.ToCheck);
        readiness.Blocked.Should().BeNull("a warning is for the analyst to look at, not a block");
    }

    [Fact]
    public async Task APersonWithoutPresentBriefs_IsRefused_EveryFlashCall()
    {
        var id = await ReadyArticle();
        var plan = await _db.Distribution().FlashPlanAsync(id, Edition.Team);
        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        var svc = _db.Distribution();

        await ((Func<Task>)(() => svc.FlashReadinessAsync(id))).Should().ThrowAsync<ForbiddenException>();
        await ((Func<Task>)(() => svc.FlashPlanAsync(id, Edition.Team))).Should().ThrowAsync<ForbiddenException>();
        await ((Func<Task>)(() => svc.FlashEditionToSendAsync(id, Edition.Team, f => f.ToString()))).Should().ThrowAsync<ForbiddenException>();
        await ((Func<Task>)(() => svc.PreviewFlashEmailAsync(id, Edition.Team, f => f.ToString()))).Should().ThrowAsync<ForbiddenException>();
        await ((Func<Task>)(() => svc.SendFlashAsync(plan, Reason))).Should().ThrowAsync<ForbiddenException>();
        await ((Func<Task>)(() => _db.Settings().GetFlashRecipientsAsync(Edition.Team))).Should().ThrowAsync<ForbiddenException>();
        _db.Email.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AFlash_IsRefused_WhenItChangedSinceTheConfirmation()
    {
        var id = await ReadyArticle();
        var svc = _db.Distribution();
        var plan = await svc.FlashPlanAsync(id, Edition.Public);
        var form = ArticleForm.From((await _db.Articles().GetAsync(id))!);
        form.Bullets[0].Text = "a sentence nobody confirmed";
        await _db.Articles().SaveAsync(form);

        var act = () => svc.SendFlashAsync(plan, Reason);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed since you confirmed*");
        _db.Email.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task ACorrectionOfAFlash_DiffsAgainstTheFlashAsSent_AndGoesToTheFlashsRecipients()
    {
        var id = await ReadyArticle();
        await _db.Settings().SaveUrgentRecipientsAsync(Edition.Public, "oncall@example.org");
        var flash = (await Flash(id, Edition.Public)).Send;
        var form = ArticleForm.From((await _db.Articles().GetAsync(id))!);
        form.Bullets[0].Text = "public bullet, corrected";
        await _db.Articles().SaveAsync(form);
        await _db.Settings().SaveUrgentRecipientsAsync(Edition.Public, "");
        var corrections = _db.Corrections();

        var start = await corrections.StartAsync(flash.Id);
        var plan = await corrections.PlanAsync(new CorrectionRequest(flash.Id, false, [new CorrectedSection(1, id)], "The first bullet was wrong."));
        var row = await corrections.SendAsync(plan);

        start.Sections.Should().ContainSingle().Which.ArticleId.Should().Be(id);
        row.Status.Should().Be(SendStatus.Sent);
        row.BriefId.Should().BeNull();
        var mail = _db.Email.Sent[^1];
        mail.To.Should().BeEquivalentTo(["everyone@example.org", "oncall@example.org"], "the flash's recipients, not the list as it is now");
        mail.Subject.Should().Be("Correction: " + flash.Subject);
        mail.Html.Should().Contain("flash").And.Contain("• public bullet, corrected").And.Contain(">Was<");
        foreach (var leak in AboveGreen)
        {
            mail.Html.Should().NotContain(leak);
            mail.Text.Should().NotContain(leak);
        }
        (await corrections.FlashCorrectionsAsync(id)).Should().ContainSingle().Which.Id.Should().Be(row.Id);
        (await corrections.CorrectionsAsync(_db.Clock.Today)).Should().BeEmpty("a flash's corrections are in its article's log");
    }

    [Fact]
    public async Task AFlash_IsntTheDaysBrief_NorInItsSendLog_NorItsPlan()
    {
        var day = _db.SendDay;
        var briefed = await _db.Articles().CreateAsync("On the brief", "Vendor");
        var bf = ArticleForm.From((await _db.Articles().GetAsync(briefed))!);
        bf.Bluf = "Read me.";
        bf.Bullets = [new() { Text = "a bullet" }];
        await _db.Articles().SaveAsync(bf);
        var brief = await _db.Briefs().GetOrStartAsync(day);
        await _db.Briefs().AddArticleAsync(brief.Id, briefed);
        await _db.Briefs().MarkPresentedAsync(brief.Id);
        var id = await ReadyArticle();

        await Flash(id, Edition.Public);
        var svc = _db.Distribution();

        (await svc.SendsAsync(_db.Clock.Today)).Should().BeEmpty();
        (await svc.PlanAsync(day, Edition.Public)).LastSentAtUtc.Should().BeNull("the day's edition hasn't gone");
        (await _db.Briefs().GetAsync(day))!.Status.Should().NotBe(BriefStatus.Sent);
        (await svc.FlashSendsAsync(id)).Should().ContainSingle().Which.FlashReason.Should().Be(Reason);
    }

    // --- 01.2 Urgent recipient list -------------------------------------------------------------------------------

    [Fact]
    public async Task TheUrgentList_GetsTheEditionsFlashes_EachAddressOnce_AndNeverTheDailyBrief()
    {
        var id = await ReadyArticle();
        await _db.Settings().SaveUrgentRecipientsAsync(Edition.Team, "oncall@example.org; CTI@example.org");

        await Flash(id, Edition.Team);

        _db.Email.Sent.Single().To.Should().BeEquivalentTo(["cti@example.org", "soc@example.org", "oncall@example.org"]);

        var day = _db.SendDay;
        var brief = await _db.Briefs().GetOrStartAsync(day);
        if (brief.Items.All(i => i.ArticleId != id)) await _db.Briefs().AddArticleAsync(brief.Id, id);
        await _db.Briefs().MarkPresentedAsync(brief.Id);
        var svc = _db.Distribution();
        var plan = await svc.PlanAsync(day, Edition.Team);
        plan.Recipients.Should().NotContain("oncall@example.org");
        await svc.SendAsync(plan);
        _db.Email.Sent[^1].To.Should().NotContain("oncall@example.org", "the urgent list gets flashes only");
    }

    [Fact]
    public async Task WithoutAnUrgentList_AFlashGoesToTheEditionsList()
    {
        var id = await ReadyArticle();

        var plan = await _db.Distribution().FlashPlanAsync(id, Edition.Public);
        await _db.Distribution().SendFlashAsync(plan, Reason);

        plan.Urgent.Should().Be(0);
        _db.Email.Sent.Single().To.Should().Equal("everyone@example.org");
    }

    [Fact]
    public async Task OnlyAnAdministrator_SetsTheUrgentList_AndAnOutsideAddressIsConfirmed()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        var act = () => _db.Settings().SaveUrgentRecipientsAsync(Edition.Team, "oncall@example.org");
        await act.Should().ThrowAsync<ForbiddenException>();

        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var outside = () => _db.Settings().SaveUrgentRecipientsAsync(Edition.Team, "pager@vendor.example.com");
        await outside.Should().ThrowAsync<OutsideAddressesException>();
        await _db.Settings().SaveUrgentRecipientsAsync(Edition.Team, "pager@vendor.example.com", confirmOutside: true);
        (await _db.Settings().GetUrgentRecipientsAsync(Edition.Team)).Should().Equal("pager@vendor.example.com");
        var bad = () => _db.Settings().SaveUrgentRecipientsAsync(Edition.Team, "not an address");
        await bad.Should().ThrowAsync<ArgumentException>();
    }

    // --- 01.3 Carry a flashed article onto the next brief ---------------------------------------------------------

    [Fact]
    public async Task AFlashThatWent_PutsItsArticleOnTheNextBrief_Once_AndOneTakenOffStaysOff()
    {
        var id = await ReadyArticle();

        var sent = await Flash(id, Edition.Team);

        sent.CarriedTo.Should().NotBeNull();
        var next = sent.CarriedTo!.Value;
        next.Should().BeOnOrAfter(_db.Clock.Today);
        var briefs = _db.Briefs();
        var brief = (await briefs.GetAsync(next))!;
        var item = brief.Items.Should().ContainSingle(i => i.ArticleId == id).Subject;
        var flashed = await _db.Distribution().FlashedAsync([id]);
        flashed[id].Should().Be(_db.Clock.ToLocal(sent.Send.SentAtUtc), "the running order says when it was flashed");

        // Flashed to the other edition too: it's on the brief already, so it isn't added twice.
        await Flash(id, Edition.Public);
        (await briefs.GetAsync(next))!.Items.Count(i => i.ArticleId == id).Should().Be(1);

        // The presenter takes it off; reading (or starting) the brief again doesn't put it back.
        await briefs.RemoveItemAsync(brief.Id, item.Id);
        (await briefs.GetOrStartAsync(next)).Items.Should().NotContain(i => i.ArticleId == id);
    }

    [Fact]
    public async Task AFlashAfterTodaysMeetingEnded_GoesOnTheNextWorkingDaysBrief_NotTodaysFinishedOne()
    {
        // Tuesday, Dec 8, 1 pm in the organization's time, after the 10:30 meeting: a working day whatever day the test runs
        // (on a weekend there's no brief "today" to have held).
        using var db = new TestDb(time: new TestClock(new DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero)));
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var id = await ReadyArticle(db);
        var today = db.Clock.Today;
        var held = await db.Briefs().GetOrStartAsync(today);
        await using (var ctx = db.Context())
            await ctx.Briefs.Where(b => b.Id == held.Id).ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Status, BriefStatus.Presented).SetProperty(b => b.MeetingHeldAtUtc, db.Clock.Now.ToUniversalTime()));

        var sent = await Flash(db, id, Edition.Team);

        var next = db.Clock.Days.Next(today);
        sent.CarriedTo.Should().Be(next, "today's meeting is over, so it wouldn't discuss the article");
        (await db.Briefs().GetAsync(today))!.Items.Should().NotContain(i => i.ArticleId == id);
        (await db.Briefs().GetAsync(next))!.Items.Should().ContainSingle(i => i.ArticleId == id);
    }

    [Fact]
    public async Task AFlashBeforeTodaysBriefIsStarted_GoesOnTodaysBrief_NotTheNextWorkingDays()
    {
        // Tuesday, Dec 8, 7:30 am in the organization's time: nobody has started today's brief, and the meeting is at 10:30.
        using var db = new TestDb(time: new TestClock(new DateTimeOffset(2026, 12, 8, 12, 30, 0, TimeSpan.Zero)));
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var today = db.Clock.Today;
        await db.Settings().SaveRecipientsAsync(Edition.Team, "cti@example.org");
        var id = await db.Articles().CreateAsync("Overnight edge VPN zero-day", "Vendor");
        var form = ArticleForm.From((await db.Articles().GetAsync(id))!);
        form.Bluf = "Patch the edge VPN now.";
        form.Bullets = [new() { Text = "public bullet" }];
        await db.Articles().SaveAsync(form);
        await db.Articles().SetStatusAsync(id, ArticleStatus.Ready);
        var svc = db.Distribution();

        var sent = await svc.SendFlashAsync(await svc.FlashPlanAsync(id, Edition.Team), Reason);

        sent.CarriedTo.Should().Be(today, "today's meeting hasn't been held, so it should discuss the article");
        (await db.Briefs().GetAsync(today))!.Items.Should().ContainSingle(i => i.ArticleId == id);
        (await db.Briefs().GetAsync(db.Clock.Days.Next(today))).Should().BeNull("no brief is started for tomorrow");
    }

    [Fact]
    public async Task TheNextBrief_CarriesTheFlashedArticleOnce_WithAFirstSentAsAFlashLine()
    {
        var id = await ReadyArticle();
        var sent = await Flash(id, Edition.Public);
        var next = sent.CarriedTo!.Value;
        await using (var ctx = _db.Context())
            await ctx.Briefs.Where(b => b.BriefDate == next).ExecuteUpdateAsync(s => s.SetProperty(b => b.BriefDate, _db.SendDay));
        var day = _db.SendDay;
        var brief = (await _db.Briefs().GetAsync(day))!;
        await _db.Briefs().MarkPresentedAsync(brief.Id);
        var svc = _db.Distribution();

        await svc.SendAsync(await svc.PlanAsync(day, Edition.Public));
        await svc.SendAsync(await svc.PlanAsync(day, Edition.Team));

        var pub = _db.Email.Sent[^2];
        var line = BriefRenderer.FlashedLine(_db.Clock.ToLocal(sent.Send.SentAtUtc).DateTime);
        pub.Html.Should().Contain(line);
        pub.Text.Should().Contain(line);
        (pub.Html.Split("Edge VPN zero-day exploited").Length - 1).Should().Be(1, "the article appears once");
        _db.Email.Sent[^1].Html.Should().NotContain("First sent as a flash", "the team edition wasn't flashed");
        (await svc.GetPublishedAsync(day))!.WebHtml.Should().Contain(line);
    }

    [Fact]
    public async Task ACorrectionOfTheBriefThatCarriedAFlash_DoesntCountTheFirstSentAsAFlashLineAsRemoved()
    {
        var id = await ReadyArticle();
        var sent = await Flash(id, Edition.Public);
        var next = sent.CarriedTo!.Value;
        await using (var ctx = _db.Context())
            await ctx.Briefs.Where(b => b.BriefDate == next).ExecuteUpdateAsync(s => s.SetProperty(b => b.BriefDate, _db.SendDay));
        var day = _db.SendDay;
        await _db.Briefs().MarkPresentedAsync((await _db.Briefs().GetAsync(day))!.Id);
        var svc = _db.Distribution();
        var daily = await svc.SendAsync(await svc.PlanAsync(day, Edition.Public));
        var line = BriefRenderer.FlashedLine(_db.Clock.ToLocal(sent.Send.SentAtUtc).DateTime);
        (await svc.GetPublishedAsync(day))!.WebHtml.Should().Contain(line);

        var plan = await _db.Corrections().PlanAsync(new CorrectionRequest(daily.Id, false, [new CorrectedSection(1, id)], "A CVE number elsewhere was wrong."));

        var diff = plan.Articles.Should().ContainSingle().Subject;
        diff.Lines.Should().NotContain(l => l.Text.Contains("First sent as a flash"));
        diff.State.Should().Be(CorrectedState.Unchanged, "nothing in the article changed");
        plan.WebHtml.Should().NotContain("First sent as a flash");
    }

    // --- 01.4 Published briefs, Trends ----------------------------------------------------------------------------

    [Fact]
    public async Task ACompanyWideFlash_IsListedOnItsDay_AsAFlash_BesideTheEdition_AndATeamFlashIsNot()
    {
        var id = await ReadyArticle();
        var team = await ReadyArticle(TlpLevel.Amber, "Partner-only warning");
        var pub = await Flash(id, Edition.Public);
        await Flash(team, Edition.Team);
        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        var svc = _db.Distribution();

        var list = await svc.PublishedBriefsAsync();
        var flashes = await svc.PublishedFlashesAsync(_db.Clock.Today);

        var day = list.Should().ContainSingle().Subject;
        day.FlashOnly.Should().BeTrue("no edition went that day");
        day.Flashes.Should().ContainSingle().Which.Headline.Should().Be("Edge VPN zero-day exploited");
        flashes.Should().ContainSingle().Which.Id.Should().Be(pub.Send.Id);
        flashes[0].FlashReason.Should().BeNull("the reason is the team's");
        flashes[0].Recipients.Should().BeEmpty();
        string.Join(" ", flashes.Select(f => f.WebHtml)).Should().NotContain("Partner-only warning");
        (await svc.PublishedBriefsAsync("zero-day")).Should().ContainSingle("the filter matches a flash's words");
        (await svc.PublishedBriefsAsync("Partner-only")).Should().BeEmpty();
        (await svc.GetPublishedAsync(_db.Clock.Today)).Should().BeNull("a flash is never the day's edition");
    }

    [Fact]
    public async Task ATlpSlipOfAFlash_WithdrawsIt_AsABriefWouldBe_AndItsImagesStopReachingReaders()
    {
        var id = await ReadyArticle();
        var flash = (await Flash(id, Edition.Public)).Send;
        var corrections = _db.Corrections();

        var plan = await corrections.PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null));
        await corrections.SendAsync(plan, acknowledgedNoRecall: true);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        var svc = _db.Distribution();
        (await svc.PublishedFlashesAsync(_db.Clock.Today)).Should().BeEmpty();
        var day = (await svc.PublishedBriefsAsync()).Should().ContainSingle("the day still shows, with the slip's notice").Subject;
        day.Withdrawn.Should().BeTrue();
        day.Flashes.Should().BeEmpty();
        day.Headlines.Should().BeEmpty();
        (await svc.PublishedCorrectionsAsync(_db.Clock.Today)).Should().ContainSingle().Which.IsTlpSlip.Should().BeTrue();
        (await svc.PublishedBriefsAsync("zero-day")).Should().BeEmpty("a withdrawn flash's words stop matching");
        await using var ctx = _db.Context();
        var image = await ctx.BriefSendImages.SingleAsync(i => i.SendId == flash.Id);
        (await _db.Screenshots().OpenAsync(image.FileId)).Should().BeNull("Readers get only a published send's images");
    }

    [Fact]
    public async Task ASlipOfAFlash_LeavesItsHeadlineOutOfTheSubject_UnlessTheWriterSaysTheHeadlineIsntWhatSlipped()
    {
        var id = await ReadyArticle(title: "Ransomware hits Acme Corp payroll");
        var flash = (await Flash(id, Edition.Public)).Send;
        var corrections = _db.Corrections();

        var named = await corrections.PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null, NameHeadline: true));
        var plan = await corrections.PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null));
        var row = await corrections.SendAsync(plan, acknowledgedNoRecall: true);

        flash.Subject.Should().Contain("Acme Corp");
        named.Subject.Should().Be("Correction: " + flash.Subject);
        var expected = "Correction: " + flash.Subject.Replace(": Ransomware hits Acme Corp payroll", "");
        plan.Subject.Should().Be(expected).And.EndWith("[TLP:CLEAR]");
        row.Subject.Should().Be(expected);
        _db.Email.Sent[^1].Subject.Should().Be(expected);
    }

    [Fact]
    public async Task ACorrectionOfAFlash_AfterTheCeilingIsLowered_LeavesTheHeadlineAsSentOutOfTheSubject()
    {
        var id = await ReadyArticle(TlpLevel.Amber, "Partner-only headline");
        var flash = (await Flash(id, Edition.Team)).Send;
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Green);
        var corrections = _db.Corrections();

        var plan = await corrections.PlanAsync(new CorrectionRequest(flash.Id, false, [new CorrectedSection(1, id)], "Read it again."));
        var slip = await corrections.PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null, NameHeadline: true));

        flash.Subject.Should().Contain("Partner-only headline").And.EndWith("[TLP:AMBER]");
        plan.Subject.Should().NotContain("Partner-only headline").And.Contain("(security team)").And.EndWith("[TLP:GREEN]");
        slip.Subject.Should().NotContain("Partner-only headline").And.EndWith("[TLP:GREEN]");
    }

    [Fact]
    public async Task ASlipOfAFlash_LeavesTheDaysEdition_AndASlipOfTheEdition_WithdrawsTheDaysFlashesBeforeIt()
    {
        // Wednesday, Dec 9, 3:04 pm in the organization's time: the day's brief went this morning.
        using var db = new TestDb(time: new TestClock(new DateTimeOffset(2026, 12, 9, 20, 4, 0, TimeSpan.Zero)));
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var day = db.Clock.Today;
        await db.Settings().SaveRecipientsAsync(Edition.Public, "everyone@example.org");
        async Task<Guid> Ready(string title)
        {
            var id = await db.Articles().CreateAsync(title, "Vendor");
            var form = ArticleForm.From((await db.Articles().GetAsync(id))!);
            form.Bluf = "Read me.";
            form.Bullets = [new() { Text = title + " bullet" }];
            await db.Articles().SaveAsync(form);
            await db.Articles().SetStatusAsync(id, ArticleStatus.Ready);
            return id;
        }
        var morning = await Ready("Morning story");
        var brief = await db.Briefs().GetOrStartAsync(day);
        await db.Briefs().AddArticleAsync(brief.Id, morning);
        await db.Briefs().MarkPresentedAsync(brief.Id);
        var svc = db.Distribution();
        var edition = await svc.SendAsync(await svc.PlanAsync(day, Edition.Public));
        var first = await Ready("First flash");
        var second = await Ready("Second flash");
        var firstFlash = (await svc.SendFlashAsync(await svc.FlashPlanAsync(first, Edition.Public), Reason)).Send;
        await svc.SendFlashAsync(await svc.FlashPlanAsync(second, Edition.Public), Reason);
        var corrections = db.Corrections();

        await corrections.SendAsync(await corrections.PlanAsync(new CorrectionRequest(firstFlash.Id, true, [new CorrectedSection(1, first)], null)), acknowledgedNoRecall: true);

        (await svc.GetPublishedAsync(day))!.Id.Should().Be(edition.Id, "a flash's slip names one article: the edition stands");
        (await svc.PublishedFlashesAsync(day)).Select(f => f.FlashArticleId).Should().Equal(second);

        await corrections.SendAsync(await corrections.PlanAsync(new CorrectionRequest(edition.Id, true, [new CorrectedSection(1, morning)], null)), acknowledgedNoRecall: true);

        (await svc.GetPublishedAsync(day)).Should().BeNull();
        (await svc.PublishedFlashesAsync(day)).Should().BeEmpty("the edition's slip doesn't say which article slipped, so the day's flashes before it go too");
    }

    [Fact]
    public async Task APublishedFlashsImages_ReachReaders()
    {
        var id = await ReadyArticle();
        var flash = (await Flash(id, Edition.Public)).Send;
        await using var ctx = _db.Context();
        var image = await ctx.BriefSendImages.SingleAsync(i => i.SendId == flash.Id);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };

        (await _db.Screenshots().OpenAsync(image.FileId)).Should().NotBeNull();
    }

    // --- review fixes -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task TwoConfirmationsOfTheSameFlash_AtOnce_SendItOnce()
    {
        using var db = new TestDb(connectionPerContext: true);
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        await db.Settings().SaveRecipientsAsync(Edition.Team, "cti@example.org");
        var id = await db.Articles().CreateAsync("Edge VPN zero-day exploited", "Vendor");
        var form = ArticleForm.From((await db.Articles().GetAsync(id))!);
        form.Bluf = "Patch the edge VPN now.";
        form.Bullets = [new() { Text = "public bullet" }];
        await db.Articles().SaveAsync(form);
        await db.Articles().SetStatusAsync(id, ArticleStatus.Ready);
        var plan = await db.Distribution().FlashPlanAsync(id, Edition.Team);

        async Task<Exception?> Try()
        {
            try { await db.Distribution().SendFlashAsync(plan, Reason); return null; }
            catch (InvalidOperationException e) { return e; }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Try)));

        results.Count(r => r is null).Should().Be(1, "of confirmations made at once, only the first sends");
        db.Email.Sent.Should().ContainSingle();
        await using var ctx = db.Context();
        (await ctx.BriefSends.CountAsync(s => s.FlashArticleId == id)).Should().Be(1);
    }

    [Fact]
    public async Task ACorrectionOfAFlash_ThatAddsWords_WaitsForTheArticlesRequiredReview()
    {
        var id = await ReadyArticle();
        var flash = (await Flash(id, Edition.Team)).Send;
        var form = ArticleForm.From((await _db.Articles().GetAsync(id))!);
        form.Bullets[0].Text = "public bullet, corrected";
        await _db.Articles().SaveAsync(form);
        await new ReviewService(_db, _db.User, _db.Rotation(), _db.Clock, TimeProvider.System).SaveRuleAsync(ReviewRule.AmberOrThreats);

        var act = () => _db.Corrections().PlanAsync(new CorrectionRequest(flash.Id, false, [new CorrectedSection(1, id)], "The first bullet was wrong."));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Review is required*",
            "the flash's article isn't on its day's brief, so its own review is what's checked");
        (await _db.Corrections().PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null)))
            .Recipients.Should().NotBeEmpty("a slip adds no words, so it's never held");
    }

    [Fact]
    public async Task ACorrectionOfAFlash_CountsWhoIsOffTheList_AgainstTheUrgentListToo()
    {
        var id = await ReadyArticle();
        await _db.Settings().SaveUrgentRecipientsAsync(Edition.Public, "oncall@example.org");
        var flash = (await Flash(id, Edition.Public)).Send;
        var form = ArticleForm.From((await _db.Articles().GetAsync(id))!);
        form.Bullets[0].Text = "public bullet, corrected";
        await _db.Articles().SaveAsync(form);

        var plan = await _db.Corrections().PlanAsync(new CorrectionRequest(flash.Id, false, [new CorrectedSection(1, id)], "The first bullet was wrong."));

        (plan.NewOnList, plan.OffList).Should().Be((0, 0), "the on-call address is still on the urgent list");
    }

    [Fact]
    public async Task BothUrgentLists_AreSavedOrNeither_AndOneChangedByAnotherAdministratorIsntPutBack()
    {
        var settings = _db.Settings();
        var bad = () => settings.SaveUrgentRecipientsAsync("oncall@example.org", "not an address");
        await bad.Should().ThrowAsync<ArgumentException>();
        (await settings.GetUrgentRecipientsAsync(Edition.Team)).Should().BeEmpty("a bad company-wide list leaves the team's unsaved too");

        await settings.SaveUrgentRecipientsAsync("oncall@example.org", "leads@example.org", loaded: ("", ""));
        await settings.SaveUrgentRecipientsAsync(Edition.Team, "pager@example.org");   // another administrator, meanwhile
        var stale = () => settings.SaveUrgentRecipientsAsync("soc@example.org", "leads@example.org", loaded: ("oncall@example.org", "leads@example.org"));

        await stale.Should().ThrowAsync<StaleEditException>();
        (await settings.GetUrgentRecipientsAsync(Edition.Team)).Should().Equal("pager@example.org");
        await settings.SaveUrgentRecipientsAsync("oncall@example.org", "everyone-leads@example.org", loaded: ("oncall@example.org", "leads@example.org"));
        (await settings.GetUrgentRecipientsAsync(Edition.Team)).Should().Equal(["pager@example.org"], "only the list changed here is saved");
        (await settings.GetUrgentRecipientsAsync(Edition.Public)).Should().Equal("everyone-leads@example.org");
    }

    [Fact]
    public async Task TheSlipOfAFlash_NamesTheCompanyWideEditionsThatCarriedTheArticle_AndStayPublished()
    {
        var day = _db.SendDay;
        var id = await ReadyArticle();
        var brief = await _db.Briefs().GetOrStartAsync(day);
        await _db.Briefs().AddArticleAsync(brief.Id, id);
        await _db.Briefs().MarkPresentedAsync(brief.Id);
        var svc = _db.Distribution();
        await svc.SendAsync(await svc.PlanAsync(day, Edition.Public));
        var flash = (await Flash(id, Edition.Public)).Send;
        var team = (await Flash(id, Edition.Team)).Send;

        (await _db.Corrections().StartAsync(flash.Id)).AlsoPublishedOn.Should().Equal(day);
        (await _db.Corrections().StartAsync(team.Id)).AlsoPublishedOn.Should().BeNull("a team flash isn't published");
    }

    [Fact]
    public async Task AFlash_IsPostedAsBriefSent_WithItsArticle()
    {
        await _db.Webhooks().AddAsync("https://hooks.example.org/tide", [WebhookService.BriefSent]);
        var id = await ReadyArticle();
        await Flash(id, Edition.Team);

        await _db.Webhooks(new ShiftedClock(TimeSpan.FromMinutes(1))).DeliverDueAsync();

        var body = System.Text.Json.JsonDocument.Parse(_db.Posts.Posted.Single().Body).RootElement;
        var data = body.GetProperty("data");
        data.GetProperty("flash").GetBoolean().Should().BeTrue();
        data.GetProperty("articleId").GetGuid().Should().Be(id);
        data.GetProperty("url").GetString().Should().EndWith($"/articles/{id}", "a flash links to its article, as its email does");
        body.GetProperty("summary").GetString().Should().StartWith("A flash in the security team edition was sent on ");
    }

    [Fact]
    public async Task AFlashWithdrawnByATlpSlip_BeforeItsWebhookPost_IsNeverPosted_ButOneSentAfterTheSlipIs()
    {
        await _db.Webhooks().AddAsync("https://hooks.example.org/tide", [WebhookService.BriefSent]);
        var id = await ReadyArticle(title: "Ransomware hits Acme Corp payroll");
        var flash = (await Flash(id, Edition.Public)).Send;
        var later = new ShiftedClock(TimeSpan.FromMinutes(1));
        _db.Posts.Status = 503;
        await _db.Webhooks(later).DeliverDueAsync();   // the receiver is down
        _db.Posts.Posted.Clear();
        var corrections = _db.Corrections();
        await corrections.SendAsync(await corrections.PlanAsync(new CorrectionRequest(flash.Id, true, [new CorrectedSection(1, id)], null)), acknowledgedNoRecall: true);
        var again = (await Flash(id, Edition.Public)).Send;

        _db.Posts.Status = 200;
        var run = await _db.Webhooks(later).DeliverDueAsync();

        run.Failed.Should().BeEmpty();
        _db.Posts.Posted.Should().ContainSingle("the slip withdrew the first flash, headline and all")
            .Which.Headers["X-Tide-Event-Id"].Should().Be($"{WebhookService.BriefSent}:{again.Id}");
    }
}
