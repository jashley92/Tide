using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Distribution;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Api;

/// <summary>
/// Warns administrators before an API token in use expires (roadmap 22.2): one email to every administrator with an
/// address when a token comes within 14 days of its expiry, and another within 3 days (<see cref="TokenExpiry"/>). Each
/// warning is sent once (a <see cref="NotificationMark"/> per token and stage, saved when it went or may have); a token
/// unused for 30 days, revoked or expired isn't warned about. Email turned off sends nothing and marks nothing:
/// Diagnostics still shows the warning.
/// </summary>
public static class TokenExpiryWarnings
{
    public const string MarkKind = "token-expiry";

    public static string MarkKey(Guid tokenId, int stage) => string.Create(CultureInfo.InvariantCulture, $"{tokenId:N}:{stage}");

    /// <summary>One pass; what it did, for the job history.</summary>
    public static async Task<string> RunAsync(IAppDbContext db, IEmailSender email, DateTimeOffset now, CancellationToken ct = default)
    {
        var live = await db.ApiTokens.AsNoTracking().Where(t => t.RevokedAtUtc == null && t.ExpiresAtUtc > now).ToListAsync(ct);
        var due = live.Select(t => (Token: t, Stage: TokenExpiry.Stage(t.ExpiresAtUtc, t.RevokedAtUtc, t.LastUsedAtUtc, now)))
            .Where(x => x.Stage is not null).Select(x => (x.Token, Stage: x.Stage!.Value)).ToList();
        if (due.Count == 0) return "no token in use expires soon";
        var keys = due.Select(x => MarkKey(x.Token.Id, x.Stage)).ToList();
        var sent = (await db.NotificationMarks.AsNoTracking().Where(m => m.Kind == MarkKind && keys.Contains(m.Key)).Select(m => m.Key).ToListAsync(ct)).ToHashSet();
        var fresh = due.Where(x => !sent.Contains(MarkKey(x.Token.Id, x.Stage))).OrderBy(x => x.Token.ExpiresAtUtc).ToList();
        if (fresh.Count == 0) return $"{due.Count} token(s) expiring soon, already warned";
        if (!email.Enabled) return $"{fresh.Count} token(s) expiring soon; email is off (Diagnostics shows them)";

        var blocked = await BlockedPeople.IdsAsync(db, ct);
        var admins = (await db.Users.AsNoTracking().Where(u => u.Email != null && u.Email != "" && u.RolesCsv.Contains(nameof(AppRole.Admin))).ToListAsync(ct))
            .Where(u => StoredRoles.Has(u.RolesCsv, Permission.Administer) && !blocked.Contains(u.Sid)).Select(u => u.Email!).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
        if (admins.Count == 0) return $"{fresh.Count} token(s) expiring soon; no administrator has an email address";

        var result = await email.SendAsync(Compose(admins, fresh.Select(x => x.Token).ToList(), now), ct);
        if (!result.MayHaveGone) throw new InvalidOperationException("The token expiry warning wasn't sent: " + (result.Error ?? "the relay refused it") + ". It's tried again at the next run.");
        foreach (var (t, stage) in fresh) db.NotificationMarks.Add(new NotificationMark { Kind = MarkKind, Key = MarkKey(t.Id, stage), SentAtUtc = now });
        await db.SaveChangesAsync(CancellationToken.None);
        return $"warned {admins.Count} administrator(s) about {fresh.Count} token(s)";
    }

    internal static OutgoingEmail Compose(IReadOnlyList<string> to, IReadOnlyList<ApiToken> tokens, DateTimeOffset now)
    {
        var rows = string.Concat(tokens.Select(t =>
            $"<li><strong>{EmailComposer.Esc(t.Name)}</strong> (····{EmailComposer.Esc(t.Hint)}) expires {t.ExpiresAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC, "
            + $"in {TokenExpiry.DaysLeft(t.ExpiresAtUtc, now)} day(s); last used {t.LastUsedAtUtc!.Value.UtcDateTime:yyyy-MM-dd}.</li>"));
        var body = "<p>These API tokens are still in use and expire soon. When one expires, the integration calling with it stops.</p>"
            + $"<ul>{rows}</ul><p>Open <strong>Administration › API access</strong> and choose <strong>Renew</strong>: a new token with the same "
            + "name, scopes and ceiling, shown once. Put it in the integration, then revoke the old one (it keeps working until its own expiry).</p>";
        var subject = tokens.Count == 1 ? $"TIDE: the API token \"{tokens[0].Name}\" expires soon" : $"TIDE: {tokens.Count} API tokens expire soon";
        var html = EmailComposer.Shell(EmailComposer.SingleLine(subject), "API tokens", body, "Sent to TIDE's administrators, once at 14 days and again at 3.");
        return new OutgoingEmail(to, EmailComposer.SingleLine(subject), html, EmailComposer.ToText(html), []);
    }
}
