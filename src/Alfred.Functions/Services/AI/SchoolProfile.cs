namespace Alfred.Functions.Services.AI;

/// <summary>
/// Valentina's school year group, derived from the date so the prompts never go stale.
/// She was in Year 1 for the 2025/26 school year and moves up a year every September.
/// </summary>
internal static class SchoolProfile
{
    // The academic year (by its starting calendar year) in which she was in Year 1.
    private const int Year1AcademicStartYear = 2025;

    private static readonly TimeZoneInfo MaltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");

    private static DateTime TodayMalta() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;

    /// <summary>Year group for the school year containing <paramref name="date"/> (rolls over on 1 September).</summary>
    internal static int YearGroup(DateTime date)
    {
        var academicStartYear = date.Month >= 9 ? date.Year : date.Year - 1;
        return 1 + academicStartYear - Year1AcademicStartYear;
    }

    internal static int YearGroup() => YearGroup(TodayMalta());

    /// <summary>
    /// "a Year N student at Sacred Heart College Junior School", plus a note about moving up
    /// during the July–August break, when next year's information starts arriving.
    /// </summary>
    internal static string StudentDescription(DateTime date)
    {
        var year = YearGroup(date);
        var description = $"a Year {year} student at Sacred Heart College Junior School";
        return date.Month is 7 or 8
            ? $"{description} (moving up to Year {year + 1} in September {date.Year})"
            : description;
    }

    internal static string StudentDescription() => StudentDescription(TodayMalta());
}
