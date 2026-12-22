using Tide.Application.Api;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Domain.Entities;
using Tide.Infrastructure.Notifications;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.Web.Components.Pages.Admin;

/// <summary>One part of TIDE on the Overview's health strip: how it stands, a short figure, and its section on Diagnostics.</summary>
public sealed record HealthCell(string Label, CheckLevel Level, string Figure, string Href);

/// <summary>Something an administrator should act on, on the Overview: what, why, and the link (Act) to where it's fixed.</summary>
public sealed record Need(string Icon, CheckLevel Level, string Title, string Detail, string Href, string Act);

/// <summary>What the health strip reads besides Diagnostics' report: the data root's disk and the backups (false
/// <paramref name="BackupsRead"/> when the backups couldn't be read).</summary>
public sealed record StorageFacts(double? DiskFreeShare, DateTimeOffset? LastFullBackup, string? BackupProblem, bool BackupsRead = true);

/// <summary>
/// What the Administration Overview shows besides its index: the health strip, read from Diagnostics' own report so the
/// two never disagree, and the things that need an administrator, each by the rule the page that fixes it uses (a
/// source's standing as the Sources page's chips, a token's expiry as the warning emails).
/// </summary>
internal static class AdminHome
{
    private const string Diagnostics = "admin/system";
    private const string Sources = "admin/sources";

    // The parts the strip and Needs you say in their own words: Needs you lists Diagnostics' other warnings.
    private static readonly HashSet<HealthPart> SaidElsewhere =
        [HealthPart.Database, HealthPart.Jobs, HealthPart.Email, HealthPart.Storage, HealthPart.Sources, HealthPart.Tokens, HealthPart.Updates];

    /// <summary>
    /// The database, background jobs, email, storage and backups, each as the worst of Diagnostics' checks on it. Storage
    /// adds the data root's disk under its floor, and backups a stale one (both as <c>/health/jobs</c> says them); with no
    /// backup recorded and no age set for one, that's a note.
    /// </summary>
    public static IReadOnlyList<HealthCell> Health(DiagnosticsReport r, EmailOptions email, StorageFacts facts, Application.Org.OrgClock clock)
    {
        var db = r.Database;
        // A folder or key ring that needs seeing to is said in the cell, with where it's fixed, over the disk's figure: the
        // strip is its only place on the Overview (a note, as development's default key ring, isn't).
        var storageIssue = r.Checks.Where(c => c.Part == HealthPart.Storage && c.Level >= CheckLevel.Attention).MaxBy(c => c.Level);
        return
        [
            new("Database", Worst(r.Checks, HealthPart.Database),
                !db.Reachable ? "Not answering" : db.Pending.Count > 0 ? $"{Ui.Plural(db.Pending.Count, "migration")} to apply" : $"{db.Provider} answers",
                DiagnosticsPart(DiagnosticsAdmin.ServerItem, "diag-db")),
            new("Background jobs", Worst(r.Checks, HealthPart.Jobs),
                JobsFigure(r),
                DiagnosticsPart(DiagnosticsAdmin.JobsItem, "diag-jobs")),
            new("Email", Worst(r.Checks, HealthPart.Email),
                !r.Email.Enabled ? "Off" : r.Email.Problem is not null ? "Not set up" : r.Email.BackedOffFor > TimeSpan.Zero ? "Relay backed off"
                : !string.IsNullOrWhiteSpace(email.PickupDirectory) ? "To a pickup folder" : $"Via {email.SmtpHost}",
                DiagnosticsPart(DiagnosticsAdmin.EmailItem, "diag-email")),
            new("Storage", Worst(r.Checks, HealthPart.Storage, SystemStats.DiskProblem(facts.DiskFreeShare) is null ? CheckLevel.Ok : CheckLevel.Attention),
                storageIssue is not null ? Ui.Clip($"{storageIssue.Label}: {storageIssue.Detail}", 60)
                : facts.DiskFreeShare is { } free ? $"{free:P0} free" : r.Storage[0].Writable == true ? "Writable" : "Not writable",
                storageIssue?.FixHref ?? DiagnosticsPart(DiagnosticsAdmin.ServerItem, "diag-storage")),
            new("Backups", !facts.BackupsRead || facts.BackupProblem is not null ? CheckLevel.Attention : facts.LastFullBackup is null ? CheckLevel.Info : CheckLevel.Ok,
                !facts.BackupsRead ? "Couldn't be read" : facts.LastFullBackup is { } at ? "Last full " + Ui.When(clock, at) : "None recorded",
                DiagnosticsPart(DiagnosticsAdmin.DataItem, "diag-data-backup")),
        ];
    }

    /// <summary>How the background jobs stand, in a few words: the jobs to look at (hung, overdue, failing, or whose last run
    /// failed), else what's wrong with who runs them, as the checks on them say. Diagnostics' own list says it too.</summary>
    internal static string JobsFigure(DiagnosticsReport r)
    {
        // Standing by, no job runs here: a run that failed before then is the other process's to say.
        var troubled = r.JobHealth.StandingBy ? 0
            : r.JobHealth.Findings.Count + r.Jobs.Count(j => j.Enabled && j.LastSucceeded == false && r.JobHealth.For(j.Job) is null);
        return troubled > 0 ? $"{Ui.Plural(troubled, "job")} to look at"
            : ToLookAt(r.Checks, HealthPart.Jobs)
            ?? (r.JobHealth.StandingBy ? $"Run by {r.Lease.HolderName ?? "another process"}" : $"{r.Jobs.Count(j => j.Enabled)} on, none failing");
    }

    /// <summary>The checks on <paramref name="parts"/> that need a look, by name ("Schema, Screenshot folder to look at"); null for none.</summary>
    internal static string? ToLookAt(IEnumerable<HealthItem> checks, params HealthPart[] parts)
    {
        var labels = checks.Where(c => c.Level >= CheckLevel.Attention && parts.Contains(c.Part)).Select(c => c.Label).ToList();
        return labels.Count == 0 ? null : string.Join(", ", labels) + " to look at";
    }

    // A section of Diagnostics, in the part that has it: without the part, the page opens on its health checks.
    private static string DiagnosticsPart(string item, string section) => ListSelection.HrefOf(Diagnostics, item) + "#" + section;

    /// <summary>The worst of the checks on <paramref name="part"/>, and <paramref name="atLeast"/>.</summary>
    internal static CheckLevel Worst(IEnumerable<HealthItem> checks, HealthPart part, CheckLevel atLeast = CheckLevel.Ok) =>
        checks.Where(c => c.Part == part).Select(c => c.Level).Append(atLeast).Max();

    /// <summary>Sources whose last poll failed: the Sources page's Failing chip.</summary>
    public static Need? Failing(IEnumerable<Source> sources) =>
        OneOrMany(Standing(sources.Select(s => (s, (SourceRecord?)null)), SourceStanding.Failing), "bi-rss", "Fix", s => AdminItem.Href(Sources, s.Id),
            s => ($"{s.Name} is failing", Ui.Clip(s.LastError, 100)),
            all => ($"{all.Count} sources are failing", Names(all.Select(s => s.Name))));

    /// <summary>Sources nobody has used lately (Source health's suggestion): the Sources page's Worth pausing chip.</summary>
    public static Need? WorthPausing(IEnumerable<SourceRecord> records)
    {
        var why = SourceHealthPanel.PauseWhy + ".";
        return OneOrMany(Standing(records.Select(r => (r.Source, (SourceRecord?)r)), SourceStanding.WorthPausing), "bi-heart-pulse", "Review",
            s => AdminItem.Href(Sources, s.Id),
            s => ($"{s.Name} is worth pausing", why),
            all => ($"{all.Count} sources are worth pausing", $"{Names(all.Select(s => s.Name))}. {why}"));
    }

    private static List<Source> Standing(IEnumerable<(Source Source, SourceRecord? Record)> sources, SourceStanding standing) =>
        [.. sources.Where(x => x.Source.StandingOf(x.Record) == standing).Select(x => x.Source).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Tokens still in use that expire within the warnings' window, as the expiry emails and Diagnostics warn of them.</summary>
    public static Need? Expiring(IEnumerable<ApiTokenRow> tokens, DateTimeOffset now)
    {
        string Left(ApiTokenRow t) => Ui.Plural(TokenExpiry.DaysLeft(t.ExpiresAtUtc, now), "day");
        return OneOrMany([.. tokens.Where(t => t.ExpiryStage(now) is not null).OrderBy(t => t.ExpiresAtUtc)], Icons.Token, "Renew",
            t => AdminItem.Href("admin/api", t.Id),
            t => ($"API token {t.Name} expires in {Left(t)}", "Still in use. " + TokenExpiry.RenewAdvice),
            all => ($"{all.Count} API tokens expire soon", string.Join(", ", all.Select(t => $"{t.Name} (in {Left(t)})")) + ". " + TokenExpiry.RenewAdvice));
    }

    /// <summary>A newer TIDE release, when the update check found one.</summary>
    public static Need? Update(UpdateStatus status) =>
        status is { State: UpdateState.Available, Latest: { } latest }
            ? new("bi-cloud-arrow-down", CheckLevel.Info, $"TIDE {latest.Version} is out",
                status.Running is { } running ? $"This server runs {running}." : "A newer release than this one.", "admin/system/updates", "See")
            : null;

    /// <summary>Next year's holidays aren't in yet, in December once any are kept (HolidayService.NextYearMissingAsync).</summary>
    public static Need? Holidays(bool nextYearMissing, int nextYear) =>
        nextYearMissing
            ? new("bi-calendar-x", CheckLevel.Attention, $"{nextYear}'s holidays aren't in yet", "They would count as working days.",
                ListSelection.HrefOf("admin/organization", OrganizationAdmin.HolidaysItem) + "#holidays-title", "Add")
            : null;

    /// <summary>Diagnostics' other warnings and problems, with where each is fixed (else its checks).</summary>
    public static IEnumerable<Need> OtherChecks(IEnumerable<HealthItem> checks) =>
        checks.Where(c => c.Level >= CheckLevel.Attention && !SaidElsewhere.Contains(c.Part))
            .Select(c => new Need("bi-activity", c.Level, c.Label, Ui.Clip(c.Detail, 160), c.FixHref ?? Diagnostics + "#diag-checks", "See"));

    // One thing as itself ("Feed X is failing", to it), or several as one item naming them and going to the first.
    private static Need? OneOrMany<T>(IReadOnlyList<T> all, string icon, string act, Func<T, string> href,
        Func<T, (string Title, string Detail)> one, Func<IReadOnlyList<T>, (string Title, string Detail)> many)
    {
        if (all.Count == 0) return null;
        var (title, detail) = all.Count == 1 ? one(all[0]) : many(all);
        return new(icon, CheckLevel.Attention, title, detail, href(all[0]), act);
    }

    // "Alpha, Beta, Gamma and 2 more".
    private static string Names(IEnumerable<string> names)
    {
        var all = names.ToList();
        var shown = string.Join(", ", all.Take(3));
        return all.Count > 3 ? $"{shown} and {all.Count - 3} more" : shown;
    }
}
