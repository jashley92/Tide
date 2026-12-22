using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using static Tide.Application.Distribution.EmailComposer;

namespace Tide.Application.Distribution;

/// <summary>One template as the editor shows it: its parts as used (saved or default), whether any is saved, and a stamp
/// of what's saved so a stale page can't write over a newer change.</summary>
public sealed record EmailTemplateView(EmailTemplate Template, string Subject, string Heading, string Body, bool IsCustomized, string Stamp)
{
    public string Text(EmailPart part) => part switch { EmailPart.Subject => Subject, EmailPart.Heading => Heading, _ => Body };
}

/// <summary>An email shown in the editor's preview.</summary>
public sealed record EmailPreview(string Subject, string Html);

/// <summary>
/// Administration › Email templates: reads and saves the wording of the notification emails.
/// Each part is a <c>Settings</c> row, audited like any change; a part saved as its default has no
/// row, so a reset is removing them. A save takes effect at once. Administrators only.
/// </summary>
public sealed class EmailTemplateService(IAppDbContextFactory dbs, ICurrentUser user, EmailTemplateStore store, IEmailSender email,
    OrgClock clock, IOptions<AppOptions> app, TimeProvider time, EmailCopyStore? copies = null, EmailBoundary? boundary = null)
{
    private readonly EmailCopyStore _copies = copies ?? new EmailCopyStore();

    /// <summary>The organization's boundary (<see cref="OrganizationBoundary"/>): copies outside it are confirmed.</summary>
    public OrganizationBoundary Boundary => boundary.CurrentOrUnknown();

    /// <summary>The organization's domains as said on the page ("example.org"), or null when none is known.</summary>
    public string? HomeDomain => Boundary.Known ? Boundary.Describe : null;

    /// <summary>A template's standing copies as saved.</summary>
    public TemplateCopies Copies(string id)
    {
        RequireAdmin();
        return _copies.For(EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template."));
    }

    /// <summary>The archive copy's address, or null.</summary>
    public string? Archive
    {
        get
        {
            RequireAdmin();
            return _copies.Archive;
        }
    }

    /// <summary>
    /// Saves a template's standing copies (addresses separated by commas, semicolons or lines; blank for none). Refused,
    /// saying why: an address that isn't one, more than <see cref="EmailCopyRules.MaxPerList"/> in either, a CC on a
    /// template that goes outside TIDE (BCC only, so its readers never see an internal address), and, unless
    /// <paramref name="confirmOutside"/>, an address outside the organization's boundary not confirmed before
    /// (<see cref="OutsideCopiesException"/>, naming them, for the page to ask). Audited like any setting; takes effect at once.
    /// A page passes the copies it showed when it loaded as <paramref name="loaded"/>: then only a list changed on it is
    /// saved, so another administrator's change to the other stands, and a list changed here that someone else has changed
    /// since is refused (<see cref="Articles.StaleEditException"/>) rather than put back.
    /// </summary>
    public async Task SaveCopiesAsync(string id, string? cc, string? bcc, bool confirmOutside = false, TemplateCopies? loaded = null, CancellationToken ct = default)
    {
        RequireAdmin();
        var t = EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template.");
        var ccList = EmailCopyRules.Parse(cc, "Copy (CC)");
        var bccList = EmailCopyRules.Parse(bcc, "Blind copy (BCC)");
        if (EmailCopyRules.GoesOutside(t) && ccList.Count > 0)
            throw new ArgumentException($"“{t.Title}” goes to people outside TIDE: use Blind copy (BCC), so they don't see who else gets it.");
        string ccKey = EmailCopyRules.Key(t.Id, bcc: false), bccKey = EmailCopyRules.Key(t.Id, bcc: true), confirmedKey = EmailCopyRules.ConfirmedKey(t.Id);
        string ccValue = EmailCopyRules.Join(ccList), bccValue = EmailCopyRules.Join(bccList);
        string? ccWas = loaded is null ? null : EmailCopyRules.Join(loaded.Cc), bccWas = loaded is null ? null : EmailCopyRules.Join(loaded.Bcc);
        bool ccChanged = ccValue != ccWas, bccChanged = bccValue != bccWas;
        if (!ccChanged && !bccChanged) return;
        var inside = Boundary;
        var stale = StaleCopies(t);
        // The check and the save it guards in one serializable transaction, read from the rows rather than the copies in
        // force, so a colleague's save in between is seen.
        await StaleSave.SerializedAsync(dbs, stale, async db =>
        {
            var keys = new List<string> { ccKey, bccKey, confirmedKey };
            var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToListAsync(ct);
            var saved = rows.ToDictionary(r => r.Key, r => r.Value ?? "", StringComparer.OrdinalIgnoreCase);
            string ccNow = saved.GetValueOrDefault(ccKey, ""), bccNow = saved.GetValueOrDefault(bccKey, ""), confirmedNow = saved.GetValueOrDefault(confirmedKey, "");
            // A list left alone here stays as it is now, which someone else may have changed; one changed here that someone
            // else has changed since it loaded is refused, not put back.
            var isStale = false;
            var finalCc = ccWas is null ? ccValue : StaleMerge.Pick(ccValue, ccWas, ccNow, ref isStale);
            var finalBcc = bccWas is null ? bccValue : StaleMerge.Pick(bccValue, bccWas, bccNow, ref isStale);
            if (isStale) throw stale;
            var outside = inside.Outside(EmailCopyRules.Split(finalCc).Concat(EmailCopyRules.Split(finalBcc)));
            // One confirmed when saved before isn't asked about again.
            var asked = outside.Except(EmailCopyRules.Split(confirmedNow), StringComparer.OrdinalIgnoreCase).ToList();
            if (asked.Count > 0 && !confirmOutside) throw new OutsideCopiesException(asked, inside);
            // The ones confirmed are kept as such: each is checked again as an email goes (CopyingEmailSender), and only
            // these may be outside then.
            var values = new Dictionary<string, string> { [confirmedKey] = EmailCopyRules.Join(outside) };
            if (ccChanged) values[ccKey] = ccValue;
            if (bccChanged) values[bccKey] = bccValue;
            WriteCopyRows(db, rows, values);
        }, ct);
        await _copies.RefreshAsync(dbs, ct);
    }

    private static Articles.StaleEditException StaleCopies(EmailTemplate t) =>
        new($"Someone changed “{t.Title}”'s copies since you opened it, so nothing was saved: it would have undone their change. " +
            "Reload the page, then make yours again.");

    /// <summary>
    /// Saves the archive copy: one address blind-copied on every email TIDE sends, a brief's editions included, so it
    /// must be inside the organization's boundary (and there must be one: <c>Email:OrganizationDomains</c>, or the domain of
    /// <c>Email:From</c>). Blank for none. <paramref name="loaded"/> is the address the page showed when it loaded (null for
    /// none): one left as it was saves nothing, so another administrator's change stands, and one changed here that someone
    /// else has changed since is refused (<see cref="Articles.StaleEditException"/>) rather than written over theirs.
    /// </summary>
    public async Task SaveArchiveAsync(string? address, string? loaded, CancellationToken ct = default)
    {
        RequireAdmin();
        var list = EmailCopyRules.Parse(address, "Archive copy", max: 1);
        var inside = Boundary;
        if (list.Count == 1 && !inside.IsInside(list[0]))
            throw new ArgumentException(!inside.Known
                ? "The archive copy gets every email TIDE sends, so it must be inside your organization's domain, and none is known: set Email:From on the server, or the organization's domains on Access & distribution, first."
                : $"The archive copy gets every email TIDE sends, a brief's editions included, so it must be inside {inside.Describe}.");
        string value = EmailCopyRules.Join(list), was = loaded ?? "";
        if (value == was) return;
        var stale = new Articles.StaleEditException("Someone changed the archive address since you opened it, so nothing was saved: " +
            "it would have undone their change. Reload the page, then make yours again.");
        await StaleSave.SerializedAsync(dbs, stale, async db =>
        {
            var rows = await db.Settings.Where(s => s.Key == EmailCopyRules.ArchiveKey).ToListAsync(ct);
            if (StaleMerge.Conflicts(was, value, rows.FirstOrDefault()?.Value ?? "")) throw stale;
            WriteCopyRows(db, rows, new Dictionary<string, string> { [EmailCopyRules.ArchiveKey] = value });
        }, ct);
        await _copies.RefreshAsync(dbs, ct);
    }

    // Each key's row: written, or removed when blank.
    private void WriteCopyRows(IAppDbContext db, List<AppSetting> rows, IReadOnlyDictionary<string, string> values)
    {
        foreach (var (key, value) in values)
        {
            var row = rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
            if (value.Length == 0)
            {
                if (row is not null) db.Settings.Remove(row);
                continue;
            }
            if (row?.Value == value) continue;
            if (row is null) db.Settings.Add(row = new AppSetting { Key = key });
            row.Value = value;
            row.UpdatedAtUtc = time.GetUtcNow();
            row.UpdatedBy = user.UserId;
        }
    }

    public async Task<IReadOnlyList<EmailTemplateView>> GetAllAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        var saved = await SavedAsync(null, ct);
        return [.. EmailTemplateCatalog.All.Select(t => View(t, saved))];
    }

    /// <summary>
    /// Saves a template's three parts, each checked (<see cref="EmailTemplateCatalog.Problem(EmailTemplate, EmailPart, string?)"/>).
    /// <paramref name="stamp"/> is the template's <see cref="EmailTemplateView.Stamp"/> when the editor opened it: the save
    /// writes the whole template, so one someone changed since is refused rather than undone.
    /// </summary>
    public async Task SaveAsync(string id, string? subject, string? heading, string? body, string stamp, CancellationToken ct = default)
    {
        RequireAdmin();
        var t = EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template.");
        var parts = new Dictionary<EmailPart, string?> { [EmailPart.Subject] = subject, [EmailPart.Heading] = heading, [EmailPart.Body] = body };
        foreach (var (part, text) in parts)
            if (EmailTemplateCatalog.Problem(t, part, text) is { } problem) throw new ArgumentException(problem);

        await using (var db = await dbs.CreateAsync(ct))
        {
            var keys = Keys(t);
            var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToListAsync(ct);
            if (StampOf(rows) != stamp) throw Stale(t);
            foreach (var (part, text) in parts)
            {
                var key = EmailTemplateCatalog.Key(t.Id, part);
                var value = EmailTemplateCatalog.Normalize(part, text);
                var row = rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
                if (value == t.Default(part))
                {
                    if (row is not null) db.Settings.Remove(row);
                    continue;
                }
                if (row?.Value == value) continue;
                if (row is null) db.Settings.Add(row = new AppSetting { Key = key });
                row.Value = value;
                row.UpdatedAtUtc = time.GetUtcNow();
                row.UpdatedBy = user.UserId;
            }
            try { await db.SaveChangesAsync(ct); }
            // Another administrator's first change to this template went in between the read and this save.
            catch (DbUpdateException ex) { throw Stale(t, ex); }
        }
        await store.RefreshAsync(dbs, ct);
    }

    /// <summary>Puts a template back to its defaults (nothing happens when none of it is saved). As with a save,
    /// <paramref name="stamp"/> is what the editor opened with: wording someone changed since is kept, and the reset refused.</summary>
    public async Task ResetAsync(string id, string stamp, CancellationToken ct = default)
    {
        RequireAdmin();
        var t = EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template.");
        await dbs.SerializedAsync(async db =>
        {
            var keys = Keys(t);
            var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToListAsync(ct);
            if (rows.Count == 0) return;   // someone else reset it first: it's as asked
            if (StampOf(rows) != stamp) throw Stale(t);
            db.Settings.RemoveRange(rows);
        }, ct);
        await store.RefreshAsync(dbs, ct);
    }

    /// <summary>The draft on screen, filled in with sample values, as it would arrive. Nothing is saved.</summary>
    public EmailPreview Preview(string id, string? subject, string? heading, string? body)
    {
        RequireAdmin();
        var t = EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template.");
        var r = EmailTemplateRenderer.Render(t, EmailTemplateCatalog.Normalize(EmailPart.Subject, subject),
            EmailTemplateCatalog.Normalize(EmailPart.Heading, heading), EmailTemplateCatalog.Normalize(EmailPart.Body, body), Samples(t), app.Value.BaseUrl);
        return new EmailPreview(r.Subject, Shell(r.Heading, Subtitle(t), r.BodyHtml, r.Footer));
    }

    /// <summary>Where <see cref="SendTestAsync"/> sends: the administrator's address (see <see cref="OwnAddress"/>), or null.</summary>
    public Task<string?> TestAddressAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return OwnAddress.ForAsync(user, dbs, ct);
    }

    /// <summary>Sends the draft on screen, with sample values, to the administrator's own address only. Nothing is saved.</summary>
    public async Task<EmailSendResult> SendTestAsync(string id, string? subject, string? heading, string? body, CancellationToken ct = default)
    {
        RequireAdmin();
        var t = EmailTemplateCatalog.ById(id) ?? throw new KeyNotFoundException("There's no such email template.");
        foreach (var (part, text) in new[] { (EmailPart.Subject, subject), (EmailPart.Heading, heading), (EmailPart.Body, body) })
            if (EmailTemplateCatalog.Problem(t, part, text) is { } problem) throw new ArgumentException(problem);
        var to = await OwnAddress.ForAsync(user, dbs, ct)
            ?? throw new InvalidOperationException("Your directory account has no email address (the mail attribute), so a test can't be sent to you.");
        var preview = Preview(id, subject, heading, body);
        return await email.SendAsync(new OutgoingEmail([to], "[TEST] " + preview.Subject, preview.Html, ToText(preview.Html), []), ct);
    }

    private static List<string> Keys(EmailTemplate t) => [.. Enum.GetValues<EmailPart>().Select(p => EmailTemplateCatalog.Key(t.Id, p))];

    private async Task<List<AppSetting>> SavedAsync(EmailTemplate? only, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var prefix = only is null ? EmailTemplateCatalog.KeyPrefix : EmailTemplateCatalog.KeyPrefix + only.Id + ":";
        return await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).ToListAsync(ct);
    }

    private static EmailTemplateView View(EmailTemplate t, IReadOnlyList<AppSetting> saved)
    {
        var mine = saved.Where(s => EmailTemplateCatalog.Parse(s.Key)?.Template == t).ToList();
        string Part(EmailPart part) => mine.FirstOrDefault(s => EmailTemplateCatalog.Parse(s.Key)?.Part == part) is { } row
                                       && EmailTemplateCatalog.Problem(t, part, row.Value) is null
            ? EmailTemplateCatalog.Normalize(part, row.Value) : t.Default(part);
        return new EmailTemplateView(t, Part(EmailPart.Subject), Part(EmailPart.Heading), Part(EmailPart.Body), mine.Count > 0, StampOf(mine));
    }

    // What's saved for one template, as a short hash: the editor opened with it, and a save or reset checks it hasn't moved.
    private static string StampOf(IEnumerable<AppSetting> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f',
            rows.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase).Select(r => r.Key.ToLowerInvariant() + "\u001e" + r.Value)))))[..16];

    private static InvalidOperationException Stale(EmailTemplate t, Exception? inner = null) =>
        new($"Someone changed “{t.Title}” since you opened it, so nothing was saved: it would have undone their change. " +
            "Reload the page, then make yours again.", inner);

    private string Subtitle(EmailTemplate t) => t.Id switch
    {
        "digest" => $"{clock.TeamName} · week of {SampleMonday:MMMM d}",
        "personal-digest" => $"{clock.TeamName} · {clock.Today.ToString("dddd, MMMM d", CultureInfo.InvariantCulture)}",
        "brief-not-ready" => $"{clock.TeamName} · the meeting is at {clock.MeetingTime.ToString("h:mm tt", CultureInfo.InvariantCulture)}",
        "presenting" => $"{clock.TeamName} · from {SampleDay:dddd, MMMM d}",
        _ when t.Id.StartsWith("rotation-", StringComparison.Ordinal) => clock.TeamName + " brief rotation",
        _ => $"{clock.TeamName} · {clock.Today.ToString("dddd, MMMM d", CultureInfo.InvariantCulture)}",
    };

    private DateOnly SampleDay => clock.Days.Next(clock.Today);
    private DateOnly SampleMonday => Rotation.RotationService.WeekStart(clock.Today);

    // Values that look like the real thing, for the preview and a test send.
    private Dictionary<string, string> Samples(EmailTemplate t)
    {
        var today = clock.Today;
        var baseUrl = string.IsNullOrWhiteSpace(app.Value.BaseUrl) ? "https://tide.example" : app.Value.BaseUrl.TrimEnd('/');
        string Link(string text, string path) => $"<a style=\"color:{Palette.Link};\" href=\"{Esc(baseUrl + "/" + path)}\">{Esc(text)}</a>";
        var sample = t == EmailTemplateCatalog.OutreachFollowUp ? SampleOutreach(today) : SampleActions(today);
        var day = SampleDay;
        var change = "Robin covers Sam's brief days " + day.ToString("ddd MMM d", CultureInfo.InvariantCulture) + ".";
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Actions"] = "2 actions",
            ["OverdueActions"] = "2 overdue actions",
            ["ActionList"] = ActionEmails.ActionTable(sample, today, baseUrl, clock.Days),
            ["Team"] = "Detection engineering",
            ["WeekOf"] = Content.Words.MonthDay(SampleMonday),
            ["OpenCount"] = "2",
            ["OverdueCount"] = ReminderService.OverdueCount(1),
            ["ClosedCount"] = "1",
            ["OpenList"] = ReminderService.ListHeading("Open", top: 8) + ActionEmails.ActionTable(sample, today, baseUrl, clock.Days),
            ["ClosedList"] = ReminderService.ListHeading("Closed in the last week", top: 14) + ActionEmails.ActionTable(SampleClosed(today), today, baseUrl, clock.Days),
            ["Status"] = "Today's brief has 4 articles and isn't marked ready.",
            ["BriefLink"] = " " + Link("Open it in TIDE", "briefs/" + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) + ".",
            ["MeetingTime"] = clock.MeetingTime.ToString("h:mm tt", CultureInfo.InvariantCulture),
            ["Day"] = day.ToString("dddd, MMMM d", CultureInfo.InvariantCulture),
            ["FirstDay"] = day.ToString("ddd MMM d", CultureInfo.InvariantCulture),
            ["RotationLink"] = t == EmailTemplateCatalog.Presenting ? " " + Link("See the rotation", "rotation") + "." : " (" + Link("open it", "rotation") + ")",
            ["Requester"] = "Sam",
            ["Partner"] = "Robin",
            ["Ask"] = "cover their brief days",
            ["Change"] = change,
            ["ChangeShort"] = "Robin covers Sam " + day.ToString("ddd MMM d", CultureInfo.InvariantCulture),
            ["Note"] = t == EmailTemplateCatalog.ArticleHandoff
                ? "<p style=\"margin:0 0 12px;\">“Finish the IOCs; the vendor's advisory is linked.”</p>"
                : "<p style=\"margin:0 0 12px;\">“I'm out at a conference that day.”</p>",
            ["DecisionNote"] = t == EmailTemplateCatalog.RotationDeclined ? " “I'm on leave that week.”" : ": “Happy to.”",
            ["RecordedBy"] = "Robin",
            ["Name"] = "Robin",
            ["Period"] = today.ToString("dddd, MMMM d", CultureInfo.InvariantCulture),
            ["Cadence"] = "daily",
            ["DueSoonCount"] = "1",
            ["NewCount"] = "1",
            ["OverdueList"] = ReminderService.ListHeading("Overdue", top: 8) + ActionEmails.ActionTable(sample.Skip(1), today, baseUrl, clock.Days),
            ["DueSoonList"] = ReminderService.ListHeading("Due today or the next business day", top: 14) + ActionEmails.ActionTable(sample.Take(1), today, baseUrl, clock.Days),
            ["NewList"] = ReminderService.ListHeading("New to you since your last digest", top: 14) + ActionEmails.ActionTable(SampleNew(today), today, baseUrl, clock.Days),
            ["FromTeam"] = "Vulnerability management",
            ["By"] = "Robin",
            ["Reason"] = "The fix is a firewall change, which is theirs.",
            ["Contact"] = "Alex",
            ["From"] = clock.TeamName,
            ["Requests"] = "2 requests",
            ["RequestList"] = ReminderService.RequestList(SampleExternal(today), today, clock.Days),
            ["Days"] = "5 business days",
            ["WaitingList"] = ReminderService.WaitingList([(44, "psirt@vendor.example", today.AddDays(-7))]),
            ["Writer"] = "Sam",
            ["Before"] = "Robin",
            ["Article"] = "Fortinet FortiOS SSL-VPN heap overflow exploited",
            ["ArticleLink"] = " (" + Link("open it", "articles") + ")",
        };
        return values;
    }

    private static List<ActionItem> SampleActions(DateOnly today) =>
    [
        new() { Number = 41, Title = "Block the phishing domains from today's brief at the mail gateway", Kind = ActionKind.Block, Priority = Priority.P2, AssigneeName = "Robin", DueDate = today, Status = ActionStatus.Open },
        new() { Number = 42, Title = "Hunt for the loader's scheduled task across endpoints", Kind = ActionKind.ThreatHunt, Priority = Priority.P1, AssigneeName = "Sam", DueDate = today.AddDays(-2), Status = ActionStatus.InProgress },
    ];

    private static List<ActionItem> SampleOutreach(DateOnly today) =>
    [
        new() { Number = 44, Title = "Ask the VPN vendor whether our version is affected", Kind = ActionKind.Outreach, Priority = Priority.P2, AssigneeName = "Robin", DueDate = today.AddDays(2), Status = ActionStatus.InProgress },
    ];

    private static List<ActionItem> SampleExternal(DateOnly today) =>
    [
        new() { Number = 45, Title = "Block the phishing domains at the network edge", Description = "Add the three domains in the attached list to the outbound block list.", Kind = ActionKind.Block, Priority = Priority.P2, DueDate = today.AddDays(-3), Status = ActionStatus.Tracking, TicketUrl = "https://tickets.example.org/NET-1042" },
        new() { Number = 46, Title = "Confirm the VPN appliances run the fixed version", Kind = ActionKind.PatchRemediate, Priority = Priority.P1, DueDate = today.AddDays(1), Status = ActionStatus.Tracking },
    ];

    private static List<ActionItem> SampleNew(DateOnly today) =>
    [
        new() { Number = 43, Title = "Review the new detection rule's false positives", Kind = ActionKind.Other, Priority = Priority.P3, AssigneeName = "Robin", DueDate = today.AddDays(9), Status = ActionStatus.Open },
    ];

    private static List<ActionItem> SampleClosed(DateOnly today) =>
    [
        new() { Number = 39, Title = "Patch the VPN appliances against the edge zero-day", Kind = ActionKind.PatchRemediate, Priority = Priority.P1, AssigneeName = "Robin", DueDate = today.AddDays(-3), ClosedDate = today.AddDays(-1), Outcome = ActionOutcome.Remediated, Status = ActionStatus.Done },
    ];

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the email templates.");
    }
}
