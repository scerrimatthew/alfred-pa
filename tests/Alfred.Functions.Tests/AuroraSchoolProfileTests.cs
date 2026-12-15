using Alfred.Functions.Services.AI;
using Xunit;

namespace Alfred.Functions.Tests;

// Aurora starts Kinder 1 at her state kindergarten in February 2027 (mid 2026/27), then
// moves up every 1 September: KG2 in 2027/28, Year 1 in 2028/29, Year 2 in 2029/30...
// The prompts derive her stage from the date, so these pin the rollover boundaries, the
// pre-start wording and the July/August "moving up" note. SchoolFamily stitches both
// girls' descriptions into the text the shared prompts use.
public class AuroraSchoolProfileTests
{
    private const string School = "St Theresa College, Annibale Preca Primary School (Ħal Lija)";

    // ---- Stage ----

    [Theory]
    [InlineData("2026-01-15", "Kinder 1 (KG1)")] // long before she starts: never a negative stage
    [InlineData("2026-08-31", "Kinder 1 (KG1)")]
    [InlineData("2026-09-01", "Kinder 1 (KG1)")] // her KG1 school year
    [InlineData("2027-02-01", "Kinder 1 (KG1)")] // the day she joins
    [InlineData("2027-08-31", "Kinder 1 (KG1)")] // last day before rollover
    [InlineData("2027-09-01", "Kinder 2 (KG2)")] // rollover day
    [InlineData("2028-08-31", "Kinder 2 (KG2)")]
    [InlineData("2028-09-01", "Year 1")]         // primary from September 2028
    [InlineData("2029-08-31", "Year 1")]
    [InlineData("2029-09-01", "Year 2")]
    [InlineData("2033-09-01", "Year 6")]
    public void Stage_RollsOverOnFirstOfSeptember(string date, string expected)
    {
        Assert.Equal(expected, AuroraSchoolProfile.Stage(DateTime.Parse(date)));
    }

    [Fact]
    public void Stage_IgnoresTimeOfDay()
    {
        Assert.Equal("Kinder 1 (KG1)", AuroraSchoolProfile.Stage(new DateTime(2027, 8, 31, 23, 59, 59)));
        Assert.Equal("Kinder 2 (KG2)", AuroraSchoolProfile.Stage(new DateTime(2027, 9, 1, 0, 0, 0)));
    }

    // ---- Student description ----

    [Theory]
    [InlineData("2026-12-15")]
    [InlineData("2026-07-15")] // a summer before she starts: no "moving up" note either
    [InlineData("2027-01-31")] // last day before she joins
    public void StudentDescription_BeforeSheStarts_SaysSheIsStartingInFebruary2027(string date)
    {
        var description = AuroraSchoolProfile.StudentDescription(DateTime.Parse(date));

        Assert.Equal($"starting Kinder 1 (KG1) at {School} in February 2027", description);
        Assert.DoesNotContain("moving up", description);
    }

    [Fact]
    public void StudentDescription_LateOnTheDayBeforeStart_IsStillPreStart()
    {
        // The start check compares dates, not instants
        Assert.StartsWith("starting Kinder 1",
            AuroraSchoolProfile.StudentDescription(new DateTime(2027, 1, 31, 23, 59, 0)));
        Assert.StartsWith("a Kinder 1 (KG1) pupil",
            AuroraSchoolProfile.StudentDescription(new DateTime(2027, 2, 1, 0, 0, 0)));
    }

    [Theory]
    [InlineData("2027-02-01", $"a Kinder 1 (KG1) pupil at {School}")] // start day
    [InlineData("2027-06-30", $"a Kinder 1 (KG1) pupil at {School}")] // just before the break
    [InlineData("2027-09-01", $"a Kinder 2 (KG2) pupil at {School}")] // already moved up
    [InlineData("2028-01-10", $"a Kinder 2 (KG2) pupil at {School}")]
    [InlineData("2028-09-01", $"a Year 1 pupil at {School}")]
    public void StudentDescription_DuringTerm_NamesTheStageWithoutAMoveUpNote(string date, string expected)
    {
        var description = AuroraSchoolProfile.StudentDescription(DateTime.Parse(date));

        Assert.Equal(expected, description);
        Assert.DoesNotContain("moving up", description);
    }

    [Theory]
    [InlineData("2027-07-01", $"a Kinder 1 (KG1) pupil at {School} (moving up to Kinder 2 (KG2) in September 2027)")]
    [InlineData("2027-08-31", $"a Kinder 1 (KG1) pupil at {School} (moving up to Kinder 2 (KG2) in September 2027)")]
    [InlineData("2028-07-15", $"a Kinder 2 (KG2) pupil at {School} (moving up to Year 1 in September 2028)")]
    [InlineData("2029-08-01", $"a Year 1 pupil at {School} (moving up to Year 2 in September 2029)")]
    public void StudentDescription_InJulyAndAugust_NotesTheUpcomingMoveUp(string date, string expected)
    {
        Assert.Equal(expected, AuroraSchoolProfile.StudentDescription(DateTime.Parse(date)));
    }

    [Fact]
    public void ParameterlessOverloads_AgreeWithEachOther()
    {
        // Both resolve "today" in Malta time; the description must carry the same stage
        // (or the pre-start wording, which names KG1)
        var stage = AuroraSchoolProfile.Stage();
        var description = AuroraSchoolProfile.StudentDescription();

        Assert.Contains(stage, description);
        Assert.Contains(School, description);
    }

    // ---- SchoolFamily: both girls in one prompt block ----

    [Fact]
    public void FamilyDescription_IntroducesBothGirlsWithTheirOwnSchoolDetails()
    {
        var date = new DateTime(2027, 3, 10);

        var text = SchoolFamily.Describe(date);

        Assert.Contains($"Valentina, {SchoolProfile.StudentDescription(date)}.", text);
        Assert.Contains($"relevant to Year {SchoolProfile.YearGroup(date)}", text);
        Assert.Contains($"Aurora, {AuroraSchoolProfile.StudentDescription(date)}.", text);
        Assert.Contains("kindergarten/Kinder 1 (KG1)", text);
    }

    [Fact]
    public void FamilyDescription_ExplainsTheTaggingConventions()
    {
        var text = SchoolFamily.Describe(new DateTime(2027, 3, 10));

        // The prompts can only tell the girls apart through these tags
        Assert.Contains("subjects start with \"[Aurora]\"", text);
        Assert.Contains("calendar events with \"Aurora:\"", text);
        Assert.Contains("an untagged item is Valentina's, a tagged one Aurora's", text);
        Assert.Contains("When a question names one girl, answer only about her", text);
    }

    [Fact]
    public void FamilyDescription_BeforeAuroraStarts_SaysSheIsStarting()
    {
        var date = new DateTime(2026, 12, 15);

        var text = SchoolFamily.Describe(date);

        Assert.Contains($"Aurora, starting Kinder 1 (KG1) at {School} in February 2027.", text);
        Assert.Contains($"Valentina, {SchoolProfile.StudentDescription(date)}.", text);
    }

    [Fact]
    public void FamilyDescription_FollowsTheDateForBothGirls()
    {
        var date = new DateTime(2027, 10, 1);

        var text = SchoolFamily.Describe(date);

        Assert.Contains("a Kinder 2 (KG2) pupil", text);
        Assert.Contains("kindergarten/Kinder 2 (KG2)", text);
        Assert.Contains($"Year {SchoolProfile.YearGroup(date)}", text);
        Assert.DoesNotContain("Kinder 1", text);
    }

    [Fact]
    public void FamilyDescription_ParameterlessOverload_DescribesToday()
    {
        var text = SchoolFamily.Describe();

        Assert.Contains($"Aurora, {AuroraSchoolProfile.StudentDescription()}.", text);
        Assert.Contains($"Valentina, {SchoolProfile.StudentDescription()}.", text);
    }
}
