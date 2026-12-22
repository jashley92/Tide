using Tide.Application.Articles;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Briefs;

/// <summary>
/// What the meeting's form on the brief page edits: the presenter, and the title slide line with its marking.
/// <see cref="AnalystId"/> is empty while the brief says someone other than its analyst presented it (whoever started its
/// live meeting), so choosing anyone, its analyst included, is a change.
/// </summary>
public sealed record BriefDetails(string AnalystId, string? Intro, TlpLevel IntroTlp)
{
    public static BriefDetails Of(Brief brief) => new(BriefService.PresentedBy(brief) == brief.AnalystName ? brief.AnalystId : "", brief.Intro, brief.IntroTlp);

    /// <summary>Whether a form holding these has changes to what's <paramref name="saved"/> (spaces around the line aren't one).</summary>
    public static bool Changed(Brief saved, string analystId, string? intro, TlpLevel tlp) =>
        analystId != Of(saved).AnalystId || (intro ?? "").Trim() != (saved.Intro ?? "").Trim() || tlp != saved.IntroTlp;

    /// <summary>These, over what's saved <paramref name="now"/>, by <see cref="StaleMerge"/>'s rule: what's still as it was
    /// <paramref name="loaded"/> takes what's saved now; <paramref name="stale"/> is set when someone else changed what
    /// was changed here. The line and its marking are one value, so a marking never lands on words it wasn't chosen for.</summary>
    public BriefDetails Merge(BriefDetails loaded, BriefDetails now, ref bool stale)
    {
        var line = StaleMerge.Pick(Line, loaded.Line, now.Line, ref stale);
        return new(StaleMerge.Pick(AnalystId, loaded.AnalystId, now.AnalystId, ref stale), line == Line ? Intro : line.Text, line.Tlp);
    }

    private (string? Text, TlpLevel Tlp) Line => (ArticleService.TidyOrNull(Intro, multiline: true), IntroTlp);
}
