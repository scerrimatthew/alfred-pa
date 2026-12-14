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
}
