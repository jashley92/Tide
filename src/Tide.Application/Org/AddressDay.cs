using System.Globalization;

namespace Tide.Application.Org;

/// <summary>
/// A day as an address or a date box writes it ("2026-10-01"). Only the years 1900 to 9998 are read: pages and files
/// step from the day they're given (the day before or after, its week, period or month), and at the very ends of the
/// calendar those steps don't exist.
/// </summary>
public static class AddressDay
{
    public const int FirstYear = 1900, LastYear = 9998;

    public static bool TryParse(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
        && day.Year is >= FirstYear and <= LastYear;

    /// <summary>The day <paramref name="text"/> writes; null for none or anything else.</summary>
    public static DateOnly? Parse(string? text) => TryParse(text, out var d) ? d : null;
}
