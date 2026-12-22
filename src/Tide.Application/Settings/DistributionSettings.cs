using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Distribution;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Settings;

/// <summary>The defaults for how briefs are cut (config section <c>Distribution</c>); admins can override them in the app.</summary>
public sealed class DistributionOptions
{
    /// <summary>The highest TLP the company-wide (public) edition carries.</summary>
    public TlpLevel PublicMaxTlp { get; set; } = TlpLevel.Green;

    /// <summary>The highest TLP the team edition (and the meeting) carries. RED is for named recipients, so not by
    /// default.</summary>
    public TlpLevel TeamMaxTlp { get; set; } = TlpLevel.AmberStrict;

    /// <summary>Who the team edition is emailed to, until an administrator sets the list in the app.</summary>
    public string[] TeamRecipients { get; set; } = [];

    /// <summary>Who the company-wide edition is emailed to (often one distribution list), until set in the app.</summary>
    public string[] PublicRecipients { get; set; } = [];

    /// <summary>Who also gets the team edition's flashes (ADR 0032), never its daily brief, until set in the app.</summary>
    public string[] TeamUrgentRecipients { get; set; } = [];

    /// <summary>Who also gets the company-wide edition's flashes, never its daily brief, until set in the app.</summary>
    public string[] PublicUrgentRecipients { get; set; } = [];

    /// <summary>Whether a brief isn't finished until someone confirms its SharePoint copy was posted.</summary>
    public bool RequireSharePoint { get; set; }
}

/// <summary>The edition ceilings and recipient lists in force: the administered value when one is saved, else the
/// configured default.</summary>
public sealed class DistributionSettings(IAppDbContextFactory dbs, ICurrentUser user, IOptions<DistributionOptions> defaults,
    Briefs.IMeetingsInProgress? meetings = null, Distribution.EmailBoundary? boundary = null)
{
    public const string PublicMaxTlpKey = "Distribution:PublicMaxTlp";
    public const string TeamMaxTlpKey = "Distribution:TeamMaxTlp";
    public const string TeamRecipientsKey = "Distribution:TeamRecipients";
    public const string PublicRecipientsKey = "Distribution:PublicRecipients";
    public const string TeamUrgentRecipientsKey = "Distribution:TeamUrgentRecipients";
    public const string PublicUrgentRecipientsKey = "Distribution:PublicUrgentRecipients";

    /// <summary>The most addresses one edition's list may hold (a large audience is a distribution list).</summary>
    public const int MaxRecipients = 200;

    internal static readonly char[] Separators = [';', ',', ' ', '\t', '\r', '\n'];

    /// <summary>The ceilings in force. Read wherever a brief is cut (the brief page, present mode, the editor's preview,
    /// the sends): the team edition's readers, and a Visitor in a live meeting (its slides are cut by them).</summary>
    public async Task<(TlpLevel Public, TlpLevel Team)> GetAsync(CancellationToken ct = default)
    {
        if (!user.Has(Permission.ReadTeamEdition) && !Briefs.MeetingAccess.SeatedAnywhere(user, meetings)) throw new ForbiddenException("You don't have access to the edition settings.");
        return await ReadAsync(ct);
    }

    /// <summary>The ceilings in force, for a background job that has no user to check (the webhooks hold to the team
    /// edition's).</summary>
    internal async Task<(TlpLevel Public, TlpLevel Team)> ReadAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        return await CeilingsIn(db, ct);
    }

    private async Task<(TlpLevel Public, TlpLevel Team)> CeilingsIn(IAppDbContext db, CancellationToken ct)
    {
        var (pub, team) = await StoredCeilingsIn(db, ct);
        return (HeldPublic(pub, team), team);
    }

    /// <summary>The public ceiling in force: the public edition never carries more than the team one.</summary>
    internal static TlpLevel HeldPublic(TlpLevel pub, TlpLevel team) => pub > team ? team : pub;

    // The ceilings as saved (else configured), the public one not yet held to the team's.
    private async Task<(TlpLevel Public, TlpLevel Team)> StoredCeilingsIn(IAppDbContext db, CancellationToken ct)
    {
        var saved = await db.Settings.AsNoTracking()
            .Where(s => s.Key == PublicMaxTlpKey || s.Key == TeamMaxTlpKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var pub = saved.TryGetValue(PublicMaxTlpKey, out var p) && Tlp.Parse(p) is { } pv ? pv : defaults.Value.PublicMaxTlp;
        var team = saved.TryGetValue(TeamMaxTlpKey, out var t) && Tlp.Parse(t) is { } tv ? tv : defaults.Value.TeamMaxTlp;
        return (pub, team);
    }

    /// <summary>Saves the edition ceilings. A page passes the ceilings it showed when it loaded as <paramref name="loaded"/>:
    /// then only one changed on it is saved, so another administrator's change to the other stands, and one changed here
    /// that someone else has changed since is refused (<see cref="Articles.StaleEditException"/>) rather than put back.</summary>
    public async Task SaveAsync(TlpLevel publicMax, TlpLevel teamMax, (TlpLevel Public, TlpLevel Team)? loaded = null,
        bool confirmOutside = false, CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the edition ceilings.");
        Tlp.Checked(publicMax);
        Tlp.Checked(teamMax);
        if (publicMax.Above(teamMax)) throw new ArgumentException("The public edition can't carry more than the team edition.");
        // Without loaded, both are saved.
        bool pubChanged = loaded?.Public != publicMax, teamChanged = loaded?.Team != teamMax;
        if (!pubChanged && !teamChanged) return;
        // Checked against the ceilings in force, read in the context that saves, before anything changes.
        Task CheckRaised(IAppDbContext db, (TlpLevel Public, TlpLevel Team) now) => confirmOutside ? Task.CompletedTask
            : CheckRaisedAsync(db, now, pubChanged ? publicMax : null, teamChanged ? teamMax : null, ct);
        if (loaded is not { } was)
        {
            await using var db = await dbs.CreateAsync(ct);
            await CheckRaised(db, await CeilingsIn(db, ct));
            await Upsert(db, PublicMaxTlpKey, publicMax.ToString(), ct);
            await Upsert(db, TeamMaxTlpKey, teamMax.ToString(), ct);
            await db.SaveChangesAsync(ct);
            return;
        }
        await Serialized(async db =>
        {
            var now = await CeilingsIn(db, ct);
            await CheckRaised(db, now);
            var stale = false;
            var pub = StaleMerge.Pick(publicMax, was.Public, now.Public, ref stale);
            var team = StaleMerge.Pick(teamMax, was.Team, now.Team, ref stale);
            // The one left alone here stays as it is now, which someone else may have changed: the pair must still hold.
            if (stale || pub > team) throw Stale();
            if (pubChanged) await Upsert(db, PublicMaxTlpKey, publicMax.ToString(), ct);
            if (teamChanged) await Upsert(db, TeamMaxTlpKey, teamMax.ToString(), ct);
            // A public ceiling stored above the team one (an import can leave one) is held down to it: raising the team
            // ceiling would lift it unseen and unconfirmed, so it's kept at what was in force.
            if (teamChanged && !pubChanged && (await StoredCeilingsIn(db, ct)).Public != pub) await Upsert(db, PublicMaxTlpKey, pub.ToString(), ct);
        }, ct);
    }

    // The check and the save it guards in one serializable transaction, as the other settings on the Access page are saved.
    private Task Serialized(Func<IAppDbContext, Task> change, CancellationToken ct) => StaleSave.SerializedAsync(dbs, Stale(), change, ct);

    // The review rule's save, on the same page, refuses in the same words.
    internal static Articles.StaleEditException Stale() => new("Someone else changed a setting you changed here since you " +
        "opened this page, so nothing was saved. Reload to see their change, then make yours again.");

    /// <summary>The addresses an edition is emailed to: read by whoever may send it (the plan, the send, the send dialog)
    /// and by administrators (who hold every permission).</summary>
    public async Task<IReadOnlyList<string>> GetRecipientsAsync(Edition edition, CancellationToken ct = default)
    {
        if (!user.Has(Permission.PresentBriefs)) throw new ForbiddenException("Only analysts can see who the brief is sent to.");
        await using var db = await dbs.CreateAsync(ct);
        return await RecipientsIn(db, edition, ct);
    }

    /// <summary>An edition's urgent list (ADR 0032): who gets its flashes besides its own list, never its daily brief. It
    /// holds to the edition's ceiling, having none of its own. Read as <see cref="GetRecipientsAsync"/> is.</summary>
    public async Task<IReadOnlyList<string>> GetUrgentRecipientsAsync(Edition edition, CancellationToken ct = default)
    {
        RequireFlashRecipients();
        await using var db = await dbs.CreateAsync(ct);
        return await RecipientsIn(db, edition, ct, urgent: true);
    }

    /// <summary>Who an edition's flash goes to: its list, then its urgent list, each address once; and how many of them
    /// are on the urgent list alone.</summary>
    public async Task<(IReadOnlyList<string> All, int UrgentOnly)> GetFlashRecipientsAsync(Edition edition, CancellationToken ct = default)
    {
        RequireFlashRecipients();
        await using var db = await dbs.CreateAsync(ct);
        return await FlashListIn(db, edition, ct);
    }

    private async Task<(IReadOnlyList<string> All, int UrgentOnly)> FlashListIn(IAppDbContext db, Edition edition, CancellationToken ct)
    {
        var own = await RecipientsIn(db, edition, ct);
        var all = own.Concat(await RecipientsIn(db, edition, ct, urgent: true)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (all, all.Count - own.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private void RequireFlashRecipients()
    {
        if (!user.Has(Permission.PresentBriefs)) throw new ForbiddenException("Only analysts can see who a flash is sent to.");
    }

    private async Task<IReadOnlyList<string>> RecipientsIn(IAppDbContext db, Edition edition, CancellationToken ct, bool urgent = false)
    {
        var (key, configured) = ListOf(edition, urgent);
        var saved = await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return Split(saved ?? string.Join(';', configured ?? []));
    }


    // An edition's list, or its urgent list: its settings key and the server's default.
    private (string Key, string[]? Defaults) ListOf(Edition edition, bool urgent)
    {
        var d = defaults.Value;
        return (edition, urgent) switch
        {
            (Edition.Public, false) => (PublicRecipientsKey, d.PublicRecipients),
            (Edition.Public, true) => (PublicUrgentRecipientsKey, d.PublicUrgentRecipients),
            (_, false) => (TeamRecipientsKey, d.TeamRecipients),
            _ => (TeamUrgentRecipientsKey, d.TeamUrgentRecipients),
        };
    }

    /// <summary>Saves an edition's urgent list as its own list is saved: administrators only, every address valid, and one
    /// outside the organization that the list didn't have refused (<see cref="Distribution.OutsideAddressesException"/>)
    /// unless <paramref name="confirmOutside"/>. An empty list means the edition's flashes go to its own list alone.</summary>
    public async Task SaveUrgentRecipientsAsync(Edition edition, string? addresses, bool confirmOutside = false, CancellationToken ct = default)
    {
        RequireUrgentAdmin();
        var value = CheckedRecipients(addresses);
        if (!confirmOutside) await CheckOutsideAsync([(edition, value)], ct, urgent: true);
        await using var db = await dbs.CreateAsync(ct);
        await Upsert(db, ListOf(edition, urgent: true).Key, value, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Saves both editions' urgent lists, both or neither, as their own lists are
    /// saved: each checked before either is saved, and with <paramref name="loaded"/> (the lists as the
    /// page showed them) only a list changed here is saved, and one someone else has changed since is refused
    /// (<see cref="Articles.StaleEditException"/>).</summary>
    public async Task SaveUrgentRecipientsAsync(string? teamAddresses, string? publicAddresses, bool confirmOutside = false,
        (string? Team, string? Public)? loaded = null, CancellationToken ct = default)
    {
        RequireUrgentAdmin();
        await SaveListsAsync(teamAddresses, publicAddresses, confirmOutside, loaded, urgent: true, ct);
    }

    private void RequireUrgentAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change who a flash is sent to.");
    }

    /// <summary>Saves an edition's recipient list (addresses separated by commas, semicolons or lines). Every address must
    /// be a valid one; an empty list means the edition isn't emailed. An address outside the organization that the list
    /// didn't have is refused (<see cref="Distribution.OutsideAddressesException"/>, naming it) unless
    /// <paramref name="confirmOutside"/>.</summary>
    public async Task SaveRecipientsAsync(Edition edition, string? addresses, bool confirmOutside = false, CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change who the brief is sent to.");
        var value = CheckedRecipients(addresses);
        await using var db = await dbs.CreateAsync(ct);
        if (!confirmOutside) await CheckOutsideAsync([(edition, value)], ct);
        await Upsert(db, edition == Edition.Public ? PublicRecipientsKey : TeamRecipientsKey, value, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Saves both editions' recipient lists, both or neither: each is checked before either is saved, so a bad
    /// address in one list, or an outside one not confirmed, leaves the other as it was too. A page passes the lists it
    /// showed when it loaded as <paramref name="loaded"/>: then only a list changed on it is saved, so another
    /// administrator's change to the other stands (an address they took off isn't put back), and a list changed here that
    /// someone else has changed since is refused (<see cref="Articles.StaleEditException"/>) rather than put back.</summary>
    public async Task SaveRecipientsAsync(string? teamAddresses, string? publicAddresses, bool confirmOutside = false,
        (string? Team, string? Public)? loaded = null, CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change who the brief is sent to.");
        await SaveListsAsync(teamAddresses, publicAddresses, confirmOutside, loaded, urgent: false, ct);
    }

    // Both editions' lists (or both urgent lists), both or neither, as SaveRecipientsAsync says.
    private async Task SaveListsAsync(string? teamAddresses, string? publicAddresses, bool confirmOutside,
        (string? Team, string? Public)? loaded, bool urgent, CancellationToken ct)
    {
        List<(Edition Edition, string Value, string? Was)> lists =
        [
            (Edition.Team, CheckedRecipients(teamAddresses), loaded?.Team),
            (Edition.Public, CheckedRecipients(publicAddresses), loaded?.Public),
        ];
        if (loaded is not null) lists.RemoveAll(l => l.Value == Stored(l.Was));
        if (lists.Count == 0) return;
        if (!confirmOutside) await CheckOutsideAsync(lists.Select(l => (l.Edition, l.Value)).ToList(), ct, urgent);
        await Serialized(async db =>
        {
            foreach (var (edition, value, was) in lists)
            {
                var now = string.Join("; ", await RecipientsIn(db, edition, ct, urgent));
                if (loaded is not null && StaleMerge.Conflicts(Stored(was), value, now)) throw Stale();
                await Upsert(db, ListOf(edition, urgent).Key, value, ct);
            }
        }, ct);
    }

    // A list as a page showed it, as it would be stored, to compare with what it sends and with what's in force now.
    private static string Stored(string? addresses) => string.Join("; ", Split(addresses ?? ""));

    // An edition goes to everyone on its list with all it carries: the team edition up to its ceiling (AMBER by default),
    // so an address outside the organization is one more way for it to leave. Each one the list didn't already have is
    // confirmed, naming it and what the edition carries; both lists' at once, so confirming one never passes the other's.
    // An urgent list gets the edition's flashes, cut at the same ceiling, so it's confirmed the same way.
    private async Task CheckOutsideAsync(IReadOnlyList<(Edition Edition, string Value)> lists, CancellationToken ct, bool urgent = false)
    {
        var inside = boundary.CurrentOrUnknown();
        var added = new List<(Edition Edition, string Address)>();
        await using (var db = await dbs.CreateAsync(ct))
            foreach (var (edition, value) in lists)
            {
                var had = await RecipientsIn(db, edition, ct, urgent);
                added.AddRange(inside.Outside(Split(value).Except(had, StringComparer.OrdinalIgnoreCase)).Select(a => (edition, a)));
            }
        if (added.Count == 0) return;
        var (pub, team) = await ReadAsync(ct);
        inside.Check(added.Select(a => ((string?)a.Address, urgent
            ? $"The {(a.Edition == Edition.Public ? "company-wide" : "team")} edition's flashes go there with everything marked up to {Tlp.Label(a.Edition == Edition.Public ? pub : team)}."
            : GoesThere(a.Edition, a.Edition == Edition.Public ? pub : team))), confirmed: false);
    }

    // An address outside was confirmed at the marking its edition carried then: a ceiling raised (a null one isn't being
    // saved) sends it more, so each one on that edition's list is confirmed again, naming the new marking.
    private async Task CheckRaisedAsync(IAppDbContext db, (TlpLevel Public, TlpLevel Team) inForce, TlpLevel? publicMax, TlpLevel? teamMax,
        CancellationToken ct)
    {
        var (pub, team) = inForce;
        var raised = new List<(string? Address, string Consequence)>();
        foreach (var (edition, max, now) in new[] { (Edition.Public, publicMax, pub), (Edition.Team, teamMax, team) })
            if (max > now)
                // Its urgent list too: it gets the edition's flashes, cut at the same ceiling.
                raised.AddRange((await FlashListIn(db, edition, ct)).All
                    .Select(a => ((string?)a, GoesThere(edition, max.Value, "will go"))));
        boundary.CurrentOrUnknown().Check(raised, confirmed: false);
    }

    // What an edition sends an address on its list, for the question that confirms one outside the organization.
    private static string GoesThere(Edition edition, TlpLevel max, string goes = "goes") =>
        $"The {(edition == Edition.Public ? "company-wide" : "team")} edition {goes} there with everything marked up to {Tlp.Label(max)}.";

    // A recipient list as it's stored, or an ArgumentException saying what's wrong.
    private static string CheckedRecipients(string? addresses) => CheckedAddresses(addresses,
        MaxRecipients, $"A list can hold at most {MaxRecipients} addresses; use a distribution list for more.",
        4000, "That list is too long; use a distribution list.");

    /// <summary>
    /// Addresses as they're kept ("a@x.org; b@x.org"), the brief's recipients or an outreach email's: separated by
    /// semicolons, commas, spaces or lines, each a valid address (the first few that aren't are named), repeats dropped ignoring
    /// case. More than <paramref name="maxCount"/>, or longer than <paramref name="maxLength"/> written out, is refused
    /// in the caller's words. None at all is "".
    /// </summary>
    internal static string CheckedAddresses(string? addresses, int maxCount, string tooMany, int maxLength, string tooLong)
    {
        var raw = (addresses ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var bad = raw.Where(a => !IsAddress(a)).ToList();
        if (bad.Count > 0) throw new ArgumentException($"Not an email address: {string.Join(", ", bad.Take(3))}{(bad.Count > 3 ? "…" : "")}");
        var kept = raw.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (kept.Count > maxCount) throw new ArgumentException(tooMany);
        var value = string.Join("; ", kept);
        if (value.Length > maxLength) throw new ArgumentException(tooLong);
        return value;
    }

    private static List<string> Split(string value) => value
        .Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(IsAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    internal static bool IsAddress(string a) =>
        System.Net.Mail.MailAddress.TryCreate(a, out var parsed) && parsed.Address.Equals(a, StringComparison.OrdinalIgnoreCase);

    private async Task Upsert(IAppDbContext db, string key, string value, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) db.Settings.Add(row = new AppSetting { Key = key });
        row.Value = value;
        row.UpdatedAtUtc = DateTimeOffset.UtcNow;
        row.UpdatedBy = user.UserId;
    }
}
