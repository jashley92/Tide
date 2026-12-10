using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Api;
using Tide.Application.Security;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.6: a token held to some addresses and some teams.</summary>
public class TokenLimitTests : IDisposable
{
    private readonly TestDb _db = new();

    public TokenLimitTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("10.20.0.0/16", "10.20.3.4", true)]
    [InlineData("10.20.0.0/16", "10.21.0.1", false)]
    [InlineData("192.0.2.7", "192.0.2.7", true)]
    [InlineData("192.0.2.7", "::ffff:192.0.2.7", true)]
    [InlineData("192.0.2.7, 2001:db8::/32", "2001:db8::5", true)]
    [InlineData("", "203.0.113.9", true)]
    [InlineData("192.0.2.7", null, false)]
    public void An_address_is_allowed_only_from_the_tokens_list(string allowed, string? from, bool ok) =>
        TokenLimits.Allows(TokenLimits.Addresses(allowed), from is null ? null : IPAddress.Parse(from)).Should().Be(ok);

    [Fact]
    public async Task Addresses_are_checked_when_issued_and_carried_when_renewed()
    {
        await FluentActions.Invoking(() => _db.ApiTokens().IssueAsync("x", [ApiScopes.ActionsRead], TlpLevel.Green, 1, addresses: "10.0.0.0/8 not-an-ip"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*not-an-ip*");
        var issued = await _db.ApiTokens().IssueAsync("Ticket queue", [ApiScopes.ActionsRead], TlpLevel.Green, 10, addresses: "10.0.0.0/8,192.0.2.7");
        await _db.ApiTokens().RenewAsync(issued.Id);
        (await _db.ApiTokens().ListAsync()).Should().HaveCount(2).And.OnlyContain(r => r.Addresses.SequenceEqual(new[] { "10.0.0.0/8", "192.0.2.7/32" }));
        (await _db.ApiTokens().AuthenticateAsync(issued.Token, IPAddress.Parse("10.1.2.3")))!.Addresses.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_call_from_an_address_the_token_may_not_use_isnt_counted_as_a_use()
    {
        var issued = await _db.ApiTokens().IssueAsync("Fenced queue", [ApiScopes.ActionsRead], TlpLevel.Green, 10, addresses: "192.0.2.7");

        (await _db.ApiTokens().AuthenticateAsync(issued.Token, IPAddress.Parse("203.0.113.9")))!.WrongAddress.Should().BeTrue();
        (await _db.ApiTokens().ListAsync()).Single().Should().Match<ApiTokenRow>(r => r.Calls == 0 && r.LastUsedAtUtc == null);

        (await _db.ApiTokens().AuthenticateAsync(issued.Token, IPAddress.Parse("192.0.2.7")))!.WrongAddress.Should().BeFalse();
        (await _db.ApiTokens().ListAsync()).Single().Should().Match<ApiTokenRow>(r => r.Calls == 1 && r.LastUsedAtUtc != null);
    }

    [Fact]
    public async Task Renewing_drops_a_team_removed_since_and_refuses_when_every_team_is_gone()
    {
        var network = await _db.Teams().AddAsync("Network", null, null);
        var identity = await _db.Teams().AddAsync("Identity", null, null);
        var both = await _db.ApiTokens().IssueAsync("Two queues", [ApiScopes.ActionsWrite], TlpLevel.Green, 10, teams: [network, identity]);
        var one = await _db.ApiTokens().IssueAsync("Identity queue", [ApiScopes.ActionsWrite], TlpLevel.Green, 10, teams: [identity]);
        await _db.Teams().SetRetiredAsync(identity, true); // no actions, so it's removed

        var renewed = await _db.ApiTokens().RenewAsync(both.Id);
        renewed.DroppedTeams.Should().Be(1);
        (await _db.ApiTokens().AuthenticateAsync(renewed.Token))!.Teams.Should().Equal(network);
        await FluentActions.Invoking(() => _db.ApiTokens().RenewAsync(one.Id)).Should().ThrowAsync<ArgumentException>().WithMessage("*issue a new token*");
    }

    [Fact]
    public async Task A_token_held_to_one_team_cant_change_another_teams_action()
    {
        var network = await _db.Teams().AddAsync("Network", null, null);
        var identity = await _db.Teams().AddAsync("Identity", null, null);
        var theirs = await _db.Actions().CreateAsync(new ActionForm { Title = "Reset the service account", TeamId = identity });
        var ours = await _db.Actions().CreateAsync(new ActionForm { Title = "Block the range", TeamId = network });

        var issued = await _db.ApiTokens().IssueAsync("Network queue", [ApiScopes.ActionsWrite], TlpLevel.Green, 10, teams: [network]);
        var teams = (await _db.ApiTokens().AuthenticateAsync(issued.Token))!.Teams;
        teams.Should().Equal(network);

        await FluentActions.Invoking(() => _db.Api().UpdateActionAsync(theirs, new ApiActionUpdate("InProgress", null, null), TlpLevel.Green, callerTeams: teams))
            .Should().ThrowAsync<ForbiddenException>();
        (await _db.Api().UpdateActionAsync(ours, new ApiActionUpdate("InProgress", null, null), TlpLevel.Green, callerTeams: teams))!.Status.Should().Be("InProgress");
        await FluentActions.Invoking(() => _db.ApiTokens().IssueAsync("x", [ApiScopes.ActionsWrite], TlpLevel.Green, 1, teams: [Guid.NewGuid()]))
            .Should().ThrowAsync<ArgumentException>();
    }
}

/// <summary>Roadmap 22.6 through the app: a call from an address the token isn't allowed is refused and is an event.</summary>
public class TokenAddressHttpTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task A_call_from_elsewhere_is_refused_and_logged()
    {
        string token;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            token = (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().IssueAsync("Fenced queue", [ApiScopes.ActionsRead], TlpLevel.Green, 1,
                addresses: "192.0.2.7")).Token;
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        (await client.GetAsync("/api/v1/actions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the test host's caller isn't 192.0.2.7");
        app.SecurityEvents.Of(SecurityEventKind.AccessDenied).Should().Contain(e => e.Who == "Fenced queue" && e.What.Contains("isn't one it may call from"));
    }
}
