using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Admin;
using Tide.Application.Api;
using Tide.Application.Security;
using Tide.Domain.Enums;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.3: what writes a security event, with who, what and when, and never an article's content.</summary>
public class SecurityEventServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public SecurityEventServiceTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Issuing_and_revoking_a_token_are_events_naming_it_by_its_hint_never_the_token()
    {
        var issued = await _db.ApiTokens().IssueAsync("XSOAR playbooks", [ApiScopes.ActionsRead], TlpLevel.Green, 30);
        await _db.ApiTokens().RevokeAsync(issued.Id);
        await _db.ApiTokens().RevokeAsync(issued.Id);

        var made = _db.SecurityEventSink.Of(SecurityEventKind.TokenIssued).Single();
        made.What.Should().Contain("\"XSOAR playbooks\" (····" + issued.Token[^4..] + ")").And.Contain("actions:read").And.NotContain(issued.Token);
        made.Who.Should().Contain(_db.User.UserId);
        _db.SecurityEventSink.Of(SecurityEventKind.TokenRevoked).Should().ContainSingle("revoking it again changes nothing");
    }

    [Fact]
    public async Task A_role_mapping_and_an_edition_ceiling_changed_are_events_whichever_path_saved_them()
    {
        var roles = new RoleMappingService(_db, _db.User, new CountingRoleDirectory());
        await roles.AddAsync(@"CONTOSO\SOC Leads", AppRole.Viewer);
        var id = (await roles.ListAsync()).Single(m => m.AdGroup == @"CONTOSO\SOC Leads").Id;
        await roles.RemoveAsync(id);
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Red);

        _db.SecurityEventSink.Of(SecurityEventKind.RoleMappingChanged).Select(e => e.What).Should().Equal(
            @"The AD group CONTOSO\SOC Leads was given the role Viewer.", @"The AD group CONTOSO\SOC Leads lost the role Viewer.");
        _db.SecurityEventSink.Of(SecurityEventKind.CeilingChanged).Select(e => e.What).Should().Contain(w => w.Contains("Distribution:TeamMaxTlp") && w.Contains("Red"));
    }

    [Fact]
    public void Diagnostics_says_whether_events_reach_the_Windows_event_log()
    {
        SystemDiagnostics.SecurityEventCheck("TIDE", registered: true, windows: true).Level.Should().Be(CheckLevel.Ok);
        var missing = SystemDiagnostics.SecurityEventCheck("TIDE", registered: false, windows: true);
        missing.Level.Should().Be(CheckLevel.Attention);
        missing.Detail.Should().Contain("New-EventLog -LogName Application -Source TIDE");
        SystemDiagnostics.SecurityEventCheck("TIDE", registered: false, windows: true, development: true).Level.Should().Be(CheckLevel.Info);
        SystemDiagnostics.SecurityEventCheck("", registered: false, windows: true).Level.Should().Be(CheckLevel.Info);
    }
}

/// <summary>Roadmap 22.3 through the app: refusals at the API and the circuit, and downloads.</summary>
public class SecurityEventHttpTests(TideApp app) : IClassFixture<TideApp>
{
    private HttpClient Client(string? token)
    {
        var client = app.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task A_bad_token_a_missing_scope_and_a_foreign_circuit_origin_are_each_an_event()
    {
        var hint = "q" + Guid.NewGuid().ToString("N")[..3];
        (await Client("tide_pat_not-a-real-token-" + hint).GetAsync("/api/v1/actions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        app.SecurityEvents.Of(SecurityEventKind.TokenSignInFailed).Should().Contain(e => e.What.Contains("····" + hint) && e.What.Contains("/api/v1/actions"));

        string token;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            token = (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().IssueAsync("Events probe", [ApiScopes.ActionsRead], TlpLevel.Green, 1)).Token;
        app.SecurityEvents.Of(SecurityEventKind.TokenIssued).Should().Contain(e => e.What.Contains("Events probe"));
        (await Client(token).GetAsync("/api/v1/metrics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.SecurityEvents.Of(SecurityEventKind.AccessDenied).Should().Contain(e => e.Who == "Events probe" && e.What.Contains("metrics:read"));

        var evil = new HttpRequestMessage(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1");
        evil.Headers.TryAddWithoutValidation("Origin", "https://evil-" + hint + ".example");
        (await app.CreateClient().SendAsync(evil)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.SecurityEvents.Of(SecurityEventKind.CircuitOriginRefused).Should().Contain(e => e.What.Contains("evil-" + hint));
    }

    [Fact]
    // A file download (7308) is ActionFilesTests' A_file_downloaded_from_the_page_or_the_API_is_a_security_event_….
    public async Task An_export_above_GREEN_is_an_event_and_an_export_at_GREEN_isnt()
    {
        Guid article;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            article = await scope.ServiceProvider.GetRequiredService<Tide.Application.Articles.ArticleService>().CreateAsync("Security event export", "Vendor", null, TlpLevel.Amber);

        (await app.CreateClient().GetAsync($"/exports/article/{article}?tlp=green")).StatusCode.Should().Be(HttpStatusCode.OK);
        app.SecurityEvents.Of(SecurityEventKind.ExportAboveGreen).Should().NotContain(e => e.What.Contains(article.ToString()), "the access log has an export at GREEN");
        (await app.CreateClient().GetAsync($"/exports/article/{article}?tlp=amber")).StatusCode.Should().Be(HttpStatusCode.OK);
        app.SecurityEvents.Of(SecurityEventKind.ExportAboveGreen).Should().ContainSingle(e => e.What.Contains(article.ToString()))
            .Which.What.Should().Contain("TLP:AMBER").And.NotContain("security-event-export", "never the article's content");
    }
}
