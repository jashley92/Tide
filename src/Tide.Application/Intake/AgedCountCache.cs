namespace Tide.Application.Intake;

/// <summary>
/// How many new items last aged into Older, kept for <see cref="Lifetime"/> so the sidebar's Triage badge, drawn on every
/// page for everyone who triages, needn't read the aged items each time. Working it out reads each aged item's title and
/// excerpt (the "what we run" matcher and the KEV and EPSS exemption run in memory): at volume that read was most of SQL
/// Server's work (docs/operations/perf-validation-2026-12.md). The answer is kept against how many new items are past the
/// age cutoff, a count the status index gives alone, so an item triaged, pruned or newly aged changes the count and the
/// next badge reads again. What leaves that count alone (an Our stack entry, a CVE newly KEV-listed, two changes that
/// cancel out) shows within the lifetime. One process (ADR 0001), so held in memory, as <see cref="SourcePollGuard"/> is.
/// </summary>
public sealed class AgedCountCache
{
    /// <summary>How long a count is trusted while the number past the cutoff stays the same.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private sealed record Entry(int AgeDays, int PastCutoff, DateTimeOffset At, int Aged);

    private Entry? _last;

    /// <summary>The count kept for this age setting and number past the cutoff, when it's younger than the lifetime.</summary>
    public bool TryGet(int ageDays, int pastCutoff, DateTimeOffset now, out int aged)
    {
        var e = Volatile.Read(ref _last);
        var fresh = e is not null && e.AgeDays == ageDays && e.PastCutoff == pastCutoff && now >= e.At && now - e.At < Lifetime;
        aged = fresh ? e!.Aged : 0;
        return fresh;
    }

    public void Set(int ageDays, int pastCutoff, DateTimeOffset now, int aged) => Volatile.Write(ref _last, new Entry(ageDays, pastCutoff, now, aged));
}
