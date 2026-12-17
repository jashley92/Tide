using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Api;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.2: administrators are warned twice before a token in use expires, and renew it in one step.</summary>
public class TokenExpiryTests : IDisposable
{
    private readonly TestDb _db = new();

    public TokenExpiryTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private async Task<Guid> Token(string name, int days, int? usedDaysAgo)
    {
        var issued = await _db.ApiTokens().IssueAsync(name, [ApiScopes.ActionsRead], TlpLevel.Green, days);
        if (usedDaysAgo is { } ago)
        {
            await using var ctx = _db.Context();
            var used = DateTimeOffset.UtcNow.AddDays(-ago);
            await ctx.ApiTokens.Where(t => t.Id == issued.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.LastUsedAtUtc, used));
        }
        return issued.Id;
    }

    private async Task Admin(string email, string roles)
    {
        await using var ctx = _db.Context();
        ctx.Users.Add(new AppUser { Sid = "S-1-5-21-" + Guid.NewGuid().ToString("N")[..8], DisplayName = email, Email = email, RolesCsv = roles });
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task A_token_in_use_is_warned_about_at_14_days_and_again_at_3_and_an_unused_one_never()
    {
        await Admin("ann@example.org", "Admin");
        await Admin("vic@example.org", "Viewer");
        await Token("XSOAR playbooks", 30, usedDaysAgo: 1);
        await Token("Old export", 30, usedDaysAgo: 45);
        var mail = new FakeEmailSender();

        async Task<string> Run(int daysLater)
        {
            await using var ctx = _db.Context();
            return await TokenExpiryWarnings.RunAsync(ctx, mail, DateTimeOffset.UtcNow.AddDays(daysLater));
        }

        (await Run(0)).Should().Contain("no token in use");
        mail.Sent.Should().BeEmpty();
        // 17 days on, 13 left: the first warning, to administrators only. The XSOAR token was used 18 days before then.
        await Run(17);
        mail.Sent.Should().ContainSingle().Which.To.Should().Equal("ann@example.org");
        mail.Sent[0].Subject.Should().Contain("XSOAR playbooks");
        mail.Sent[0].Text.Should().NotContain("Old export", "a token unused for 30 days is listed as unused, not warned about");
        (await Run(18)).Should().Contain("already warned");
        mail.Sent.Should().HaveCount(1);
        // 28 days on, 2 left: the second; the token's last use is still within 30 days of then.
        await Run(28);
        mail.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Email_turned_off_sends_nothing_and_marks_nothing_so_the_warning_goes_once_it_is_on()
    {
        await Admin("ann@example.org", "Admin");
        await Token("Splunk", 10, usedDaysAgo: 0);
        var mail = new FakeEmailSender { Enabled = false };
        await using (var ctx = _db.Context()) (await TokenExpiryWarnings.RunAsync(ctx, mail, DateTimeOffset.UtcNow)).Should().Contain("email is off");
        mail.Enabled = true;
        await using (var ctx = _db.Context()) await TokenExpiryWarnings.RunAsync(ctx, mail, DateTimeOffset.UtcNow);
        mail.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task Renewing_issues_the_same_name_scopes_and_ceiling_for_as_long_and_leaves_the_old_one_working()
    {
        var old = await _db.ApiTokens().IssueAsync("XSOAR playbooks", [ApiScopes.ActionsRead, ApiScopes.ActionsWrite], TlpLevel.Amber, 90);

        var renewed = await _db.ApiTokens().RenewAsync(old.Id);

        renewed.Token.Should().NotBe(old.Token);
        var rows = await _db.ApiTokens().ListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(r => r.Name == "XSOAR playbooks" && r.MaxTlp == TlpLevel.Amber && r.Scopes.SequenceEqual(new[] { ApiScopes.ActionsRead, ApiScopes.ActionsWrite }));
        (rows.Max(r => r.ExpiresAtUtc) - DateTimeOffset.UtcNow).TotalDays.Should().BeApproximately(90, 0.1);
        (await _db.ApiTokens().AuthenticateAsync(old.Token)).Should().NotBeNull("the old one works until its own expiry");
        (await _db.ApiTokens().AuthenticateAsync(renewed.Token)).Should().NotBeNull();
        _db.SecurityEventSink.Of(SecurityEventKind.TokenIssued).Should().HaveCount(2);

        await _db.ApiTokens().RevokeAsync(old.Id);
        await FluentActions.Invoking(() => _db.ApiTokens().RenewAsync(old.Id)).Should().ThrowAsync<ArgumentException>();
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        await FluentActions.Invoking(() => _db.ApiTokens().RenewAsync(renewed.Id)).Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public void Diagnostics_warns_of_a_token_in_use_expiring_soon_and_notes_unused_ones()
    {
        var now = DateTimeOffset.UtcNow;
        var issued = now.AddDays(-60);
        var soon = SystemDiagnostics.TokenCheck([("XSOAR", issued, now.AddDays(5), now.AddDays(-1)), ("Old", issued, now.AddDays(5), now.AddDays(-40))], now)!;
        soon.Level.Should().Be(CheckLevel.Attention);
        soon.Detail.Should().Contain("XSOAR (in 5 day(s))").And.NotContain("Old");
        SystemDiagnostics.TokenCheck([("Old", issued, now.AddDays(50), null)], now)!.Level.Should().Be(CheckLevel.Info);
        SystemDiagnostics.TokenCheck([("Fine", issued, now.AddDays(50), now)], now).Should().BeNull();
    }

    [Fact]
    public async Task A_token_issued_or_renewed_minutes_ago_and_not_yet_called_is_not_listed_or_noted_as_unused()
    {
        var now = DateTimeOffset.UtcNow;
        SystemDiagnostics.TokenCheck([("XSOAR", now.AddMinutes(-5), now.AddDays(90), null)], now).Should().BeNull("a token minutes old hasn't gone 30 days unused");
        SystemDiagnostics.TokenCheck([("Old", now.AddDays(-31), now.AddDays(59), null)], now)!.Level.Should().Be(CheckLevel.Info);

        var old = await Token("XSOAR playbooks", 90, usedDaysAgo: 1);
        await _db.ApiTokens().RenewAsync(old);
        (await _db.ApiTokens().ListAsync()).Should().HaveCount(2).And.OnlyContain(r => !r.Unused(DateTimeOffset.UtcNow));
        (await _db.ApiTokens().ListAsync()).Should().OnlyContain(r => r.Unused(DateTimeOffset.UtcNow.AddDays(32)), "neither is called in the 30 days after");
    }
}
