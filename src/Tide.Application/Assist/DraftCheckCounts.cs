using Tide.Domain.Entities;

namespace Tide.Application.Assist;

/// <summary>
/// How a draft's checks went, kept on its <see cref="AiDraft"/> as counts (epic 18.2): never the text itself. Each place a
/// draft is recorded calls one of these as it builds the row, so the counts move with the recording wherever it lives.
/// </summary>
public static class DraftCheckCounts
{
    /// <summary>An article draft's bullets, how many of them are flagged, and the items <see cref="DraftChecks"/> dropped.</summary>
    public static AiDraft WithChecks(this AiDraft draft, Suggestions checkedDraft)
    {
        draft.Bullets = checkedDraft.Bullets.Count;
        draft.UnsupportedBullets = checkedDraft.Bullets.Count(b => !b.Supported);
        draft.Dropped = checkedDraft.DroppedTechniques + checkedDraft.DroppedTags + checkedDraft.DroppedIndicators;
        return draft;
    }

    /// <summary>A prose draft's numbers that <see cref="ReportDraftChecks"/> didn't find in the material.</summary>
    public static AiDraft WithChecks(this AiDraft draft, CheckedProse checkedDraft)
    {
        draft.UnknownNumbers = checkedDraft.UnknownNumbers.Count;
        return draft;
    }
}
