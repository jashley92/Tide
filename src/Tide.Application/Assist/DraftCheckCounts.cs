using Tide.Domain.Entities;

namespace Tide.Application.Assist;

/// <summary>
/// How a draft's checks went, kept on its <see cref="AiDraft"/> as counts (epic 18.2): never the text itself. A feature's
/// check returns them on its <see cref="Checked{T}"/>, and <see cref="SuggestionPipeline"/> stores them where it records
/// the draft. Null where the check has nothing of that kind.
/// </summary>
public sealed record DraftCheckCounts(int? Bullets = null, int? UnsupportedBullets = null, int? Dropped = null, int? UnknownNumbers = null)
{
    /// <summary>An article draft's bullets, how many of them are flagged, and the items <see cref="DraftChecks"/> dropped.</summary>
    public static DraftCheckCounts Of(Suggestions checkedDraft) =>
        new(checkedDraft.Bullets.Count, checkedDraft.UnsupportedBullets, checkedDraft.Dropped);

    /// <summary>A prose draft's numbers that <see cref="ReportDraftChecks"/> didn't find in the material.</summary>
    public static DraftCheckCounts Of(CheckedProse checkedDraft) => new(UnknownNumbers: checkedDraft.UnknownNumbers.Count);

    /// <summary>Sets the counts on <paramref name="draft"/> as it's recorded.</summary>
    public AiDraft On(AiDraft draft)
    {
        draft.Bullets = Bullets;
        draft.UnsupportedBullets = UnsupportedBullets;
        draft.Dropped = Dropped;
        draft.UnknownNumbers = UnknownNumbers;
        return draft;
    }
}
