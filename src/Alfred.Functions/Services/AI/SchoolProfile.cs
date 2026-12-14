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

    // Highest year group an open-ended title ("Year 1 onwards") can reach
    private const int HighestYearGroup = 13;

    // "Year 1", "Years 1 & 2", "Yr 3", "Y1", "Years 1-3", "Year 1 and Year 2", "Year 1+2",
    // "Years 1 or 2", plus open-ended "Year 1+", "Year 1 onwards", "Year 1 and above" …
    private static readonly System.Text.RegularExpressions.Regex YearRefRegex = new(
        @"\b(?:years?|yrs?|y)\s*(?<n>\d{1,2})(?!\d)"
        + @"(?:\s*(?<sep>&|and|or|,|/|\+|-|–|—|to)\s*(?:(?:years?|yrs?|y)\s*)?(?<n>\d{1,2})(?!\d))*"
        + @"(?<open>\s*(?:\+|\bonwards\b|\bupwards\b|\band\s+(?:above|up|over|older)\b|\bor\s+(?:above|older)\b))?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Year groups a calendar title names ("Years 1-3" → 1,2,3; "Year 1 onwards" → 1..13).
    /// Empty when it names none, i.e. a whole-school event.
    /// </summary>
    internal static HashSet<int> YearGroupsInTitle(string title)
    {
        var years = new HashSet<int>();
        foreach (System.Text.RegularExpressions.Match m in YearRefRegex.Matches(title))
        {
            var numbers = m.Groups["n"].Captures.Select(c => int.Parse(c.Value)).ToList();
            var separators = m.Groups["sep"].Captures.Select(c => c.Value.ToLowerInvariant()).ToList();
            years.Add(numbers[0]);
            for (var i = 1; i < numbers.Count; i++)
            {
                var isRange = separators[i - 1] is "-" or "–" or "—" or "to";
                if (isRange && numbers[i] > numbers[i - 1] && numbers[i] - numbers[i - 1] <= 12)
                {
                    for (var n = numbers[i - 1] + 1; n <= numbers[i]; n++) years.Add(n);
                }
                else
                {
                    years.Add(numbers[i]);
                }
            }

            if (m.Groups["open"].Success)
            {
                for (var n = numbers[^1] + 1; n <= HighestYearGroup; n++) years.Add(n);
            }
        }
        return years;
    }

    /// <summary>
    /// True when a school calendar title is specific to other year groups only — e.g.
    /// "Outing: Zoo Year 1" once she's in Year 2. Whole-school titles and titles that
    /// also include her year ("Years 1 & 2") are not.
    /// </summary>
    internal static bool IsForOtherYearGroupsOnly(string title, int currentYear)
    {
        var years = YearGroupsInTitle(title);
        return years.Count > 0 && !years.Contains(currentYear);
    }
}
