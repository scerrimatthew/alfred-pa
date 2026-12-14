using Alfred.Functions.Services.AI;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// Valentina was in Year 1 (Bluebells class) for the 2025/26 school year and Year 2
// (Roses class) for 2026/27; she moves up every 1 September. The prompts derive her
// year group and class from the date, so these pin the rollover boundary, the class
// map, and the July/August "moving up" note.
public class SchoolProfileTests
{
    [Theory]
    [InlineData("2025-09-01", 1)] // first day of the Year 1 school year
    [InlineData("2026-06-30", 1)]
    [InlineData("2026-08-31", 1)] // last day before rollover
    [InlineData("2026-09-01", 2)] // rollover day
    [InlineData("2026-12-14", 2)]
    [InlineData("2027-08-31", 2)]
    [InlineData("2027-09-01", 3)]
    public void YearGroup_RollsOverOnFirstOfSeptember(string date, int expected)
    {
        Assert.Equal(expected, SchoolProfile.YearGroup(DateTime.Parse(date)));
    }

    [Fact]
    public void YearGroup_IgnoresTimeOfDay()
    {
        Assert.Equal(1, SchoolProfile.YearGroup(new DateTime(2026, 8, 31, 23, 59, 59)));
        Assert.Equal(2, SchoolProfile.YearGroup(new DateTime(2026, 9, 1, 0, 0, 0)));
    }

    // ---- Class name ----

    [Theory]
    [InlineData("2025-09-01", "Bluebells")] // Year 1
    [InlineData("2026-08-31", "Bluebells")]
    [InlineData("2026-09-01", "Roses")]     // Year 2 from the rollover day
    [InlineData("2027-08-31", "Roses")]
    public void ClassName_FollowsTheYearGroup(string date, string expected)
    {
        Assert.Equal(expected, SchoolProfile.ClassName(DateTime.Parse(date)));
    }

    [Theory]
    [InlineData("2027-09-01")] // Year 3 — class not known yet
    [InlineData("2030-01-15")]
    public void ClassName_IsNullWhenNotYetKnown(string date)
    {
        Assert.Null(SchoolProfile.ClassName(DateTime.Parse(date)));
    }

    [Theory]
    [InlineData("2026-03-10", "Year 1 (Bluebells class)")]
    [InlineData("2026-12-14", "Year 2 (Roses class)")]
    [InlineData("2027-09-01", "Year 3")] // unknown class: plain year group, no empty parentheses
    public void YearAndClass_NamesTheClassWhenKnown(string date, string expected)
    {
        Assert.Equal(expected, SchoolProfile.YearAndClass(DateTime.Parse(date)));
    }

    // ---- Student description ----

    [Theory]
    [InlineData("2026-07-01", "a Year 1 student in the Bluebells class at Sacred Heart College Junior School (moving up to Year 2 in September 2026)")]
    [InlineData("2026-08-31", "a Year 1 student in the Bluebells class at Sacred Heart College Junior School (moving up to Year 2 in September 2026)")]
    [InlineData("2027-07-15", "a Year 2 student in the Roses class at Sacred Heart College Junior School (moving up to Year 3 in September 2027)")]
    [InlineData("2028-08-01", "a Year 3 student at Sacred Heart College Junior School (moving up to Year 4 in September 2028)")]
    public void StudentDescription_InSummerBreak_NotesTheUpcomingMoveUp(string date, string expected)
    {
        Assert.Equal(expected, SchoolProfile.StudentDescription(DateTime.Parse(date)));
    }

    [Theory]
    [InlineData("2026-06-30", "a Year 1 student in the Bluebells class at Sacred Heart College Junior School")] // just before the break
    [InlineData("2026-09-01", "a Year 2 student in the Roses class at Sacred Heart College Junior School")]     // already moved up
    [InlineData("2026-12-14", "a Year 2 student in the Roses class at Sacred Heart College Junior School")]
    [InlineData("2027-01-10", "a Year 2 student in the Roses class at Sacred Heart College Junior School")]
    [InlineData("2027-09-01", "a Year 3 student at Sacred Heart College Junior School")]                       // class unknown
    public void StudentDescription_OutsideJulyAndAugust_HasNoMoveUpNote(string date, string expected)
    {
        var description = SchoolProfile.StudentDescription(DateTime.Parse(date));

        Assert.Equal(expected, description);
        Assert.DoesNotContain("moving up", description);
    }

    [Fact]
    public void ParameterlessOverloads_AgreeWithEachOther()
    {
        // All resolve "today" in Malta time; they must describe the same year group and class.
        var year = SchoolProfile.YearGroup();
        var className = SchoolProfile.ClassName();

        Assert.Equal(className is null ? $"Year {year}" : $"Year {year} ({className} class)", SchoolProfile.YearAndClass());
        Assert.StartsWith(
            className is null
                ? $"a Year {year} student at Sacred Heart College Junior School"
                : $"a Year {year} student in the {className} class at Sacred Heart College Junior School",
            SchoolProfile.StudentDescription());
    }

    // ---- School year start ----

    [Theory]
    [InlineData("2026-09-01", "2026-09-01")]
    [InlineData("2026-12-14", "2026-09-01")]
    [InlineData("2027-01-01", "2026-09-01")]
    [InlineData("2027-08-31", "2026-09-01")]
    [InlineData("2026-08-31", "2025-09-01")]
    public void SchoolYearStart_IsTheFirstOfSeptemberStartingTheYear(string date, string expected)
    {
        Assert.Equal(DateTime.Parse(expected), SchoolProfile.SchoolYearStart(DateTime.Parse(date)));
    }

    // ---- Planning date (summer break looks ahead to the coming year) ----

    [Theory]
    [InlineData("2026-07-01", "2026-09-01")] // first day of the break
    [InlineData("2026-07-31", "2026-09-01")]
    [InlineData("2026-08-31", "2026-09-01")] // last day of the break
    [InlineData("2026-06-30", "2026-06-30")] // still term
    [InlineData("2026-09-01", "2026-09-01")]
    [InlineData("2026-12-14", "2026-12-14")]
    [InlineData("2027-01-10", "2027-01-10")]
    public void PlanningDate_JulyAndAugustJumpToTheFirstOfSeptember(string date, string expected)
    {
        Assert.Equal(DateTime.Parse(expected), SchoolProfile.PlanningDate(DateTime.Parse(date)));
    }

    [Fact]
    public void PlanningDate_DropsTheTimeOfDay()
    {
        Assert.Equal(new DateTime(2026, 12, 14), SchoolProfile.PlanningDate(new DateTime(2026, 12, 14, 15, 30, 0)));
        Assert.Equal(new DateTime(2026, 9, 1), SchoolProfile.PlanningDate(new DateTime(2026, 8, 20, 23, 59, 0)));
    }

    [Fact]
    public void PlanningDate_DuringTheBreak_CountsNextYearsGroupAsHers()
    {
        var july = new DateTime(2026, 7, 15);

        Assert.Equal(1, SchoolProfile.YearGroup(july));
        Assert.Equal(2, SchoolProfile.YearGroup(SchoolProfile.PlanningDate(july)));
        Assert.Equal("Year 2 (Roses class)", SchoolProfile.YearAndClass(SchoolProfile.PlanningDate(july)));
    }

    // ---- Prompts ----

    [Fact]
    public void SummarizePrompt_UsesTheDerivedYearAndClass()
    {
        var email = Email(subject: "Weekly plan", body: "See attached plan");

        var prompt = ClaudeSummarizerService.BuildSummarizePrompt(email, "Monday, 14 December 2026", "", "");

        Assert.Contains(SchoolProfile.StudentDescription(), prompt);
        Assert.Contains($"Valentina is in {SchoolProfile.YearAndClass()}.", prompt);
        Assert.Contains($"Only include information relevant to Year {SchoolProfile.YearGroup()}", prompt);
        Assert.Contains("ignore content addressed only to a different class in her year", prompt);
        Assert.Contains($"Always include \"Year {SchoolProfile.YearGroup()}\" in the title", prompt);
        // The class name follows the date; last year's class never leaks into this year's prompt
        if (SchoolProfile.ClassName() != "Bluebells")
            Assert.DoesNotContain("Bluebells", prompt);
    }

    [Fact]
    public void DigestPrompt_UsesTheDerivedStudentDescription()
    {
        var (system, _) = ClaudeSummarizerService.BuildDigestPrompt(
            "Monday, 14 December 2026", "", 0, "", "");

        Assert.Contains($"Valentina, {SchoolProfile.StudentDescription()}.", system);
        if (SchoolProfile.ClassName() != "Bluebells")
            Assert.DoesNotContain("Bluebells", system);
    }
}
