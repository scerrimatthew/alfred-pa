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

    // Her class name changes every year — add next year's once it's known
    private static readonly Dictionary<int, string> ClassNames = new()
    {
        [1] = "Bluebells",
        [2] = "Roses",
    };

    /// <summary>Her class name for the school year containing <paramref name="date"/>, or null when not yet known.</summary>
    internal static string? ClassName(DateTime date) =>
        ClassNames.TryGetValue(YearGroup(date), out var name) ? name : null;

    internal static string? ClassName() => ClassName(TodayMalta());

    /// <summary>"Year 2 (Roses class)", or just "Year 2" when the class name isn't known.</summary>
    internal static string YearAndClass(DateTime date)
    {
        var className = ClassName(date);
        return className is null ? $"Year {YearGroup(date)}" : $"Year {YearGroup(date)} ({className} class)";
    }

    internal static string YearAndClass() => YearAndClass(TodayMalta());

    /// <summary>
    /// "a Year N student in the X class at Sacred Heart College Junior School", plus a note about moving up
    /// during the July–August break, when next year's information starts arriving.
    /// </summary>
    internal static string StudentDescription(DateTime date)
    {
        var year = YearGroup(date);
        var className = ClassName(date);
        var description = className is null
            ? $"a Year {year} student at Sacred Heart College Junior School"
            : $"a Year {year} student in the {className} class at Sacred Heart College Junior School";
        return date.Month is 7 or 8
            ? $"{description} (moving up to Year {year + 1} in September {date.Year})"
            : description;
    }

    internal static string StudentDescription() => StudentDescription(TodayMalta());

    /// <summary>1 September that starts the school year containing <paramref name="date"/>.</summary>
    internal static DateTime SchoolYearStart(DateTime date) =>
        new(date.Month >= 9 ? date.Year : date.Year - 1, 9, 1);

    /// <summary>
    /// The date whose school year is "hers" for planning: during the July–August break
    /// she's about to move up, so next year counts (1 September); otherwise the date itself.
    /// </summary>
    internal static DateTime PlanningDate(DateTime date) =>
        date.Month is 7 or 8 ? new DateTime(date.Year, 9, 1) : date.Date;
}
