using System.Globalization;
using System.Net.Mail;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Distribution;
using Tide.Application.Org;
using Tide.Application.Preferences;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using static Tide.Application.Distribution.EmailComposer;

namespace Tide.Application.Rotation;

/// <summary>Who presents the brief on a day: the analyst, and whether that's the week's regular analyst or an approved change.</summary>
public sealed record RotationDay(DateOnly Date, string? AnalystId, string? AnalystName, string? RegularId, string? RegularName, Guid? ChangeId)
{
    public bool IsChanged => ChangeId is not null && AnalystId != RegularId;
}

/// <summary>A week of the rota as the admin page shows it: who has it, whether by hand (an exception), and, from this week
/// on, who the cycle gives it.</summary>
public sealed record RotaWeek(DateOnly Week, string? AnalystId, string? AnalystName, bool IsException, string? CycleId, string? CycleName);

/// <summary>
/// What setting a week did to its presented days: those kept for whoever presented them, or, as a correction, those
/// changed to the new analyst.
/// </summary>
public sealed record WeekSet(IReadOnlyList<(DateOnly Date, string AnalystName)> Kept, IReadOnlyList<DateOnly> Corrected);

/// <summary>A run of consecutive business days one analyst presents the brief.</summary>
public sealed record RotationRun(string AnalystId, string AnalystName, DateOnly From, DateOnly To);

/// <summary>What's coming up for a person: their next brief days, and requests waiting on them or on others.</summary>
public sealed record Upcoming(IReadOnlyList<RotationRun> MyRuns, IReadOnlyList<RotationChange> ToApprove, IReadOnlyList<RotationChange> MyRequests);

/// <summary>A swap or cover as the request form fills it in.</summary>
public sealed class RotationRequest
{
    public RotationChangeKind Kind { get; set; } = RotationChangeKind.Cover;

    /// <summary>Whose days are given away: blank for the current user (only an administrator names someone else).</summary>
    public string? RequesterId { get; set; }
    public string PartnerId { get; set; } = "";
    public DateOnly GiveFrom { get; set; }
    public DateOnly GiveTo { get; set; }
    public DateOnly? TakeFrom { get; set; }
    public DateOnly? TakeTo { get; set; }
    public string? Note { get; set; }
}

/// <summary>Looks up who presents the brief on a day. Used when a brief is started, and by the reminders.</summary>
public interface IPresenterLookup
{
    Task<(string Id, string Name)?> PresenterAsync(DateOnly date, CancellationToken ct = default);
}

/// <summary>
/// The brief rotation (who presents the daily brief; not an on-call schedule): a weekly rota handed out from an ordered roster, and day-level changes on top of it. An analyst
/// asks a colleague to cover some of their days, or to swap days or weeks; only that colleague approves, and the
/// manager is emailed a notice of every approved change. An administrator keeps the roster and the rota, can arrange
/// cover on someone's behalf (still approved by the colleague taking it on), and can undo a change.
/// </summary>
public sealed class RotationService(IAppDbContextFactory dbs, ICurrentUser user, OrgClock clock, IEmailSender email, IOptions<AppOptions> app, EmailTemplateStore? templates = null,
    EmailBoundary? boundary = null, Briefs.IMeetingsInProgress? meetings = null)
    : IPresenterLookup
{
    public const string ManagerEmailsKey = "Rotation:ManagerEmails";

    /// <summary>The longest stretch one request can move, in business days (four weeks).</summary>
    public const int MaxRequestDays = 20;

    public DateOnly Today => clock.Today;

    public static DateOnly WeekStart(DateOnly d) => d.AddDays(-DaysFromMonday(d.DayOfWeek));

    /// <summary>How many days <paramref name="day"/> falls after the Monday that starts its week.</summary>
    public static int DaysFromMonday(DayOfWeek day) => ((int)day + 6) % 7;

    /// <summary>The working days from <paramref name="from"/> to <paramref name="to"/>: a holiday has no presenter.</summary>
    public static IEnumerable<DateOnly> BusinessDays(DateOnly from, DateOnly to, WorkingDays workingDays)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
            if (workingDays.IsWorkingDay(d)) yield return d;
    }

    /// <summary>Consecutive working days with the same analyst, as runs (a weekend or holiday doesn't break a run).</summary>
    public static IReadOnlyList<RotationRun> Runs(IEnumerable<RotationDay> days, WorkingDays? workingDays = null)
    {
        var w = workingDays ?? WorkingDays.Weekdays;
        var runs = new List<RotationRun>();
        foreach (var d in days.Where(d => d.AnalystId is not null).OrderBy(d => d.Date))
        {
            if (runs.Count > 0 && runs[^1].AnalystId == d.AnalystId && w.Next(runs[^1].To) == d.Date)
                runs[^1] = runs[^1] with { To = d.Date };
            else runs.Add(new RotationRun(d.AnalystId!, d.AnalystName!, d.Date, d.Date));
        }
        return runs;
    }

    // --- who presents ---------------------------------------------------------------------------------------------

    public async Task<(string Id, string Name)?> PresenterAsync(DateOnly date, CancellationToken ct = default)
    {
        var days = await DaysAsync(date, date, ct);
        var day = days.Count > 0 ? days[0] : null;
        return day?.AnalystId is { } id ? (id, day.AnalystName!) : null;
    }

    /// <summary>Who presents the brief each business day from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public async Task<IReadOnlyList<RotationDay>> CalendarAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        RequireRead();
        if (to.DayNumber - from.DayNumber > 400) throw new ArgumentException("Choose a range of a year or less.");
        return await DaysAsync(from, to, ct);
    }

    private async Task<IReadOnlyList<RotationDay>> DaysAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var firstWeek = WeekStart(from);
        var weeks = await db.RotationWeeks.AsNoTracking().Where(w => w.WeekStart >= firstWeek && w.WeekStart <= to).ToDictionaryAsync(w => w.WeekStart, ct);
        var overrides = await db.RotationOverrides.AsNoTracking().Where(o => o.Date >= from && o.Date <= to).ToDictionaryAsync(o => o.Date, ct);
        return BusinessDays(from, to, clock.Days).Select(d =>
        {
            var week = weeks.GetValueOrDefault(WeekStart(d));
            var o = overrides.GetValueOrDefault(d);
            return new RotationDay(d, o?.AnalystId ?? week?.AnalystId, o?.AnalystName ?? week?.AnalystName, week?.AnalystId, week?.AnalystName, o?.ChangeId);
        }).ToList();
    }

    /// <summary>What's coming up for the current user over the next couple of months.</summary>
    public async Task<Upcoming> UpcomingAsync(CancellationToken ct = default)
    {
        RequireRead();
        var today = clock.Today;
        var days = await DaysAsync(today, today.AddDays(70), ct);
        await using var db = await dbs.CreateAsync(ct);
        var pending = await db.RotationChanges.AsNoTracking().Where(c => c.Status == RotationChangeStatus.Pending
            && (c.PartnerId == user.UserId || c.RequesterId == user.UserId || c.CreatedById == user.UserId)).ToListAsync(ct);
        return new Upcoming(Runs(days, clock.Days).Where(r => r.AnalystId == user.UserId).ToList(),
            pending.Where(c => c.PartnerId == user.UserId).OrderBy(c => c.GiveFrom).ToList(),
            pending.Where(c => c.PartnerId != user.UserId).OrderBy(c => c.GiveFrom).ToList());
    }

    /// <summary>Recent and upcoming changes (any status), newest first.</summary>
    public async Task<IReadOnlyList<RotationChange>> ChangesAsync(int take = 50, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await db.RotationChanges.AsNoTracking().OrderByDescending(c => c.CreatedAtUtc).Take(take).ToListAsync(ct);
    }

    // --- the roster and the rota (administrators) ----------------------------------------------------------------

    /// <summary>Everyone in the cycle, in its order; with <paramref name="activeOnly"/>, only those in it this week.</summary>
    public async Task<IReadOnlyList<RotationMember>> MembersAsync(bool activeOnly = false, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var thisWeek = WeekStart(clock.Today);
        return InOrder(await db.RotationMembers.AsNoTracking().ToListAsync(ct)).Where(m => !activeOnly || m.InOn(thisWeek)).ToList();
    }

    /// <summary>
    /// Adds someone to the cycle, or brings back someone who left: from the week of <paramref name="joinsOn"/> (null, or a
    /// week already begun: from now), next after <paramref name="after"/> in its order (null: at the end; "" at the start).
    /// Weeks before they join stay as they are. Returns how many coming weeks moved (<see cref="KeepFilledAsync"/>).
    /// </summary>
    public Task<int> AddMemberAsync(string userId, string displayName, DateOnly? joinsOn = null, string? after = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("Choose a person.");
        var id = userId.Trim();
        return ChangeCycleAsync((db, all) =>
        {
            var member = all.Find(m => m.UserId == id);
            if (member is null)
            {
                member = new RotationMember { UserId = id, DisplayName = ArticleService.Clean(displayName, 256) };
                db.RotationMembers.Add(member);
            }
            else all.Remove(member);
            member.JoinsOn = UpcomingWeek(joinsOn, clock.Today);
            member.LeavesOn = null;
            // After whoever's named: at the end when that's nobody, or someone not in the cycle.
            var at = after switch
            {
                null => all.Count,
                "" => 0,
                _ => all.FindIndex(m => m.UserId == after) is var i and >= 0 ? i + 1 : all.Count,
            };
            all.Insert(at, member);
            for (var i = 0; i < all.Count; i++) all[i].SortOrder = i;
        }, ct);
    }

    /// <summary>Sets the week someone joins the cycle (null, or a week already begun: they're in it now). Returns how many
    /// coming weeks moved.</summary>
    public Task<int> SetJoiningAsync(string userId, DateOnly? joinsOn, CancellationToken ct = default) =>
        ChangeMemberAsync(userId, m => m.JoinsOn = UpcomingWeek(joinsOn, clock.Today), ct);

    /// <summary>
    /// Sets the week someone leaves the cycle, from which their weeks go round to the others (weeks before stay theirs);
    /// null keeps them. A week already begun takes them out from now. Returns how many coming weeks moved.
    /// </summary>
    public Task<int> SetLeavingAsync(string userId, DateOnly? leavesOn, CancellationToken ct = default) =>
        ChangeMemberAsync(userId, m =>
        {
            m.LeavesOn = leavesOn is { } d ? UpcomingWeek(d, clock.Today) ?? WeekStart(clock.Today) : null;
            // Leaving on or before the week they'd join: they don't join, and are out from now.
            if (m is { JoinsOn: { } joins, LeavesOn: { } leaves } && leaves <= joins) (m.JoinsOn, m.LeavesOn) = (null, WeekStart(clock.Today));
        }, ct);

    public Task<int> MoveMemberAsync(string userId, int by, CancellationToken ct = default) =>
        ChangeCycleAsync((_, all) => AdminLists.Move(all, all.FindIndex(m => m.UserId == userId), by, (m, i) => m.SortOrder = i), ct);

    private Task<int> ChangeMemberAsync(string userId, Action<RotationMember> change, CancellationToken ct) =>
        ChangeCycleAsync((_, all) =>
        {
            var m = all.Find(x => x.UserId == userId) ?? throw new KeyNotFoundException("They aren't in the rotation.");
            change(m);
            if (m is { JoinsOn: { } joins, LeavesOn: { } leaves } && leaves <= joins) throw new ArgumentException("They'd leave before they join: choose an earlier week.");
        }, ct);

    // Every change to the cycle, in one go: the cycle started first if it hasn't, from the order as it was; the change, to
    // the members in their order; then the coming weeks filled from the cycle as it is now. Returns how many moved.
    private async Task<int> ChangeCycleAsync(Action<IAppDbContext, List<RotationMember>> change, CancellationToken ct)
    {
        RequireAdmin();
        return await OneAtATimeAsync(async db =>
        {
            await StartCycleAsync(db, ct);
            change(db, InOrder(await db.RotationMembers.ToListAsync(ct)));
            await db.SaveChangesAsync(ct);
            return await FillAsync(db, ct);
        }, ct);
    }

    /// <summary>The Monday of the week <paramref name="day"/> is in, when that week is still to come; null for none, or for
    /// a week already begun on <paramref name="today"/> (that's now).</summary>
    public static DateOnly? UpcomingWeek(DateOnly? day, DateOnly today) => day is { } d && WeekStart(d) > WeekStart(today) ? WeekStart(d) : null;

    // ---- the cycle ---------------------------------------------------------------------------------------------------

    /// <summary>How many weeks, from this one, the cycle keeps filled.</summary>
    public const int CycleWeeks = 16;

    /// <summary>The setting that marks the cycle has started: from then, weeks set by hand to someone it doesn't give are
    /// its exceptions, and the rest follow it.</summary>
    public const string CycleSinceKey = "Rotation:CycleSince";

    // Whole weeks from one Monday to another.
    private static int WeeksFrom(DateOnly from, DateOnly to) => (to.DayNumber - from.DayNumber) / 7;

    /// <summary>
    /// Who the cycle gives each of <paramref name="weeks"/> weeks from <paramref name="from"/>: the next person in
    /// <paramref name="order"/> after the last, starting after <paramref name="after"/> (at the start when they're not in
    /// it), passing by whoever isn't in the cycle that week; null for a week nobody is.
    /// </summary>
    public static IReadOnlyList<RotationMember?> Plan(IReadOnlyList<RotationMember> order, string? after, DateOnly from, int weeks)
    {
        var plan = new List<RotationMember?>(weeks);
        var at = -1;
        for (var i = 0; i < order.Count; i++) if (order[i].UserId == after) at = i;
        for (var w = 0; w < weeks; w++)
        {
            var week = from.AddDays(7 * w);
            // The next in the order after the last, who's in the cycle that week; nobody when nobody is.
            RotationMember? next = null;
            for (var k = 1; k <= order.Count && next is null; k++)
                if (order[(at + k) % order.Count].InOn(week)) next = order[at = (at + k) % order.Count];
            plan.Add(next);
        }
        return plan;
    }

    // The cycle's people for the weeks from this one: carrying on after the last week up to this one that the cycle gave
    // (an exception doesn't move it: one made once its week had begun still says who the cycle gave it), at most a year
    // back. When that's this week, it's theirs: it isn't moved.
    private static async Task<IReadOnlyList<RotationMember?>> CycleAsync(IAppDbContext db, DateOnly thisWeek, int weeks, CancellationToken ct)
    {
        var order = InOrder(await db.RotationMembers.AsNoTracking().ToListAsync(ct));
        var anchor = await db.RotationWeeks.AsNoTracking()
            .Where(w => w.WeekStart <= thisWeek && w.WeekStart >= thisWeek.AddDays(-364) && (!w.IsException || w.CycleAnalystId != null))
            .OrderByDescending(w => w.WeekStart).FirstOrDefaultAsync(ct);
        var last = anchor?.CycleAnalystId ?? anchor?.AnalystId;
        if (anchor?.WeekStart == thisWeek)
        {
            var holder = order.Find(m => m.UserId == last) ?? new RotationMember { UserId = last!, DisplayName = anchor.AnalystName };
            return [holder, .. Plan(order, last, thisWeek.AddDays(7), weeks - 1)];
        }
        var from = anchor is null ? thisWeek : anchor.WeekStart.AddDays(7);
        var lead = WeeksFrom(from, thisWeek);
        return [.. Plan(order, last, from, lead + weeks).Skip(lead)];
    }

    // Who the cycle gives the week starting start (this week or one to come).
    private async Task<string?> CycleGivesAsync(IAppDbContext db, DateOnly start, CancellationToken ct)
    {
        var thisWeek = WeekStart(clock.Today);
        return (await CycleAsync(db, thisWeek, WeeksFrom(thisWeek, start) + 1, ct))[^1]?.UserId;
    }

    // The rows of the weeks from start, tracked or not.
    private static IQueryable<RotationWeek> WeeksOf(IQueryable<RotationWeek> rows, DateOnly start, int weeks) =>
        rows.Where(w => w.WeekStart >= start && w.WeekStart < start.AddDays(7 * weeks));

    /// <summary>
    /// The rota for <paramref name="weeks"/> weeks from <paramref name="from"/>: each week's analyst, whether it's an
    /// exception, and, from this week on, who the cycle gives it.
    /// </summary>
    public async Task<IReadOnlyList<RotaWeek>> RotaAsync(DateOnly from, int weeks, CancellationToken ct = default)
    {
        RequireRead();
        var start = WeekStart(from);
        var thisWeek = WeekStart(clock.Today);
        await using var db = await dbs.CreateAsync(ct);
        var rows = await WeeksOf(db.RotationWeeks.AsNoTracking(), start, weeks).ToDictionaryAsync(w => w.WeekStart, ct);
        var ahead = WeeksFrom(thisWeek, start.AddDays(7 * weeks));
        var cycle = ahead > 0 ? await CycleAsync(db, thisWeek, ahead, ct) : [];
        return [.. Enumerable.Range(0, weeks).Select(i =>
        {
            var week = start.AddDays(7 * i);
            var row = rows.GetValueOrDefault(week);
            var n = WeeksFrom(thisWeek, week);
            var c = n >= 0 && n < cycle.Count ? cycle[n] : null;
            return new RotaWeek(week, row?.AnalystId, row?.AnalystName, row?.IsException == true, c?.UserId, c?.DisplayName);
        })];
    }

    /// <summary>
    /// Keeps the next <see cref="CycleWeeks"/> weeks as the cycle gives them: a week nobody has, or one the cycle gave
    /// someone else (the cycle changed: a new order, someone joining or leaving), passes to whoever it gives now, through
    /// <see cref="SetWeekAsync"/>'s rules (days already presented keep their presenter). An exception stays; this week,
    /// once someone has it, isn't moved. Daily (the job); each change to the cycle does it too. Returns how many weeks it
    /// set.
    /// </summary>
    public Task<int> KeepFilledAsync(CancellationToken ct = default) => OneAtATimeAsync(async db =>
    {
        await StartCycleAsync(db, ct);
        return await FillAsync(db, ct);
    }, ct);

    private async Task<int> FillAsync(IAppDbContext db, CancellationToken ct)
    {
        if (!await db.RotationMembers.AnyAsync(ct)) return 0;
        var thisWeek = WeekStart(clock.Today);
        var cycle = await CycleAsync(db, thisWeek, CycleWeeks, ct);
        var rows = await WeeksOf(db.RotationWeeks.AsNoTracking(), thisWeek, CycleWeeks).ToDictionaryAsync(w => w.WeekStart, ct);
        var moved = 0;
        for (var i = 0; i < CycleWeeks; i++)
        {
            var week = thisWeek.AddDays(7 * i);
            var row = rows.GetValueOrDefault(week);
            if (row is { IsException: true } || row?.AnalystId == cycle[i]?.UserId || (row is not null && week == thisWeek)) continue;
            await SetWeekInAsync(db, week, cycle[i]?.UserId, false, false, ct);
            moved++;
        }
        await db.SaveChangesAsync(ct);
        return moved;
    }

    // The first time there's a cycle (someone in it), the coming weeks already set to someone it wouldn't give become
    // its exceptions, rather than being given away: an upgrade keeps the rota it had. Every one, however far ahead: those
    // past the weeks it fills come within them later, when this has run. Before any change to the cycle, so
    // that's the cycle as it was. Marks it started (the Rotation:CycleSince setting), and remembers that.
    private bool _cycleStarted;

    private async Task StartCycleAsync(IAppDbContext db, CancellationToken ct)
    {
        if (_cycleStarted) return;
        if (await db.Settings.AnyAsync(x => x.Key == CycleSinceKey, ct))
        {
            _cycleStarted = true;
            return;
        }
        if (!await db.RotationMembers.AnyAsync(ct)) return;
        var thisWeek = WeekStart(clock.Today);
        var rows = await db.RotationWeeks.Where(w => w.WeekStart >= thisWeek).OrderBy(w => w.WeekStart).ToListAsync(ct);
        var cycle = rows.Count == 0 ? [] : await CycleAsync(db, thisWeek, WeeksFrom(thisWeek, rows[^1].WeekStart) + 1, ct);
        foreach (var row in rows)
            row.IsException |= row.AnalystId != cycle[WeeksFrom(thisWeek, row.WeekStart)]?.UserId;
        var now = DateTimeOffset.UtcNow;
        await SystemStamps.WriteAsync(db, CycleSinceKey, now, now, ct);
        await db.SaveChangesAsync(ct);
        _cycleStarted = true;
    }

    /// <summary>Puts an exception back to the cycle: the week goes to whoever the cycle gives it.</summary>
    public async Task<WeekSet> ResetWeekAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        RequireAdmin();
        var start = WeekStart(weekStart);
        if (start < WeekStart(clock.Today)) throw new ArgumentException("A week gone by isn't the cycle's to change.");
        return await OneAtATimeAsync(async db =>
        {
            var set = await SetWeekInAsync(db, start, await CycleGivesAsync(db, start, ct), false, false, ct);
            await db.SaveChangesAsync(ct);
            return set;
        }, ct);
    }

    /// <summary>
    /// Sets (or, with no one, clears) a week's analyst. The week's days whose meeting was held (the brief presented or sent,
    /// or held and put back to ready: <see cref="HeldAsync"/>) keep whoever presented them, as days kept for them, and are
    /// returned in <see cref="WeekSet.Kept"/>; the rest pass to the new analyst. With <paramref name="correctPastDays"/>, an
    /// administrator's deliberate correction, those days change too, and the audit trail records it as a correction.
    /// A day an approved change moved stays with that change either way. Given to someone other than the cycle gives it,
    /// the week is an exception (a week gone by always is: the cycle carries on from the weeks it gave).
    /// </summary>
    public async Task<WeekSet> SetWeekAsync(DateOnly weekStart, string? userId, bool correctPastDays = false, CancellationToken ct = default)
    {
        RequireAdmin();
        var start = WeekStart(weekStart);
        var who = string.IsNullOrWhiteSpace(userId) ? null : userId;
        return await OneAtATimeAsync(async db =>
        {
            var cycled = start < WeekStart(clock.Today) ? null : await CycleGivesAsync(db, start, ct);
            // A coming week left empty by hand would only be filled again: the cycle keeps them all.
            if (who is null && cycled is not null) throw new ArgumentException("The cycle fills every coming week: give this one to someone instead.");
            var byHand = start < WeekStart(clock.Today) || who != cycled;
            var set = await SetWeekInAsync(db, start, who, correctPastDays, byHand, ct);
            await db.SaveChangesAsync(ct);
            return set;
        }, ct);
    }

    // Sets a week in db, unsaved.
    private async Task<WeekSet> SetWeekInAsync(IAppDbContext db, DateOnly start, string? userId, bool correctPastDays, bool isException, CancellationToken ct)
    {
        var end = start.AddDays(6);
        var row = await db.RotationWeeks.FirstOrDefaultAsync(w => w.WeekStart == start, ct);
        var was = row?.AnalystId;
        var wasName = row?.AnalystName;
        // An exception made once the week has begun remembers whoever the cycle had given it, so the coming weeks still
        // follow on from them; one made ahead doesn't, as the cycle can change before its week comes.
        var cycleGave = !isException ? null
            : row is { IsException: false } && start <= WeekStart(clock.Today) ? row.AnalystId
            : row?.CycleAnalystId;
        RotationMember? m = null;
        if (!string.IsNullOrWhiteSpace(userId))
            m = await db.RotationMembers.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct) ?? throw new ArgumentException("Add them to the rotation first.");
        if (m?.UserId == was && !correctPastDays)
        {
            // The same analyst: only whether it's an exception can change (put back to the cycle, or given by hand).
            if (row is not null) (row.IsException, row.CycleAnalystId) = (isException, cycleGave);
            return new WeekSet([], []);
        }

        var overrides = await db.RotationOverrides.Where(o => o.Date >= start && o.Date <= end).ToListAsync(ct);
        var days = BusinessDays(start, end, clock.Days).ToList();
        var briefs = await db.Briefs.AsNoTracking().Where(b => b.BriefDate >= start && b.BriefDate <= end).ToListAsync(ct);
        var held = await HeldAsync(db, briefs, ct);
        var heldBriefs = briefs.Where(b => held.Contains(b.Id)).ToDictionary(b => b.BriefDate);
        var heldDays = heldBriefs.Keys.ToHashSet();
        var kept = new List<(DateOnly, string)>();
        var corrected = new List<DateOnly>();
        foreach (var d in days.Where(heldDays.Contains))
        {
            var o = overrides.FirstOrDefault(x => x.Date == d);
            if (o?.ChangeId is not null) continue;   // an approved change moved it: not the week's to give
            // Whoever presented it: kept for them already, the week's analyst, or, in a week nobody had, whoever the brief names.
            (string? presenter, string? presenterName) = o is not null ? (o.AnalystId, o.AnalystName)
                : was is not null ? (was, wasName!)
                : PresentedBy(heldBriefs[d]);
            if (correctPastDays)
            {
                // The day follows the week again, kept or not before.
                if (o is not null) db.RotationOverrides.Remove(o);
                if (presenter != m?.UserId) corrected.Add(d);
            }
            else if (presenter == m?.UserId)
            {
                // Kept for the analyst the week goes back to: the week says so again.
                if (o is not null) db.RotationOverrides.Remove(o);
            }
            else if (presenter is not null)
            {
                // Kept for whoever presented it.
                if (o is null) db.RotationOverrides.Add(new RotationOverride { Date = d, AnalystId = presenter, AnalystName = presenterName!, ChangeId = null });
                kept.Add((d, presenterName!));
            }
        }

        if (m is null)
        {
            if (row is not null) db.RotationWeeks.Remove(row);
        }
        else
        {
            if (row is null) db.RotationWeeks.Add(row = new RotationWeek { WeekStart = start });
            row.AnalystId = m.UserId;
            row.AnalystName = m.DisplayName;
            (row.IsException, row.CycleAnalystId) = (isException, cycleGave);
            row.UpdatedAtUtc = DateTimeOffset.UtcNow;
            row.UpdatedBy = user.UserId;
            // The week's days that no change moves and that weren't presented pass to the new analyst, and so do their briefs.
            // In a week nobody had (was is null), a brief already started names whoever started it, and passes too.
            var moved = overrides.Select(o => o.Date).ToHashSet();
            await FollowAsync(db, days.Where(d => !moved.Contains(d) && !heldDays.Contains(d)).Select(d => (d, was, m.UserId, m.DisplayName)), ct);
        }
        if (corrected.Count > 0)
        {
            // The interceptor records the week's row; this says the presented days were changed on purpose.
            db.AuditLog.Add(new AuditLogEntry
            {
                AtUtc = DateTimeOffset.UtcNow, UserId = user.UserId, UserName = user.DisplayName, Action = "Modified", EntityType = nameof(RotationWeek),
                EntityKey = start.ToString(CultureInfo.InvariantCulture),
                ChangesJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?[]>
                {
                    ["Correction"] = [null, "Presented days corrected: " + string.Join(", ", corrected.Select(Day))],
                    ["AnalystName"] = [wasName, m?.DisplayName],
                }),
            });
        }
        return new WeekSet(kept, corrected);
    }

    public async Task<IReadOnlyList<string>> ManagerEmailsAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == ManagerEmailsKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return (value ?? "").Split([';', ',', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => MailAddress.TryCreate(a, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Who's told about every approved swap and cover (they don't approve them). An address outside the
    /// organization that the list didn't have is refused (<see cref="OutsideAddressesException"/>, naming it) unless
    /// <paramref name="confirmOutside"/>. A page passes the list it showed when it loaded as <paramref name="loaded"/>:
    /// then a list left as it was isn't saved, and one changed here that someone else has changed since is refused
    /// (<see cref="Articles.StaleEditException"/>) rather than putting back an address they took off.</summary>
    public async Task SaveManagerEmailsAsync(string? addresses, bool confirmOutside = false, string? loaded = null, CancellationToken ct = default)
    {
        RequireAdmin();
        var list = SplitManagers(addresses);
        var bad = list.Where(a => !MailAddress.TryCreate(a, out var p) || !p.Address.Equals(a, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bad.Count > 0) throw new ArgumentException("Not an email address: " + string.Join(", ", bad.Take(3)));
        var value = string.Join("; ", list.Distinct(StringComparer.OrdinalIgnoreCase));
        // The setting's column holds 4,000 characters; SQL Server refuses more, SQLite would keep it.
        if (value.Length > 4000) throw new ArgumentException("That's too many addresses; use a distribution list instead.");
        var was = loaded is null ? null : StoredManagers(loaded);
        if (was == value) return;
        // The check and the save in one serializable transaction, as the other settings pages' lists are saved.
        await Settings.StaleSave.SerializedAsync(dbs, StaleManagers(), async db =>
        {
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == ManagerEmailsKey, ct);
            if (was is not null && Settings.StaleMerge.Conflicts(was, value, StoredManagers(row?.Value))) throw StaleManagers();
            boundary.CurrentOrUnknown().CheckAdded(list, Settings.OperationalSettings.SplitAddresses(row?.Value), confirmOutside,
                "Every approved swap and cover, with who presents when, is emailed there.");
            if (row is null) db.Settings.Add(row = new AppSetting { Key = ManagerEmailsKey });
            row.Value = value;
            row.UpdatedAtUtc = DateTimeOffset.UtcNow;
            row.UpdatedBy = user.UserId;
        }, ct);
    }

    private static List<string> SplitManagers(string? addresses) =>
        (addresses ?? "").Split([';', ',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // The managers' list as it's stored and shown (ManagerEmailsAsync), to compare what a page showed, what it sends and
    // what's saved now.
    private static string StoredManagers(string? addresses) =>
        string.Join("; ", SplitManagers(addresses).Where(a => MailAddress.TryCreate(a, out _)).Distinct(StringComparer.OrdinalIgnoreCase));

    private static Articles.StaleEditException StaleManagers() => new("Someone else changed the managers to notify since you " +
        "opened this page, so nothing was saved. Reload to see their change, then make yours again.");

    // --- swaps and cover -----------------------------------------------------------------------------------------

    /// <summary>
    /// Asks a colleague to cover some of the requester's days, or to swap them for some of the colleague's. The requester
    /// must hold every business day they give; for a swap, the colleague on every day they give back. Each must be in the
    /// cycle for the days they'd take. The colleague is emailed to approve. Returns the request.
    /// </summary>
    public async Task<RotationChange> RequestAsync(RotationRequest r, CancellationToken ct = default)
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException("Only analysts in the rotation can ask for a swap or cover.");
        var requesterId = string.IsNullOrWhiteSpace(r.RequesterId) || r.RequesterId == user.UserId ? user.UserId
            : user.Has(Permission.Administer) ? r.RequesterId.Trim() : throw new ForbiddenException("Only an administrator can arrange cover for someone else.");
        if (!Enum.IsDefined(r.Kind)) throw new ArgumentException("Choose cover or swap.");
        if (r.PartnerId == requesterId) throw new ArgumentException("Choose someone else to take the days.");
        var give = Range(r.GiveFrom, r.GiveTo, "days given");
        IReadOnlyList<DateOnly> take = [];
        if (r.Kind == RotationChangeKind.Swap)
        {
            if (r.TakeFrom is not { } tf || r.TakeTo is not { } tt) throw new ArgumentException("A swap needs the days taken in return.");
            take = Range(tf, tt, "days taken");
            if (take.Intersect(give).Any()) throw new ArgumentException("The days given and taken can't overlap.");
        }
        await using var db = await dbs.CreateAsync(ct);
        var members = await db.RotationMembers.AsNoTracking().ToDictionaryAsync(m => m.UserId, ct);
        if (!members.TryGetValue(requesterId, out var requester)) throw new ArgumentException("Only someone in the rotation can give days away.");
        if (!members.TryGetValue(r.PartnerId, out var partner)) throw new ArgumentException("Choose someone in the rotation to take the days.");
        // Each in the cycle for the days they'd take.
        if (!InCycle(partner, give)) throw new ArgumentException($"{partner.DisplayName} isn't in the rotation for all of those days: choose someone who is.");
        if (!InCycle(requester, take)) throw new ArgumentException($"{requester.DisplayName} isn't in the rotation for all of the days taken: choose other days, or ask for cover.");
        await CheckHolds(give, requesterId, requester.DisplayName, ct);
        if (take.Count > 0) await CheckHolds(take, partner.UserId, partner.DisplayName, ct);
        var change = new RotationChange
        {
            Kind = r.Kind, RequesterId = requesterId, RequesterName = requester.DisplayName, PartnerId = partner.UserId, PartnerName = partner.DisplayName,
            GiveFrom = give[0], GiveTo = give[^1], TakeFrom = take.Count > 0 ? take[0] : null, TakeTo = take.Count > 0 ? take[^1] : null,
            Note = ArticleService.CleanOrNull(r.Note, 500), CreatedById = user.UserId, CreatedByName = user.DisplayName, CreatedAtUtc = DateTimeOffset.UtcNow,
        };
        db.RotationChanges.Add(change);
        await db.SaveChangesAsync(ct);
        await NotifyAsync(db, [partner.UserId], Render(EmailTemplateCatalog.RotationRequest, change, new()
        {
            ["Ask"] = change.Kind == RotationChangeKind.Swap ? "swap brief days" : "cover their brief days",
            ["Note"] = change.Note is null ? "" : $"<p style=\"margin:0 0 12px;\">\u201C{Esc(change.Note)}\u201D</p>",
        }), ct);
        return change;
    }

    /// <summary>
    /// The colleague approves: the days still to come change hands (the request is narrowed to them), and the manager
    /// is told.
    /// </summary>
    public async Task ApproveAsync(Guid id, string? note = null, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        await Deciding.WaitAsync(ct);
        RotationChange change;
        try
        {
            change = await Pending(db, id, ct);
            if (change.PartnerId != user.UserId) throw new ForbiddenException($"Only {change.PartnerName} can approve this.");
            // They'd present the days: someone moved to a read-only role since they were asked can only decline.
            if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException("Your role can't present briefs any more, so you can't take these days on: decline it.");
            var allGive = BusinessDays(change.GiveFrom, change.GiveTo, clock.Days).ToList();
            var allTake = change.TakeFrom is { } tf && change.TakeTo is { } tt ? BusinessDays(tf, tt, clock.Days).ToList() : [];
            // Holidays added since the request may have taken every day on one side.
            if (allGive.Count == 0 || (change.TakeFrom is not null && allTake.Count == 0))
                throw new InvalidOperationException("The days in this request are now holidays, so there's nothing to hand over. Decline it, and ask again for other days if needed.");
            // Approved late, only the days still to come change hands; a past day stays with whoever the rota shows (its
            // brief's presenter is recorded from the brief). Today is past once its meeting has been held. A swap needs
            // days to come on both sides, or it's a gift.
            var first = await FirstDayToComeAsync(db, ct);
            var give = allGive.Where(d => d >= first).ToList();
            var take = allTake.Where(d => d >= first).ToList();
            if (give.Count == 0 || (change.TakeFrom is not null && take.Count == 0))
                throw new InvalidOperationException(change.TakeFrom is not null && (give.Count > 0 || take.Count > 0)
                    ? "One side of this swap has passed, so it can't be a swap any more. Decline it, and ask again if needed."
                    : "The days in this request have passed, so there's nothing to hand over. Decline it.");
            change.GiveFrom = give[0];
            change.GiveTo = give[^1];
            if (take.Count > 0) (change.TakeFrom, change.TakeTo) = (take[0], take[^1]);
            // Still true? Another change may have moved these days since the request.
            await CheckHolds(give, change.RequesterId, change.RequesterName, ct);
            if (take.Count > 0) await CheckHolds(take, change.PartnerId, change.PartnerName, ct);
            // And still in the cycle for the days they'd take? Someone's leaving or joining week may have been set since.
            var members = await db.RotationMembers.AsNoTracking().Where(m => m.UserId == change.PartnerId || m.UserId == change.RequesterId).ToListAsync(ct);
            if (members.Find(m => !InCycle(m, m.UserId == change.PartnerId ? give : take)) is { } away)
                throw new InvalidOperationException($"{away.DisplayName} isn't in the rotation for all of the days they'd take. Decline it, and ask again for other days if needed.");
            // The requester would present the days taken: their role, as of their last sign-in, may have become read-only
            // since. Someone who has never signed in has none on record, and isn't held to one.
            if (take.Count > 0 && await db.Users.AsNoTracking().Where(u => u.Sid == change.RequesterId).Select(u => u.RolesCsv).FirstOrDefaultAsync(ct) is { } roles
                && !StoredRoles.Has(roles, Permission.WriteArticles))
                throw new InvalidOperationException($"{change.RequesterName}'s role can't present briefs any more, so they can't take your days on. Decline it, and offer to cover their days instead if needed.");
            var existing = await db.RotationOverrides.Where(o => give.Contains(o.Date) || take.Contains(o.Date)).ToDictionaryAsync(o => o.Date, ct);
            void Set(DateOnly d, string id2, string name)
            {
                if (!existing.TryGetValue(d, out var o)) db.RotationOverrides.Add(o = new RotationOverride { Date = d });
                o.AnalystId = id2;
                o.AnalystName = name;
                o.ChangeId = change.Id;
            }
            foreach (var d in give) Set(d, change.PartnerId, change.PartnerName);
            foreach (var d in take) Set(d, change.RequesterId, change.RequesterName);
            await FollowAsync(db, give.Select(d => (d, (string?)change.RequesterId, change.PartnerId, change.PartnerName))
                .Concat(take.Select(d => (d, (string?)change.PartnerId, change.RequesterId, change.RequesterName))), ct);
            Decide(change, RotationChangeStatus.Approved);
            change.DecisionNote = ArticleService.CleanOrNull(note, 500);
            await db.SaveChangesAsync(ct);
        }
        finally { Deciding.Release(); }

        var approved = Render(EmailTemplateCatalog.RotationApproved, change, new()
        {
            ["DecisionNote"] = change.DecisionNote is null ? "" : $": \u201C{change.DecisionNote}\u201D",
        });
        await NotifyAsync(db, [change.RequesterId, change.CreatedById], approved, ct);
        await NotifyManagersAsync(approved, ct);
    }

    /// <summary>
    /// Who presented <paramref name="brief"/>, for the rotation: whoever held its live meeting's presenter's seat
    /// (<see cref="Brief.PresentedByName"/>) when that names one person on the roster (the meeting keeps only names),
    /// else the presenter it was given. A brief started early by carry-over names the rota's analyst, whoever ran it.
    /// </summary>
    public async Task<(string Id, string Name)> PresenterOfAsync(Brief brief, CancellationToken ct = default)
    {
        if (brief.PresentedByName is { } name && name != brief.AnalystName)
        {
            await using var db = await dbs.CreateAsync(ct);
            var named = await db.RotationMembers.AsNoTracking().Where(m => m.DisplayName == name).ToListAsync(ct);
            if (named.Count == 1) return (named[0].UserId, named[0].DisplayName);
        }
        return (brief.AnalystId, brief.AnalystName);
    }

    /// <summary>
    /// Records, after the fact, that a past day's brief was presented by someone other than the analyst the rotation
    /// named: an approved cover from the rota's analyst to whoever presented it (<see cref="PresenterOfAsync"/>). The brief is the evidence, so there's
    /// nothing left to approve (ADR 0010 covers days to come); the brief's presenter, the rota's analyst or an
    /// administrator records it, and the other analyst and the manager are told as for any change.
    /// </summary>
    public async Task<RotationChange?> RecordPastCoverAsync(DateOnly date, CancellationToken ct = default)
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException("Only analysts can record a change to the rotation.");
        if (date >= clock.Today) throw new ArgumentException("Only a past day can be recorded this way; ask for cover for days to come.");
        await using var db = await dbs.CreateAsync(ct);
        await Deciding.WaitAsync(ct);
        RotationChange change;
        try
        {
            var brief = await db.Briefs.AsNoTracking().FirstOrDefaultAsync(b => b.BriefDate == date, ct)
                        ?? throw new KeyNotFoundException("There's no brief for that day.");
            var day = (await DaysAsync(date, date, ct)).FirstOrDefault(d => d.Date == date);
            if (day?.AnalystId is null) throw new InvalidOperationException("The rotation names nobody for that day.");
            var (presenterId, presenterName) = await PresenterOfAsync(brief, ct);
            if (day.AnalystId == presenterId) return null;
            if (user.UserId != presenterId && user.UserId != day.AnalystId && !user.Has(Permission.Administer))
                throw new ForbiddenException($"Only {presenterName}, {day.AnalystName} or an administrator can record this.");
            var now = DateTimeOffset.UtcNow;
            change = new RotationChange
            {
                Kind = RotationChangeKind.Cover, RequesterId = day.AnalystId, RequesterName = day.AnalystName!, PartnerId = presenterId, PartnerName = presenterName,
                GiveFrom = date, GiveTo = date, Note = "Recorded after the fact from the day's brief.", Status = RotationChangeStatus.Approved,
                CreatedById = user.UserId, CreatedByName = user.DisplayName, CreatedAtUtc = now, DecidedAtUtc = now, DecidedByName = user.DisplayName,
            };
            db.RotationChanges.Add(change);
            if (await db.RotationOverrides.FirstOrDefaultAsync(o => o.Date == date, ct) is not { } o) db.RotationOverrides.Add(o = new RotationOverride { Date = date });
            o.AnalystId = change.PartnerId;
            o.AnalystName = change.PartnerName;
            o.ChangeId = change.Id;
            await db.SaveChangesAsync(ct);
        }
        finally { Deciding.Release(); }

        var recorded = Render(EmailTemplateCatalog.RotationRecorded, change, new() { ["RecordedBy"] = user.DisplayName });
        await NotifyAsync(db, new[] { change.RequesterId, change.PartnerId }.Where(id => id != user.UserId), recorded, ct);
        await NotifyManagersAsync(recorded, ct);
        return change;
    }

    // The managers' copy: the same subject and body, headed as for their information. Their addresses are the
    // rotation's settings, not people's own choices, so no one's opt-out removes them.
    private async Task NotifyManagersAsync(RenderedTemplate t, CancellationToken ct)
    {
        var managers = await ManagerEmailsAsync(ct);
        if (managers.Count == 0) return;
        var notice = Html("Brief rotation change (for your information)", t.BodyHtml);
        await email.SendAsync(new OutgoingEmail(managers, t.Subject, notice, ToText(notice), []) { Template = t.TemplateId }, ct);
    }

    /// <summary>The colleague declines; the requester is told.</summary>
    public async Task DeclineAsync(Guid id, string? note = null, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        await Deciding.WaitAsync(ct);
        RotationChange change;
        try
        {
            change = await Pending(db, id, ct);
            if (change.PartnerId != user.UserId) throw new ForbiddenException($"Only {change.PartnerName} can decline this.");
            Decide(change, RotationChangeStatus.Declined);
            change.DecisionNote = ArticleService.CleanOrNull(note, 500);
            await db.SaveChangesAsync(ct);
        }
        finally { Deciding.Release(); }
        await NotifyAsync(db, [change.RequesterId, change.CreatedById], Render(EmailTemplateCatalog.RotationDeclined, change, new()
        {
            ["DecisionNote"] = change.DecisionNote is null ? "" : $" \u201C{change.DecisionNote}\u201D",
        }), ct);
    }

    /// <summary>
    /// Withdraws a pending request (its requester or whoever made it), or undoes an approved change (an administrator):
    /// the days it moved go back to the weekly rota.
    /// </summary>
    public async Task CancelAsync(Guid id, CancellationToken ct = default)
    {
        await Deciding.WaitAsync(ct);
        try { await CancelLockedAsync(id, ct); }
        finally { Deciding.Release(); }
    }

    private async Task CancelLockedAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var change = await db.RotationChanges.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("That request no longer exists.");
        if (change.Status == RotationChangeStatus.Pending)
        {
            if (change.RequesterId != user.UserId && change.CreatedById != user.UserId && !user.Has(Permission.Administer))
                throw new ForbiddenException("Only whoever asked can withdraw this.");
            // Nothing is left for the partner to answer, so their bell stops counting the ask as new (same save, so
            // their open pages hear it).
            var now = clock.Now.ToUniversalTime();
            await foreach (var n in db.Notices.Where(n => n.SubjectId == change.Id && n.Kind == NoticeKind.RotationAsked && n.SeenAtUtc == null)
                               .AsAsyncEnumerable().WithCancellation(ct))
                n.SeenAtUtc = now;
        }
        else if (change.Status == RotationChangeStatus.Approved)
        {
            if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can undo an approved change.");
            if (!HasDaysFrom(change, await FirstDayToComeAsync(db, ct)))
                throw new InvalidOperationException("Every day in this change has passed, so there's nothing to undo.");
            await RestoreDaysAsync(db, change, ct);
        }
        else return;
        Decide(change, RotationChangeStatus.Cancelled);
        await db.SaveChangesAsync(ct);
    }

    // The days an approved change held go back to what they were: the latest other approved change that still covers the
    // day (this one may have been layered on it), else the weekly rota. A day that has passed (today, once its meeting
    // was held) stays with whoever had it.
    private async Task RestoreDaysAsync(IAppDbContext db, RotationChange change, CancellationToken ct)
    {
        var toCome = await FirstDayToComeAsync(db, ct);
        var held = await db.RotationOverrides.Where(o => o.ChangeId == change.Id && o.Date >= toCome).ToListAsync(ct);
        if (held.Count == 0) return;
        var first = held.Min(o => o.Date);
        var last = held.Max(o => o.Date);
        var others = await db.RotationChanges.AsNoTracking()
            .Where(c => c.Id != change.Id && c.Status == RotationChangeStatus.Approved)
            .Where(c => (c.GiveFrom <= last && c.GiveTo >= first) || (c.TakeFrom != null && c.TakeFrom <= last && c.TakeTo >= first))
            .ToListAsync(ct);
        var firstWeek = WeekStart(first);
        var weeks = await db.RotationWeeks.AsNoTracking().Where(w => w.WeekStart >= firstWeek && w.WeekStart <= last).ToDictionaryAsync(w => w.WeekStart, ct);
        var moves = new List<(DateOnly, string?, string, string)>();
        foreach (var o in held)
        {
            var earlier = others.Select(c => (Change: c, Who: Assigns(c, o.Date))).Where(x => x.Who is not null)
                .OrderByDescending(x => x.Change.DecidedAtUtc ?? DateTimeOffset.MinValue).FirstOrDefault();
            if (earlier.Who is not { } who)
            {
                if (weeks.GetValueOrDefault(WeekStart(o.Date)) is { } week) moves.Add((o.Date, o.AnalystId, week.AnalystId, week.AnalystName));
                db.RotationOverrides.Remove(o);
                continue;
            }
            moves.Add((o.Date, o.AnalystId, who.Id, who.Name));
            o.AnalystId = who.Id;
            o.AnalystName = who.Name;
            o.ChangeId = earlier.Change.Id;
        }
        await FollowAsync(db, moves, ct);
    }

    // A brief already started for a day the rota moves (carry-over starts the next day's brief early, say) follows it,
    // until its meeting: one whose presenter is still who held the day takes whoever holds it now, so its emails and the
    // "not ready" reminder name the right analyst. A presenter set by hand to someone else is kept; a past day is left be.
    // So is a brief whose meeting was held (HeldAsync): Back to ready clears its times, and its presenter stays who held it.
    // With no From (a week nobody had), the brief names whoever started it, not anyone the rota chose, so it passes too.
    private async Task FollowAsync(IAppDbContext db, IEnumerable<(DateOnly Date, string? From, string ToId, string ToName)> moves, CancellationToken ct)
    {
        var byDay = moves.Where(m => m.Date >= clock.Today && m.From != m.ToId).GroupBy(m => m.Date).ToDictionary(g => g.Key, g => g.Last());
        if (byDay.Count == 0) return;
        var days = byDay.Keys.ToList();
        var briefs = await db.Briefs.Where(b => days.Contains(b.BriefDate) && (b.Status == BriefStatus.Draft || b.Status == BriefStatus.Ready)).ToListAsync(ct);
        var held = await HeldAsync(db, briefs, ct);
        foreach (var b in briefs.Where(b => !held.Contains(b.Id)))
        {
            var m = byDay[b.BriefDate];
            if (b.AnalystId == m.ToId || (m.From is not null && b.AnalystId != m.From)) continue;
            b.AnalystId = m.ToId;
            b.AnalystName = m.ToName;
            // A meeting started by mistake and left kept its starter, as SetDetailsAsync clears too. One running now is
            // really being presented: who by stays, in case it's dropped without End.
            if (meetings?.IsLive(b.Id) != true) b.PresentedByName = null;
            b.EditVersion = Guid.NewGuid();
        }
    }

    /// <summary>
    /// The approved changes among <paramref name="changes"/> that an Undo would still change (<see cref="CancelAsync"/>
    /// refuses the rest): a day of either half still to come, today not once its meeting has been held. The rotation
    /// page offers Undo for these only.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> UndoableAsync(IEnumerable<RotationChange> changes, CancellationToken ct = default)
    {
        RequireRead();
        var approved = changes.Where(c => c.Status == RotationChangeStatus.Approved).ToList();
        if (approved.Count == 0) return new HashSet<Guid>();
        await using var db = await dbs.CreateAsync(ct);
        var first = await FirstDayToComeAsync(db, ct);
        return approved.Where(c => HasDaysFrom(c, first)).Select(c => c.Id).ToHashSet();
    }

    // Whether a change still moves a day from first on: either half of a swap.
    private static bool HasDaysFrom(RotationChange c, DateOnly first) => c.GiveTo >= first || (c.TakeTo is { } takeTo && takeTo >= first);

    // The first day whose presenter can still change: today, unless today's meeting has been held (HeldAsync), when today
    // is as past as yesterday and its brief says who presented it.
    private async Task<DateOnly> FirstDayToComeAsync(IAppDbContext db, CancellationToken ct)
    {
        var today = clock.Today;
        var brief = await db.Briefs.AsNoTracking().FirstOrDefaultAsync(b => b.BriefDate == today, ct);
        return brief is not null && (await HeldAsync(db, [brief], ct)).Contains(brief.Id) ? today.AddDays(1) : today;
    }

    // The briefs among these whose meeting was held (BriefService.MeetingHeld), or held though Back to ready
    // (BriefService.ReopenAsync) took them back to Ready and cleared MeetingHeldAtUtc and PresentedAtUtc. What a reopen
    // keeps says so: the times in the brief's audit trail, the notes kept on the brief before they were per person; and,
    // for a past day, anyone recorded as attending or a meeting note, as its brief page says who attended once its
    // day has gone. Not today's or a later day's: an older version let a meeting start before its day and refused to end
    // it, leaving those on a brief whose meeting hadn't been held. A discussed tick isn't a sign: it can be set before
    // the meeting.
    private async Task<HashSet<Guid>> HeldAsync(IAppDbContext db, IReadOnlyCollection<Brief> briefs, CancellationToken ct)
    {
        var today = clock.Today;
        var held = briefs.Where(b => BriefService.MeetingHeld(b) || !string.IsNullOrWhiteSpace(b.MeetingNotes))
            .Select(b => b.Id).ToHashSet();
        var ids = briefs.Where(b => !held.Contains(b.Id) && b.BriefDate < today).Select(b => b.Id).ToList();
        if (ids.Count > 0)
        {
            // Not someone who joined only a meeting started ahead of its day (MeetingService.JoinedBefore).
            var days = briefs.ToDictionary(b => b.Id, b => b.BriefDate);
            held.UnionWith((await db.MeetingAttendees.Where(a => ids.Contains(a.BriefId)).Select(a => new { a.BriefId, a.JoinedAtUtc }).ToListAsync(ct))
                .Where(a => !MeetingService.JoinedBefore(clock, a.JoinedAtUtc, days[a.BriefId])).Select(a => a.BriefId));
            held.UnionWith(await db.MeetingNotes.Where(n => ids.Contains(n.BriefId)).Select(n => n.BriefId).Distinct().ToListAsync(ct));
        }
        // The audit interceptor writes a Guid key in the "D" format.
        var keys = briefs.Select(b => b.Id).Where(id => !held.Contains(id)).ToDictionary(id => id.ToString("D"));
        if (keys.Count == 0) return held;
        const string ended = "\"" + nameof(Brief.PresentedAtUtc) + "\"";
        var list = keys.Keys.ToList();
        held.UnionWith((await db.AuditLog.Where(e => e.EntityType == nameof(Brief) && list.Contains(e.EntityKey) && e.ChangesJson!.Contains(ended))
            .Select(e => e.EntityKey).Distinct().ToListAsync(ct)).Select(k => keys[k]));
        return held;
    }

    // Who presented a held brief on a day nobody had on the rota: whoever the brief names (who opened it, or was set on it).
    private static (string? Id, string Name) PresentedBy(Brief b) => (string.IsNullOrWhiteSpace(b.AnalystId) ? null : b.AnalystId, b.AnalystName);

    // Who an approved change puts on a day, or null when it doesn't touch it.
    private static (string Id, string Name)? Assigns(RotationChange c, DateOnly day) =>
        day >= c.GiveFrom && day <= c.GiveTo ? (c.PartnerId, c.PartnerName)
        : c.TakeFrom is { } tf && c.TakeTo is { } tt && day >= tf && day <= tt ? (c.RequesterId, c.RequesterName)
        : null;

    // --- the calendar file ---------------------------------------------------------------------------------------

    // How far past the calendar file's ends its first and last runs are read for: longer than anyone presents without a break.
    private const int WholeRunDays = 183;

    /// <summary>The current user's brief days over the next six months, as an iCalendar file (one all-day event per run).</summary>
    public async Task<string> MyCalendarAsync(CancellationToken ct = default)
    {
        RequireRead();
        var today = clock.Today;
        var (from, to) = (today.AddDays(-7), today.AddDays(183));
        // Read well past both ends and the runs in between kept whole. An event's UID comes from its run's dates, so a run
        // cut at either end was another event each day the file was downloaded, and the calendar kept them all.
        var runs = Runs(await DaysAsync(from.AddDays(-WholeRunDays), to.AddDays(WholeRunDays), ct), clock.Days)
            .Where(r => r.AnalystId == user.UserId && r.To >= from && r.From <= to).ToList();
        return Ics.Write(runs.SelectMany(r => AroundHolidays(r.From, r.To, clock.Days)).Select(r => (r.From, r.To, $"Presenting the {clock.TeamName} daily brief")),
            "TIDE brief rotation");
    }

    // A run as calendar events: one, unless a holiday falls inside it, which no event covers (a weekend inside one does,
    // as it always has).
    internal static IEnumerable<(DateOnly From, DateOnly To)> AroundHolidays(DateOnly from, DateOnly to, WorkingDays workingDays)
    {
        DateOnly? start = null;
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (workingDays.HolidayOn(d) is not null)
            {
                if (start is { } s) yield return (s, workingDays.Previous(d));
                start = null;
            }
            else if (start is null && workingDays.IsWorkingDay(d)) start = d;
        }
        if (start is { } last) yield return (last, to);
    }

    // --- helpers -------------------------------------------------------------------------------------------------

    private List<DateOnly> Range(DateOnly from, DateOnly to, string what)
    {
        if (to < from) throw new ArgumentException($"The {what} end before they start.");
        if (from < clock.Today) throw new ArgumentException($"The {what} can't be in the past.");
        var days = BusinessDays(from, to, clock.Days).ToList();
        if (days.Count == 0) throw new ArgumentException($"The {what} include no business day.");
        if (days.Count > MaxRequestDays) throw new ArgumentException($"One request can move at most {MaxRequestDays} business days.");
        return days;
    }

    private async Task CheckHolds(IReadOnlyList<DateOnly> days, string userId, string name, CancellationToken ct)
    {
        var who = await DaysAsync(days[0], days[^1], ct);
        var notTheirs = who.Where(d => days.Contains(d.Date) && d.AnalystId != userId).Select(d => d.Date).ToList();
        if (notTheirs.Count > 0)
            throw new InvalidOperationException($"{name} isn't presenting on {string.Join(", ", notTheirs.Take(3).Select(Day))}{(notTheirs.Count > 3 ? "…" : "")}.");
    }

    // Whether they're in the cycle every week of these days: not someone who joins after, or leaves before, some of them.
    private static bool InCycle(RotationMember m, IReadOnlyList<DateOnly> days) => days.All(d => m.InOn(WeekStart(d)));

    // Decisions (approve, decline, undo, a past cover) check who holds the days and then write; run one at a time, two
    // decisions about overlapping days can't both pass the check. Changes to the weeks (OneAtATimeAsync) wait their turn
    // with them. (TIDE runs as one process: ADR 0001.)
    private static readonly SemaphoreSlim Deciding = new(1, 1);

    // A change to the weeks: a refill reads which weeks are exceptions and then writes the rest, so a week given by hand
    // meanwhile would be overwritten.
    private async Task<T> OneAtATimeAsync<T>(Func<IAppDbContext, Task<T>> change, CancellationToken ct)
    {
        await Deciding.WaitAsync(ct);
        try
        {
            await using var db = await dbs.CreateAsync(ct);
            return await change(db);
        }
        finally { Deciding.Release(); }
    }

    private static async Task<RotationChange> Pending(IAppDbContext db, Guid id, CancellationToken ct)
    {
        var change = await db.RotationChanges.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("That request no longer exists.");
        return change.Status == RotationChangeStatus.Pending ? change : throw new InvalidOperationException("That request has already been decided.");
    }

    private void Decide(RotationChange change, RotationChangeStatus status)
    {
        change.Status = status;
        change.DecidedAtUtc = DateTimeOffset.UtcNow;
        change.DecidedByName = user.DisplayName;
    }

    // The roster in its order (by name where two share a place).
    private static List<RotationMember> InOrder(IEnumerable<RotationMember> members) =>
        members.OrderBy(m => m.SortOrder).ThenBy(m => m.DisplayName).ThenBy(m => m.UserId, StringComparer.Ordinal).ToList();

    private static string Day(DateOnly d) => d.ToString("ddd MMM d", CultureInfo.InvariantCulture);

    private static string Span(DateOnly from, DateOnly to) => from == to ? Day(from) : $"{Day(from)} to {Day(to)}";

    /// <summary>"Robin covers Sam's brief days Mon Nov 2 to Wed Nov 4." or the swap's two halves.</summary>
    public static string Describe(RotationChange c, bool brief = false) => c.Kind == RotationChangeKind.Swap && c.TakeFrom is { } tf && c.TakeTo is { } tt
        ? brief ? $"{c.RequesterName} and {c.PartnerName} swap {Span(c.GiveFrom, c.GiveTo)} / {Span(tf, tt)}"
            : $"{c.PartnerName} takes {c.RequesterName}'s brief days {Span(c.GiveFrom, c.GiveTo)}, and {c.RequesterName} takes {c.PartnerName}'s {Span(tf, tt)}."
        : brief ? $"{c.PartnerName} covers {c.RequesterName} {Span(c.GiveFrom, c.GiveTo)}"
            : $"{c.PartnerName} covers {c.RequesterName}'s brief days {Span(c.GiveFrom, c.GiveTo)}.";

    private string Link(string path) => string.IsNullOrWhiteSpace(app.Value.BaseUrl) ? ""
        : $" (<a style=\"color:{Palette.Link};\" href=\"{Esc(app.Value.BaseUrl.TrimEnd('/') + "/" + path)}\">open it</a>)";

    private string Html(string title, string body) =>
        Shell(title, clock.TeamName + " brief rotation", body, "An automatic message from TIDE. Replies aren't read.");

    // A rotation email in the wording set in Administration › Email templates (or the default): the change's own values,
    // and any the email adds.
    private RenderedTemplate Render(EmailTemplate t, RotationChange change, Dictionary<string, string> values)
    {
        values["Requester"] = change.RequesterName;
        values["Partner"] = change.PartnerName;
        values["Change"] = Describe(change);
        values["ChangeShort"] = Describe(change, brief: true);
        values["RotationLink"] = Link("rotation");
        return (templates ?? EmailTemplateStore.Defaults).Render(t, values);
    }

    // Emails the people (by user id) who have an address and haven't turned rotation requests and notices off in My
    // notifications; a send that fails doesn't undo the change.
    private async Task NotifyAsync(IAppDbContext db, IEnumerable<string> userIds, RenderedTemplate t, CancellationToken ct)
    {
        var to = (await RecipientResolver.ResolveAsync(db, NotificationKinds.RotationRequests, userIds, ct)).Reachable();
        if (to.Count == 0) return;
        var html = Html(t.Heading, t.BodyHtml);
        await email.SendAsync(new OutgoingEmail(to, t.Subject, html, ToText(html), []) { Template = t.TemplateId }, ct);
    }

    private void RequireRead()
    {
        if (!user.Has(Permission.ReadTeamEdition)) throw new ForbiddenException("You don't have access to the rotation.");
    }

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the rotation.");
    }
}

/// <summary>A minimal iCalendar (RFC 5545) writer for all-day events.</summary>
public static class Ics
{
    public static string Write(IEnumerable<(DateOnly From, DateOnly To, string Summary)> events, string calendarName)
    {
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//TIDE//Brief rotation//EN\r\nCALSCALE:GREGORIAN\r\nMETHOD:PUBLISH\r\n");
        sb.Append("X-WR-CALNAME:").Append(Escape(calendarName)).Append("\r\n");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        foreach (var (from, to, summary) in events)
        {
            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append("UID:").Append(CultureInfo.InvariantCulture, $"tide-brief-{from:yyyyMMdd}-{to:yyyyMMdd}@tide").Append("\r\n");
            sb.Append("DTSTAMP:").Append(stamp).Append("\r\n");
            sb.Append("DTSTART;VALUE=DATE:").Append(from.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            // DTEND is exclusive for all-day events.
            sb.Append("DTEND;VALUE=DATE:").Append(to.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("SUMMARY:").Append(Escape(summary)).Append("\r\n");
            sb.Append("TRANSP:TRANSPARENT\r\nEND:VEVENT\r\n");
        }
        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");
}
