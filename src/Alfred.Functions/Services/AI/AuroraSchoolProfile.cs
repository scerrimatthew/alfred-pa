namespace Alfred.Functions.Services.AI;

/// <summary>
/// Aurora's school stage, derived from the date so the prompts never go stale. Born 20 January
/// 2024, she starts Kinder 1 (KG1) at St Theresa College, Annibale Preca Primary School (Ħal
/// Lija) in February 2027 — mid-year, as Maltese state kindergartens take children who turn
/// three in January — then KG2 from September 2027 and Year 1 from September 2028, moving up
/// every September after that. Her school emails come from the state schools' MIS
/// (mis.noreply@gov.mt); Valentina's school is described by <see cref="SchoolProfile"/>.
/// </summary>
internal static class AuroraSchoolProfile
{
    internal const string Name = "Aurora";
    internal const string SchoolName = "St Theresa College, Annibale Preca Primary School (Ħal Lija)";

    // She joins KG1 here, partway through the 2026/27 school year
    internal static readonly DateTime StartDate = new(2027, 2, 1);

    // The academic year (by its starting calendar year) of her Kinder 1
    private const int Kinder1AcademicStartYear = 2026;

    private static readonly TimeZoneInfo MaltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");

    private static DateTime TodayMalta() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;

    /// <summary>"Kinder 1 (KG1)", "Kinder 2 (KG2)" or "Year N" for the school year containing <paramref name="date"/>.</summary>
    internal static string Stage(DateTime date)
    {
        var academicStartYear = date.Month >= 9 ? date.Year : date.Year - 1;
        var step = academicStartYear - Kinder1AcademicStartYear;
        return step switch
        {
            <= 0 => "Kinder 1 (KG1)",
            1 => "Kinder 2 (KG2)",
            _ => $"Year {step - 1}",
        };
    }

    internal static string Stage() => Stage(TodayMalta());

    /// <summary>
    /// "a Kinder 1 (KG1) pupil at …" — or, before she starts, that she's starting there in
    /// February 2027 — plus a note about moving up during the July–August break.
    /// </summary>
    internal static string StudentDescription(DateTime date)
    {
        if (date.Date < StartDate)
        {
            return $"starting Kinder 1 (KG1) at {SchoolName} in February 2027";
        }

        var description = $"a {Stage(date)} pupil at {SchoolName}";
        return date.Month is 7 or 8
            ? $"{description} (moving up to {Stage(new DateTime(date.Year, 9, 1))} in September {date.Year})"
            : description;
    }

    internal static string StudentDescription() => StudentDescription(TodayMalta());
}
