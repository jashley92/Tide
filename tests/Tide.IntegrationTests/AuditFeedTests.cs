using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Api;
using Tide.Application.History;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.4: a SIEM pulls the audit log since a point in time, paged, oldest first, without its values.</summary>
public class AuditFeedServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public AuditFeedServiceTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private AuditFeedService Feed() => new(_db, _db.User);

    [Fact]
    public async Task Pages_carry_on_where_they_stopped_even_through_rows_written_in_the_same_instant()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        await using (var ctx = _db.Context())
        {
            ctx.AuditLog.RemoveRange(ctx.AuditLog);
            for (var i = 0; i < 7; i++)
                ctx.AuditLog.Add(new AuditLogEntry
                {
                    AtUtc = i < 5 ? t0.AddSeconds(10) : t0.AddSeconds(10 + i), UserId = "S-1", UserName = "Ann", Action = "Modified",
                    EntityType = "Article", EntityKey = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ChangesJson = """{"Title":["secret before","secret after"],"Tlp":[1,2]}""",
                });
            ctx.AuditLog.Add(new AuditLogEntry { AtUtc = t0, UserId = "S-1", UserName = "Ann", Action = "Added", EntityType = "Article", EntityKey = "before" });
            await ctx.SaveChangesAsync();
        }

        var seen = new List<ApiAuditRow>();
        var page = await Feed().PageAsync(t0, null, 2);
        seen.AddRange(page.Rows);
        while (page.Next is { } next)
        {
            page = await Feed().PageAsync(default, next, 2);
            seen.AddRange(page.Rows);
        }

        seen.Select(r => r.RecordKey).Should().BeEquivalentTo(["0", "1", "2", "3", "4", "5", "6"], "every row after since, once, the one at since left out");
        seen.Select(r => r.AtUtc).Should().BeInAscendingOrder();
        seen[0].Fields.Should().Equal("Title", "Tlp");
        System.Text.Json.JsonSerializer.Serialize(seen).Should().NotContain("secret", "never a value");
        (await Feed().PageAsync(t0.AddSeconds(16), null, 2)).Rows.Should().BeEmpty();
        await FluentActions.Invoking(() => Feed().PageAsync(default, "not-a-cursor", 2)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task An_articles_CVE_or_technique_and_a_looked_up_indicator_are_not_in_the_record_key()
    {
        // Rows as the app writes them: a CVE and a technique put on an article, and downloads of a lookup and of a brief.
        var article = new Article { Title = "Restricted", Tlp = TlpLevel.Red };
        article.Cves.Add(new ArticleCve { CveId = "CVE-2026-4242" });
        article.Techniques.Add(new ArticleTechnique { TechniqueId = "T1566.001" });
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        await using (var ctx = _db.Context())
        {
            ctx.Articles.Add(article);
            await ctx.SaveChangesAsync();
        }
        var downloads = new DownloadAudit(_db, _db.User);
        await downloads.RecordAsync(new DownloadRecord("/exports/{scope}/{**key}", "lookup/ZXZpbC5leGFtcGxl", "lookup.csv", TlpLevel.Red, 10));
        await downloads.RecordAsync(new DownloadRecord("/exports/{scope}/{**key}", "Lookup/ZXZpbC5leGFtcGxl", "lookup.csv", TlpLevel.Red, 10));
        await downloads.RecordAsync(new DownloadRecord("/exports/{scope}/{**key}", "brief/2026-11-09", "brief.csv", TlpLevel.Red, 10));

        var rows = (await Feed().PageAsync(since, null, null)).Rows;

        rows.Single(r => r.RecordType == nameof(ArticleCve)).RecordKey.Should().Be(article.Id.ToString(), "the CVE is the article's content");
        rows.Single(r => r.RecordType == nameof(ArticleTechnique)).RecordKey.Should().Be(article.Id.ToString(), "so is the technique");
        rows.Where(r => r.RecordType == DownloadAudit.EntityType).Select(r => r.RecordKey)
            .Should().BeEquivalentTo(["lookup", "lookup", "brief/2026-11-09"], "a lookup's key is the indicator looked up");
        await using var stored = _db.Context();
        stored.AuditLog.Select(e => e.EntityKey).Should().Contain([$"{article.Id}/CVE-2026-4242", "lookup/ZXZpbC5leGFtcGxl"], "the audit log page still finds the record by them");
    }

    [Fact]
    public async Task Only_the_audit_permission_reads_it()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Manager };
        await FluentActions.Invoking(() => Feed().PageAsync(DateTimeOffset.UtcNow, null, 10)).Should().ThrowAsync<ForbiddenException>();
    }
}

public class AuditFeedHttpTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<HttpClient> Client(params string[] scopes)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var token = (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().IssueAsync("SIEM " + string.Join(",", scopes), scopes, TlpLevel.Green, 1)).Token;
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task A_token_with_audit_read_pulls_the_log_and_one_without_is_refused_as_a_security_event()
    {
        var siem = await Client(ApiScopes.AuditRead);
        var page = await siem.GetFromJsonAsync<ApiAuditPage>("/api/v1/audit?since=2000-01-01T00:00:00Z&limit=5");
        page!.Rows.Should().NotBeEmpty("issuing the tokens was audited");
        page.Rows.Should().HaveCountLessThanOrEqualTo(5);
        (await siem.GetAsync("/api/v1/audit")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await siem.GetAsync("/api/v1/audit?cursor=nope")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var other = await Client(ApiScopes.ActionsRead);
        (await other.GetAsync("/api/v1/audit?since=2000-01-01T00:00:00Z")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.SecurityEvents.Of(SecurityEventKind.AccessDenied).Should().Contain(e => e.What.Contains("audit:read"));
    }
}
