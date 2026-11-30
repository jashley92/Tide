namespace Tide.Application.Actions;

/// <summary>
/// When the meeting goes through the rest of its open actions, after <i>Actions that need review</i>: never (the
/// default), at every meeting, or at meetings on some weekdays (<c>Org:OpenActionsReview</c>). Stored as <c>Off</c>,
/// <c>Every</c>, or the weekdays' names joined by commas (<c>Monday,Thursday</c>), Monday first.
/// </summary>
public sealed record OpenActionsRoll(bool Every, IReadOnlySet<DayOfWeek> Days)
{
    public const string OffValue = "Off";
    public const string EveryValue = "Every";

    /// <summary>The rows on one of its slides.</summary>
    public const int PageSize = 10;

    public static readonly OpenActionsRoll Off = new(false, new HashSet<DayOfWeek>());

    /// <summary>Monday to Sunday, the order the days are offered and stored in.</summary>
    public static readonly IReadOnlyList<DayOfWeek> Week =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public bool IsOff => !Every && Days.Count == 0;

    /// <summary>Whether the meeting for <paramref name="day"/>'s brief goes through them.</summary>
    public bool On(DateOnly day) => Every || Days.Contains(day.DayOfWeek);

    public static OpenActionsRoll OnDays(IEnumerable<DayOfWeek> days) => new(false, days.ToHashSet());

    public override string ToString() => Every ? EveryValue : IsOff ? OffValue : string.Join(',', Week.Where(Days.Contains));

    /// <summary>A stored value read back: one that isn't one (a server's typo) is <see cref="Off"/>.</summary>
    public static OpenActionsRoll Parse(string? value)
    {
        try { return Read(value); }
        catch (ArgumentException) { return Off; }
    }

    /// <summary>The value as it's stored, or an ArgumentException saying what's wrong.</summary>
    public static string Normalize(string value) => Read(value).ToString();

    private static OpenActionsRoll Read(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0 || v.Equals(OffValue, StringComparison.OrdinalIgnoreCase)) return Off;
        if (v.Equals(EveryValue, StringComparison.OrdinalIgnoreCase)) return new(true, new HashSet<DayOfWeek>());
        var days = new HashSet<DayOfWeek>();
        foreach (var part in v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, out _) || !Enum.TryParse<DayOfWeek>(part, ignoreCase: true, out var d) || !Enum.IsDefined(d))
                throw new ArgumentException("The open actions review is Off, Every, or weekdays such as Monday,Thursday.");
            days.Add(d);
        }
        return OnDays(days);
    }
}
