using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Content;
using Tide.Application.Operations;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Intake;

/// <summary>CVE enrichment settings (config section <c>Cve</c>). Off by default.</summary>
public sealed class CveOptions
{
    public bool Enabled { get; set; }

    /// <summary>Hours between enrichment runs; EPSS is refreshed this often, NVD weekly.</summary>
    public int RefreshHours { get; set; } = 24;

    /// <summary>An NVD API key raises its rate limit tenfold. Saved in Administration › Server & secrets (<see cref="Settings.StoredSecrets"/>)
    /// or set as the <c>Cve__NvdApiKey</c> environment variable, which wins.</summary>
    public string NvdApiKey { get; set; } = "";

    public string NvdUrl { get; set; } = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    public string EpssUrl { get; set; } = "https://api.first.org/data/v1/epss";
    public string KevUrl { get; set; } = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";

    /// <summary>CVE.org's record API, read for CISA's SSVC assessment (exploitation: none, PoC or active); the CVE id is
    /// added to it as a path segment.</summary>
    public string CveOrgUrl { get; set; } = "https://cveawg.mitre.org/api/cve";

    /// <summary>The most CVE records read from CVE.org in one run, missing first, then the stalest (each refreshed weekly).</summary>
    public int MaxSsvcPerRun { get; set; } = 100;

    /// <summary>The most NVD lookups in one run (NVD allows 5 requests in 30 seconds without a key, 50 with one).</summary>
    public int MaxNvdPerRun { get; set; } = 40;

    /// <summary>Milliseconds between NVD requests; blank uses NVD's published limits (6,500 without a key, 700 with).</summary>
    public int? NvdDelayMs { get; set; }

    /// <summary>How long one NVD request may take, in seconds (10 to 180). NVD's API often takes 10 seconds or more to
    /// answer, so its requests have this limit rather than the feeds' <c>Intake:TimeoutSeconds</c>.</summary>
    public int NvdTimeoutSeconds { get; set; } = 60;

    /// <summary><see cref="NvdTimeoutSeconds"/>, held to 10 to 180 seconds.</summary>
    public TimeSpan NvdTimeout => TimeSpan.FromSeconds(Math.Clamp(NvdTimeoutSeconds, 10, 180));
}

/// <summary>What one enrichment run updated, and the first thing that went wrong.</summary>
public sealed record CveRun(DateTimeOffset AtUtc, int Kev, int Epss, int Nvd, string? Error, int Ssvc = 0);

/// <summary>One CVE looked up by hand: its record as stored now (null when a refresh was running), and what a source
/// couldn't answer.</summary>
public sealed record CveLookup(CveRecord? Record, string? Error);

/// <summary>What's stored about CVEs: records, those on KEV, with a CVSS, with an EPSS score and read from CVE.org; and of
/// the CVEs TIDE follows (on articles and recent feed items), how many are due a weekly NVD or CVE.org check.</summary>
public sealed record CveCoverage(int Stored, int OnKev, int WithCvss, int WithEpss, int SsvcChecked, int Followed, int NvdDue, int SsvcDue);

/// <summary>A priority suggested from an item's CVE data, and the reason shown beside it ("on KEV, CVSS 10").</summary>
public sealed record PrioritySuggestion(Priority Priority, string Reason);

/// <summary>The last enrichment run, kept in memory for the administration page (a restart clears it), and whether one is
/// running now. Singleton.</summary>
public sealed class CveRunLog
{
    private int _running;

    public CveRun? Last { get; set; }

    /// <summary>When the run under way started; null when none is.</summary>
    public DateTimeOffset? StartedAtUtc { get; private set; }

    /// <summary>When a scheduled run that failed is tried again (<see cref="CveService.RetryAfterFailure"/> on); null
    /// when the last one worked. A restart forgets it, and the run is then due at once.</summary>
    public DateTimeOffset? RetryAtUtc { get; set; }

    /// <summary>Starts a run unless one is under way: a refresh by hand and the scheduled one at the same moment each
    /// added the same new CVEs, and the second save failed on their keys. One process (ADR 0001), so held in memory.</summary>
    public bool TryStart(DateTimeOffset startedAtUtc)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        StartedAtUtc = startedAtUtc;
        return true;
    }

    public void Finished()
    {
        StartedAtUtc = null;
        Volatile.Write(ref _running, 0);
    }
}

/// <summary>
/// CVE context from public sources: the CISA KEV catalog (known exploited, due date, ransomware use), FIRST's EPSS score
/// (how likely exploitation is in the next 30 days), NVD's CVSS, and CISA's SSVC exploitation (none, PoC or active)
/// from the CVE's record on CVE.org. A scheduled run (off until <c>Cve:Enabled</c>)
/// refreshes the CVEs on articles and on recent feed items; pages read what's stored and never wait on these services.
/// </summary>
public sealed class CveService(IAppDbContextFactory dbs, ICurrentUser user, IOutboundHttp http, IOptionsMonitor<CveOptions> options, TimeProvider time,
    CveRunLog log, Briefs.IMeetingsInProgress? meetings = null, Operations.IJobLease? lease = null)
{
    public const string LastRunKey = "Cve:LastRun";

    /// <summary>EPSS at or above this suggests a threat (roughly the top few percent of all CVEs).</summary>
    public const decimal HighEpss = 0.5m;

    public CveRun? LastRun => log.Last;

    /// <summary>When the refresh under way (scheduled or by hand) started; null when none is.</summary>
    public DateTimeOffset? RunningSince => log.StartedAtUtc;

    public CveOptions Options => options.CurrentValue;

    /// <summary>What's stored about these CVEs, by id (ids with nothing stored are left out). A Visitor gets them only from
    /// a seat in a live meeting, for its slides' CVE chips (public NVD, KEV and EPSS data).</summary>
    public async Task<IReadOnlyDictionary<string, CveRecord>> GetAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        if (!user.Has(Permission.ReadTeamEdition) && !Briefs.MeetingAccess.SeatedAnywhere(user, meetings)) throw new ForbiddenException("You don't have access to CVE details.");
        var list = ids.Select(i => i.ToUpperInvariant()).Distinct().ToList();
        if (list.Count == 0) return new Dictionary<string, CveRecord>();
        await using var db = await dbs.CreateAsync(ct);
        return await db.CveRecords.AsNoTracking().Where(c => list.Contains(c.CveId)).ToDictionaryAsync(c => c.CveId, ct);
    }

    /// <summary>Why these CVEs suggest the article is a threat, if they do: listed on KEV, or a high EPSS.</summary>
    public static IReadOnlyList<string> ThreatHints(IEnumerable<CveRecord> records) => records
        .SelectMany(r => new[]
        {
            r.IsKev ? $"{r.CveId} is on CISA's known exploited list{(r.KevRansomware ? ", used in ransomware" : "")}." : null,
            !r.IsKev && r.EpssScore >= HighEpss ? $"{r.CveId} has a {Words.Epss(r.EpssScore.Value)} chance of exploitation in the next 30 days (EPSS)." : null,
        })
        .OfType<string>().ToList();

    /// <summary>EPSS at or above this suggests P2 when promoting.</summary>
    public const decimal SuggestEpss = 0.1m;

    /// <summary>CVSS at or above this is critical: P2 when promoting, P1 with "exploit" in the title.</summary>
    public const decimal CriticalCvss = 9m;

    /// <summary>A KEV listing older than this is shown with its date, since roundups cite years-old KEV entries.</summary>
    public const int RecentKevDays = 30;

    // A title saying it's not (yet) exploited doesn't count as saying it is.
    private static readonly string[] NotExploited =
        ["not exploited", "not yet exploited", "not been exploited", "no exploitation", "no evidence of exploitation", "no known exploit"];

    /// <summary>
    /// The priority the promote form suggests for an item with these CVEs and this title, and why ("on KEV, CVSS 10"):
    /// P1 when any is on KEV, or a critical CVSS with "exploit" in the title; P2 for an EPSS of 10% or more, or a critical
    /// CVSS; otherwise null (the form's own default). Only a suggestion: the analyst can always change it.
    /// </summary>
    public static PrioritySuggestion? SuggestedPriority(IEnumerable<CveRecord> records, string title, DateOnly today)
    {
        var list = records.ToList();
        var cvss = list.Max(r => r.CvssScore);
        var epss = list.Max(r => r.EpssScore);
        var critical = cvss >= CriticalCvss;
        var cvssText = critical ? "CVSS " + cvss!.Value.ToString("0.#", CultureInfo.InvariantCulture) : null;
        var kev = list.Where(r => r.IsKev).ToList();
        if (kev.Count > 0)
        {
            // The newest listing; an old one says when, so a roundup citing it reads for what it is.
            var added = kev.Max(r => r.KevAddedDate);
            var kevText = added is { } d && d.AddDays(RecentKevDays) < today
                ? "on KEV since " + d.ToString("MMM yyyy", CultureInfo.InvariantCulture) : "on KEV";
            return new(Priority.P1, Join(kevText, cvssText));
        }
        if (critical && SaysExploited(title)) return new(Priority.P1, Join(cvssText, "\"exploit\" in the title"));
        var epssText = epss >= SuggestEpss ? "EPSS " + Words.Epss(epss!.Value) : null;
        if (epssText is not null || critical) return new(Priority.P2, Join(epssText, cvssText));
        return null;
    }

    private static string Join(params string?[] parts) => string.Join(", ", parts.OfType<string>());

    private static bool SaysExploited(string title) =>
        title.Contains("exploit", StringComparison.OrdinalIgnoreCase)
        && !NotExploited.Any(n => title.Contains(n, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The longest a scheduled run can take before it's called hung: KEV and EPSS, then <see cref="CveOptions.MaxNvdPerRun"/>
    /// NVD lookups that each take every try to the full <see cref="CveOptions.NvdTimeout"/>, with the waits between tries
    /// and between lookups, then <see cref="CveOptions.MaxSsvcPerRun"/> CVE.org lookups of <see cref="SsvcLookup"/> each;
    /// never under two hours.
    /// </summary>
    public static TimeSpan LongestRun(CveOptions o)
    {
        var tries = NvdRetryWaits.Count + 1;
        var pause = TimeSpan.FromMilliseconds(o.NvdDelayMs ?? 6500);
        var lookup = o.NvdTimeout * tries + NvdRetryWaits.Aggregate(TimeSpan.Zero, (a, b) => a + b) + pause;
        var longest = TimeSpan.FromMinutes(10) + lookup * Math.Clamp(o.MaxNvdPerRun, 0, 500) + SsvcLookup * Math.Clamp(o.MaxSsvcPerRun, 0, 1000);
        return longest > TimeSpan.FromHours(2) ? longest : TimeSpan.FromHours(2);
    }

    /// <summary>The longest one CVE.org lookup is counted as taking, for <see cref="LongestRun"/>.</summary>
    public static readonly TimeSpan SsvcLookup = TimeSpan.FromSeconds(30);

    /// <summary>How long after a scheduled run that failed (KEV, EPSS, NVD or CVE.org unreachable or unreadable) it's
    /// tried again, rather than a whole <see cref="CveOptions.RefreshHours"/> later.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>Runs enrichment if it's on and due: <see cref="CveOptions.RefreshHours"/> after the last full run that
    /// worked, or <see cref="RetryAfterFailure"/> after one that failed. Returns the run, or null when nothing ran.
    /// <paramref name="started"/> is told when a run starts.</summary>
    public async Task<CveRun?> EnrichDueAsync(Action<DateTimeOffset>? started = null, CancellationToken ct = default)
    {
        var o = options.CurrentValue;
        if (!o.Enabled) return null;
        if (log.RetryAtUtc is { } retry && time.GetUtcNow() < retry) return null;
        await using (var db = await dbs.CreateAsync(ct))
        {
            if (await SystemStamps.ReadAsync(db, LastRunKey, ct) is { } at
                && time.GetUtcNow() - at < TimeSpan.FromHours(Math.Max(1, o.RefreshHours)))
                return null;
        }
        return await EnrichAsync(ct, started: started);
    }

    /// <summary>The most NVD lookups (and CVE.org lookups) a refresh started by hand makes, so the page isn't held for minutes.</summary>
    public const int ManualLookups = 5;

    /// <summary>An administrator refreshes the CVE data now (whether or not the schedule is on). NVD is limited to a few
    /// lookups; the scheduled run does the rest, and isn't put back by this one. Null when a refresh is already running.
    /// Refused on a process standing by under the job lease.</summary>
    public async Task<CveRun?> EnrichNowAsync(CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can refresh the CVE data.");
        await lease.RequireHeldAsync(ct);
        return await EnrichAsync(ct, ManualLookups);
    }

    // One run at a time: one asked for meanwhile (by hand, or the schedule's) doesn't run, and is null.
    private async Task<CveRun?> EnrichAsync(CancellationToken ct, int? lookupCap = null, Action<DateTimeOffset>? started = null)
    {
        var at = time.GetUtcNow();
        if (!log.TryStart(at)) return null;
        started?.Invoke(at);
        // Only a full run sets when the next try is: one that failed or threw is tried again shortly, not every minute or
        // a whole interval later; a capped refresh by hand leaves it as it was.
        try
        {
            var run = await RunAsync(lookupCap, ct);
            if (lookupCap is null) log.RetryAtUtc = run.Error is null ? null : run.AtUtc + RetryAfterFailure;
            return run;
        }
        catch (Exception) when (lookupCap is null && !ct.IsCancellationRequested)
        {
            log.RetryAtUtc = time.GetUtcNow() + RetryAfterFailure;
            throw;
        }
        finally { log.Finished(); }
    }

    /// <summary>Marks a CVE record as on the KEV catalog, as that entry lists it: the refresh and a KEV poll both do.</summary>
    internal static void MarkKev(CveRecord r, FeedParser.KevEntry e)
    {
        r.IsKev = true;
        r.KevAddedDate = e.Added;
        r.KevDueDate = e.Due;
        r.KevRansomware = e.Ransomware;
    }

    private async Task<CveRun> RunAsync(int? lookupCap, CancellationToken ct)
    {
        var o = options.CurrentValue;
        var now = time.GetUtcNow();
        string? error = null;
        int kev = 0, epss = 0, nvd = 0, ssvc = 0;
        await using var db = await dbs.CreateAsync(ct);

        var wanted = await FollowedAsync(db, now, ct);
        var records = await db.CveRecords.ToDictionaryAsync(c => c.CveId, ct);
        CveRecord Record(string id)
        {
            if (!records.TryGetValue(id, out var r)) db.CveRecords.Add(records[id] = r = new CveRecord { CveId = id });
            return r;
        }

        // 1. KEV: the whole catalog, so any CVE that's on it says so, and every record, the run's new ones too, is marked
        // checked once it's read. A record made while KEV can't be read isn't, so the outreach templates don't say "No".
        var kevRead = false;
        var kevFetch = await http.GetAsync(o.KevUrl, null, ct);
        if (kevFetch is { Status: FetchStatus.Ok, Content: { } kevBytes })
        {
            try
            {
                using var ms = new MemoryStream(kevBytes, writable: false);
                var entries = FeedParser.ParseKev(ms).DistinctBy(e => e.CveId).ToDictionary(e => e.CveId);
                foreach (var e in entries.Values)
                {
                    var r = Record(e.CveId);
                    MarkKev(r, e);
                    r.Vendor ??= Trim(e.Vendor, 200);
                    r.Product ??= Trim(e.Product, 200);
                    r.Description ??= Trim(e.Description, 2000);
                    kev++;
                }
                foreach (var r in records.Values.Where(r => r.IsKev && !entries.ContainsKey(r.CveId))) r.IsKev = false;
                kevRead = true;
            }
            catch (FormatException ex) { error ??= "KEV: " + ex.Message; }
        }
        else error ??= "KEV: " + (kevFetch.Error ?? "not fetched");

        // 2. EPSS, a hundred at a time.
        var refresh = TimeSpan.FromHours(Math.Max(1, o.RefreshHours));
        var epssDue = wanted.Where(id => Record(id).EpssCheckedAtUtc is not { } at || now - at >= refresh).ToList();
        foreach (var batch in epssDue.Chunk(100))
        {
            var fetch = await http.GetAsync($"{o.EpssUrl}?cve={string.Join(',', batch)}", null, ct);
            if (fetch is not { Status: FetchStatus.Ok, Content: { } bytes })
            {
                error ??= "EPSS: " + (fetch.Error ?? "not fetched");
                break;
            }
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var scores = CveParsers.ParseEpss(ms).DistinctBy(s => s.CveId).ToDictionary(s => s.CveId);
                foreach (var id in batch)
                {
                    ApplyEpss(Record(id), scores.GetValueOrDefault(id), now);
                    epss++;
                }
            }
            catch (FormatException ex) { error ??= "EPSS: " + ex.Message; break; }
        }

        // The CVEs a one-CVE-a-request source is due to be asked about: never asked, or not within a week; missing first,
        // then the stalest, at most max (and the cap on a refresh by hand).
        List<string> WeeklyDue(Func<CveRecord, DateTimeOffset?> checkedAt, int max) =>
            [.. wanted.Where(id => WeeklyCheckDue(checkedAt(Record(id)), now))
                .OrderBy(id => checkedAt(Record(id)) ?? DateTimeOffset.MinValue).Take(Math.Min(lookupCap ?? int.MaxValue, max))];

        // 3. NVD, one CVE per request, paced to its rate limit.
        var nvdDue = WeeklyDue(r => r.NvdCheckedAtUtc, Math.Clamp(o.MaxNvdPerRun, 0, 500));
        var nvdRequest = NvdRequest(o);
        var pause = TimeSpan.FromMilliseconds(o.NvdDelayMs ?? (nvdRequest.Headers is null ? 6500 : 700));
        // An answer about one CVE that can't be read is set aside, and marked checked (tried again in a week like any
        // other) once the next CVE reads fine, so it can't sit first in the queue and hold up the rest. Two in a row, or
        // an answer that isn't JSON at all (a proxy's or a rate limit's page), stop the run with nothing marked.
        string? unreadable = null;
        for (var i = 0; i < nvdDue.Count; i++)
        {
            if (i > 0 && pause > TimeSpan.Zero) await Task.Delay(pause, time, ct);
            var id = nvdDue[i];
            var (fetch, tries) = await FetchNvdAsync($"{o.NvdUrl}?cveId={id}", nvdRequest, ct);
            if (fetch is not { Status: FetchStatus.Ok, Content: { } bytes })
            {
                error ??= "NVD: " + (fetch.Error ?? "not fetched") + (tries > 1 ? $" ({tries} tries)" : "");
                break;
            }
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                ApplyNvd(Record(id), CveParsers.ParseNvd(ms), now);
                nvd++;
                if (unreadable is not null) Record(unreadable).NvdCheckedAtUtc = now;
                unreadable = null;
            }
            catch (FormatException ex)
            {
                error ??= $"NVD ({id}): " + ex.Message;
                if (unreadable is not null || !LooksLikeJson(bytes)) break;
                unreadable = id;
            }
        }
        if (unreadable is not null && unreadable == nvdDue[^1]) Record(unreadable).NvdCheckedAtUtc = now;   // the last one, alone

        // 4. CISA's SSVC from each CVE's record on CVE.org, one a request, weekly. A CVE CVE.org has no record of (a 404:
        // reserved, rejected or mistyped) is marked checked; any other failure, or an answer that can't be read, stops
        // this part for the run.
        var cveOrg = o.CveOrgUrl.TrimEnd('/');
        foreach (var id in WeeklyDue(r => r.SsvcCheckedAtUtc, Math.Clamp(o.MaxSsvcPerRun, 0, 1000)))
        {
            var fetch = await http.GetAsync($"{cveOrg}/{id}", null, ct);
            var r = Record(id);
            if (fetch is not { Status: FetchStatus.Ok, Content: { } bytes })
            {
                if (NoCveOrgRecord(fetch))
                {
                    r.SsvcCheckedAtUtc = now;
                    continue;
                }
                error ??= "CVE.org: " + (fetch.Error ?? "not fetched");
                break;
            }
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                ApplySsvc(r, ms, now);
                ssvc++;
            }
            catch (FormatException ex) { error ??= $"CVE.org ({id}): " + ex.Message; break; }
        }

        if (kevRead) foreach (var r in records.Values) r.KevCheckedAtUtc = now;

        // Only a full run that worked sets when the next is due (EnrichAsync sets a failed one's retry). A capped refresh
        // by hand leaves the schedule as it was, or doing one each morning kept the full run from ever coming round.
        if (lookupCap is null && error is null) await SystemStamps.WriteAsync(db, LastRunKey, now, now, ct);
        await SaveAsync(db, ct);
        return log.Last = new CveRun(now, kev, epss, nvd, error is null ? null : Trim(error, 300), ssvc);
    }

    // Saves the run. A KEV poll (IntakeService.MarkKevAsync) can store a record of a CVE the run added, while the run was
    // asking NVD and CVE.org: the run's insert would break the key and lose everything it read. Each such record is
    // updated instead, but for its listing, which the poll read from a newer catalog than the run's.
    private static async Task SaveAsync(IAppDbContext db, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
            {
                var added = db.ChangeTracker.Entries<CveRecord>().Where(e => e.State == EntityState.Added).ToList();
                var ids = added.Select(e => e.Entity.CveId).ToList();
                var stored = (await db.CveRecords.AsNoTracking().Where(c => ids.Contains(c.CveId)).Select(c => c.CveId).ToListAsync(ct)).ToHashSet();
                if (stored.Count == 0) throw;
                foreach (var e in added.Where(e => stored.Contains(e.Entity.CveId)))
                {
                    e.State = EntityState.Modified;
                    foreach (var listing in new[] { nameof(CveRecord.IsKev), nameof(CveRecord.KevAddedDate), nameof(CveRecord.KevDueDate), nameof(CveRecord.KevRansomware) })
                        e.Property(listing).IsModified = false;
                }
            }
        }
    }

    /// <summary>The waits before NVD is asked again for a CVE after a timeout, a 5xx or a 429: its API is slow and now and
    /// then answers 503 for a moment. Only when the last try fails too does the NVD part stop for the run. Three failures
    /// within two minutes back the host off (<c>OutboundCircuit</c>), so the first two never keep a retry from going out;
    /// fast 503s back it off only on the third, the last try, once the run has stopped asking anyway.</summary>
    public static readonly IReadOnlyList<TimeSpan> NvdRetryWaits = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>The longest a Retry-After from NVD is waited, so one answer can't stall a run.</summary>
    public static readonly TimeSpan MaxNvdRetryAfter = TimeSpan.FromMinutes(2);

    // One CVE from NVD, tried again after NvdRetryWaits (or NVD's own Retry-After) while it fails in a way that passes.
    private async Task<(HttpFetch Fetch, int Tries)> FetchNvdAsync(string url, OutboundRequest request, CancellationToken ct)
    {
        for (var tries = 1; ; tries++)
        {
            var fetch = await http.GetAsync(url, request, ct);
            if (!fetch.Retryable || tries > NvdRetryWaits.Count) return (fetch, tries);
            var wait = fetch.RetryAfter is { } asked
                ? TimeSpan.FromTicks(Math.Clamp(asked.Ticks, TimeSpan.TicksPerSecond, MaxNvdRetryAfter.Ticks))
                : NvdRetryWaits[tries - 1];
            await Task.Delay(wait, time, ct);
        }
    }

    // The CVEs anyone looks at, and so the ones refreshed: on articles, and on feed items from the last two weeks.
    private static async Task<List<string>> FollowedAsync(IAppDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-14);
        return (await db.ArticleCves.AsNoTracking().Select(c => c.CveId).Distinct().ToListAsync(ct))
            .Concat((await db.FeedItems.AsNoTracking().Where(i => i.Cves != null && i.FetchedAtUtc >= since).Select(i => i.Cves!).ToListAsync(ct))
                .SelectMany(c => c.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            .Select(c => c.ToUpperInvariant()).Distinct().ToList();
    }

    // NVD and CVE.org are asked about each CVE weekly: never asked, or not within a week, is due.
    private static bool WeeklyCheckDue(DateTimeOffset? checkedAt, DateTimeOffset now) => checkedAt is not { } at || now - at >= TimeSpan.FromDays(7);

    private static OutboundRequest NvdRequest(CveOptions o) => new(
        Headers: string.IsNullOrWhiteSpace(o.NvdApiKey) ? null : new Dictionary<string, string> { ["apiKey"] = o.NvdApiKey.Trim() },
        Timeout: o.NvdTimeout);

    private static void ApplyEpss(CveRecord r, CveParsers.EpssScore? score, DateTimeOffset now)
    {
        if (score is not null) { r.EpssScore = score.Score; r.EpssPercentile = score.Percentile; }
        r.EpssCheckedAtUtc = now;
    }

    private static void ApplyNvd(CveRecord r, CveParsers.NvdCve? found, DateTimeOffset now)
    {
        if (found is not null)
        {
            r.Description = Trim(found.Description, 2000) ?? r.Description;
            r.CvssScore = found.Score;
            r.CvssSeverity = Trim(found.Severity, 16);
            r.CvssVector = Trim(found.Vector, 200);
            r.NvdPublishedAtUtc = found.Published;
        }
        r.NvdCheckedAtUtc = now;
    }

    // A CVE.org record's SSVC exploitation; throws FormatException for one that can't be read.
    private static void ApplySsvc(CveRecord r, Stream record, DateTimeOffset now)
    {
        r.SsvcExploitation = CveParsers.ParseSsvcExploitation(record);
        r.SsvcCheckedAtUtc = now;
    }

    // CVE.org has no record of a reserved, rejected or mistyped CVE: it's checked, with nothing to read.
    private static bool NoCveOrgRecord(HttpFetch fetch) => fetch.StatusCode == 404;

    /// <summary>One CVE looked up now, followed or not, schedule on or not: EPSS, NVD and CVE.org asked at once and stored
    /// as a refresh stores them (KEV as last read). Refused while a refresh or another lookup runs: both would add the record.</summary>
    public async Task<CveLookup> LookupAsync(string cveId, CancellationToken ct = default)
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException("Only an analyst can look a CVE up.");
        var id = Indicators.IocExtractor.NormalizeCve(cveId) ?? throw new ArgumentException($"'{cveId}' isn't a CVE id (CVE-YYYY-NNNN).");
        if (lease is not null) await lease.RequireHeldAsync(ct);
        var now = time.GetUtcNow();
        if (!log.TryStart(now)) return new CveLookup(null, "A CVE refresh or another lookup is running; look it up again in a moment.");
        try
        {
            var o = options.CurrentValue;
            var epss = http.GetAsync($"{o.EpssUrl}?cve={id}", null, ct);
            var nvd = FetchNvdAsync($"{o.NvdUrl}?cveId={id}", NvdRequest(o), ct);
            var cveOrg = http.GetAsync($"{o.CveOrgUrl.TrimEnd('/')}/{id}", null, ct);
            await Task.WhenAll(epss, nvd, cveOrg);

            await using var db = await dbs.CreateAsync(ct);
            var r = await db.CveRecords.FirstOrDefaultAsync(c => c.CveId == id, ct);
            if (r is null)
            {
                // A KEV read stamps every record alike; when there was one, it didn't list this CVE.
                var kevRead = await db.CveRecords.AsNoTracking().Where(c => c.KevCheckedAtUtc != null).Select(c => c.KevCheckedAtUtc).FirstOrDefaultAsync(ct);
                db.CveRecords.Add(r = new CveRecord { CveId = id, KevCheckedAtUtc = kevRead });
            }
            // What the source couldn't answer, or null once its answer is applied.
            static string? Read(string source, HttpFetch fetch, Action<Stream> apply)
            {
                try
                {
                    if (fetch is not { Status: FetchStatus.Ok, Content: { } bytes }) return $"{source}: {fetch.Error ?? "not fetched"}";
                    using var ms = new MemoryStream(bytes, writable: false);
                    apply(ms);
                    return null;
                }
                catch (FormatException ex) { return $"{source}: {ex.Message}"; }
            }
            var noCveOrgRecord = NoCveOrgRecord(cveOrg.Result);
            if (noCveOrgRecord) r.SsvcCheckedAtUtc = now;
            var errors = new[]
            {
                Read("EPSS", epss.Result, s => ApplyEpss(r, CveParsers.ParseEpss(s).FirstOrDefault(e => e.CveId == id), now)),
                Read("NVD", nvd.Result.Fetch, s => ApplyNvd(r, CveParsers.ParseNvd(s), now)),
                noCveOrgRecord ? null : Read("CVE.org", cveOrg.Result, s => ApplySsvc(r, s, now)),
            }.OfType<string>().ToList();

            await db.SaveChangesAsync(ct);
            return new CveLookup(r, errors.Count == 0 ? null : Trim(string.Join(" ", errors), 300));
        }
        finally { log.Finished(); }
    }

    /// <summary>What's stored, and how much of what TIDE follows is due a weekly NVD or CVE.org check, for Sources.</summary>
    public async Task<CveCoverage> CoverageAsync(CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can see the CVE data's coverage.");
        await using var db = await dbs.CreateAsync(ct);
        var now = time.GetUtcNow();
        var records = db.CveRecords.AsNoTracking();
        var stored = await records.GroupBy(_ => 1).Select(g => new
        {
            All = g.Count(), Kev = g.Count(c => c.IsKev), Cvss = g.Count(c => c.CvssScore != null),
            Epss = g.Count(c => c.EpssScore != null), Ssvc = g.Count(c => c.SsvcCheckedAtUtc != null),
        }).SingleOrDefaultAsync(ct);
        var followed = await FollowedAsync(db, now, ct);
        // A thousand ids a query: a list is sent as one parameter each, and SQL Server takes at most 2,100.
        var checks = new Dictionary<string, (DateTimeOffset? Nvd, DateTimeOffset? Ssvc)>();
        foreach (var chunk in followed.Chunk(1000))
            foreach (var c in await records.Where(c => chunk.Contains(c.CveId)).Select(c => new { c.CveId, c.NvdCheckedAtUtc, c.SsvcCheckedAtUtc }).ToListAsync(ct))
                checks[c.CveId] = (c.NvdCheckedAtUtc, c.SsvcCheckedAtUtc);
        return new CveCoverage(stored?.All ?? 0, stored?.Kev ?? 0, stored?.Cvss ?? 0, stored?.Epss ?? 0, stored?.Ssvc ?? 0, followed.Count,
            followed.Count(id => WeeklyCheckDue(checks.GetValueOrDefault(id).Nvd, now)),
            followed.Count(id => WeeklyCheckDue(checks.GetValueOrDefault(id).Ssvc, now)));
    }

    private static bool LooksLikeJson(byte[] body) =>
        body.SkipWhile(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF).FirstOrDefault() == (byte)'{';

    private static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s.Trim() : s[..max].Trim();
}

/// <summary>Readers for the EPSS and NVD responses.</summary>
public static class CveParsers
{
    public sealed record EpssScore(string CveId, decimal Score, decimal Percentile);

    public sealed record NvdCve(string? Description, decimal? Score, string? Severity, string? Vector, DateTimeOffset? Published);

    /// <summary>FIRST's EPSS API: <c>{"data":[{"cve":"CVE-…","epss":"0.97","percentile":"0.99"}]}</c>.</summary>
    public static IReadOnlyList<EpssScore> ParseEpss(Stream content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) throw new FormatException("There's no data list.");
            return data.EnumerateArray()
                .Select(d => (Cve: Str(d, "cve"), Epss: Dec(d, "epss"), Pct: Dec(d, "percentile")))
                .Where(x => x.Cve is not null && x.Epss is not null)
                .Select(x => new EpssScore(x.Cve!.ToUpperInvariant(), x.Epss!.Value, x.Pct ?? 0)).ToList();
        }
        catch (JsonException ex) { throw new FormatException("The EPSS answer isn't valid JSON.", ex); }
    }

    /// <summary>NVD's CVE API 2.0 for one CVE: the English description and the newest CVSS (v4.0, then 3.1, 3.0, 2).</summary>
    public static NvdCve? ParseNvd(Stream content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 32 });
            if (!doc.RootElement.TryGetProperty("vulnerabilities", out var list) || list.ValueKind != JsonValueKind.Array) throw new FormatException("There's no vulnerabilities list.");
            if (list.GetArrayLength() == 0) return null;
            var cve = list[0].GetProperty("cve");
            var description = cve.TryGetProperty("descriptions", out var ds) && ds.ValueKind == JsonValueKind.Array
                ? ds.EnumerateArray().Where(d => Str(d, "lang") == "en").Select(d => Str(d, "value")).FirstOrDefault()
                : null;
            DateTimeOffset? published = DateTimeOffset.TryParse(Str(cve, "published"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var p) ? p : null;
            decimal? score = null;
            string? severity = null, vector = null;
            if (cve.TryGetProperty("metrics", out var metrics))
                foreach (var name in new[] { "cvssMetricV40", "cvssMetricV31", "cvssMetricV30", "cvssMetricV2" })
                {
                    if (!metrics.TryGetProperty(name, out var m) || m.ValueKind != JsonValueKind.Array || m.GetArrayLength() == 0) continue;
                    var chosen = m.EnumerateArray().FirstOrDefault(x => Str(x, "type") == "Primary");
                    if (chosen.ValueKind == JsonValueKind.Undefined) chosen = m[0];
                    if (!chosen.TryGetProperty("cvssData", out var data)) continue;
                    score = data.TryGetProperty("baseScore", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDecimal() : null;
                    severity = Str(data, "baseSeverity") ?? Str(chosen, "baseSeverity");
                    vector = Str(data, "vectorString");
                    break;
                }
            return new NvdCve(description, score, severity, vector, published);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException("The NVD answer isn't in the expected shape.", ex);
        }
    }

    /// <summary>The SSVC exploitation values CISA uses, as kept: none known, proof of concept public, active.</summary>
    public const string SsvcNone = "none", SsvcPoc = "poc", SsvcActive = "active";

    private static readonly HashSet<string> SsvcExploitations = new(StringComparer.Ordinal) { SsvcNone, SsvcPoc, SsvcActive };

    /// <summary>
    /// A CVE record from CVE.org (CVE JSON 5): CISA's SSVC "Exploitation" from the CISA-ADP container, lower case
    /// ("none", "poc" or "active"), or null when CISA hasn't assessed the CVE or says something else:
    /// <c>{"containers":{"adp":[{"providerMetadata":{"shortName":"CISA-ADP"},"metrics":[{"other":{"type":"ssvc",
    /// "content":{"options":[{"Exploitation":"poc"},…]}}}]}]}}</c>.
    /// </summary>
    public static string? ParseSsvcExploitation(Stream content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("containers", out var containers))
                throw new FormatException("There's no containers object.");
            if (containers.ValueKind != JsonValueKind.Object || !containers.TryGetProperty("adp", out var adp) || adp.ValueKind != JsonValueKind.Array) return null;
            var options = adp.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("providerMetadata", out var p) && Str(p, "shortName") == "CISA-ADP")
                .SelectMany(a => Items(a, "metrics"))
                .Select(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("other", out var o) ? o : default)
                .Where(o => Str(o, "type") == "ssvc" && o.TryGetProperty("content", out _))
                .SelectMany(o => Items(o.GetProperty("content"), "options"));
            var said = options.Select(o => Str(o, "Exploitation")).FirstOrDefault(s => s is not null)?.Trim().ToLowerInvariant();
            return said is not null && SsvcExploitations.Contains(said) ? said : null;
        }
        catch (JsonException ex) { throw new FormatException("The CVE record isn't valid JSON.", ex); }
    }

    // An array property's items, or none when it's missing or isn't an array.
    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray() : [];

    // An entry that isn't an object (a stray number in the list) reads as having nothing, not as a crash.
    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static decimal? Dec(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) ? p.ValueKind switch
    {
        JsonValueKind.Number => p.GetDecimal(),
        JsonValueKind.String when decimal.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    } : null;
}
