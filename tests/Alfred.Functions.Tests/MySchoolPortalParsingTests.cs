using Alfred.Functions.Models;
using Alfred.Functions.Services.Portal;
using Xunit;

namespace Alfred.Functions.Tests;

// Pure HTML parsing of the MySchool portal pages. Fixtures mirror the live markup shapes
// (select ids/names, row classes, the View button's onclick) with made-up ids and names.
public class MySchoolPortalParsingTests
{
    private const string BaseUrl = "https://portal.example.test";
    private static readonly PortalCourse Diary = new("5501", "Diary Year 2 Roses");

    // ---------- student ----------

    [Fact]
    public void ParseStudentId_ReturnsTheSelectedStudent()
    {
        const string html = """
            <select name="_switch_student" class="form-control">
              <option value='1111'>Doe, Sibling</option>
              <option value='4242' selected='selected'>Doe, Jane</option>
            </select>
            """;

        Assert.Equal("4242", MySchoolPortalService.ParseStudentId(html));
    }

    [Fact]
    public void ParseStudentId_WithoutSelectedOption_FallsBackToTheFirst()
    {
        const string html = """<select name="_switch_student"><option value='4242'>Doe, Jane</option><option value='1111'>Doe, Sibling</option></select>""";

        Assert.Equal("4242", MySchoolPortalService.ParseStudentId(html));
    }

    [Fact]
    public void ParseStudentId_WithoutTheSwitchStudentSelect_ReturnsNull()
    {
        const string html = """<select name="other"><option value='4242' selected='selected'>Doe, Jane</option></select>""";

        Assert.Null(MySchoolPortalService.ParseStudentId(html));
    }

    // ---------- courses ----------

    [Fact]
    public void ParseCourses_SkipsAllCoursesPlaceholderAndDecodesEntities()
    {
        const string html = """
            <select name="_switch_student"><option value='4242' selected='selected'>Doe, Jane</option></select>
            <select onchange="getCourseDiaries()" name="course_id" id="course_id">
              <option value='0' selected='selected'>All courses</option>
              <option value='8001'>Art Year 2 Roses</option>
              <option value='8002'>Maths &amp; Numeracy Year 2 Roses</option>
              <option value=''>Broken</option>
            </select>
            """;

        var courses = MySchoolPortalService.ParseCourses(html);

        Assert.Equal(
            [new PortalCourse("8001", "Art Year 2 Roses"), new PortalCourse("8002", "Maths & Numeracy Year 2 Roses")],
            courses);
    }

    [Fact]
    public void ParseCourses_DoesNotPickUpTheStudentSelectOptions()
    {
        const string html = """
            <select name="_switch_student"><option value='4242' selected='selected'>Doe, Jane</option></select>
            <select name="course_id" id="course_id"><option value='0'>All courses</option></select>
            """;

        Assert.Empty(MySchoolPortalService.ParseCourses(html));
    }

    [Fact]
    public void ParseCourses_WithoutTheCourseSelect_ReturnsEmpty()
    {
        Assert.Empty(MySchoolPortalService.ParseCourses("<html><body>No diary here</body></html>"));
    }

    // ---------- entries ----------

    private static string Row(int id, string title, int condition = 8) =>
        $"""<div class="row course_resource" id="resource_{id}"><div class="col-sm-8 col-xs-8"><div class="material-icons">local_library</div>{title}</div><div class="col-sm-2 hidden-xs"></div><div class="col-sm-2 col-xs-4"><button class="btn pull-right open-course-resource" data-test="x" type="button" onclick="viewCourseResource({id}, 'View', {condition});">View</button></div></div>""";

    [Fact]
    public void ParseEntries_ExtractsIdConditionAndCleanTitle()
    {
        var html = "<div class=\"diary\">" + Row(123, "14/12/2026") + Row(124, "11/12/2026 HW", condition: 3) + "</div>";

        var entries = MySchoolPortalService.ParseEntries(html, Diary);

        Assert.Equal(
            [new PortalEntry("123", Diary, "14/12/2026", "8"), new PortalEntry("124", Diary, "11/12/2026 HW", "3")],
            entries);
    }

    [Theory]
    [InlineData("30-11-2026")]
    [InlineData("Show and tell schedule")]
    [InlineData("5/10/2026 HW, Maths chapter 1 notes batch, blue literacy cbk")]
    public void ParseEntries_KeepsRealWorldTitlesIntact(string title)
    {
        var entry = Assert.Single(MySchoolPortalService.ParseEntries(Row(77, title), Diary));

        Assert.Equal(title, entry.Title);
        Assert.Equal("portal-77", entry.StateKey);
    }

    [Fact]
    public void ParseEntries_DecodesEntitiesAndCollapsesWhitespaceInTitles()
    {
        var entry = Assert.Single(MySchoolPortalService.ParseEntries(Row(9, "Spelling &amp; reading\n   list"), Diary));

        Assert.Equal("Spelling & reading list", entry.Title);
    }

    [Fact]
    public void ParseEntries_KeepsAViewWordInsideTheTitle()
    {
        var entry = Assert.Single(MySchoolPortalService.ParseEntries(Row(10, "Preview of the week"), Diary));

        Assert.Equal("Preview of the week", entry.Title);
    }

    [Fact]
    public void ParseEntries_LastRowTitleIgnoresTrailingScriptsAndStyles()
    {
        // The table HTML ends with the page's inline script — it lands in the last row's block
        var html = Row(1, "13/12/2026") + Row(2, "14/12/2026")
            + "<script type=\"text/javascript\">$(function () { initDiary('View'); });</script>"
            + "<style>.course_resource { color: red; }</style>";

        var entries = MySchoolPortalService.ParseEntries(html, Diary);

        Assert.Equal(["13/12/2026", "14/12/2026"], entries.Select(e => e.Title));
    }

    [Fact]
    public void ParseCourses_IgnoresScriptInsideTheSelect()
    {
        const string html = """<select id="course_id"><option value='8001'>Art<script>var x = 1;</script></option></select>""";

        Assert.Equal("Art", Assert.Single(MySchoolPortalService.ParseCourses(html)).Name);
    }

    [Fact]
    public void ParseEntries_SkipsRowsWithoutAViewCall()
    {
        var html = """<div class="row course_resource" id="resource_1"><div>local_library 1/12/2026</div></div>""" + Row(2, "2/12/2026");

        var entry = Assert.Single(MySchoolPortalService.ParseEntries(html, Diary));

        Assert.Equal("2", entry.ResourceId);
    }

    [Fact]
    public void ParseEntries_EmptyTable_ReturnsNothing()
    {
        Assert.Empty(MySchoolPortalService.ParseEntries("<div class=\"no-data\">No entries</div>", Diary));
    }

    // ---------- content ----------

    [Fact]
    public void ParseContent_ConvertsBreaksListsAndEntitiesToText()
    {
        const string html = """
            <p>Dear parents,<br>Today&#39;s homework is as follows:</p>
            <ul><li>Maths &amp; numbers p.&nbsp;&nbsp;12</li><li>Reading</li></ul>
            <script>alert('x')</script><style>p{color:red}</style>
            <p>Kind regards</p>
            """;

        var content = MySchoolPortalService.ParseContent(html, BaseUrl);

        Assert.Equal(
            "Dear parents,\nToday's homework is as follows:\n• Maths & numbers p. 12\n• Reading\nKind regards",
            content.Text);
    }

    [Fact]
    public void HtmlToText_StartsEveryListItemOnItsOwnLine()
    {
        const string html = "Today's homework is as follows:<ul><li>Maths p. 4</li><li>English</li></ul>Thanks<ol><li>One</li></ol>";

        Assert.Equal(
            "Today's homework is as follows:\n• Maths p. 4\n• English\nThanks\n• One",
            MySchoolPortalService.HtmlToText(html));
    }

    [Fact]
    public void HtmlToText_ListAtTheStart_HasNoLeadingBlankLine()
    {
        Assert.Equal("• Bring a towel", MySchoolPortalService.HtmlToText("<ul><li class=\"x\">Bring a towel</li></ul>"));
    }

    [Fact]
    public void ParseContent_ResolvesRelativeLinksDedupesAndDropsNonHttp()
    {
        const string html = """
            <p>Listen:</p>
            <a href="https://bucket.s3.eu-west-1.amazonaws.com/u/1/track.mp3">Tikka 2a p. 49</a>
            <a href="https://bucket.s3.eu-west-1.amazonaws.com/u/1/track.mp3">Tikka again</a>
            <a href="/files/notes.pdf?a=1&amp;b=2">Maths <b>notes</b></a>
            <a href="mailto:teacher@example.test">Email the teacher</a>
            <a href="javascript:void(0)">Nothing</a>
            """;

        var content = MySchoolPortalService.ParseContent(html, BaseUrl);

        Assert.Equal(
            [
                new PortalLink("Tikka 2a p. 49", "https://bucket.s3.eu-west-1.amazonaws.com/u/1/track.mp3"),
                new PortalLink("Maths notes", "https://portal.example.test/files/notes.pdf?a=1&b=2"),
            ],
            content.Links);
        Assert.Contains("Tikka 2a p. 49", content.Text);
    }

    [Fact]
    public void ParseContent_NoLinks_ReturnsEmptyLinkList()
    {
        var content = MySchoolPortalService.ParseContent("Bring a towel tomorrow.", BaseUrl);

        Assert.Equal("Bring a towel tomorrow.", content.Text);
        Assert.Empty(content.Links);
    }

    // ---------- title dates ----------

    [Theory]
    [InlineData("14/12/2026", 2026, 12, 14)]
    [InlineData("5/1/2026", 2026, 1, 5)]
    [InlineData("30-11-2026", 2026, 11, 30)]
    [InlineData("01.10.2026", 2026, 10, 1)]
    [InlineData("11/12/2026 HW", 2026, 12, 11)]
    [InlineData("HW 21/10/2026", 2026, 10, 21)]
    [InlineData("5/10/2026 HW, Maths chapter 1 notes batch, blue literacy cbk", 2026, 10, 5)]
    public void ParseTitleDate_ReadsDayMonthYear(string title, int year, int month, int day)
    {
        Assert.Equal(new DateTime(year, month, day), MySchoolPortalService.ParseTitleDate(title));
    }

    [Theory]
    [InlineData("14/12/26", 2026, 12, 14)]
    [InlineData("HW 3-9-26", 2026, 9, 3)]
    [InlineData("1.10.27 notes", 2027, 10, 1)]
    public void ParseTitleDate_ReadsTwoDigitYearsAsThisCentury(string title, int year, int month, int day)
    {
        Assert.Equal(new DateTime(year, month, day), MySchoolPortalService.ParseTitleDate(title));
    }

    [Theory]
    [InlineData("Show and tell schedule")]
    [InlineData("Week 3 notes")]
    [InlineData("12/2026")]
    [InlineData("31/02/2026")]
    [InlineData("14/13/2026")]
    [InlineData("31/02/26")]
    [InlineData("123/12/2026")] // three-digit day — not a date
    [InlineData("14/123/2026")]
    [InlineData("14/12/20261")] // five-digit year — not a date
    [InlineData("14/12/202")] // three-digit year
    [InlineData("Room 4/12/2")]
    public void ParseTitleDate_UndatedOrInvalid_ReturnsNull(string title)
    {
        Assert.Null(MySchoolPortalService.ParseTitleDate(title));
    }

    // ---------- spelled-out title dates ----------

    // Tuesday 15 December 2026, the reference "today" in Malta
    private static readonly DateTime Reference = new(2026, 12, 15);

    [Theory]
    [InlineData("Friday 13th November", 2026, 11, 13)]
    [InlineData("Tuesday 15th December 2026", 2026, 12, 15)]
    [InlineData("Literacy Purple - Monday 14th December", 2026, 12, 14)]
    [InlineData("2 Oct 2026", 2026, 10, 2)] // with a year, neither ordinal nor weekday is needed
    [InlineData("Friday 13 November", 2026, 11, 13)] // a weekday alone is enough
    [InlineData("Fri 13 Nov", 2026, 11, 13)]
    [InlineData("Thurs, 17 December", 2026, 12, 17)]
    [InlineData("Tues 1 Dec", 2026, 12, 1)]
    [InlineData("Saturday 2 January", 2027, 1, 2)]
    [InlineData("22nd Sept", 2026, 9, 22)]
    [InlineData("3rd Sep 2027", 2027, 9, 3)]
    [InlineData("1st of March", 2027, 3, 1)] // closer in the new year than last March
    [InlineData("Monday 4th January", 2027, 1, 4)] // December reference: January is next year's
    [InlineData("13 November, 2025", 2025, 11, 13)] // an explicit year wins over closeness
    [InlineData("Thursday 31st December", 2026, 12, 31)]
    [InlineData("FRIDAY 13TH NOVEMBER", 2026, 11, 13)]
    [InlineData("friday 13th nov", 2026, 11, 13)]
    [InlineData("Wednesday 17th November", 2026, 11, 17)] // wrong weekday (it's a Tuesday) is ignored
    [InlineData("29th February 2028", 2028, 2, 29)]
    public void ParseTitleDate_ReadsSpelledOutDates(string title, int year, int month, int day)
    {
        Assert.Equal(new DateTime(year, month, day), MySchoolPortalService.ParseTitleDate(title, Reference));
    }

    [Theory]
    [InlineData("14/12/2026 Friday 13th November")]
    [InlineData("Friday 13th November 14/12/2026")]
    public void ParseTitleDate_NumericDateTakesPrecedenceOverASpelledOutOne(string title)
    {
        Assert.Equal(new DateTime(2026, 12, 14), MySchoolPortalService.ParseTitleDate(title, Reference));
    }

    [Theory]
    [InlineData("31st November")]
    [InlineData("0 December")]
    [InlineData("32nd December")]
    [InlineData("29th February 2027")] // not a leap year
    [InlineData("29th February")] // 2025, 2026, 2027: no leap year within a year of the reference
    public void ParseTitleDate_InvalidSpelledOutDay_ReturnsNull(string title)
    {
        Assert.Null(MySchoolPortalService.ParseTitleDate(title, Reference));
    }

    [Theory]
    [InlineData(2027, 12, 15, 2028)] // next year is the leap year
    [InlineData(2028, 6, 1, 2028)]
    [InlineData(2029, 1, 10, 2028)] // last year was
    public void ParseTitleDate_YearlessLeapDay_TakesTheLeapYearWithinAYear(int refYear, int refMonth, int refDay, int expectedYear)
    {
        Assert.Equal(new DateTime(expectedYear, 2, 29),
            MySchoolPortalService.ParseTitleDate("Tuesday 29th February", new DateTime(refYear, refMonth, refDay)));
    }

    [Theory]
    [InlineData(2026, 12, 15, 2027)] // in December, "1st January" is a fortnight ahead
    [InlineData(2027, 1, 3, 2027)] // just after New Year it's two days ago
    [InlineData(2026, 3, 1, 2026)]
    public void ParseTitleDate_YearlessDate_TakesTheLatestPlausibleYear(int refYear, int refMonth, int refDay, int expectedYear)
    {
        Assert.Equal(new DateTime(expectedYear, 1, 1),
            MySchoolPortalService.ParseTitleDate("Friday 1st January", new DateTime(refYear, refMonth, refDay)));
    }

    [Fact]
    public void ParseTitleDate_ReferenceTimeOfDayIsIgnored()
    {
        Assert.Equal(new DateTime(2027, 1, 4), MySchoolPortalService.ParseTitleDate("Monday 4th January", new DateTime(2026, 12, 15, 23, 59, 0)));
    }

    [Theory]
    [InlineData("Sound 2.5 short oo")]
    [InlineData("Set 2 sounds")]
    [InlineData("Year 2 Roses")]
    [InlineData("Sett 6.2")]
    [InlineData("Revision 3")]
    [InlineData("2 decorations")]
    [InlineData("Page 12 Augustine")]
    [InlineData("3 junes")]
    [InlineData("Year 2 Roses June trip")]
    [InlineData("145 November")] // the day can't be carved out of a longer number
    [InlineData("2 Oct")] // yearless, with neither ordinal nor weekday
    [InlineData("2 may bring")]
    [InlineData("Group 3 Jan's table")]
    [InlineData("Set 1 March of the toys")]
    [InlineData("Unit 4 Dec")]
    [InlineData("Chapter 10 of December's book")]
    [InlineData("Sunny 13 November")] // "Sun" only counts as a whole word
    public void ParseTitleDate_NumbersNextToWordsAreNotSpelledOutDates(string title)
    {
        Assert.Null(MySchoolPortalService.ParseTitleDate(title, Reference));
    }

    // ---------- View button label inside titles ----------

    [Theory]
    [InlineData("Revision 1 View Sound 2.1 ay", "Revision 1")]
    [InlineData("Monday 19th October View Revision 1 - wordwall", "Monday 19th October")]
    [InlineData("A View B View C", "A")] // cut at the first one
    public void ParseEntries_CutsTheTitleAtAStandaloneViewLabel(string title, string expected)
    {
        var entry = Assert.Single(MySchoolPortalService.ParseEntries(Row(31, title), Diary));

        Assert.Equal(expected, entry.Title);
    }

    [Theory]
    [InlineData("Review of sounds")]
    [InlineData("Overview of the week")]
    [InlineData("Viewing the moon tonight")]
    [InlineData("Things to view at home")] // lowercase isn't the button label
    [InlineData("View from the window")] // leading: nothing before it to keep
    public void ParseEntries_DoesNotCutAtViewInsideWordsLowercaseOrAtTheStart(string title)
    {
        var entry = Assert.Single(MySchoolPortalService.ParseEntries(Row(32, title), Diary));

        Assert.Equal(title, entry.Title);
    }

    [Fact]
    public void ParseEntries_ViewCutKeepsEachRowsOwnIdAndCondition()
    {
        var entries = MySchoolPortalService.ParseEntries(
            Row(41, "Revision 1 View Sound 2.1 ay") + Row(42, "Sound 2.1 ay", condition: 3), Diary);

        Assert.Equal(
            [new PortalEntry("41", Diary, "Revision 1", "8"), new PortalEntry("42", Diary, "Sound 2.1 ay", "3")],
            entries);
    }

    // ---------- yearless year choice ----------

    [Theory]
    [InlineData("Friday 18th December", "2027-06-20", "2026-12-18")] // 2027-12-18 is too far ahead
    [InlineData("18th December", "2027-06-20", "2026-12-18")]
    [InlineData("Monday 4th January", "2026-12-30", "2027-01-04")]
    [InlineData("Wednesday 17th November", "2026-12-15", "2026-11-17")] // mistyped weekday: no jump to another year
    [InlineData("Saturday 1st August", "2020-03-15", "2019-08-01")] // 2020-08-01 is over 90 days ahead
    [InlineData("Thursday 1st January", "2026-12-15", "2026-01-01")] // the weekday picks 2026 over the later 2027
    [InlineData("1st January", "2026-12-15", "2027-01-01")] // no weekday: the latest plausible date
    [InlineData("Friday 1st January", "2026-12-15", "2027-01-01")]
    [InlineData("29th February", "2027-06-01", "2028-02-29")] // the only valid year is too far ahead: closest wins
    public void ParseTitleDate_YearlessDate_ChoosesThePlausibleYear(string title, string reference, string expected)
    {
        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            MySchoolPortalService.ParseTitleDate(title, DateTime.Parse(reference, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void ParseTitleDate_MaxDaysAhead_IsNinetyDays()
    {
        Assert.Equal(90, MySchoolPortalService.MaxDaysAhead);
        // Exactly 90 days ahead is still plausible; 91 is not (falls back to last year's)
        var reference = new DateTime(2026, 10, 3); // +90 days = 2027-01-01
        Assert.Equal(new DateTime(2027, 1, 1), MySchoolPortalService.ParseTitleDate("1st January", reference));
        Assert.Equal(new DateTime(2026, 1, 1), MySchoolPortalService.ParseTitleDate("1st January", reference.AddDays(-1)));
    }

    // ---------- several date-like matches in one title ----------

    [Theory]
    [InlineData("Week 1 Dec – Friday 4th December", 2026, 12, 4)] // "1 Dec" doesn't qualify; the next one does
    [InlineData("Unit 4 Dec, Friday 11th December", 2026, 12, 11)]
    [InlineData("Monday 7th December to Friday 11th December", 2026, 12, 7)] // the first qualifying one wins
    public void ParseTitleDate_TakesTheFirstQualifyingSpelledOutDate(string title, int year, int month, int day)
    {
        Assert.Equal(new DateTime(year, month, day), MySchoolPortalService.ParseTitleDate(title, Reference));
    }

    [Fact]
    public void ParseTitleDate_NoQualifyingMatchAmongSeveral_ReturnsNull()
    {
        Assert.Null(MySchoolPortalService.ParseTitleDate("Week 1 Dec – Unit 4 Dec", Reference));
    }
}
