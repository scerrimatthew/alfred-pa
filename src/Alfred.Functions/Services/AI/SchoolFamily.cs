namespace Alfred.Functions.Services.AI;

/// <summary>
/// Prompt text introducing both girls for the prompts that see school data for both of them
/// (evening digest, school chat Q&amp;A, personal chat). Valentina's data is untagged, as it
/// always was; Aurora's emails are tagged "[Aurora]" and her calendar events "Aurora: ".
/// </summary>
internal static class SchoolFamily
{
    internal static string Describe(DateTime date) => $"""
        - Valentina, {SchoolProfile.StudentDescription(date)}. Her school emails, homework and calendar events carry no name tag. For her, only content relevant to Year {SchoolProfile.YearGroup(date)} (or whole-school) matters.
        - Aurora, {AuroraSchoolProfile.StudentDescription(date)}. Everything about her is tagged: her school emails' subjects start with "[Aurora]" and her calendar events with "Aurora:". For her, only kindergarten/{AuroraSchoolProfile.Stage(date)} or whole-school content matters.
        Never mix the two up: an untagged item is Valentina's, a tagged one Aurora's. When a question names one girl, answer only about her; otherwise cover both and say which child each item is for.
        """;

    internal static string Describe() => Describe(SchoolProfileClock.TodayMalta());
}

internal static class SchoolProfileClock
{
    private static readonly TimeZoneInfo MaltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");

    internal static DateTime TodayMalta() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;
}
