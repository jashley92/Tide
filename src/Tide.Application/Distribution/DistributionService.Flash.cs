using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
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

    /// <summary>The flash as <see cref="FlashPlanAsync"/> cuts it now, ready to render for the dialog's "as readers get
    /// it" preview, which adds the reason as it's typed (<see cref="BriefEditions.WithFlashReason"/>).</summary>
    public async Task<EditionCopy> FlashEditionToSendAsync(Guid articleId, Edition edition, Func<Guid, string> imageUrl, CancellationToken ct = default)
    {
        RequireSend();
        return await CopyOfAsync(await FlashEditionAsync(articleId, edition, ct), imageUrl, ct);
    }

    /// <summary>The flash email as it would be sent now, its images pointed at <paramref name="imageUrl"/> for a browser.</summary>
    public async Task<string> PreviewFlashEmailAsync(Guid articleId, Edition edition, Func<Guid, string> imageUrl, CancellationToken ct = default)
    {
        RequireSend();
        var copy = await CopyOfAsync(await FlashEditionAsync(articleId, edition, ct), imageUrl, ct);
        return renderer.Email(copy.Edition, copy.Context, copy.Images);
    }

    private async Task<FlashPlan> FlashPlanForAsync(BriefEdition cut, Guid articleId, CancellationToken ct)
    {
        var (recipients, urgent) = await settings.GetFlashRecipientsAsync(cut.Edition, ct);
        BriefSend? last;
        await using (var db = await dbs.CreateAsync(ct))
            last = (await FlashesOfAsync(db, articleId, cut.Edition, ct)).Where(s => s.Status != SendStatus.Sending).MaxBy(s => s.SentAtUtc);
        if (cut.Articles.Count == 0)
            return new FlashPlan(articleId, cut.Edition, false, TlpLevel.Clear, recipients, urgent, 0, 0, "", email.Enabled, "",
                last?.SentAtUtc, last?.SentByName, last?.Status == SendStatus.Unknown);
        var (rendered, fingerprint) = await FingerprintAsync(cut, ct);
        return new FlashPlan(articleId, cut.Edition, true, cut.Marking, recipients, urgent, rendered.Images.Count, cut.Articles[0].WithheldParts,
            rendered.Subject, email.Enabled, fingerprint, last?.SentAtUtc, last?.SentByName, last?.Status == SendStatus.Unknown);
    }

    // The real flashes of the article's edition that went or may have (one left "sending" past the in-flight time is
    // Unknown; one still "sending" is with the relay now). DateTimeOffset doesn't order on SQLite, so callers pick here.
    private static async Task<List<BriefSend>> FlashesOfAsync(IAppDbContext db, Guid articleId, Edition edition, CancellationToken ct)
    {
        var sent = await db.BriefSends.AsNoTracking()
            .Where(s => s.FlashArticleId == articleId && s.Edition == edition && !s.IsTest && s.Status != SendStatus.Failed)
            .Select(s => new BriefSend { SentAtUtc = s.SentAtUtc, SentByName = s.SentByName, Status = s.Status })
            .ToListAsync(ct);
        foreach (var s in sent) s.Status = SendOutcome.Seen(s.Status, s.SentAtUtc);
        return sent;
    }

    // Also held while an article is deleted, so one being flashed is kept.
    // A flash, or a correction of one, checks what's with the relay and what went since the confirmation, then freezes;
    // run one at a time, two confirmations of the same flash can't both pass the check. A flash has no brief whose edit
    // version could serialize them, and the article's isn't moved (its editor would take that as an edit). (TIDE runs as
    // one process: ADR 0001.)
    internal static readonly SemaphoreSlim Flashing = new(1, 1);

    /// <summary>
    /// Sends the article as a flash of one edition, as confirmed in <paramref name="confirmed"/>, to the edition's list and
    /// its urgent list, with <paramref name="reason"/> (why it can't wait for the next brief; required, kept for the log,
    /// and shown to readers under "Why it's a flash" where <see cref="BriefEditions.WithFlashReason"/> lets the edition carry
    /// it). It's cut by <see cref="BriefEditions.Flash"/>, frozen with copies of its images, then emailed, and its outcome
    /// kept, as a brief's send is. The confirmation is of the article as cut; the reason is the sender's own words, added
    /// after the check, and never raises the marking they confirmed. Once the relay takes it, the article is put on the next brief that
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

        cut = BriefEditions.WithFlashReason(cut, why);
        var (rendered, files) = await RenderForEmailAsync(cut, ct);
        var send = NewSend(cut, rendered.Subject, now.Recipients, isTest: false, null);
        send.BriefId = null;
        send.FlashArticleId = confirmed.ArticleId;
        send.FlashReason = why;
        send.EmailHtml = rendered.EmailHtml;
        send.WebHtml = rendered.WebHtml;

        // Freeze first. One flash of an article's edition at a time: refused while another is with the relay, or if one
        // went since the confirmation (two analysts confirming in the same instant).
        var written = new List<Guid>();
        await Flashing.WaitAsync(ct);
        try
        {
            await using var db = await dbs.CreateAsync(ct);
            // Deleted since the checks above (ArticleService.DeleteAsync takes this lock too).
            if (!await db.Articles.AnyAsync(a => a.Id == confirmed.ArticleId, ct)) throw new KeyNotFoundException("That article no longer exists.");
            var flashes = await FlashesOfAsync(db, confirmed.ArticleId, confirmed.Edition, ct);
            if (flashes.FirstOrDefault(s => s.Status == SendStatus.Sending) is { } other)
                throw new InvalidOperationException($"{other.SentByName} is flashing this article to this edition now. Wait for it to finish, then check the log.");
            if (flashes.MaxBy(s => s.SentAtUtc)?.SentAtUtc != confirmed.LastSentAtUtc)
                throw new InvalidOperationException("Someone flashed this article to this edition as you confirmed. Check the log, then confirm again if it still needs to go.");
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
        finally
        {
            Flashing.Release();
        }

        var (status, error) = await SendOutcome.DeliverAsync(email, new OutgoingEmail(now.Recipients, rendered.Subject, rendered.EmailHtml,
            rendered.Text, Inline(rendered, files)));
        await SendOutcome.RecordAsync(() => RecordOutcomeAsync(send.Id, null, status, error));
        send.Status = status;
        send.Error = error;
        // The relay has it: what follows doesn't stop for the caller's token.
        return new FlashSent(send, status == SendStatus.Sent ? await CarryFlashedAsync(confirmed.ArticleId) : null);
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
        var rows = await ArticleDates.SentFlashes(db).AsNoTracking()
            .Where(s => articleIds.Contains(s.FlashArticleId!.Value) && (edition == null || s.Edition == edition))
            .Select(s => new { ArticleId = s.FlashArticleId!.Value, s.SentAtUtc })
            .ToListAsync(ct);
        // DateTimeOffset doesn't order on SQLite, so the first is picked here.
        return rows.GroupBy(r => r.ArticleId).ToDictionary(g => g.Key, g => clock.ToLocal(g.Min(r => r.SentAtUtc)));
    }

    // A flash that went puts its article on the next brief whose meeting hasn't been held, so the meeting still discusses
    // it: the earliest from today on; with none, today's, started, on a working day before its meeting time, or else the
    // next working day's, started. A brief presented but not yet sent is skipped, as the meeting's own carry skips one.
    // It happens here, once, and nothing builds a brief again later, so an article the presenter takes off stays off.
    // One already on a brief from today on is left where it is. Null when it wasn't put on one (a brief that can't take it now; a person who can't build briefs).
    private async Task<DateOnly?> CarryFlashedAsync(Guid articleId)
    {
        if (briefs is null || !user.Has(Permission.WriteArticles)) return null;
        var ct = CancellationToken.None;   // the flash went: putting it on a brief isn't cancelled with the request
        try
        {
            var today = clock.Today;
            DateOnly target;
            await using (var db = await dbs.CreateAsync(ct))
            {
                if (await db.BriefItems.AnyAsync(i => i.ArticleId == articleId && db.Briefs.Any(b => b.Id == i.BriefId && b.BriefDate >= today), ct))
                    return null;
                var dates = await db.Briefs.AsNoTracking().Where(b => b.BriefDate >= today && b.MeetingHeldAtUtc == null && b.PresentedAtUtc == null
                        && (b.Status == BriefStatus.Draft || b.Status == BriefStatus.Ready))
                    .Select(b => b.BriefDate).ToListAsync(ct);
                var todayToCome = dates.Count == 0 && clock.Days.IsWorkingDay(today) && TimeOnly.FromDateTime(clock.Now.DateTime) < clock.MeetingTime
                    && !await db.Briefs.AnyAsync(b => b.BriefDate == today, ct);
                target = dates.Count > 0 ? dates.Min() : todayToCome ? today : clock.Days.Next(today);
            }
            var brief = await briefs.GetOrStartAsync(target, ct);
            await briefs.AddArticleAsync(brief.Id, articleId, ct: ct);
            return target;
        }
        // The flash went: nothing that goes wrong putting it on a brief (one that can't take the article now, a save that
        // lost a race) undoes that or may read as a refusal. The analyst adds it by hand.
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log?.LogWarning(e, "Flashed article {ArticleId} wasn't put on the next brief.", articleId);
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
