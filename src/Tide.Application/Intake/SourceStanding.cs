using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Intake;

/// <summary>How a source stands, as the Sources page's chips, Diagnostics' Sources check and the Overview all say it.</summary>
public enum SourceStanding { Ok, Failing, WorthPausing, Paused, Retired }

public static class SourceStandings
{
    /// <summary>
    /// How <paramref name="s"/> stands. Retired and paused say so first: a paused source's last error is old news, and
    /// one not polled isn't worth pausing. Failing is a last poll that failed (its error is kept until a poll answers),
    /// not the backoff's count of failures, which a changed address or a source turned back on sets to nought. Worth
    /// pausing needs the source's <see cref="SourceRecord"/> (Source health); without one it isn't said.
    /// An API source is never polled, so it's never paused: retiring it is what stops its proposals.
    /// </summary>
    public static SourceStanding StandingOf(this Source s, SourceRecord? r = null) =>
        s.IsRetired ? SourceStanding.Retired
        : !s.Enabled && s.Kind != SourceKind.Api ? SourceStanding.Paused
        : s.LastError is not null ? SourceStanding.Failing
        : r is { SuggestPause: true } ? SourceStanding.WorthPausing
        : SourceStanding.Ok;
}
