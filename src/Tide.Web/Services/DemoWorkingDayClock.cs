namespace Tide.Web.Services;

/// <summary>
/// Development only, for the layout checks (tools/screenshots, <c>Demo:WorkingDay</c>): the system clock, moved so that a
/// run stays on the working day it started on. Started on a weekend in the organization's zone, it's moved on whole days
/// to Monday; started in the evening (from <see cref="EveningFrom"/>), it's moved back <see cref="EveningBack"/> hours, so
/// a run that would cross midnight doesn't (the demo seeds today's brief once, as it starts, and Today shows the day the
/// clock says: past midnight it would be a day with no brief). Otherwise it is the system clock. Today's brief is then
/// today's for the whole run, so present mode's meeting on it can start whatever day and hour the checks run. Holidays
/// aren't known when it's made, so only weekends move.
/// </summary>
public sealed class DemoWorkingDayClock : TimeProvider
{
    /// <summary>The hour of the day (in the organization's zone) from which a run starts the clock earlier.</summary>
    public const int EveningFrom = 18;

    /// <summary>How many hours earlier an evening run's clock is: it reads noon to 6 PM, still after the morning meeting, with six
    /// hours or more before midnight (a layout run takes well under one).</summary>
    public const int EveningBack = 6;

    private readonly TimeProvider _system;
    private readonly TimeSpan _offset;

    public DemoWorkingDayClock(TimeZoneInfo zone, TimeProvider? system = null)
    {
        _system = system ?? System;
        var local = TimeZoneInfo.ConvertTime(_system.GetUtcNow(), zone);
        Hours = local.Hour >= EveningFrom ? -EveningBack : 0;
        Days = local.AddHours(Hours).DayOfWeek switch { DayOfWeek.Saturday => 2, DayOfWeek.Sunday => 1, _ => 0 };
        _offset = TimeSpan.FromDays(Days) + TimeSpan.FromHours(Hours);
    }

    /// <summary>The clock <paramref name="config"/> asks for with <c>Demo:WorkingDay</c>, in its <c>Org:TimeZone</c>
    /// (the default zone when none is set), or null when it doesn't ask for one. Program uses it only in the demo mode.</summary>
    public static DemoWorkingDayClock? From(IConfiguration config, TimeProvider? system = null)
    {
        if (!config.GetValue<bool>("Demo:WorkingDay")) return null;
        var zone = config["Org:TimeZone"] is { Length: > 0 } id ? id : new Tide.Application.Org.OrgOptions().TimeZone;
        return new DemoWorkingDayClock(TimeZoneInfo.FindSystemTimeZoneById(zone), system);
    }

    /// <summary>How many days on from the system clock this one is (0 on a working day).</summary>
    public int Days { get; }

    /// <summary>How many hours it's moved besides (0, or <c>-EveningBack</c> when started in the evening).</summary>
    public int Hours { get; }

    public override DateTimeOffset GetUtcNow() => _system.GetUtcNow() + _offset;
}
