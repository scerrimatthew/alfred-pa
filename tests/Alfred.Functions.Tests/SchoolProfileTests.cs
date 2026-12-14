using Alfred.Functions.Services.AI;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// Valentina was in Year 1 for the 2025/26 school year and moves up every 1 September.
// The prompts derive her year group from the date, so these pin the rollover boundary
// and the July/August "moving up" note.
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

    [Theory]
    [InlineData("2026-07-01", 1, 2026)]
    [InlineData("2026-07-15", 1, 2026)]
    [InlineData("2026-08-31", 1, 2026)]
    [InlineData("2027-07-15", 2, 2027)]
    public void StudentDescription_InSummerBreak_NotesTheUpcomingMoveUp(string date, int year, int septemberYear)
    {
        var description = SchoolProfile.StudentDescription(DateTime.Parse(date));

        Assert.Equal(
            $"a Year {year} student at Sacred Heart College Junior School (moving up to Year {year + 1} in September {septemberYear})",
            description);
    }

    [Theory]
    [InlineData("2026-06-30", 1)] // just before the break — no note yet
    [InlineData("2026-09-01", 2)] // already moved up — no note
    [InlineData("2026-12-14", 2)]
    [InlineData("2027-01-10", 2)]
    public void StudentDescription_OutsideJulyAndAugust_HasNoMoveUpNote(string date, int year)
    {
        var description = SchoolProfile.StudentDescription(DateTime.Parse(date));

        Assert.Equal($"a Year {year} student at Sacred Heart College Junior School", description);
        Assert.DoesNotContain("moving up", description);
    }

    [Fact]
    public void ParameterlessOverloads_AgreeWithEachOther()
    {
        // Both resolve "today" in Malta time; the description must name the same year group.
        Assert.StartsWith($"a Year {SchoolProfile.YearGroup()} student at Sacred Heart College Junior School",
            SchoolProfile.StudentDescription());
    }

    [Fact]
    public void SummarizePrompt_UsesTheDerivedYearGroup_NotTheHardcodedClass()
    {
        var email = Email(subject: "Weekly plan", body: "See attached plan");

        var prompt = ClaudeSummarizerService.BuildSummarizePrompt(email, "Monday, 14 December 2026", "", "");

        Assert.Contains(SchoolProfile.StudentDescription(), prompt);
        Assert.Contains($"Valentina is in Year {SchoolProfile.YearGroup()}.", prompt);
        Assert.Contains($"Always include \"Year {SchoolProfile.YearGroup()}\" in the title", prompt);
        Assert.DoesNotContain("Bluebells", prompt);
    }

    [Fact]
    public void DigestPrompt_UsesTheDerivedStudentDescription()
    {
        var (system, _) = ClaudeSummarizerService.BuildDigestPrompt(
            "Monday, 14 December 2026", "", 0, "", "");

        Assert.Contains($"Valentina, {SchoolProfile.StudentDescription()}.", system);
        Assert.DoesNotContain("Bluebells", system);
    }
}
