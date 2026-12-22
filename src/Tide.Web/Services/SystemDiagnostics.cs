using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Assist;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Infrastructure.Notifications;
using Tide.Infrastructure.Persistence;

namespace Tide.Web.Services;

public enum CheckLevel { Ok, Info, Attention, Problem }

/// <summary>The part of TIDE a health check is about, for a page that shows the checks by part (the Overview's strip).</summary>
public enum HealthPart { Other, Database, Jobs, Email, Storage, Sources, Tokens, Updates, Connection, SignIn, Access, SecurityEvents, Ai }

/// <summary>One health check: how it stands, why, and where it's fixed (relative to the app); <see cref="Part"/> is what
/// it's about.</summary>
public sealed record HealthItem(string Label, CheckLevel Level, string Detail, string? FixHref = null)
{
    public HealthPart Part { get; init; }
}

public sealed record BuildInfo(string Version, string Runtime, string Os, string Environment, string Machine, string Account, string? AppPool,
    DateTimeOffset StartedUtc, string ContentRoot);

public sealed record DatabaseInfo(string Provider, bool Reachable, string? Problem, int Applied, string? LatestApplied, IReadOnlyList<string> Pending,
    bool AppliesItsOwn);

public sealed record StorageInfo(string Label, string? Path, bool Exists, bool? Writable, long? FreeBytes, string? Note);

public sealed record EmailInfo(bool Enabled, string Delivery, string SignIn, string? Problem, TimeSpan BackedOffFor);

public sealed record SourceHealth(int Enabled, int Failing, IReadOnlyList<string> FailingNames);

/// <summary>How pages talk to the server: the asking admin's own circuit (null outside one) and every connection since the app started.</summary>
public sealed record ConnectionInfo(HttpTransportType? Current, IReadOnlyList<TransportCount> Counts)
{
    public string CurrentName => ConnectionTransport.Name(Current);
    public long SinceStart => Counts.Sum(c => c.SinceStart);
    public long FellBack => Counts.Where(c => c.Transport != HttpTransportType.WebSockets).Sum(c => c.SinceStart);

    /// <summary>The admin's own connection: Ok on WebSockets, Attention on a fallback, Info when it isn't known.</summary>
    public CheckLevel Level => Current switch
    {
        null => CheckLevel.Info,
        HttpTransportType.WebSockets => CheckLevel.Ok,
        _ => CheckLevel.Attention,
    };

    /// <summary>Whether the fix is worth showing: this page, or anyone's since the app started, fell back.</summary>
    public bool NeedsFix => Level == CheckLevel.Attention || FellBack > 0;
}

/// <summary>
/// How people sign in with Windows: the asking admin's own latest sign-in (null when none was seen, as with the
/// development sign-in or an API token) and everyone's since the app started, by protocol. <see cref="Machine"/> is the
/// computer account (DOMAIN\NAME$) that decrypts Kerberos tickets with IIS's defaults, for the SPN in the fix.
/// </summary>
public sealed record SignInInfo(Tide.Web.Security.SignInSeen? Yours, IReadOnlyList<Tide.Web.Security.SignInProtocolCount> Counts,
    IReadOnlyList<string> NtlmHosts, string Machine)
{
    public int People => Counts.Sum(c => c.People);
    public int Ntlm => Counts.Where(c => c.Protocol == Tide.Web.Security.SignInProtocol.Ntlm).Sum(c => c.People);
    public int Kerberos => Counts.Where(c => c.Protocol == Tide.Web.Security.SignInProtocol.Kerberos).Sum(c => c.People);

    /// <summary>The admin's own sign-in: Ok on Kerberos, Attention on NTLM, Info when it isn't known.</summary>
    public CheckLevel Level => Yours?.Protocol switch
    {
        Tide.Web.Security.SignInProtocol.Kerberos => CheckLevel.Ok,
        Tide.Web.Security.SignInProtocol.Ntlm => CheckLevel.Attention,
        _ => CheckLevel.Info,
    };

    /// <summary>
    /// What makes Kerberos work: an HTTP/&lt;host&gt; SPN on the account that decrypts the tickets (this server's
    /// computer account with IIS's defaults), and the site opened by that name from a domain machine.
    /// </summary>
    public string Fix(string? host)
    {
        var name = string.IsNullOrWhiteSpace(host) ? "<host>" : host;
        return $"Kerberos needs the SPN HTTP/{name} on the account that decrypts the tickets: with IIS's defaults (kernel-mode "
            + $"authentication on, useAppPoolCredentials off) this server's computer account, so a domain admin runs "
            + $"setspn -S HTTP/{name} {Machine}. Then open TIDE by that name, not an IP address, from a domain-joined machine; "
            + "a browser on the server itself uses NTLM even then. Sign out of Windows, or run klist purge, for a client to ask "
            + "for a ticket again.";
    }
}

/// <summary>The report. <see cref="Lease"/> is whether this process runs the background jobs; <see cref="JobHealth"/>
/// is what <c>/health/jobs</c> answers from; <see cref="JobHistory"/> is the job history's last 30 days.</summary>
public sealed record DiagnosticsReport(
    DateTimeOffset CheckedAtUtc, BuildInfo Build, DatabaseInfo Database, IReadOnlyList<JobState> Jobs, EmailInfo Email,
    IReadOnlyList<StorageInfo> Storage, SourceHealth Sources, CveRun? LastCveRun, IReadOnlyList<HealthItem> Checks, ConnectionInfo Connection,
    LeaseStatus Lease, JobHealthReport JobHealth, JobRunHistory JobHistory, SignInInfo SignIn);

/// <summary>
/// Whether TIDE is healthy, for Administration › System › Diagnostics: the build and how long it's been
/// up, the database and its schema, which process runs the background jobs, each job's last run (and whether it's
/// failing, overdue or hung, as <c>/health/jobs</c> says) and its history, email delivery, the folders it writes, and the
/// feeds that are failing; summed up as checks, each with where it's fixed. It reads and probes; it changes nothing
/// (the folder probe writes and deletes one empty file). Nothing it shows carries a secret: the connection is
/// described by provider only, and errors are scrubbed. Administrators only: the page says so, and so does
/// <see cref="RunAsync"/>.
/// </summary>
public sealed class SystemDiagnostics(
    IConfiguration config, IWebHostEnvironment env, IDbContextFactory<AppDbContext> contexts, IAppDbContextFactory dbs, JobMonitor jobs,
    IJobLease lease, IOptionsMonitor<EmailOptions> email, OutboundCircuit circuit, CveRunLog cveLog, IRoleDirectory roles, UpdateCheckService updates,
    TimeProvider time, ICurrentUser user, PresenceCircuit presenceCircuit, TransportCounts transportCounts,
    Tide.Web.Security.SignInProtocols signIns, Tide.Web.Security.WindowsEventLogSink eventLog, IOptionsMonitor<AiOptions> ai, AiHostHealth aiHost,
    IOptionsMonitor<Tide.Web.Security.AccessOptions> access, Tide.Web.Security.DirectoryCheck? directoryCheck = null)
{
    public static readonly TimeSpan DatabaseTimeLimit = TimeSpan.FromSeconds(5);

    public async Task<DiagnosticsReport> RunAsync(CancellationToken ct = default)
    {
        if (!user.Has(Tide.Domain.Enums.Permission.Administer))
            throw new Tide.Application.Security.ForbiddenException("Only an administrator can see the diagnostics.");
        var build = Build();
        var database = await DatabaseAsync(ct);
        var mail = Email();
        var storage = Storage();
        var sources = database.Reachable ? await SourcesAsync(ct) : new SourceHealth(0, 0, []);
        var states = jobs.States;
        var leaseStatus = lease.Status;
        var jobHealth = Tide.Application.Operations.JobHealth.Evaluate(states, leaseStatus, time.GetUtcNow());
        var history = database.Reachable ? await HistoryAsync(ct) : JobRunHistory.None;
        var connection = new ConnectionInfo(presenceCircuit.Transport, transportCounts.Snapshot());
        var signIn = new SignInInfo(signIns.For(user.UserId), signIns.Snapshot(), signIns.NtlmHosts(),
            ComputerAccount(System.Environment.MachineName, JoinedDomain()));
        var checks = Checks(database, mail, storage, sources);
        var connectionChecks = ConnectionChecks(connection).ToList();
        checks.InsertRange(1, connectionChecks);
        checks.InsertRange(1 + connectionChecks.Count, SignInChecks(signIn));
        checks.InsertRange(checks.FindIndex(c => c.Part == HealthPart.Sources) + 1, JobChecks(states, leaseStatus, jobHealth));
        if (database.Reachable && await TokenCheckAsync(ct) is { } tokens) checks.Add(tokens);
        checks.AddRange(AiChecks(ai.CurrentValue, aiHost.Current));
        return new DiagnosticsReport(time.GetUtcNow(), build, database, states, mail, storage, sources, cveLog.Last, checks, connection,
            leaseStatus, jobHealth, history, signIn);
    }

    /// <summary>
    /// The admin's own Windows sign-in (Attention on NTLM) and everyone's since the app started (Attention when anyone
    /// signed in with NTLM), each with what makes Kerberos work. Nothing is shown for a sign-in that isn't Windows.
    /// </summary>
    internal static IEnumerable<HealthItem> SignInChecks(SignInInfo signIn) => In(HealthPart.SignIn, SignInItems(signIn));

    private static IEnumerable<HealthItem> SignInItems(SignInInfo signIn)
    {
        var yours = signIn.Yours;
        yield return signIn.Level switch
        {
            CheckLevel.Ok => new("Your sign-in", CheckLevel.Ok, $"Kerberos{At(yours?.Host)}."),
            CheckLevel.Attention => new("Your sign-in", CheckLevel.Attention,
                $"NTLM{At(yours?.Host)}, not Kerberos: Windows fell back to it. {signIn.Fix(yours?.Host)}"),
            _ => new("Your sign-in", CheckLevel.Info, yours is null
                ? "Not a Windows sign-in, or none seen since the app started."
                : "Windows didn't say which protocol. Check again after a new page load."),
        };
        if (signIn.People == 0) yield break;
        if (signIn.Ntlm == 0)
        {
            yield return new("Everyone's sign-ins", signIn.Kerberos == signIn.People ? CheckLevel.Ok : CheckLevel.Info,
                signIn.Kerberos == signIn.People
                    ? $"All {Tide.Web.Components.Shared.Ui.Plural(signIn.People, "person", "people")} since the app started signed in with Kerberos."
                    : $"{signIn.Kerberos} of {signIn.People} people since the app started signed in with Kerberos; Windows didn't say for the rest.");
            yield break;
        }
        var hosts = signIn.NtlmHosts.Count == 0 ? "" : $" (opened at {string.Join(", ", signIn.NtlmHosts.Take(3))})";
        yield return new("Everyone's sign-ins", CheckLevel.Attention,
            $"{signIn.Ntlm} of {signIn.People} people since the app started signed in with NTLM{hosts}. {signIn.Fix(signIn.NtlmHosts.Count > 0 ? signIn.NtlmHosts[0] : yours?.Host)}");
    }

    /// <summary>
    /// This server's computer account as setspn takes it (DOMAIN\NAME$), in the domain the server is joined to: not the
    /// process's own, which is IIS APPPOOL under ApplicationPoolIdentity and NT AUTHORITY under NetworkService.
    /// </summary>
    internal static string ComputerAccount(string machine, string? joinedDomain) =>
        string.IsNullOrWhiteSpace(joinedDomain) ? $"{machine}$" : $"{joinedDomain}\\{machine}$";

    /// <summary>The NetBIOS name of the domain this server is joined to, or null in a workgroup or off Windows.</summary>
    private static string? JoinedDomain()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (NativeMethods.NetGetJoinInformation(null, out var name, out var status) != 0) return null;
            try { return status == NativeMethods.NetSetupDomainName ? Marshal.PtrToStringUni(name) : null; }
            finally { _ = NativeMethods.NetApiBufferFree(name); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static class NativeMethods
    {
        internal const int NetSetupDomainName = 3;

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);

        [DllImport("netapi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int NetApiBufferFree(IntPtr buffer);
    }

    // Checks about one part of TIDE, marked as about it.
    private static IEnumerable<HealthItem> In(HealthPart part, IEnumerable<HealthItem> checks) => checks.Select(c => c with { Part = part });

    private static string At(string? host) => string.IsNullOrWhiteSpace(host) ? "" : $" at {host}";

    private async Task<JobRunHistory> HistoryAsync(CancellationToken ct)
    {
        try { return await JobRunLog.HistoryAsync(dbs, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return JobRunHistory.None; }
    }

    /// <summary>
    /// Which process runs the background jobs (the job lease), and how the jobs stand: hung or overdue is a Problem,
    /// failing again and again is Attention, as <c>/health/jobs</c> says Unhealthy or Degraded; a last run that failed
    /// is Attention too. A process standing by runs none, so none is judged.
    /// </summary>
    internal static IEnumerable<HealthItem> JobChecks(IReadOnlyList<JobState> states, LeaseStatus lease, JobHealthReport health) => In(HealthPart.Jobs, JobItems(states, lease, health));

    private static IEnumerable<HealthItem> JobItems(IReadOnlyList<JobState> states, LeaseStatus lease, JobHealthReport health)
    {
        var holder = lease.HolderName ?? "another process";
        yield return lease.State switch
        {
            LeaseState.Held when lease.Problem is { } p => new("Job lease", CheckLevel.Attention,
                $"This process ({holder}) runs the background jobs, but couldn't renew the lease ({p}). It stops before the lease lapses unless the database answers."),
            LeaseState.Held => new("Job lease", CheckLevel.Ok, $"This process ({holder}) runs the background jobs."),
            LeaseState.StandingBy => new("Job lease", CheckLevel.Info,
                $"Standing by: {holder} runs the background jobs, so this process runs none. It takes over within a few minutes if that one stops."),
            LeaseState.Unreachable => new("Job lease", CheckLevel.Problem,
                $"Couldn't take the lease ({lease.Problem}): no background job runs here until the database answers."),
            _ => new("Job lease", CheckLevel.Info, "Not asked yet: it's taken within a minute of start-up."),
        };
        if (lease.Alarm is { } alarm) yield return new("Second process", CheckLevel.Problem, alarm);
        if (health.StandingBy)
        {
            yield return new("Background jobs", CheckLevel.Info, $"Not run here: {holder} runs them.");
            yield break;
        }
        if (health.Level != JobHealthLevel.Healthy)
        {
            var worst = health.Findings.Where(f => f.Level == health.Level).Select(f => f.Text);
            yield return new("Background jobs", health.Level == JobHealthLevel.Unhealthy ? CheckLevel.Problem : CheckLevel.Attention,
                string.Join(" ", worst) + " See the jobs below.");
            yield break;
        }
        var failed = states.Where(s => s.Enabled && s.LastSucceeded == false).Select(s => s.Job.Name).ToList();
        yield return failed.Count == 0
            ? new("Background jobs", CheckLevel.Ok, "None failing, overdue or hung.")
            : new("Background jobs", CheckLevel.Attention, $"Last run failed: {string.Join(", ", failed)}. See the jobs below.");
    }

    private BuildInfo Build()
    {
        using var process = Process.GetCurrentProcess();
        return new BuildInfo(AppVersionInfo.Display, RuntimeInformation.FrameworkDescription,
            $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})", env.EnvironmentName, System.Environment.MachineName,
            $"{System.Environment.UserDomainName}\\{System.Environment.UserName}", System.Environment.GetEnvironmentVariable("APP_POOL_ID"),
            process.StartTime.ToUniversalTime(), env.ContentRootPath);
    }

    private async Task<DatabaseInfo> DatabaseAsync(CancellationToken ct)
    {
        var provider = config["Database:Provider"] ?? "Sqlite";
        var appliesItsOwn = config.GetValue("Database:ApplyMigrations", true);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DatabaseTimeLimit);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(limit.Token);
            var applied = (await db.Database.GetAppliedMigrationsAsync(limit.Token)).ToList();
            var pending = (await db.Database.GetPendingMigrationsAsync(limit.Token)).ToList();
            return new DatabaseInfo(provider, true, null, applied.Count, applied.LastOrDefault(), pending, appliesItsOwn);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DatabaseInfo(provider, false, $"no answer within {DatabaseTimeLimit.TotalSeconds:0} seconds", 0, null, [], appliesItsOwn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DatabaseInfo(provider, false, SecretMask.Scrub(ex.GetType().Name + ": " + ex.Message), 0, null, [], appliesItsOwn);
        }
    }

    private EmailInfo Email()
    {
        var o = email.CurrentValue;
        var delivery = !string.IsNullOrWhiteSpace(o.PickupDirectory) ? $"Written to the pickup folder {o.PickupDirectory}"
            : string.IsNullOrWhiteSpace(o.SmtpHost) ? "No relay set (Email:SmtpHost)"
            : $"{o.SmtpHost}:{o.SmtpPort}{(o.EnableSsl ? " with STARTTLS" : " without TLS")}";
        // How it signs in, never with what.
        var signIn = o.SmtpUseDefaultCredentials ? "As the app pool's account"
            : !string.IsNullOrWhiteSpace(o.SmtpUsername) ? $"As {o.SmtpUsername}, with a password ({(string.IsNullOrWhiteSpace(o.SmtpPassword) ? "not set" : "set")})"
            : "Without signing in";
        var problem = o.SignInProblem() ?? (o.Enabled && string.IsNullOrWhiteSpace(o.SmtpHost) && string.IsNullOrWhiteSpace(o.PickupDirectory)
            ? "Email:Enabled is on but no relay is set (Email:SmtpHost)." : null);
        return new EmailInfo(o.Enabled, delivery, signIn, problem, circuit.RetryIn(EmailSender.Target(o)));
    }

    private List<StorageInfo> Storage()
    {
        var files = config["Files:RootPath"];
        var filesPath = string.IsNullOrWhiteSpace(files) ? null : Path.GetFullPath(files, env.ContentRootPath);
        var keys = config["DataProtection:KeyPath"];
        var list = new List<StorageInfo> { Folder("Screenshots", filesPath, probe: true, null) };
        list.Add(string.IsNullOrWhiteSpace(keys)
            ? new StorageInfo("Data Protection keys", null, false, null, null,
                env.IsDevelopment() ? "Not set: development keeps the default key ring." : "Not set: sign-ins don't survive an app-pool recycle.")
            : Folder("Data Protection keys", keys, probe: false, $"{KeyCount(keys)} {Protection().Note}".Trim()));
        return list;
    }

    private static StorageInfo Folder(string label, string? path, bool probe, string? note)
    {
        if (path is null) return new StorageInfo(label, null, false, null, null, "Not set");
        var exists = Directory.Exists(path);
        bool? writable = null;
        if (exists && probe)
        {
            var test = Path.Combine(path, ".tide-write-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllBytes(test, []);
                File.Delete(test);
                writable = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { writable = false; }
        }
        long? free = null;
        try { if (exists) free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* not shown */ }
        return new StorageInfo(label, path, exists, writable, free, note);
    }

    // How new keys are protected: a certificate (readable on any server that holds it), with when it expires, or machine
    // DPAPI (this server only).
    // How new keys are protected, and a warning when the certificate expires soon (KeyRingCertificate.Describe).
    private (string Note, string? Warning) Protection() =>
        Tide.Web.Security.KeyRingCertificate.Describe(config, time.GetUtcNow(), OperatingSystem.IsWindows());

    private static string? KeyCount(string path)
    {
        try { return Directory.Exists(path) ? $"{Directory.GetFiles(path, "key-*.xml").Length} key(s)" : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Roadmap 22.2: API tokens in use that expire within 14 days (Attention), and live ones nobody has used in 30 days (Info).
    private async Task<HealthItem?> TokenCheckAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbs.CreateAsync(ct);
            var now = time.GetUtcNow();
            var live = await db.ApiTokens.AsNoTracking().Where(t => t.RevokedAtUtc == null && t.ExpiresAtUtc > now).Select(t => new { t.Name, t.CreatedAtUtc, t.ExpiresAtUtc, t.LastUsedAtUtc }).ToListAsync(ct);
            return TokenCheck([.. live.Select(t => (t.Name, t.CreatedAtUtc, t.ExpiresAtUtc, t.LastUsedAtUtc))], now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    internal static HealthItem? TokenCheck(IReadOnlyList<(string Name, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, DateTimeOffset? LastUsedUtc)> live, DateTimeOffset now) =>
        Tokens(live, now) is { } check ? check with { Part = HealthPart.Tokens } : null;

    private static HealthItem? Tokens(IReadOnlyList<(string Name, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, DateTimeOffset? LastUsedUtc)> live, DateTimeOffset now)
    {
        var soon = live.Where(t => Tide.Application.Api.TokenExpiry.Stage(t.ExpiresUtc, null, t.LastUsedUtc, now) is not null).OrderBy(t => t.ExpiresUtc).ToList();
        if (soon.Count > 0)
            return new("API tokens", CheckLevel.Attention, "Expiring soon and still in use: "
                + string.Join(", ", soon.Select(t => $"{t.Name} (in {Tide.Application.Api.TokenExpiry.DaysLeft(t.ExpiresUtc, now)} day(s))"))
                + ". " + Tide.Application.Api.TokenExpiry.RenewAdvice, "admin/api");
        var unused = live.Count(t => Tide.Application.Api.TokenExpiry.Unused(t.CreatedUtc, t.LastUsedUtc, now));
        return unused > 0 ? new("API tokens", CheckLevel.Info, $"{unused} live token(s) not used in 30 days: revoke any no integration needs.", "admin/api") : null;
    }

    private async Task<SourceHealth> SourcesAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbs.CreateAsync(ct);
            // Failing as the Sources page's chip says it (SourceStandings), the most failures in a row first.
            var live = await db.Sources.AsNoTracking().Where(s => s.Enabled && !s.IsRetired)
                .Select(s => new Tide.Domain.Entities.Source { Name = s.Name, Enabled = s.Enabled, IsRetired = s.IsRetired, LastError = s.LastError, ConsecutiveFailures = s.ConsecutiveFailures })
                .ToListAsync(ct);
            var failing = live.Where(s => s.StandingOf() == SourceStanding.Failing).OrderByDescending(s => s.ConsecutiveFailures).Select(s => s.Name).ToList();
            return new SourceHealth(live.Count, failing.Count, [.. failing.Take(5)]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new SourceHealth(0, 0, []); }
    }

    /// <summary>
    /// The AI settings that aren't doing what they say: a limit that isn't the one used (RED is read as AMBER+STRICT, ADR
    /// 0004), a local model that can't be used and why, and Azure settings still under the keys they've moved from; each
    /// provider's ceiling as used; and, with <paramref name="host"/>, how the local model's server last answered.
    /// </summary>
    internal static IEnumerable<HealthItem> AiChecks(AiOptions ai, AiHostHealth.State? host = null) => In(HealthPart.Ai, AiItems(ai, host));

    private static IEnumerable<HealthItem> AiItems(AiOptions ai, AiHostHealth.State? host)
    {
        const string server = "admin/system/server";
        if (ai.MaxTlpProblem is { } problem) yield return new("AI limit", CheckLevel.Attention, problem, server);
        if (ai.Providers.Local.Problem is { } unusable)
            yield return new("Local model", CheckLevel.Attention, unusable + " It isn't used until that's fixed.", server);
        else if (ai.Providers.Local.Ready && !ai.On)
            yield return new("Local model", CheckLevel.Info, "Ai:Providers:Local is set, but Ai:Provider is blank, so no model is called.", server);
        if (string.IsNullOrWhiteSpace(ai.Providers.Azure.Endpoint + ai.Providers.Azure.Deployment) && !string.IsNullOrWhiteSpace(ai.Endpoint + ai.Deployment))
            yield return new("AI settings", CheckLevel.Info,
                "Azure OpenAI is set with Ai:Endpoint and Ai:Deployment, which are read for one more release. Move them to Ai:Providers:Azure.", server);

        // Each provider's ceiling as it's used (17.2), and a setting that isn't the one used.
        var local = ai.Providers.Local;
        if (ai.LocalConfigured && local.OnOurNetwork && !local.Local)
            yield return new("Local model", CheckLevel.Attention, $"Ai:Providers:Local:OnOurNetwork is on, but {local.Address?.Host} is neither this machine "
                + "nor listed in Ai:Providers:Local:InternalHosts, so it's treated as outside our network.", server);
        var routes = new List<string>();
        foreach (var (on, key, name, own, ours) in new[]
                 {
                     (ai.AzureConfigured, "Ai:Providers:Azure:MaxTlp", AiOptions.AzureName, ai.Providers.Azure.MaxTlp, false),
                     (ai.LocalConfigured, "Ai:Providers:Local:MaxTlp", local.Shown, local.MaxTlp, local.Local),
                 })
        {
            if (!on) continue;
            if (ai.CeilingProblem(key, name, own, ours) is { } why) yield return new("AI limit", CheckLevel.Attention, why, server);
            routes.Add(new AiRoute("", name, ours, ai.Ceiling(own, ours)).UpTo);
        }
        if (routes.Count > 0) yield return new("AI providers", CheckLevel.Ok, string.Join("; ", routes) + ".");
        if (ai.LocalConfigured && host is not null) yield return LocalHostCheck(local, host);
    }

    /// <summary>The local model's server (17.4): when it last answered and its model, or unreachable after
    /// <see cref="AiHostHealth.Unreachable"/> failed checks in a row.</summary>
    internal static HealthItem LocalHostCheck(LocalModelSettings local, AiHostHealth.State host) => LocalHost(local, host) with { Part = HealthPart.Ai };

    private static HealthItem LocalHost(LocalModelSettings local, AiHostHealth.State host)
    {
        const string label = "Local model host";
        var model = local.Model.Trim();
        var where = $"{local.Shown} ({local.Address?.Host})";
        var last = host.LastAnswerUtc is { } at ? $"last answered {at.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "hasn't answered since TIDE started";
        if (host.Failures >= AiHostHealth.Unreachable)
            return new(label, CheckLevel.Problem, $"{where} is unreachable: {host.LastError} ({host.Failures} checks in a row); it {last}. "
                + "Drafts sent to it fail and say why; copy a prompt instead until it answers.");
        if (host.LastAnswerUtc is null) return new(label, CheckLevel.Info, $"{where} hasn't been checked yet; it's checked every {Tide.Infrastructure.Assist.LocalModelProbe.Interval.TotalMinutes:0} minutes.");
        if (host.Models is { Count: > 0 } served && !served.Contains(model, StringComparer.OrdinalIgnoreCase))
            return new(label, CheckLevel.Attention, $"{where} {last}, but doesn't list the model {model} (it serves {string.Join(", ", served.Take(5))}).");
        return new(label, CheckLevel.Ok, $"{where} {last}; model {model}.");
    }

    /// <summary>
    /// The admin's own connection (Attention unless it's WebSockets) and everyone's since the app started (Attention when
    /// any fell back), each with the fix.
    /// </summary>
    internal static IEnumerable<HealthItem> ConnectionChecks(ConnectionInfo connection) => In(HealthPart.Connection, ConnectionItems(connection));

    private static IEnumerable<HealthItem> ConnectionItems(ConnectionInfo connection)
    {
        yield return connection.Level switch
        {
            CheckLevel.Ok => new("Your connection", CheckLevel.Ok, "WebSockets."),
            CheckLevel.Info => new("Your connection", CheckLevel.Info, "Not known yet: this page isn't on a live connection. Check again once it is."),
            _ => new("Your connection", CheckLevel.Attention,
                $"{connection.CurrentName}, not WebSockets: every click and keystroke is a request of its own, so pages lag. {ConnectionTransport.Fix}"),
        };
        if (connection.SinceStart == 0) yield break;
        if (connection.FellBack == 0)
        {
            yield return new("Everyone's connections", CheckLevel.Ok, $"All {connection.SinceStart} since the app started used WebSockets.");
            yield break;
        }
        var which = string.Join(", ", connection.Counts.Where(c => c.Transport != HttpTransportType.WebSockets && c.SinceStart > 0)
            .Select(c => $"{c.SinceStart} {c.Name.ToLowerInvariant()}"));
        yield return new("Everyone's connections", CheckLevel.Attention,
            $"{connection.FellBack} of {connection.SinceStart} since the app started didn't use WebSockets ({which}). {ConnectionTransport.Fix}");
    }

    /// <summary>Whether security events reach the Windows event log for a SOC's agent (roadmap 22.3): they always reach
    /// the app's log, under Tide.Security.</summary>
    internal static HealthItem SecurityEventCheck(string source, bool registered, bool windows, bool development = false) =>
        (source.Length == 0 ? new HealthItem("Security events", CheckLevel.Info, "To the app's log only: SecurityEvents:EventLogSource is blank.")
        : registered ? new("Security events", CheckLevel.Ok, $"Written to the Application event log, source {source}, and the app's log.")
        : !windows ? new("Security events", CheckLevel.Info, "To the app's log only: there's no Windows event log here.")
        : new("Security events", development ? CheckLevel.Info : CheckLevel.Attention,
            $"To the app's log only: the {source} event source isn't registered, so a SOC's agent can't collect them. Run Upgrade-Tide.ps1, or elevated: New-EventLog -LogName Application -Source {source}, then restart the app.")) with { Part = HealthPart.SecurityEvents };

    /// <summary>Whether AD answers about the people using TIDE, so a disabled account is blocked (ADR 0034).</summary>
    internal static HealthItem DirectoryCheckItem(Tide.Web.Security.AccessOptions access, (int Checked, IReadOnlyList<string> Held, IReadOnlyList<string> Unanswered) status)
    {
        const string name = "Disabled AD accounts", href = "admin/access?item=blocked";
        static string Few(IReadOnlyList<string> who) => string.Join(", ", who.Take(5)) + (who.Count > 5 ? $" and {who.Count - 5} more" : "");
        if (!access.DirectoryCheck) return new(name, CheckLevel.Info, "Not checked: Access:DirectoryCheck is off. Someone disabled in AD can keep using TIDE for a while; block them by hand.", href);
        if (status.Held.Count > 0)
            return new(name, CheckLevel.Problem, $"AD says an unusual share of people are disabled or gone, so they haven't been blocked: {Few(status.Held)}. Block them by hand if it's right.", href);
        if (status.Unanswered.Count > 0)
            return new(name, CheckLevel.Attention, $"AD didn't say whether {Few(status.Unanswered)} {(status.Unanswered.Count == 1 ? "is" : "are")} still enabled, so nothing was changed. Block someone by hand meanwhile.", href);
        return new(name, CheckLevel.Ok, $"Checked every {access.Interval.TotalMinutes:0} min; {status.Checked} {(status.Checked == 1 ? "person" : "people")} lately.");
    }

    private List<HealthItem> Checks(DatabaseInfo db, EmailInfo mail, IReadOnlyList<StorageInfo> storage, SourceHealth sources)
    {
        var checks = new List<HealthItem>();
        void Add(HealthPart part, HealthItem check) => checks.Add(check with { Part = part });

        Add(HealthPart.Database, db.Reachable
            ? new("Database", CheckLevel.Ok, $"{db.Provider} answers.")
            : new("Database", CheckLevel.Problem, $"{db.Provider} didn't answer: {db.Problem}", "admin/system/server"));
        if (db.Reachable)
            Add(HealthPart.Database, db.Pending.Count == 0
                ? new("Schema", CheckLevel.Ok, $"Up to date ({db.Applied} migrations).")
                : new("Schema", CheckLevel.Problem, $"{db.Pending.Count} migration(s) not applied: {string.Join(", ", db.Pending)}. "
                    + (db.AppliesItsOwn ? "Restart the app to apply them." : "Run this release's schema script (deploy/sql).")));

        var screenshots = storage[0];
        Add(HealthPart.Storage, screenshots.Writable == true
            ? new("Screenshot folder", CheckLevel.Ok, "Writable.")
            : new("Screenshot folder", CheckLevel.Problem, screenshots.Exists ? "The app pool can't write to it."
                : "Start-up couldn't create it. The Tide.Files warning in the log says why: usually the app pool's permissions, or a wrong Files:RootPath.",
                "admin/system/server"));
        var keys = storage[1];
        Add(HealthPart.Storage, keys.Path is not null
            ? !keys.Exists ? new("Data Protection keys", CheckLevel.Attention, "The folder doesn't exist.")
                : Protection().Warning is { } expiring ? new("Data Protection keys", CheckLevel.Attention, $"Kept on disk. {expiring}", "admin/system/server")
                : new("Data Protection keys", CheckLevel.Ok, "Kept on disk.")
            : new("Data Protection keys", env.IsDevelopment() ? CheckLevel.Info : CheckLevel.Attention, keys.Note ?? "", "admin/system/server"));

        Add(HealthPart.Email, !mail.Enabled ? new("Email", CheckLevel.Info, "Off (Email:Enabled): nothing is emailed.", "admin/system/server")
            : mail.Problem is { } p ? new("Email", CheckLevel.Problem, p, "admin/system/server")
            : mail.BackedOffFor > TimeSpan.Zero ? new("Email", CheckLevel.Attention, $"The relay failed several times; sends wait {Math.Ceiling(mail.BackedOffFor.TotalMinutes):0} more minute(s).")
            : new("Email", CheckLevel.Ok, mail.Delivery + "."));

        Add(HealthPart.Sources, sources.Failing == 0
            ? new("Sources", CheckLevel.Ok, sources.Enabled == 0 ? "None turned on." : $"All {sources.Enabled} answering.")
            : new("Sources", CheckLevel.Attention, $"{sources.Failing} of {sources.Enabled} failing: {string.Join(", ", sources.FailingNames)}.", "admin/sources"));

        Add(HealthPart.Access, roles.IsCurrent
            ? new("Role mappings", CheckLevel.Ok, "Loaded.")
            : new("Role mappings", CheckLevel.Attention, "The last reload failed; sign-ins use the mappings from before the latest change, and a lifted block still applies.", "admin/access"));
        if (directoryCheck is not null) Add(HealthPart.Access, DirectoryCheckItem(access.CurrentValue, directoryCheck.Status()));

        checks.Add(SecurityEventCheck(eventLog.Source, eventLog.Registered, OperatingSystem.IsWindows(), env.IsDevelopment()));

        if (updates.UpdateAvailable && updates.Status.Latest is { } latest)
            Add(HealthPart.Updates, new("Updates", CheckLevel.Info, $"TIDE {latest.Version} is available.", "admin/system/updates"));
        return checks;
    }
}
