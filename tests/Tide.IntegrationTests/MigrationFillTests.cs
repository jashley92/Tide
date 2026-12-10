using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Tide.Application.Intake;
using Tide.Application.Search;
using Tide.Application.Indicators;
using Tide.Domain.Common;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Domain.Observables;
using Tide.Infrastructure.Persistence;

namespace Tide.IntegrationTests;

/// <summary>
/// Migrations that fill a new column from what's already there, run over real rows: the database is migrated, rows are
/// written, it's taken back to the migration before and brought forward again, as an upgrade from that release would.
/// Each provider runs its own migrations (TestDb's SQL Server database is made from the model, so it can't).
/// </summary>
public class MigrationFillTests
{
    private static readonly DateTimeOffset Decided = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ScreenshotAndOutcomeTimes_AreFilledFromTheAuditTrail(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var (legacy, current, send) = (new Article { Title = "Reviewed on alpha.9", AuthorId = "x", AuthorName = "X" },
            new Article { Title = "Reviewed since", AuthorId = "x", AuthorName = "X" },
            new BriefSend { Edition = Edition.Team, Status = SendStatus.Sent, Subject = "Daily brief", SentAtUtc = Decided, SentById = "x", SentByName = "X" });
        await using (var ctx = database.Context())
        {
            var brief = new Brief { BriefDate = new DateOnly(2026, 11, 2), AnalystName = "Robin" };
            (send.BriefId, send.BriefDate) = (brief.Id, brief.BriefDate);
            ctx.AddRange(brief, send, legacy, current);
            ctx.ArticleReviews.AddRange(
                new ArticleReview { ArticleId = legacy.Id, Status = ReviewStatus.Approved, DecidedAtUtc = Decided, ReviewedVersion = legacy.EditVersion },
                new ArticleReview { ArticleId = current.Id, Status = ReviewStatus.Approved, DecidedAtUtc = Decided, ReviewedVersion = Guid.NewGuid() });
            ctx.AuditLog.AddRange(
                Audit(nameof(BriefSend), "Modified", send.Id, Decided.AddMinutes(20), """{"Status":["Unknown","Sent"]}"""),
                Audit(nameof(BriefSend), "Modified", send.Id, Decided.AddMinutes(30), """{"Error":[null,"Checked"]}"""),
                Audit(nameof(ArticleScreenshot), "Added", Guid.NewGuid(), Decided.AddMinutes(5), $$"""{"ArticleId":[null,"{{legacy.Id}}"]}"""),
                Audit(nameof(ArticleScreenshot), "Deleted", Guid.NewGuid(), Decided.AddMinutes(40), $$"""{"ArticleId":["{{legacy.Id}}",null]}"""),
                Audit(nameof(ArticleScreenshot), "Added", Guid.NewGuid(), Decided.AddMinutes(50), $$"""{"ArticleId":[null,"{{current.Id}}"]}"""));
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ScreenshotAndOutcomeTimes");

        await using (var ctx = database.Context())
        {
            (await ctx.BriefSends.SingleAsync()).OutcomeAtUtc.Should().Be(Decided.AddMinutes(30), "its row's last change");
            var articles = await ctx.Articles.ToDictionaryAsync(a => a.Id);
            articles[legacy.Id].ScreenshotsChangedAtUtc.Should().Be(Decided.AddMinutes(40), "its last screenshot change");
            articles[current.Id].ScreenshotsChangedAtUtc.Should().BeNull("its review records the content version, which covers screenshots");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task BriefReopenAndNotSent_RecordsWhatAPresentedBriefsMeetingMarked(string provider)
    {
        using var database = new MigratedDatabase(provider);
        Article Made(string title, ArticleStatus status) => new() { Title = title, AuthorId = "x", AuthorName = "X", Status = status };
        var (earlier, fresh, carried, sentOnly) = (Made("Presented on Friday", ArticleStatus.Presented), Made("Presented on Monday", ArticleStatus.Presented),
            Made("Carried on", ArticleStatus.Ready), Made("On a sent brief", ArticleStatus.Presented));
        var friday = new Brief { BriefDate = new DateOnly(2026, 10, 23), AnalystName = "Robin", Status = BriefStatus.Sent };
        var monday = new Brief { BriefDate = new DateOnly(2026, 10, 26), AnalystName = "Robin", Status = BriefStatus.Presented };
        await using (var ctx = database.Context())
        {
            ctx.AddRange(earlier, fresh, carried, sentOnly, friday, monday);
            ctx.BriefItems.AddRange(
                new BriefItem { BriefId = friday.Id, ArticleId = earlier.Id }, new BriefItem { BriefId = friday.Id, ArticleId = sentOnly.Id },
                new BriefItem { BriefId = monday.Id, ArticleId = earlier.Id, SortOrder = 0 }, new BriefItem { BriefId = monday.Id, ArticleId = fresh.Id, SortOrder = 1 },
                new BriefItem { BriefId = monday.Id, ArticleId = carried.Id, SortOrder = 2 });
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("BriefReopenAndNotSent");

        await using (var ctx = database.Context())
        {
            var items = await ctx.BriefItems.AsNoTracking().ToListAsync();
            items.Single(i => i.BriefId == monday.Id && i.ArticleId == fresh.Id).StatusBeforeMeeting.Should().Be(ArticleStatus.Ready, "Monday's meeting presented it");
            items.Single(i => i.BriefId == monday.Id && i.ArticleId == earlier.Id).StatusBeforeMeeting.Should().BeNull("Friday's brief presented it first");
            items.Single(i => i.BriefId == monday.Id && i.ArticleId == carried.Id).StatusBeforeMeeting.Should().BeNull("it wasn't marked presented");
            items.Where(i => i.BriefId == friday.Id).Should().OnlyContain(i => i.StatusBeforeMeeting == null, "a sent brief can't be reopened");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task OutreachEmailsAndStackContacts_MovesVendorInquirysSlaTarget_AndItsActionsAreOutreachActions(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var team = new Team { Key = "network", Name = "Network" };
        var asked = new ActionItem { Number = 1, Title = "Ask the vendor", Kind = (ActionKind)6, Team = team };
        await using (var ctx = database.Context())
        {
            ctx.AddRange(team, asked);
            ctx.Settings.AddRange(
                new AppSetting { Key = "Actions:Sla:Kind:VendorInquiry", Value = "4", UpdatedAtUtc = Decided, UpdatedBy = "x" },
                new AppSetting { Key = "Actions:Sla:Kind:Block", Value = "1", UpdatedAtUtc = Decided, UpdatedBy = "x" });
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("OutreachEmailsAndStackContacts");

        await using (var ctx = database.Context())
        {
            (await ctx.Settings.AsNoTracking().OrderBy(s => s.Key).Select(s => s.Key + "=" + s.Value).ToListAsync())
                .Should().Equal("Actions:Sla:Kind:Block=1", "Actions:Sla:Kind:Outreach=4");
            (await ctx.Actions.AsNoTracking().SingleAsync()).Kind.Should().Be(ActionKind.Outreach, "the kind is stored as its number");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task WebhookCeiling_GivesExistingHooksTheTeamEditionsCeiling_ToReview(string provider)
    {
        // A team edition an administrator lowered to AMBER, and one left at the default (AMBER+STRICT).
        foreach (var (saved, expected) in new (string?, TlpLevel)[] { ("Amber", TlpLevel.Amber), (null, TlpLevel.AmberStrict) })
        {
            using var database = new MigratedDatabase(provider);
            await using (var ctx = database.Context())
            {
                ctx.Webhooks.Add(new Webhook { Url = "https://xsoar.example.org/hooks/tide", Events = "action.raised", Secret = "x" });
                if (saved is not null) ctx.Settings.Add(new AppSetting { Key = "Distribution:TeamMaxTlp", Value = saved, UpdatedAtUtc = Decided, UpdatedBy = "x" });
                await ctx.SaveChangesAsync();
            }

            database.UpgradeAgainFrom("WebhookCeiling");

            await using (var ctx = database.Context())
                (await ctx.Webhooks.AsNoTracking().SingleAsync()).Should().Match<Webhook>(w =>
                    w.MaxTlp == expected && w.CeilingCarriedOver && !w.SkipAboveCeiling && w.Format == WebhookFormat.Json && w.Teams == null,
                    $"saved as {saved ?? "nothing"}, nothing changes on upgrade");
        }
    }

    private static AuditLogEntry Audit(string type, string action, Guid key, DateTimeOffset at, string changes) => new()
    {
        AtUtc = at, UserId = "x", UserName = "X", Action = action, EntityType = type, EntityKey = key.ToString(), ChangesJson = changes,
    };

    // The same, by someone named.
    private static AuditLogEntry By(string name, AuditLogEntry e)
    {
        e.UserName = name;
        return e;
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task HandoffsTrackingAndExternalTeams_GivesExistingTeamsTheReminderDefaults_AndLeavesThemInternalWithNoLimit(string provider)
    {
        using var database = new MigratedDatabase(provider);
        await using (var ctx = database.Context())
        {
            ctx.Teams.Add(new Team { Key = "network-engineering", Name = "Network Engineering" });
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("HandoffsTrackingAndExternalTeams");

        await using (var ctx = database.Context())
        {
            var team = await ctx.Teams.SingleAsync();
            (team.IsExternal, team.ActiveLimit, team.LimitMode).Should().Be((false, (int?)null, ActiveLimitMode.Show));
            (team.RemindersOn, team.RemindBeforeDays, team.RemindOverdueEveryDays).Should().Be((true, 2, (int?)3));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task EscalationLadder_LeavesExistingTeamsWithNoContact_AndExistingActionsNotEscalated(string provider)
    {
        using var database = new MigratedDatabase(provider);
        await using (var ctx = database.Context())
        {
            var team = new Team { Key = "network-engineering", Name = "Network Engineering", IsExternal = true, ContactEmail = "network@example.org" };
            ctx.Teams.Add(team);
            ctx.Actions.Add(new ActionItem { Number = 7, Title = "Block the domains", TeamId = team.Id, DueDate = new DateOnly(2026, 11, 2) });
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("EscalationLadder");

        await using (var ctx = database.Context())
        {
            var team = await ctx.Teams.SingleAsync();
            (team.EscalationName, team.EscalationEmail, team.ContactEmail).Should().Be(((string?)null, (string?)null, "network@example.org"));
            (await ctx.Actions.SingleAsync()).Should().Match<ActionItem>(a => a.EscalatedForDue == null && a.EscalatedAtUtc == null && !a.IsEscalated,
                "nothing is escalated until the ladder, turned on, says so");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task PlaybooksTeamLibrary_TurnsActiveIntoRetired_AndNamesWhoMadeAndChangedEach(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var starter = new Playbook { Name = "IOC sweep", CreatedBy = "system", CreatedAtUtc = Decided };
        var admins = new Playbook { Name = "Old sweep", CreatedBy = "S-1-ADA", CreatedAtUtc = Decided, ModifiedAtUtc = Decided.AddHours(1), IsRetired = true };
        await using (var ctx = database.Context())
        {
            ctx.Playbooks.AddRange(starter, admins);
            ctx.AuditLog.AddRange(
                By("Ada Admin", Audit(nameof(Playbook), "Added", admins.Id, Decided, "{}")),
                By("Bo", Audit(nameof(Playbook), "Modified", admins.Id, Decided.AddMinutes(30), "{}")),
                By("Cy", Audit(nameof(Playbook), "Modified", admins.Id, Decided.AddHours(1), "{}")));
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("PlaybooksTeamLibrary");

        await using (var ctx = database.Context())
        {
            var all = await ctx.Playbooks.ToDictionaryAsync(p => p.Id);
            (all[starter.Id].IsRetired, all[starter.Id].CreatedByName, all[starter.Id].ModifiedByName).Should().Be((false, "TIDE", (string?)null), "the starters are TIDE's");
            (all[admins.Id].IsRetired, all[admins.Id].CreatedByName, all[admins.Id].ModifiedByName).Should().Be((true, "Ada Admin", "Cy"),
                "an inactive one is retired, named from the audit trail: who added it, and who changed it last");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ActionOriginalDueDate_StartsFromTheDateEachActionHas(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var team = new Team { Key = "fill", Name = "Fill" };
        var dated = new ActionItem { Number = 1, Title = "Dated", Team = team, DueDate = new DateOnly(2026, 11, 2) };
        dated.DueDate = new DateOnly(2026, 11, 20);   // moved before the upgrade: the move isn't on record then
        var undated = new ActionItem { Number = 2, Title = "Undated", Team = team };
        await using (var ctx = database.Context())
        {
            ctx.AddRange(team, dated, undated);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ActionOriginalDueDate");

        await using (var ctx = database.Context())
        {
            var all = await ctx.Actions.IgnoreQueryFilters([ActionItem.DeletedFilter]).ToDictionaryAsync(a => a.Number);
            (all[1].DueDate, all[1].OriginalDueDate, all[1].DueDateMoves).Should().Be((new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 20), 0),
                "an action from before starts from the date it has, with no moves counted");
            (all[2].DueDate, all[2].OriginalDueDate, all[2].DueDateMoves).Should().Be(((DateOnly?)null, (DateOnly?)null, 0));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ActionStatusTimes_AreFilledFromWhatWasRecorded(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var team = new Team { Key = "fill-team", Name = "Fill team" };
        var number = 0;
        ActionItem Made(ActionStatus status, int createdDaysAgo) => new()
        {
            Number = ++number, Title = $"Fill {number}", TeamId = team.Id, Status = status, CreatedAtUtc = Decided.AddDays(-createdDaysAgo),
        };
        var (never, moved, updated, taken, closed, misled) = (Made(ActionStatus.Open, 9), Made(ActionStatus.InProgress, 9), Made(ActionStatus.Blocked, 9),
            Made(ActionStatus.InProgress, 9), Made(ActionStatus.Done, 9), Made(ActionStatus.Blocked, 9));
        closed.ClosedAtUtc = Decided.AddDays(-1);
        ActionEvent Line(ActionItem a, int daysAgo, string text) => new() { ActionId = a.Id, AtUtc = Decided.AddDays(-daysAgo), ByName = "X", Text = text };
        await using (var ctx = database.Context())
        {
            ctx.Add(team);
            ctx.AddRange(never, moved, updated, taken, closed, misled);
            ctx.ActionEvents.AddRange(
                Line(never, 8, "Raised from the brief."),
                Line(moved, 7, "Status: Open → Blocked."), Line(moved, 5, "Status: Blocked → In progress."), Line(moved, 2, "Changed priority: P3 → P2."),
                Line(updated, 4, "Update from Network: waiting on the vendor. Status: In progress → Blocked."),
                Line(taken, 3, "Took it on and started it."),
                Line(closed, 6, "Status: Open → In progress."),
                // A person's words that only look like a move don't count.
                Line(misled, 2, "Deleted the checklist item \"Status: Open → Blocked\"."));
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ActionStatusChangedAt");

        await using (var ctx = database.Context())
        {
            var at = await ctx.Actions.ToDictionaryAsync(a => a.Id, a => a.StatusChangedAtUtc);
            at[never.Id].Should().Be(Decided.AddDays(-9), "never moved: since it was raised");
            at[moved.Id].Should().Be(Decided.AddDays(-5), "its last move into the status it has");
            at[updated.Id].Should().Be(Decided.AddDays(-4), "a team's update that moved it");
            at[taken.Id].Should().Be(Decided.AddDays(-3), "taking it on started it");
            at[closed.Id].Should().Be(Decided.AddDays(-1), "when it was closed");
            at[misled.Id].Should().Be(Decided.AddDays(-9), "no move was recorded, so since it was raised");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task WhyItMattersKept_LeavesEveryArticleUnkept_AndKeepsWhatIsKept(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var threat = new Article
        {
            Title = "Written before", AuthorId = "x", AuthorName = "X", Classification = Classification.Threat,
            WhyItMatters = "We run two of these.", WhyItMattersTlp = TlpLevel.Clear,
        };
        await using (var ctx = database.Context())
        {
            ctx.Add(threat);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("WhyItMattersKept");

        await using (var ctx = database.Context())
        {
            var a = await ctx.Articles.SingleAsync();
            (a.WhyItMattersKeptTlp, a.WhyItMattersKeptHash, a.WhyItMattersKeptById, a.WhyItMattersKeptByName, a.WhyItMattersKeptAtUtc)
                .Should().Be(((TlpLevel?)null, (string?)null, (string?)null, (string?)null, (DateTimeOffset?)null), "nothing was kept before");
            Tide.Application.Articles.ArticleChecks.WhyReachesCompany(a, TlpLevel.Green).Should().NotBeNull("so its warning still shows");
            a.KeepWhyItMatters("dev:robin", "Robin", Decided);
            await ctx.SaveChangesAsync();
        }
        await using (var ctx = database.Context())
        {
            var a = await ctx.Articles.SingleAsync();
            (a.WhyItMattersKeptTlp, a.WhyItMattersKeptById, a.WhyItMattersKeptByName, a.WhyItMattersKeptAtUtc, a.WhyItMattersKept)
                .Should().Be(((TlpLevel?)TlpLevel.Clear, "dev:robin", "Robin", (DateTimeOffset?)Decided, true));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task UrlHashes_AreFilledABatchAtATime_CarryingOnAfterARestart_WithoutTouchingTheArticles(string provider)
    {
        using var database = new MigratedDatabase(provider);
        await using (var ctx = database.Context())
            (await UrlHashFill.DoneAsync(ctx)).Should().BeTrue("a database migrated with no address in it has nothing to fill");
        var urls = new[]
        {
            "https://news.example/vpn?utm_source=mail", "HTTPS://News.Example/vpn/", "https://news.example/VPN", "http://other.example:8080/a?b=2&a=1",
            "https://third.example/x#part", "ftp://files.example/x", "not an address", null,
        };
        var articles = urls.Select((u, i) => new Article { Title = "Article " + i, SourceUrl = u, AuthorId = "x", AuthorName = "X", ModifiedAtUtc = Decided }).ToList();
        var links = new[] { "https://linked.example/a/?fbclid=1", "https://linked.example/b", "mailto:someone@example.com" }
            .Select(u => new ArticleLink { ArticleId = articles[0].Id, Url = u, Title = u, AddedAtUtc = Decided, AddedByName = "X" }).ToList();
        await using (var ctx = database.Context())
        {
            ctx.Articles.AddRange(articles);
            ctx.ArticleLinks.AddRange(links);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ArticleUrlHashes");

        // The columns as stored, not entities (whose setters would hash the address again).
        async Task<(Dictionary<Guid, string?> Articles, Dictionary<Guid, string?> Links)> Stored()
        {
            await using var ctx = database.Context();
            return (await ctx.Articles.ToDictionaryAsync(a => a.Id, a => a.SourceUrlHash), await ctx.ArticleLinks.ToDictionaryAsync(l => l.Id, l => l.UrlHash));
        }
        var before = await Stored();
        before.Articles.Values.Concat(before.Links.Values).Should().AllSatisfy(h => h.Should().BeNull(), "the rows were saved before the hash was kept");
        await using (var ctx = database.Context())
        {
            (await UrlHashFill.DoneAsync(ctx)).Should().BeFalse("an upgraded database with addresses has them to fill");
            // The setting as the app reads it: the migration writes the time as each provider stores one (UTC ticks on SQLite).
            var pending = await ctx.Settings.AsNoTracking().SingleAsync(s => s.Key == UrlHashFill.PendingKey);
            (pending.Value, pending.UpdatedBy).Should().Be(("1", "system"));
            pending.UpdatedAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
            pending.UpdatedAtUtc.Offset.Should().Be(TimeSpan.Zero);
            var first = new UrlHashProgress();
            (await UrlHashFill.FillAsync(ctx, first, batches: 2, batch: 2)).Should().BeFalse();
            first.Filled.Should().BeInRange(2, 4, "two batches of two, less any without a canonical address");
            (await UrlHashFill.LeftAsync(ctx, first)).Should().Be(7 + 3 - 4, "ten addresses to read, four read");
        }

        // A restart (or the lease moving to another process) starts with nothing in memory, and carries on from the rows.
        var filled = (await Stored()).Articles.Values.Count(h => h is not null);
        var again = new UrlHashProgress();
        await using (var ctx = database.Context())
        {
            while (!await UrlHashFill.FillAsync(ctx, again, batches: 1, batch: 2)) { }
            (await UrlHashFill.DoneAsync(ctx)).Should().BeTrue("the pending setting is deleted once none is left");
        }
        again.Filled.Should().Be(5 + 2 - filled, "only what the first run didn't fill");

        var after = await Stored();
        after.Articles.Should().Equal(articles.ToDictionary(a => a.Id, a => UrlCanonicalizer.HashOf(a.SourceUrl)));
        after.Links.Should().Equal(links.ToDictionary(l => l.Id, l => UrlCanonicalizer.HashOf(l.Url)));
        articles.Take(2).Select(a => after.Articles[a.Id]).Should().AllBe(UrlCanonicalizer.Hash("https://news.example/vpn"), "a tracking tag, a trailing slash and a host's case aside");
        after.Articles[articles[2].Id].Should().NotBe(after.Articles[articles[0].Id], "a path's case is part of the address");
        await using (var ctx = database.Context())
        {
            var stamps = await ctx.Articles.ToDictionaryAsync(a => a.Id, a => (a.EditVersion, a.ModifiedAtUtc));
            stamps.Should().Equal(articles.ToDictionary(a => a.Id, a => (a.EditVersion, (DateTimeOffset?)Decided)), "filling a hash isn't an edit");
            var done = new UrlHashProgress();
            (await UrlHashFill.FillAsync(ctx, done, batches: 1)).Should().BeTrue();
            done.Filled.Should().Be(0, "once it is done, nothing is read again");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task DetectionRuleCaller_IsFilledFromEachPushedRulesId_AsTheAppReadsIt(string provider)
    {
        using var database = new MigratedDatabase(provider);
        DetectionRule Rule(DetectionSource source, string id) => new() { Source = source, ExternalId = id, Name = id, LastSeenAtUtc = Decided };
        var rules = new[]
        {
            Rule(DetectionSource.Api, "api:splunk sync\u001F1001"), Rule(DetectionSource.Api, "s-1-5-21-test-7\u001Fx\u001Fy"),
            Rule(DetectionSource.Api, "old-1"), Rule(DetectionSource.Api, "\u001Fno caller"), Rule(DetectionSource.Csv, "csv\u001Fr1"),
            Rule(DetectionSource.Sigma, "sigma-1"), Rule(DetectionSource.Api, "api:sécurité 🚨 sync\u001F42"),
        };
        await using (var ctx = database.Context())
        {
            ctx.DetectionRules.AddRange(rules);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("DetectionRuleCaller");

        await using (var ctx = database.Context())
        {
            // The columns as stored, not an entity (whose setters would read the caller again).
            var stored = (await ctx.DetectionRules.Select(r => new { r.ExternalId, r.Caller }).ToListAsync()).ToDictionary(r => r.ExternalId, r => r.Caller);
            stored.Should().Equal(rules.ToDictionary(r => r.ExternalId, r => DetectionRule.CallerOf(r.Source, r.ExternalId)));
            stored["api:splunk sync\u001F1001"].Should().Be("api:splunk sync");
            stored["s-1-5-21-test-7\u001Fx\u001Fy"].Should().Be("s-1-5-21-test-7", "up to the first mark");
            stored["api:sécurité 🚨 sync\u001F42"].Should().Be("api:sécurité 🚨 sync", "an accent and an emoji are counted as the app counts them");
            stored.Where(s => s.Value is not null).Should().HaveCount(3,"an imported rule, and a push from before callers were kept, has none");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task IndicatorKeys_AreFilledForTheRowsAlreadyThere_ADeletedActionsToo(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var article = new Article { Title = "Keyed after the upgrade", AuthorId = "x", AuthorName = "X" };
        var team = new Team { Key = "cyber-defense", Name = "Cyber Defense" };
        var gone = new ActionItem { Number = 1, Title = "A deleted sweep", Kind = ActionKind.IocSweep, Team = team, DeletedAtUtc = Decided };
        var longUrl = "https://Evil.example.net/" + new string('x', 1950);
        await using (var ctx = database.Context())
        {
            ctx.AddRange(article, team, gone);
            ctx.ArticleIndicators.AddRange(
                new ArticleIndicator { ArticleId = article.Id, Type = IndicatorType.Domain, Value = "Mail.Evil.example.net" },
                new ArticleIndicator { ArticleId = article.Id, Type = IndicatorType.Url, Value = longUrl },
                new ArticleIndicator { ArticleId = article.Id, Type = IndicatorType.FileHash, Value = "d41d8cd98f00b204e9800998ecf8427e" });
            ctx.ActionIndicators.Add(new ActionIndicator { ActionId = gone.Id, Type = IndicatorType.IpAddress, Value = "198.51.100.7", AddedByName = "X" });
            await ctx.SaveChangesAsync();
        }
        await using (var ctx = database.Context()) (await IndicatorKeyFill.DoneAsync(ctx)).Should().BeTrue("rows saved since are keyed as they're saved");

        database.UpgradeAgainFrom("IndicatorKeys");

        await using (var ctx = database.Context())
        {
            (await ctx.ArticleIndicators.AsNoTracking().CountAsync(i => i.ValueKey == null && i.HostRev == null)).Should().Be(3, "the upgrade adds the keys empty");
            (await IndicatorKeyFill.LeftAsync(ctx)).Should().Be(4, "a deleted action's indicator is keyed too: it may be restored");
            while (!(await IndicatorKeyFill.FillAsync(ctx, batches: 1, batch: 2)).Done) { }
        }
        await using (var ctx = database.Context())
        {
            (await ctx.ArticleIndicators.AsNoTracking().OrderBy(i => i.Type).Select(i => new { i.Type, i.ValueKey, i.HostRev }).ToListAsync())
                .Select(i => (i.Type, i.ValueKey, i.HostRev)).Should().BeEquivalentTo(new (IndicatorType, string?, string?)[]
                {
                    (IndicatorType.Domain, IndicatorKey.ValueOf("mail.evil.example.net"), "net.example.evil.mail"),
                    (IndicatorType.Url, IndicatorKey.ValueOf(longUrl.ToLowerInvariant()), "net.example.evil"),
                    (IndicatorType.FileHash, IndicatorKey.ValueOf("d41d8cd98f00b204e9800998ecf8427e"), null),
                });
            (await ctx.ActionIndicators.IgnoreQueryFilters([ActionItem.DeletedFilter]).AsNoTracking().SingleAsync()).ValueKey.Should().Be(IndicatorKey.ValueOf("198.51.100.7"));
            (await IndicatorKeyFill.DoneAsync(ctx)).Should().BeTrue();
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ArticleWriter_IsFilledWithTheAuthor_SinceTheArticleWasStarted(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var (draft, presented) = (new Article { Title = "Half-written", AuthorId = "dev:pat", AuthorName = "Pat", CreatedAtUtc = Decided },
            new Article { Title = "Presented last week", AuthorId = "dev:sam", AuthorName = "Sam", Status = ArticleStatus.Presented, CreatedAtUtc = Decided.AddDays(-7) });
        await using (var ctx = database.Context())
        {
            ctx.Articles.AddRange(draft, presented);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ArticleWriter");

        await using (var ctx = database.Context())
        {
            var stored = await ctx.Articles.ToDictionaryAsync(a => a.Id);
            (stored[draft.Id].WriterId, stored[draft.Id].WriterName, stored[draft.Id].WriterSinceUtc, stored[draft.Id].HandoffNote)
                .Should().Be(("dev:pat", "Pat", (DateTimeOffset?)stored[draft.Id].CreatedAtUtc, (string?)null), "the author has been writing it since it was started");
            (stored[presented.Id].WriterId, stored[presented.Id].WriterName).Should().Be(("dev:sam", "Sam"));
            stored.Values.Should().OnlyContain(a => a.CurrentWriterId == a.AuthorId && a.AuthorId != "");
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ArticleSearch_GivesEveryArticleAlreadyThereAMarkedRow_ThatTheRebuildFills(string provider)
    {
        using var database = new MigratedDatabase(provider);
        var (one, two) = (new Article { Title = "Ransomware at a vendor", AuthorId = "x", AuthorName = "X" },
            new Article { Title = "Edge appliances", Bluf = "Patched.", AuthorId = "x", AuthorName = "X" });
        await using (var ctx = database.Context())
        {
            ctx.Articles.AddRange(one, two);
            await ctx.SaveChangesAsync();
        }

        database.UpgradeAgainFrom("ArticleSearch");

        await using (var ctx = database.Context())
        {
            (await ctx.ArticleSearch.AsNoTracking().OrderBy(r => r.ArticleId).Select(r => new { r.ArticleId, r.Dirty, r.Text }).ToListAsync())
                .Should().BeEquivalentTo(new[] { one.Id, two.Id }.Select(id => new { ArticleId = id, Dirty = true, Text = "" }));
            (await ArticleSearchIndex.RebuildAsync(ctx)).Should().Be(2);
        }
        await using (var ctx = database.Context())
        {
            (await ArticleSearchIndex.LeftAsync(ctx)).Should().Be(0);
            (await ctx.ArticleSearch.AsNoTracking().SingleAsync(r => r.ArticleId == two.Id)).Text.Should().Be("Edge appliances" + ArticleSearchRow.Separator + "Patched.");
        }
    }

    // A database on one provider, migrated as the app migrates its own, and dropped afterwards.
    private sealed class MigratedDatabase : IDisposable
    {
        private readonly SqliteConnection? _connection;
        private readonly DbContextOptions<AppDbContext> _options;

        public MigratedDatabase(string provider)
        {
            var b = new DbContextOptionsBuilder<AppDbContext>();
            if (provider == TestDb.SqlServer)
                b.UseSqlServer(SqlServerFactAttribute.NewDatabase(), sql => sql.MigrationsAssembly(AppDbContextFactory.SqlServerMigrationsAssembly));
            else
            {
                _connection = new SqliteConnection("Data Source=:memory:");
                _connection.Open();
                b.UseSqlite(_connection);
            }
            _options = b.Options;
            using var db = Context();
            db.Database.Migrate();
        }

        public AppDbContext Context() => new(_options);

        /// <summary>Takes the database back to the migration before <paramref name="name"/>, then up to the latest again.</summary>
        public void UpgradeAgainFrom(string name)
        {
            using var db = Context();
            var all = db.Database.GetMigrations().ToList();
            var at = all.FindIndex(m => m.EndsWith("_" + name, StringComparison.Ordinal));
            at.Should().BePositive($"{name} is a migration with one before it");
            var migrator = db.GetService<IMigrator>();
            migrator.Migrate(all[at - 1]);
            migrator.Migrate();
        }

        public void Dispose()
        {
            if (_connection is not null) _connection.Dispose();
            else
            {
                using var db = Context();
                db.Database.EnsureDeleted();
            }
        }
    }
}
