using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Files;
using Tide.Application.Reviews;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Distribution;

/// <summary>
/// What a flash of one edition will do (ADR 0032), shown in its confirm step and handed back with the send, as
/// <see cref="SendPlan"/> is for a brief: the send is refused if the marking, recipients or content changed in between.
/// <see cref="InEdition"/> is false when the article is above the edition's ceiling: there's nothing to send it, and it
/// can't be ticked. <see cref="Recipients"/> are the edition's list and its urgent list, each address once;
/// <see cref="Urgent"/> counts those on the urgent list alone. <see cref="LastSentAtUtc"/> is this edition's latest flash
/// of the article, if any.
/// </summary>
public sealed record FlashPlan(Guid ArticleId, Edition Edition, bool InEdition, TlpLevel Marking, IReadOnlyList<string> Recipients,
    int Urgent, int Images, int WithheldParts, string Subject, bool EmailEnabled, string Fingerprint,
    DateTimeOffset? LastSentAtUtc = null, string? LastSentBy = null, bool LastOutcomeUnknown = false);

/// <summary>
/// Whether an article can be flashed, before the dialog opens: the readiness rail's checks (<see cref="ArticleChecks.For"/>
/// at the company-wide ceiling, so a "why it matters" that would reach everyone is warned about) and its review.
/// <see cref="Blocked"/> says why it can't go, or is null.
/// </summary>
public sealed record FlashReadiness(Guid ArticleId, string Title, ArticleStatus Status, IReadOnlyList<ArticleCheck> Checks,
    IReadOnlyList<ReviewGap> Reviews, string? Blocked);

/// <summary>A flash as it went, with where the article was carried: the brief it was put on, or null when it wasn't.</summary>
public sealed record FlashSent(BriefSend Send, DateOnly? CarriedTo);

public sealed partial class DistributionService
{
    /// <summary>Why a draft can't be flashed.</summary>
    public const string FlashDraft = "Mark the article ready before flashing it.";

    /// <summary>
    /// Whether the article can be flashed now: it isn't a draft, nothing blocks it being ready, and it has the review an
    /// administrator requires before a send. Warnings (a "why it matters" that reaches everyone, say) are listed for the
    /// analyst to look at, but don't block it.
    /// </summary>
    public async Task<FlashReadiness> FlashReadinessAsync(Guid articleId, CancellationToken ct = default)
    {
        RequireSend();
        await using var db = await dbs.CreateAsync(ct);
        var article = await FlashArticleAsync(db, articleId, ct);
        var (publicMax, _) = await settings.GetAsync(ct);
        var checks = ArticleChecks.For(article, publicMax);
        var reviews = await ReviewService.GapsOfAsync(db, [articleId], ct);
        var blocked = article.Status == ArticleStatus.Draft ? FlashDraft
            : ArticleChecks.NotReady(checks)
            ?? (reviews.FirstOrDefault(g => g.Required) is { } gap ? $"Review is required before it's flashed: {gap.Why}." : null);
        return new FlashReadiness(article.Id, article.Title, article.Status, checks, reviews, blocked);
    }

    /// <summary>What flashing the article to <paramref name="edition"/> would do.</summary>
    public async Task<FlashPlan> FlashPlanAsync(Guid articleId, Edition edition, CancellationToken ct = default)
    {
        RequireSend();
        var cut = await FlashEditionAsync(articleId, edition, ct);
        return await FlashPlanForAsync(cut, articleId, ct);
    }

    /// <summary>The flash as <see cref="FlashPlanAsync"/> cuts it now, for the dialog's "as readers get it" preview.</summary>
    public Task<BriefEdition> FlashEditionToSendAsync(Guid articleId, Edition edition, CancellationToken ct = default)
    {
        RequireSend();
        return FlashEditionAsync(articleId, edition, ct);
    }

    /// <summary>The flash email as it would be sent now, its images pointed at <paramref name="imageUrl"/> for a browser.</summary>
    public async Task<string> PreviewFlashEmailAsync(Guid articleId, Edition edition, Func<Guid, string> imageUrl, CancellationToken ct = default)
    {
        RequireSend();
        var cut = await FlashEditionAsync(articleId, edition, ct);
        var files = await ReadImagesAsync(cut, HeaderBytes, ct);
        var sizes = SizesOf(files);
        return renderer.Email(cut, await ContextAsync(cut, img => imageUrl(img.Shot.FileId), sizes, ct), Sendable(cut, sizes, files));
    }

    private async Task<FlashPlan> FlashPlanForAsync(BriefEdition cut, Guid articleId, CancellationToken ct)
    {
        var recipients = await settings.GetFlashRecipientsAsync(cut.Edition, ct);
        var own = (await settings.GetRecipientsAsync(cut.Edition, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var urgent = recipients.Count(r => !own.Contains(r));
        BriefSend? last;
        await using (var db = await dbs.CreateAsync(ct))
        {
            var sent = await db.BriefSends.AsNoTracking()
                .Where(s => s.FlashArticleId == articleId && s.Edition == cut.Edition && !s.IsTest && s.Status != SendStatus.Failed)
                .Select(s => new BriefSend { SentAtUtc = s.SentAtUtc, SentByName = s.SentByName, Status = s.Status })
                .ToListAsync(ct);
            foreach (var s in sent) s.Status = SendOutcome.Seen(s.Status, s.SentAtUtc);
            last = sent.Where(s => s.Status != SendStatus.Sending).MaxBy(s => s.SentAtUtc);
        }
        if (cut.Articles.Count == 0)
            return new FlashPlan(articleId, cut.Edition, false, TlpLevel.Clear, recipients, urgent, 0, 0, "", email.Enabled, "",
                last?.SentAtUtc, last?.SentByName, last?.Status == SendStatus.Unknown);
        var (rendered, fingerprint) = await FingerprintAsync(cut, ct);
        return new FlashPlan(articleId, cut.Edition, true, cut.Marking, recipients, urgent, rendered.Images.Count, cut.Articles[0].WithheldParts,
            rendered.Subject, email.Enabled, fingerprint, last?.SentAtUtc, last?.SentByName, last?.Status == SendStatus.Unknown);
    }

    /// <summary>
    /// Sends the article as a flash of one edition, as confirmed in <paramref name="confirmed"/>, to the edition's list and
    /// its urgent list, with <paramref name="reason"/> (why it can't wait for the next brief; required, kept for the log,
    /// never in the email). It's cut by <see cref="BriefEditions.Flash"/>, frozen with copies of its images, then emailed,
    /// and its outcome kept, as a brief's send is. Once the relay takes it, the article is put on the next brief that
    /// hasn't gone (started if there's none), so the meeting still discusses it. Refused for a draft, an article something
    /// blocks, one held for review, an edition the article is above, and if anything the confirmation showed has changed.
    /// </summary>
    public async Task<FlashSent> SendFlashAsync(FlashPlan confirmed, string? reason, CancellationToken ct = default)
    {
        RequireSend();
        if (!email.Enabled) throw new InvalidOperationException(SendOutcome.EmailOff);
        var why = ArticleService.CleanOrNull(reason, BriefSend.MaxFlashReason, multiline: true)
                  ?? throw new ArgumentException("Say why it can't wait for the next brief.");
        if ((await FlashReadinessAsync(confirmed.ArticleId, ct)).Blocked is { } blocked) throw new InvalidOperationException(blocked);
        var cut = await FlashEditionAsync(confirmed.ArticleId, confirmed.Edition, ct);
        if (cut.Articles.Count == 0)
            throw new InvalidOperationException($"The article is above the {BriefRenderer.EditionName(confirmed.Edition).ToLowerInvariant()}'s ceiling, so there's nothing to send it.");
        var now = await FlashPlanForAsync(cut, confirmed.ArticleId, ct);
        if (now.Marking != confirmed.Marking || now.Images != confirmed.Images
            || !string.Equals(now.Fingerprint, confirmed.Fingerprint, StringComparison.Ordinal)
            || now.LastSentAtUtc != confirmed.LastSentAtUtc
            || !SendOutcome.SameRecipients(now.Recipients, confirmed.Recipients))
            throw new InvalidOperationException("The flash or its recipients changed since you confirmed. Check it again and confirm.");
        if (now.Recipients.Count == 0)
            throw new InvalidOperationException($"No one is set to receive the {BriefRenderer.EditionName(confirmed.Edition).ToLowerInvariant()}. An administrator sets the list under Access & distribution.");

        var (rendered, files) = await RenderForEmailAsync(cut, ct);
        var send = NewSend(cut, rendered.Subject, now.Recipients, isTest: false, null);
        send.BriefId = null;
        send.FlashArticleId = confirmed.ArticleId;
        send.FlashReason = why;
        send.EmailHtml = rendered.EmailHtml;
        send.WebHtml = rendered.WebHtml;

        // Freeze first. One flash of an article's edition at a time: refused while another is with the relay. A flash has
        // no brief whose edit version could serialize two confirmations, and the article's isn't moved (its editor would
        // take that as an edit), so two analysts confirming in the same instant could both send; the log shows both.
        var written = new List<Guid>();
        await using (var db = await dbs.CreateAsync(ct))
        {
            var since = DateTimeOffset.UtcNow - SendOutcome.InFlight;
            var sending = await db.BriefSends.AsNoTracking()
                .Where(s => s.FlashArticleId == confirmed.ArticleId && s.Edition == confirmed.Edition && !s.IsTest && s.Status == SendStatus.Sending)
                .Select(s => new { s.SentAtUtc, s.SentByName })
                .ToListAsync(ct);
            if (sending.FirstOrDefault(s => s.SentAtUtc > since) is { } other)
                throw new InvalidOperationException($"{other.SentByName} is flashing this article to this edition now. Wait for it to finish, then check the log.");
            try
            {
                await FreezeImagesAsync(db, send, rendered, files, written, ct);
                db.BriefSends.Add(send);
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                foreach (var id in written) store.Delete(id);
                throw;
            }
        }

        var (status, error) = await SendOutcome.DeliverAsync(email, new OutgoingEmail(now.Recipients, rendered.Subject, rendered.EmailHtml,
            rendered.Text, Inline(rendered, files)));
        await SendOutcome.RecordAsync(() => RecordOutcomeAsync(send.Id, null, status, error));
        send.Status = status;
        send.Error = error;
        return new FlashSent(send, status == SendStatus.Sent ? await CarryFlashedAsync(confirmed.ArticleId, ct) : null);
    }

    /// <summary>Every flash of the article (tests aren't made of flashes), newest first, without the frozen copies. Who each
    /// went to is left out for anyone but an analyst, as on the brief's send log.</summary>
    public async Task<IReadOnlyList<BriefSend>> FlashSendsAsync(Guid articleId, CancellationToken ct = default)
    {
        RequireRead();
        var showTo = user.Has(Permission.PresentBriefs);
        await using var db = await dbs.CreateAsync(ct);
        var rows = await db.BriefSends.AsNoTracking().Where(s => s.FlashArticleId == articleId)
            .Select(s => new BriefSend
            {
                Id = s.Id, BriefDate = s.BriefDate, Edition = s.Edition, FlashArticleId = s.FlashArticleId, FlashReason = s.FlashReason,
                Ceiling = s.Ceiling, Marking = s.Marking, Subject = s.Subject, Recipients = showTo ? s.Recipients : string.Empty,
                RecipientCount = s.RecipientCount, SentAtUtc = s.SentAtUtc, SentById = s.SentById, SentByName = s.SentByName,
                Status = s.Status, Error = s.Error,
            })
            .ToListAsync(ct);
        foreach (var s in rows.Where(s => SendOutcome.Seen(s.Status, s.SentAtUtc) != s.Status))
            (s.Status, s.Error) = (SendStatus.Unknown, SendOutcome.StaleError);
        return rows.OrderByDescending(s => s.SentAtUtc).ToList();
    }

    /// <summary>
    /// When each of <paramref name="articleIds"/> first went out as a flash (the relay took it), in the organization's
    /// time; of <paramref name="edition"/>'s flashes only, when given. The running order says "Flashed Tue 15:04" beside
    /// such an article, and an edition's email says it was first sent as a flash.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> FlashedAsync(IReadOnlyCollection<Guid> articleIds, Edition? edition = null,
        CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await FlashedIn(db, articleIds, edition, ct);
    }

    private async Task<Dictionary<Guid, DateTimeOffset>> FlashedIn(IAppDbContext db, IReadOnlyCollection<Guid> articleIds, Edition? edition, CancellationToken ct)
    {
        if (articleIds.Count == 0) return [];
        var rows = await db.BriefSends.AsNoTracking()
            .Where(s => s.FlashArticleId != null && articleIds.Contains(s.FlashArticleId.Value) && !s.IsTest && s.Status == SendStatus.Sent
                        && (edition == null || s.Edition == edition))
            .Select(s => new { ArticleId = s.FlashArticleId!.Value, s.SentAtUtc })
            .ToListAsync(ct);
        // DateTimeOffset doesn't order on SQLite, so the first is picked here.
        return rows.GroupBy(r => r.ArticleId).ToDictionary(g => g.Key, g => clock.ToLocal(g.Min(r => r.SentAtUtc)));
    }

    // A flash that went puts its article on the next brief that hasn't gone, so the meeting still discusses it: the
    // earliest from today on, or the next working day's, started if there's none. It happens here, once, and nothing
    // builds a brief again later, so an article the presenter takes off stays off. One already on a brief from today on
    // is left where it is. Null when it wasn't put on one (a brief that can't take it now; a person who can't build briefs).
    private async Task<DateOnly?> CarryFlashedAsync(Guid articleId, CancellationToken ct)
    {
        if (briefs is null || !user.Has(Permission.WriteArticles)) return null;
        var today = clock.Today;
        DateOnly target;
        await using (var db = await dbs.CreateAsync(ct))
        {
            if (await db.BriefItems.AnyAsync(i => i.ArticleId == articleId && db.Briefs.Any(b => b.Id == i.BriefId && b.BriefDate >= today), ct))
                return null;
            var dates = await db.Briefs.AsNoTracking().Where(b => b.BriefDate >= today && b.Status != BriefStatus.Sent)
                .Select(b => b.BriefDate).ToListAsync(ct);
            target = dates.Count > 0 ? dates.Min() : clock.Days.Next(today);
        }
        try
        {
            var brief = await briefs.GetOrStartAsync(target, ct);
            await briefs.AddArticleAsync(brief.Id, articleId, ct: ct);
            return target;
        }
        // The flash went: a brief that can't take the article now doesn't undo that. The analyst adds it by hand.
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException or ForbiddenException)
        {
            return null;
        }
    }

    // The article a flash sends, with everything the cut and the checks read.
    private static async Task<Article> FlashArticleAsync(IAppDbContext db, Guid articleId, CancellationToken ct) =>
        await ArticleService.WithEverything(db.Articles.AsNoTracking()).FirstOrDefaultAsync(a => a.Id == articleId, ct)
        ?? throw new KeyNotFoundException("That article no longer exists.");

    private async Task<BriefEdition> FlashEditionAsync(Guid articleId, Edition edition, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var article = await FlashArticleAsync(db, articleId, ct);
        var (publicMax, teamMax) = await settings.GetAsync(ct);
        var ceiling = edition == Edition.Public ? publicMax : teamMax;
        var sender = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserId : user.DisplayName;
        if (edition == Edition.Public) return BriefEditions.Flash(article, clock.Today, sender, edition, ceiling);
        var probe = new Brief { Items = [new BriefItem { ArticleId = article.Id, Article = article }] };
        return BriefEditions.Flash(article, clock.Today, sender, edition, ceiling, await BriefEditions.ActionsAsync(db, probe, ct));
    }
}
