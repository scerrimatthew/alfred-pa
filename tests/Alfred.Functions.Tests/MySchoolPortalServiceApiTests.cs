using System.Net;
using System.Reflection;
using System.Text;
using System.Web;
using Alfred.Functions.Configuration;
using Alfred.Functions.Models;
using Alfred.Functions.Services.Pdf;
using Alfred.Functions.Services.Portal;
using Alfred.Functions.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Alfred.Functions.Tests;

// The portal client end to end over a fake wire: sign-in form post, course discovery,
// entry listing, content fetch and PDF downloads. Every test also checks the one
// non-negotiable: nothing ever reaches the portal's "Mark as read" call.
public class MySchoolPortalServiceApiTests
{
    private const string BaseUrl = "https://portal.example.test";
    private const string StudentId = "4242";

    private readonly FakeHttpHandler _http = new();
    private readonly IPdfExtractorService _pdf = Substitute.For<IPdfExtractorService>();

    private const string LoginPage = """
        <html><body>
        <input type="hidden" name="outside_form" value="nope">
        <form id="login_form" action="/login_check" method="post">
          <input type="hidden" name="_csrf_token" value="tok&amp;123">
          <input type="hidden" name="_target_path" value="/home">
          <input type="text" id="login_user_email" name="login[user_email]" value="">
          <input type="password" name="login[user_password]">
          <button type="submit">Log in</button>
        </form>
        </body></html>
        """;

    private const string DiaryPage = """
        <select name="_switch_student" class="form-control"><option value='4242' selected='selected'>Doe, Jane</option></select>
        <select onchange="getCourseDiaries()" name="course_id" id="course_id">
          <option value='0' selected='selected'>All courses</option>
          <option value='8001'>Diary Year 2 Roses</option>
          <option value='8002'>Art Year 2 Roses</option>
        </select>
        """;

    private static string Row(int id, string title) =>
        $"""<div class="row course_resource" id="resource_{id}"><div class="col-sm-8 col-xs-8"><div class="material-icons">local_library</div>{title}</div><div class="col-sm-2 col-xs-4"><button class="btn pull-right open-course-resource" type="button" onclick="viewCourseResource({id}, 'View', 8);">View</button></div></div>""";

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Landed(HttpRequestMessage req, string html, string? landedPath = null)
    {
        var response = Html(html);
        response.RequestMessage = landedPath is null ? req : new HttpRequestMessage(HttpMethod.Get, BaseUrl + landedPath);
        return response;
    }

    private MySchoolPortalService CreateService(Action<MySchoolOptions>? mutate = null, ILogger<MySchoolPortalService>? logger = null)
    {
        var options = new MySchoolOptions { Email = "parent@example.test", Password = "p@ss&word", BaseUrl = BaseUrl + "/" };
        mutate?.Invoke(options);
        return new MySchoolPortalService(
            Microsoft.Extensions.Options.Options.Create(options), _pdf, logger ?? NullLogger<MySchoolPortalService>.Instance)
        {
            HandlerFactory = () => _http,
        };
    }

    private void RouteHappyPortal(string? contentHtml = null, string coursePage = "<script>var selected_year_id = 42;</script>")
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Welcome</html>", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php", _ => Html(DiaryPage));
        _http.RouteResponder("GET /content/course/course_diary.php", _ => Html(coursePage));
        _http.RouteResponder("POST /data/common_handler.php", req =>
        {
            var query = Uri.UnescapeDataString(req.RequestUri!.Query);
            if (query.Contains("AJAX_U_BuildCourseDiaryTable"))
            {
                var form = HttpUtility.ParseQueryString(req.Content!.ReadAsStringAsync().Result);
                return form["course_id"] switch
                {
                    "8001" => Html(Row(101, "14/12/2026") + Row(102, "11/12/2026 HW")),
                    "8002" => Html(Row(201, "Show and tell schedule")),
                    _ => Html(""),
                };
            }
            if (query.Contains("AJAX_U_GetCourseContent"))
                return Html(contentHtml ?? "<p>Dear parents,<br>Bring a towel.</p>");
            throw new InvalidOperationException("Unexpected portal action " + query);
        });
    }

    private void AssertNeverMarkedRead() =>
        Assert.DoesNotContain(_http.Requests, r =>
            r.Uri.ToString().Contains("SetReadStatus", StringComparison.OrdinalIgnoreCase)
            || Uri.UnescapeDataString(r.Uri.ToString()).Contains("SetReadStatus", StringComparison.OrdinalIgnoreCase)
            || (r.Body?.Contains("SetReadStatus", StringComparison.OrdinalIgnoreCase) ?? false));

    private static System.Collections.Specialized.NameValueCollection Form(RecordedRequest request) =>
        HttpUtility.ParseQueryString(request.Body ?? "");

    // ---------- sign-in ----------

    [Fact]
    public async Task SignIn_PostsCredentialsPlusHiddenFormFieldsToLoginCheck()
    {
        RouteHappyPortal();

        await CreateService().FetchEntriesAsync();

        var post = Assert.Single(_http.RequestsTo("/login_check"));
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal(BaseUrl + "/login_check", post.Uri.ToString());
        var form = Form(post);
        Assert.Equal("parent@example.test", form["login[user_email]"]);
        Assert.Equal("p@ss&word", form["login[user_password]"]);
        Assert.Equal("tok&123", form["_csrf_token"]);
        Assert.Equal("/home", form["_target_path"]);
        Assert.Null(form["outside_form"]);
        AssertNeverMarkedRead();
    }

    [Fact]
    public async Task SignIn_HiddenFieldNamesIgnoreDataPrefixedLookalikeAttributes()
    {
        const string loginPage = """
            <form id="login_form" action="/login_check" method="post">
              <input type="hidden" data-name="x" name="real" data-value="decoy" value="v1">
              <input data-name='y' type='hidden' value='v2' name='other'>
              <input type="password" name="login[user_password]">
            </form>
            """;
        _http.RouteResponder("GET /login", _ => Html(loginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Bad credentials</html>", "/login"));

        await Assert.ThrowsAsync<PortalSignInException>(() => CreateService().FetchEntriesAsync());

        var form = Form(Assert.Single(_http.RequestsTo("/login_check")));
        Assert.Equal("v1", form["real"]);
        Assert.Equal("v2", form["other"]);
        Assert.Null(form["x"]);
        Assert.Null(form["y"]);
    }

    [Fact]
    public async Task SignIn_RedirectedBackToLogin_ThrowsPortalSignInException()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Bad credentials</html>", "/login"));

        await Assert.ThrowsAsync<PortalSignInException>(() => CreateService().FetchEntriesAsync());

        Assert.Empty(_http.RequestsTo("/content/"));
    }

    [Fact]
    public async Task SignIn_ResponseStillShowingTheLoginForm_ThrowsPortalSignInException()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, LoginPage, "/login_check"));

        await Assert.ThrowsAsync<PortalSignInException>(() => CreateService().FetchEntriesAsync());
    }

    [Fact]
    public async Task SignIn_ServerError_IsAPortalOutageNotABadPassword()
    {
        // A 5xx must not trip the once-a-day sign-in back-off meant for wrong credentials
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", _ => Html("oops", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Empty(_http.RequestsTo("/content/"));
    }

    // ---------- browser-like requests and named errors ----------

    [Fact]
    public async Task EveryPortalRequest_LooksLikeABrowser()
    {
        RouteHappyPortal();
        var service = CreateService();
        var snapshot = await service.FetchEntriesAsync();
        await service.FetchContentAsync(snapshot, snapshot.Entries[0]);

        Assert.Contains("Chrome/", MySchoolPortalService.BrowserUserAgent);
        // login GET, login_check POST, diary GET, table POSTs, course GET, content POST
        Assert.Contains(_http.Requests, r => r.Method == HttpMethod.Get && r.Path == "/login");
        Assert.Contains(_http.Requests, r => r.Path == "/login_check");
        Assert.Contains(_http.Requests, r => r.Path.EndsWith("course_diary_for_parents.php"));
        Assert.Contains(_http.Requests, r => r.Path == "/data/common_handler.php");
        Assert.All(_http.Requests, r =>
        {
            Assert.Equal(MySchoolPortalService.BrowserUserAgent, r.Headers["User-Agent"]);
            Assert.Equal("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", r.Headers["Accept"]);
            Assert.Equal("en-GB,en;q=0.9", r.Headers["Accept-Language"]);
        });
    }

    [Fact]
    public async Task LoginCheck500_NamesThePageAndKeepsTheStatus()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("oops") });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal("MySchool returned 500 (Internal Server Error) for /login_check", ex.Message);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task LoginCheckRedirectedToAFailingPage_NamesBothPages()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("oops"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/dashboard"),
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal("MySchool returned 500 (Internal Server Error) for /login_check → /dashboard", ex.Message);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task DiaryPage500_NamesThePage()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Welcome</html>", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php", _ => Html("oops", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal("MySchool returned 500 (Internal Server Error) for /content/course_diary/course_diary_for_parents.php", ex.Message);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Theory]
    [InlineData(null)] // the handler answered at the requested path
    [InlineData("/data/common_handler.php")] // landed on the same path (query differs)
    public async Task AjaxPost503_NamesTheActionOnly(string? landedPath)
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Welcome</html>", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php", _ => Html(DiaryPage));
        _http.RouteResponder("POST /data/common_handler.php", req =>
        {
            var response = Html("busy", HttpStatusCode.ServiceUnavailable);
            response.RequestMessage = landedPath is null ? req : new HttpRequestMessage(HttpMethod.Post, BaseUrl + landedPath + "?x=1");
            return response;
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal(
            "MySchool returned 503 (Service Unavailable) for /data/common_handler.php?action=Course_Resource::AJAX_U_BuildCourseDiaryTable",
            ex.Message);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
    }

    [Theory]
    [InlineData("/auth/login")]
    [InlineData("/Auth/Login/")]
    [InlineData("/login/")]
    public async Task SignIn_LandingOnAnyLoginPage_IsASignInFailureEvenWithoutTheForm(string landedPath)
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Please sign in</html>", landedPath));

        await Assert.ThrowsAsync<PortalSignInException>(() => CreateService().FetchEntriesAsync());

        Assert.Empty(_http.RequestsTo("/content/"));
    }

    [Fact]
    public async Task SignIn_LandingOnAPathThatMerelyContainsLogin_IsNotAFailure()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Welcome</html>", "/login-help/welcome"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php", _ => Html(DiaryPage));
        _http.RouteResponder("POST /data/common_handler.php", _ => Html(Row(101, "14/12/2026")));

        var snapshot = await CreateService().FetchEntriesAsync();

        Assert.NotEmpty(snapshot.Entries);
    }

    [Fact]
    public async Task CoursePage500_NamesThePathWithoutTheIds()
    {
        _http.RouteResponder("GET /content/course/course_diary.php", _ => Html("oops", HttpStatusCode.InternalServerError));
        var entry = new PortalEntry("101", new PortalCourse("8001", "Diary Year 2 Roses"), "14/12/2026", "8");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateService().FetchContentAsync(new PortalSnapshot(StudentId, [entry]), entry));

        Assert.Equal("MySchool returned 500 (Internal Server Error) for /content/course/course_diary.php", ex.Message);
        Assert.DoesNotContain(StudentId, ex.Message);
        Assert.DoesNotContain("8001", ex.Message);
    }

    [Fact]
    public async Task CoursePage500AfterARedirect_NamesBothPathsWithoutTheIds()
    {
        _http.RouteResponder("GET /content/course/course_diary.php", _ =>
        {
            var response = Html("oops", HttpStatusCode.InternalServerError);
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/error?student_id=4242");
            return response;
        });
        var entry = new PortalEntry("101", new PortalCourse("8001", "Diary Year 2 Roses"), "14/12/2026", "8");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateService().FetchContentAsync(new PortalSnapshot(StudentId, [entry]), entry));

        Assert.Equal("MySchool returned 500 (Internal Server Error) for /content/course/course_diary.php → /error", ex.Message);
    }

    [Fact]
    public async Task AjaxPosts_CarryTheDiaryPageAsReferer_PlainGetsDoNot()
    {
        RouteHappyPortal();
        var service = CreateService();
        var snapshot = await service.FetchEntriesAsync();
        await service.FetchContentAsync(snapshot, snapshot.Entries[0]);

        var ajax = _http.RequestsTo("/data/common_handler.php").ToList();
        Assert.Equal(3, ajax.Count); // two diary tables + one content call
        Assert.All(ajax, r => Assert.Equal(BaseUrl + "/content/course_diary/course_diary_for_parents.php", r.Headers["Referer"]));
        Assert.All(_http.Requests.Where(r => r.Method == HttpMethod.Get), r => Assert.False(r.Headers.ContainsKey("Referer")));
    }

    // ---------- entries ----------

    [Fact]
    public async Task FetchEntries_ListsEveryCourseEntryForTheSelectedStudent()
    {
        RouteHappyPortal();

        var snapshot = await CreateService().FetchEntriesAsync();

        Assert.Equal(StudentId, snapshot.StudentId);
        Assert.Equal(
            ["8001/101/14/12/2026", "8001/102/11/12/2026 HW", "8002/201/Show and tell schedule"],
            snapshot.Entries.Select(e => $"{e.Course.Id}/{e.ResourceId}/{e.Title}"));
        Assert.Equal("Art Year 2 Roses", snapshot.Entries[2].Course.Name);

        var tableCalls = _http.Requests
            .Where(r => Uri.UnescapeDataString(r.Query).Contains("Course_Resource::AJAX_U_BuildCourseDiaryTable"))
            .ToList();
        Assert.Equal(2, tableCalls.Count);
        Assert.All(tableCalls, call =>
        {
            Assert.Equal(HttpMethod.Post, call.Method);
            Assert.Equal(StudentId, Form(call)["student_id"]);
            Assert.Equal("1", Form(call)["read_only"]);
        });
        Assert.Equal(["8001", "8002"], tableCalls.Select(c => Form(c)["course_id"]));
        AssertNeverMarkedRead();
    }

    [Theory]
    [InlineData("<form id=\"login_form\" action=\"/login_check\"></form>")]
    [InlineData("<FORM ID='LOGIN_FORM'></FORM>")]
    public async Task FetchEntries_SessionExpiringMidRead_IsARunErrorNotABadPassword(string loginPage)
    {
        // The Art table comes back as the login page: the session dropped mid-run
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "<html>Welcome</html>", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php", _ => Html(DiaryPage));
        _http.RouteResponder("POST /data/common_handler.php", req =>
            HttpUtility.ParseQueryString(req.Content!.ReadAsStringAsync().Result)["course_id"] == "8002"
                ? Html(loginPage)
                : Html(Row(101, "14/12/2026")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().FetchEntriesAsync());

        Assert.Equal("MySchool: the session expired while reading the Art Year 2 Roses diary", ex.Message);
    }

    [Fact]
    public async Task FetchEntries_DiaryPageWithoutStudent_Throws()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "ok", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php",
            _ => Html("""<select id="course_id"><option value='8001'>Art</option></select>"""));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().FetchEntriesAsync());

        Assert.Contains("student", ex.Message);
        Assert.Empty(_http.RequestsTo("/data/common_handler.php"));
    }

    [Fact]
    public async Task FetchEntries_DiaryPageWithoutCourses_Throws()
    {
        _http.RouteResponder("GET /login", _ => Html(LoginPage));
        _http.RouteResponder("POST /login_check", req => Landed(req, "ok", "/home"));
        _http.RouteResponder("GET /content/course_diary/course_diary_for_parents.php",
            _ => Html("""<select name="_switch_student"><option value='4242' selected='selected'>Doe, Jane</option></select>"""));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().FetchEntriesAsync());

        Assert.Contains("no courses", ex.Message);
        Assert.Empty(_http.RequestsTo("/data/common_handler.php"));
    }

    // ---------- content ----------

    [Fact]
    public async Task FetchContent_PostsTheViewCallWithYearIdAndParsesTheBody()
    {
        RouteHappyPortal(contentHtml: """
            <p>Dear parents,<br>Today's homework is as follows:</p><ul><li>Maltese p. 49</li></ul>
            <a href="https://bucket.example.test/u/1/file.mp3">Tikka 2a p. 49</a>
            """);
        var service = CreateService();
        var snapshot = await service.FetchEntriesAsync();

        var content = await service.FetchContentAsync(snapshot, snapshot.Entries[0]);

        Assert.Equal("Dear parents,\nToday's homework is as follows:\n• Maltese p. 49\nTikka 2a p. 49", content.Text);
        Assert.Equal([new PortalLink("Tikka 2a p. 49", "https://bucket.example.test/u/1/file.mp3")], content.Links);

        var coursePage = Assert.Single(_http.RequestsTo("/content/course/course_diary.php"));
        Assert.Contains("course_id=8001", coursePage.Query);
        Assert.Contains("student_id=4242", coursePage.Query);

        var call = Assert.Single(_http.Requests, r => Uri.UnescapeDataString(r.Query).Contains("Course_Resource::AJAX_U_GetCourseContent"));
        var form = Form(call);
        Assert.Equal("101", form["course_resource_id"]);
        Assert.Equal(StudentId, form["student_id"]);
        Assert.Equal("8", form["courseResourceCondition"]);
        Assert.Equal("42", form["selected_year_id"]);
        AssertNeverMarkedRead();
    }

    [Fact]
    public async Task FetchContent_LooksUpTheYearIdOncePerSession()
    {
        RouteHappyPortal();
        var service = CreateService();
        var snapshot = await service.FetchEntriesAsync();

        foreach (var entry in snapshot.Entries)
            await service.FetchContentAsync(snapshot, entry);

        Assert.Single(_http.RequestsTo("/content/course/course_diary.php"));
        var contentCalls = _http.Requests
            .Where(r => Uri.UnescapeDataString(r.Query).Contains("AJAX_U_GetCourseContent"))
            .ToList();
        Assert.Equal(3, contentCalls.Count);
        Assert.All(contentCalls, c => Assert.Equal("42", Form(c)["selected_year_id"]));
        AssertNeverMarkedRead();
    }

    [Fact]
    public async Task FetchContent_CoursePageWithoutYearId_Throws()
    {
        RouteHappyPortal(coursePage: "<html>redesigned page</html>");
        var service = CreateService();
        var snapshot = await service.FetchEntriesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.FetchContentAsync(snapshot, snapshot.Entries[0]));

        Assert.Contains("selected_year_id", ex.Message);
        Assert.DoesNotContain(_http.Requests, r => Uri.UnescapeDataString(r.Query).Contains("AJAX_U_GetCourseContent"));
    }

    // ---------- PDF attachments ----------

    private static HttpResponseMessage Pdf(byte[] bytes, long? declaredLength = null)
    {
        var content = new ByteArrayContent(bytes);
        if (declaredLength is { } length)
            content.Headers.ContentLength = length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task FetchPdfAttachments_DownloadsOnlyPdfLinksAndExtractsText()
    {
        var bytes = new byte[] { 1, 2, 3 };
        _http.RouteResponder("GET /files/notes.PDF", _ => Pdf(bytes));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Maths notes").Returns("chapter one text");
        var content = new PortalEntryContent("body",
        [
            new PortalLink("Tikka 2a p. 49", "https://bucket.example.test/u/1/file.mp3"),
            new PortalLink("Maths notes", "https://bucket.example.test/files/notes.PDF?X-Amz-Signature=abc"),
            new PortalLink("Video", "https://video.example.test/watch"),
        ]);

        var documents = await CreateService().FetchPdfAttachmentsAsync(content);

        var doc = Assert.Single(documents);
        Assert.Equal("Maths notes", doc.Title);
        Assert.Equal("https://bucket.example.test/files/notes.PDF?X-Amz-Signature=abc", doc.Url);
        Assert.Equal(LinkedDocumentSource.BodyLink, doc.Source);
        Assert.Equal("chapter one text", doc.ExtractedText);
        _pdf.Received(1).ExtractText(Arg.Is<byte[]>(b => b.SequenceEqual(bytes)), "Maths notes");
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task FetchPdfAttachments_TakesAtMostThree()
    {
        _http.RouteResponder("GET /files/", _ => Pdf([9]));
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns(ci => "text of " + ci.ArgAt<string>(1));
        var links = Enumerable.Range(1, 5)
            .Select(i => new PortalLink($"Sheet {i}", $"https://bucket.example.test/files/sheet{i}.pdf"))
            .ToList();

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body", links));

        Assert.Equal(["Sheet 1", "Sheet 2", "Sheet 3"], documents.Select(d => d.Title));
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task FetchPdfAttachments_SkipsOversizedFilesWithoutExtracting()
    {
        _http.RouteResponder("GET /files/huge.pdf", _ => Pdf([1], declaredLength: 11L * 1024 * 1024));
        _http.RouteResponder("GET /files/small.pdf", _ => Pdf([2]));
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns("small text");

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Huge", "https://bucket.example.test/files/huge.pdf"),
            new PortalLink("Small", "https://bucket.example.test/files/small.pdf"),
        ]));

        Assert.Equal(["Small"], documents.Select(d => d.Title));
        _pdf.DidNotReceive().ExtractText(Arg.Any<byte[]>(), "Huge");
    }

    [Fact]
    public async Task FetchPdfAttachments_SwallowsDownloadAndExtractionFailures()
    {
        _http.RouteResponder("GET /files/missing.pdf", _ => Html("gone", HttpStatusCode.NotFound));
        _http.RouteResponder("GET /files/corrupt.pdf", _ => Pdf([3]));
        _http.RouteResponder("GET /files/good.pdf", _ => Pdf([4]));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Corrupt").Throws(new InvalidOperationException("bad pdf"));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Good").Returns("good text");

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Missing", "https://bucket.example.test/files/missing.pdf"),
            new PortalLink("Corrupt", "https://bucket.example.test/files/corrupt.pdf"),
            new PortalLink("Good", "https://bucket.example.test/files/good.pdf"),
        ]));

        var doc = Assert.Single(documents);
        Assert.Equal("good text", doc.ExtractedText);
    }

    [Fact]
    public async Task FetchPdfAttachments_CapCountsOnlySuccessfulReads()
    {
        _http.RouteResponder("GET /files/broken.pdf", _ => Html("gone", HttpStatusCode.NotFound));
        _http.RouteResponder("GET /files/huge.pdf", _ => Pdf([1], declaredLength: 11L * 1024 * 1024));
        _http.RouteResponder("GET /files/", _ => Pdf([2]));
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns(ci => "text of " + ci.ArgAt<string>(1));
        var links = new List<PortalLink>
        {
            new("Broken", "https://bucket.example.test/files/broken.pdf"),
            new("Huge", "https://bucket.example.test/files/huge.pdf"),
        };
        links.AddRange(Enumerable.Range(1, 4).Select(i => new PortalLink($"Sheet {i}", $"https://bucket.example.test/files/sheet{i}.pdf")));

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body", links));

        Assert.Equal(["Sheet 1", "Sheet 2", "Sheet 3"], documents.Select(d => d.Title));
        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("sheet4.pdf"));
    }

    [Fact]
    public async Task FetchPdfAttachments_OversizedWithoutContentLength_IsSkippedAfterReadingOnlyUpToTheCap()
    {
        // 64 MB of generated bytes on a non-seekable stream: no Content-Length header, so
        // only the streamed, capped read can catch it. Reading far less than 64 MB also
        // proves the download wasn't buffered whole (ResponseHeadersRead).
        var stream = new GeneratedStream(64L * 1024 * 1024);
        _http.RouteResponder("GET /files/endless.pdf", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        _http.RouteResponder("GET /files/small.pdf", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new GeneratedStream(2048)) });
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns("small text");

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Endless", "https://bucket.example.test/files/endless.pdf"),
            new PortalLink("Small", "https://bucket.example.test/files/small.pdf"),
        ]));

        Assert.Equal(["Small"], documents.Select(d => d.Title));
        _pdf.DidNotReceive().ExtractText(Arg.Any<byte[]>(), "Endless");
        _pdf.Received(1).ExtractText(Arg.Is<byte[]>(b => b.Length == 2048), "Small");
        Assert.InRange(stream.BytesRead, 10L * 1024 * 1024, 11L * 1024 * 1024);
    }

    // Non-seekable stream yielding a fixed number of generated bytes, counting what's read
    private sealed class GeneratedStream(long length) : Stream
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - BytesRead);
            Array.Fill(buffer, (byte)0x25, offset, n);
            BytesRead += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task FetchPdfAttachments_NoPdfLinks_MakesNoRequests()
    {
        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Audio", "https://bucket.example.test/u/1/file.mp3")]));

        Assert.Empty(documents);
        Assert.Empty(_http.Requests);
    }

    // ---------- attachment logging ----------

    private sealed record LogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> State);

    // Records each log call's level, rendered message and structured properties
    private sealed class CapturingLogger : ILogger<MySchoolPortalService>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = state is IEnumerable<KeyValuePair<string, object?>> kvs
                ? kvs.ToDictionary(kv => kv.Key, kv => kv.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), props));
        }

        public LogEntry Single(string messagePrefix) =>
            Assert.Single(Entries, e => e.Message.StartsWith(messagePrefix, StringComparison.Ordinal));
    }

    private const string SignedToken = "SIGNED-TOKEN-7f3a9c";

    [Fact]
    public async Task FetchPdfAttachments_NonPdfLinks_LogHostAndLowercasedTypeButNeverTheQueryString()
    {
        var logger = new CapturingLogger();
        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Class photo", $"https://bucket.example.test/u/1/Photo.JPG?X-Amz-Signature={SignedToken}&X-Amz-Credential={SignedToken}"),
            new PortalLink("Marks", $"https://docs.example.test/files/Marks.XLSX?token={SignedToken}"),
        ]));

        Assert.Empty(documents);
        Assert.Empty(_http.Requests);

        var photo = logger.Single("MySchool: not reading attachment Class photo");
        Assert.Equal(LogLevel.Information, photo.Level);
        Assert.Equal("bucket.example.test", photo.State["Host"]);
        Assert.Equal(".jpg", photo.State["Type"]);
        Assert.Equal("MySchool: not reading attachment Class photo (bucket.example.test, type .jpg)", photo.Message);

        var sheet = logger.Single("MySchool: not reading attachment Marks");
        Assert.Equal("docs.example.test", sheet.State["Host"]);
        Assert.Equal(".xlsx", sheet.State["Type"]);

        // The signed S3 token must not leak through the rendered message or any structured property
        Assert.All(logger.Entries, e =>
        {
            Assert.DoesNotContain(SignedToken, e.Message);
            Assert.DoesNotContain(e.State.Values, v => v?.ToString()?.Contains(SignedToken) == true);
        });
    }

    [Fact]
    public async Task FetchPdfAttachments_NonPdfLinkWithoutExtension_LogsTypeNone()
    {
        var logger = new CapturingLogger();
        await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Video", $"https://video.example.test/watch?v={SignedToken}")]));

        var entry = logger.Single("MySchool: not reading attachment Video");
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("video.example.test", entry.State["Host"]);
        Assert.Equal("(none)", entry.State["Type"]);
        Assert.DoesNotContain(SignedToken, entry.Message);
    }

    [Fact]
    public async Task FetchPdfAttachments_NonAbsoluteLink_LogsRelativeHostAndUnknownType()
    {
        var logger = new CapturingLogger();
        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Odd link", "not a url at all.docx")]));

        Assert.Empty(documents);
        Assert.Empty(_http.Requests);
        var entry = logger.Single("MySchool: not reading attachment Odd link");
        Assert.Equal("(relative)", entry.State["Host"]);
        Assert.Equal("(unknown)", entry.State["Type"]);
    }

    [Fact]
    public async Task FetchPdfAttachments_PdfLinks_AreNotLoggedAsUnreadAttachments()
    {
        var logger = new CapturingLogger();
        _http.RouteResponder("GET /files/notes.pdf", _ => Pdf([1, 2]));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Notes").Returns("text");

        await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Notes", "https://bucket.example.test/files/notes.pdf")]));

        Assert.DoesNotContain(logger.Entries, e => e.Message.StartsWith("MySchool: not reading attachment", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("no extractable text", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    public async Task FetchPdfAttachments_PdfWithNoExtractableText_IsStillReturnedAndLogged(string extracted)
    {
        var logger = new CapturingLogger();
        var bytes = new byte[] { 7, 7, 7, 7, 7 };
        _http.RouteResponder("GET /files/scan.pdf", _ => Pdf(bytes));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Scanned sheet").Returns(extracted);

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Scanned sheet", "https://bucket.example.test/files/scan.pdf")]));

        var doc = Assert.Single(documents);
        Assert.Equal("Scanned sheet", doc.Title);
        Assert.Equal(extracted, doc.ExtractedText);
        var entry = logger.Single("MySchool: PDF Scanned sheet has no extractable text");
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal(5, entry.State["Bytes"]);
        Assert.Equal("PDF", entry.State["Kind"]);
        Assert.Equal("MySchool: PDF Scanned sheet has no extractable text (5 bytes)", entry.Message);
    }

    [Fact]
    public async Task FetchPdfAttachments_TriesAtMostFivePdfLinks()
    {
        // Five broken links exhaust the tries — a sixth, good one is never fetched
        _http.RouteResponder("GET /files/broken", _ => Html("gone", HttpStatusCode.NotFound));
        _http.RouteResponder("GET /files/good.pdf", _ => Pdf([1]));
        var links = Enumerable.Range(1, 5)
            .Select(i => new PortalLink($"Broken {i}", $"https://bucket.example.test/files/broken{i}.pdf"))
            .Append(new PortalLink("Good", "https://bucket.example.test/files/good.pdf"))
            .ToList();

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body", links));

        Assert.Empty(documents);
        Assert.Equal(5, _http.Requests.Count);
        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("good.pdf"));
        _pdf.DidNotReceiveWithAnyArgs().ExtractText(default!, default!);
    }

    [Fact]
    public async Task FetchPdfAttachments_CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        _http.RouteResponder("GET /files/first.pdf", _ =>
        {
            cts.Cancel(); // the run's deadline passes mid-download
            return Pdf([1]);
        });
        _http.RouteResponder("GET /files/second.pdf", _ => Pdf([2]));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().FetchPdfAttachmentsAsync(
            new PortalEntryContent("body",
            [
                new PortalLink("First", "https://bucket.example.test/files/first.pdf"),
                new PortalLink("Second", "https://bucket.example.test/files/second.pdf"),
            ]), cts.Token));

        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("second.pdf"));
    }

    [Fact]
    public async Task FetchPdfAttachments_PerRequestTimeoutWithoutCallerCancellation_IsSwallowed()
    {
        // An HttpClient timeout surfaces as TaskCanceledException, but the caller's token
        // isn't cancelled — that's one slow attachment, not the end of the run
        _http.RouteResponder("GET /files/slow.pdf", _ => throw new TaskCanceledException("request timed out"));
        _http.RouteResponder("GET /files/fast.pdf", _ => Pdf([2]));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Fast").Returns("fast text");

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Slow", "https://bucket.example.test/files/slow.pdf"),
            new PortalLink("Fast", "https://bucket.example.test/files/fast.pdf"),
        ]), new CancellationTokenSource().Token);

        Assert.Equal(["Fast"], documents.Select(d => d.Title));
    }

    // ---------- office-document attachments ----------

    private static readonly byte[] LiteracyOdt = OfficeDocs.Odt(
        "<text:h>Literacy Purple</text:h><text:p>Read pages<text:s text:c=\"2\"/>10-12</text:p>");

    [Fact]
    public async Task FetchPdfAttachments_OdtLink_IsDownloadedAndItsTextExtracted()
    {
        var logger = new CapturingLogger();
        _http.RouteResponder("GET /files/Literacy.ODT", _ => Pdf(LiteracyOdt));
        const string url = "https://bucket.example.test/files/Literacy.ODT?X-Amz-Signature=abc";

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Literacy Purple 14/12", url)]));

        var doc = Assert.Single(documents);
        Assert.Equal("Literacy Purple 14/12", doc.Title);
        Assert.Equal(url, doc.Url);
        Assert.Equal(LinkedDocumentSource.BodyLink, doc.Source);
        Assert.Equal("Literacy Purple\nRead pages  10-12", doc.ExtractedText);
        // Office files never go through the PDF extractor, and aren't logged as unread
        _pdf.DidNotReceiveWithAnyArgs().ExtractText(default!, default!);
        Assert.DoesNotContain(logger.Entries, e => e.Message.StartsWith("MySchool: not reading attachment", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("no extractable text", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".docx")]
    [InlineData(".pptx")]
    [InlineData(".odp")]
    public async Task FetchPdfAttachments_OtherOfficeTypes_AreDownloadedAndExtractedByExtension(string extension)
    {
        var bytes = extension switch
        {
            ".docx" => OfficeDocs.Docx("<w:p><w:r><w:t>Worksheet text</w:t></w:r></w:p>"),
            ".pptx" => OfficeDocs.Zip(("ppt/slides/slide1.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Worksheet text</a:t></a:r></a:p>"))),
            _ => OfficeDocs.Odp("<draw:page><draw:frame><draw:text-box><text:p>Worksheet text</text:p></draw:text-box></draw:frame></draw:page>"),
        };
        _http.RouteResponder("GET /files/sheet", _ => Pdf(bytes));

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Worksheet", $"https://bucket.example.test/files/sheet{extension}?token=t")]));

        Assert.Equal("Worksheet text", Assert.Single(documents).ExtractedText);
    }

    [Fact]
    public async Task FetchPdfAttachments_MixedPdfOdtAndJpg_ReadsTheDocumentsAndLogsTheImage()
    {
        var logger = new CapturingLogger();
        var pdfBytes = new byte[] { 1, 2, 3 };
        _http.RouteResponder("GET /files/plan.pdf", _ => Pdf(pdfBytes));
        _http.RouteResponder("GET /files/literacy.odt", _ => Pdf(LiteracyOdt));
        _pdf.ExtractText(Arg.Any<byte[]>(), "Weekly plan").Returns("plan text");

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Weekly plan", "https://bucket.example.test/files/plan.pdf"),
            new PortalLink("Literacy", "https://bucket.example.test/files/literacy.odt"),
            new PortalLink("Class photo", "https://bucket.example.test/files/photo.jpg"),
        ]));

        Assert.Equal(["Weekly plan", "Literacy"], documents.Select(d => d.Title));
        Assert.Equal(["plan text", "Literacy Purple\nRead pages  10-12"], documents.Select(d => d.ExtractedText));
        _pdf.Received(1).ExtractText(Arg.Is<byte[]>(b => b.SequenceEqual(pdfBytes)), "Weekly plan");
        _pdf.DidNotReceive().ExtractText(Arg.Any<byte[]>(), "Literacy");
        Assert.Equal(2, _http.Requests.Count);
        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("photo.jpg"));
        var photo = logger.Single("MySchool: not reading attachment Class photo");
        Assert.Equal(".jpg", photo.State["Type"]);
        Assert.DoesNotContain(logger.Entries, e => e.Message.StartsWith("MySchool: not reading attachment Literacy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FetchPdfAttachments_ThreeDocumentCap_CountsOfficeFilesAlongsidePdfs()
    {
        _http.RouteResponder("GET /files/a.pdf", _ => Pdf([1]));
        _http.RouteResponder("GET /files/", _ => Pdf(LiteracyOdt));
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns("pdf text");
        var links = new List<PortalLink>
        {
            new("Odt 1", "https://bucket.example.test/files/one.odt"),
            new("Pdf A", "https://bucket.example.test/files/a.pdf"),
            new("Odt 2", "https://bucket.example.test/files/two.odt"),
            new("Odt 3", "https://bucket.example.test/files/three.odt"),
        };

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body", links));

        Assert.Equal(["Odt 1", "Pdf A", "Odt 2"], documents.Select(d => d.Title));
        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("three.odt"));
    }

    [Fact]
    public async Task FetchPdfAttachments_FiveAttemptCap_CountsOfficeFilesToo()
    {
        // Five broken office links exhaust the tries — a sixth, good PDF is never fetched
        _http.RouteResponder("GET /files/broken", _ => Html("gone", HttpStatusCode.NotFound));
        _http.RouteResponder("GET /files/good.pdf", _ => Pdf([1]));
        var links = Enumerable.Range(1, 5)
            .Select(i => new PortalLink($"Broken {i}", $"https://bucket.example.test/files/broken{i}{(i % 2 == 0 ? ".docx" : ".odt")}"))
            .Append(new PortalLink("Good", "https://bucket.example.test/files/good.pdf"))
            .ToList();

        var documents = await CreateService().FetchPdfAttachmentsAsync(new PortalEntryContent("body", links));

        Assert.Empty(documents);
        Assert.Equal(5, _http.Requests.Count);
        Assert.DoesNotContain(_http.Requests, r => r.Path.EndsWith("good.pdf"));
    }

    [Fact]
    public async Task FetchPdfAttachments_OversizedOfficeFile_IsSkippedAndLoggedAsAttachment()
    {
        var logger = new CapturingLogger();
        _http.RouteResponder("GET /files/huge.odt", _ => Pdf(LiteracyOdt, declaredLength: 11L * 1024 * 1024));

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Huge notes", "https://bucket.example.test/files/huge.odt")]));

        Assert.Empty(documents);
        Assert.Equal("MySchool: skipping oversized attachment Huge notes", logger.Single("MySchool: skipping oversized").Message);
    }

    [Fact]
    public async Task FetchPdfAttachments_FailedOfficeDownload_IsSwallowedAndLoggedAsAttachment()
    {
        var logger = new CapturingLogger();
        _http.RouteResponder("GET /files/missing.docx", _ => Html("gone", HttpStatusCode.NotFound));
        _http.RouteResponder("GET /files/ok.odt", _ => Pdf(LiteracyOdt));

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
        [
            new PortalLink("Missing", "https://bucket.example.test/files/missing.docx"),
            new PortalLink("Ok", "https://bucket.example.test/files/ok.odt"),
        ]));

        Assert.Equal(["Ok"], documents.Select(d => d.Title));
        var failure = logger.Single("MySchool: couldn't read attachment Missing");
        Assert.Equal(LogLevel.Warning, failure.Level);
    }

    [Fact]
    public async Task FetchPdfAttachments_OdtWithNoText_IsReturnedAndLoggedAsDocument()
    {
        var logger = new CapturingLogger();
        var bytes = OfficeDocs.Odt("<text:p/><text:p>  </text:p>");
        _http.RouteResponder("GET /files/blank.odt", _ => Pdf(bytes));

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Blank notes", "https://bucket.example.test/files/blank.odt")]));

        var doc = Assert.Single(documents);
        Assert.Equal(string.Empty, doc.ExtractedText);
        var entry = logger.Single("MySchool: document Blank notes has no extractable text");
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("document", entry.State["Kind"]);
        Assert.Equal(bytes.Length, entry.State["Bytes"]);
        Assert.Equal($"MySchool: document Blank notes has no extractable text ({bytes.Length} bytes)", entry.Message);
        _pdf.DidNotReceiveWithAnyArgs().ExtractText(default!, default!);
    }

    [Fact]
    public async Task FetchPdfAttachments_CorruptOdt_IsReturnedEmptyAndLoggedAsDocument()
    {
        var logger = new CapturingLogger();
        _http.RouteResponder("GET /files/broken.odt", _ => Pdf(Encoding.ASCII.GetBytes("not a zip")));

        var documents = await CreateService(logger: logger).FetchPdfAttachmentsAsync(new PortalEntryContent("body",
            [new PortalLink("Broken notes", "https://bucket.example.test/files/broken.odt")]));

        Assert.Equal(string.Empty, Assert.Single(documents).ExtractedText);
        Assert.Equal("document", logger.Single("MySchool: document Broken notes has no extractable text").State["Kind"]);
    }

    [Fact]
    public async Task FetchEntries_PassesTheCallersTokenToEveryRequest()
    {
        using var cts = new CancellationTokenSource();
        // The deadline passes while the login page is being served
        _http.RouteResponder("GET /login", _ =>
        {
            cts.Cancel();
            return Html(LoginPage);
        });
        _http.RouteResponder("POST /login_check", req => Landed(req, "ok", "/home"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().FetchEntriesAsync(cts.Token));

        // The sign-in POST and everything after it saw the cancelled token and never went out
        Assert.Equal(["/login"], _http.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task FetchContent_PassesTheCallersTokenToEveryRequest()
    {
        using var cts = new CancellationTokenSource();
        _http.RouteResponder("GET /content/course/course_diary.php", _ =>
        {
            cts.Cancel(); // the deadline passes during the year-id lookup
            return Html("<script>var selected_year_id = 42;</script>");
        });
        var entry = new PortalEntry("101", new PortalCourse("8001", "Diary Year 2 Roses"), "14/12/2026", "8");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService().FetchContentAsync(new PortalSnapshot(StudentId, [entry]), entry, cts.Token));

        // The content POST never went out
        Assert.Equal(["/content/course/course_diary.php"], _http.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task FetchEntries_AlreadyCancelledToken_SendsNothing()
    {
        RouteHappyPortal();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().FetchEntriesAsync(new CancellationToken(canceled: true)));

        Assert.Empty(_http.Requests);
    }

    // ---------- disposal ----------

    [Fact]
    public async Task Dispose_ReleasesTheSessionSoItCannotBeReused()
    {
        RouteHappyPortal();
        var service = CreateService();
        await service.FetchEntriesAsync();

        service.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.FetchEntriesAsync());
    }

    [Fact]
    public void Dispose_BeforeAnyRequest_IsHarmlessAndIdempotent()
    {
        var created = false;
        var service = CreateService();
        service.HandlerFactory = () => { created = true; return _http; };

        service.Dispose();
        service.Dispose();

        Assert.False(created); // disposing never spins up a session just to tear it down
    }

    // ---------- course URL ----------

    [Fact]
    public void CourseUrl_PointsAtTheCourseDiaryPageForTheStudent()
    {
        var url = CreateService().CourseUrl(new PortalSnapshot("42 42", []), new PortalCourse("8001", "Diary"));

        Assert.Equal("https://portal.example.test/content/course/course_diary.php?course_id=8001&student_id=42%2042", url);
    }

    // ---------- never mark read ----------

    [Fact]
    public async Task PostAsync_RefusesTheMarkAsReadActionWithoutTouchingTheNetwork()
    {
        var service = CreateService();
        var postAsync = typeof(MySchoolPortalService).GetMethod("PostAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        foreach (var action in new[] { "Course_Resource_Student::AJAX_U_SetReadStatus", "course_resource_student::ajax_u_setreadstatus" })
        {
            var task = (Task<string>)postAsync.Invoke(service, [action, new Dictionary<string, string> { ["course_resource_id"] = "101" }, CancellationToken.None])!;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
            Assert.Contains("never marks", ex.Message);
        }

        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task FullFlow_NeverRequestsSetReadStatus()
    {
        RouteHappyPortal(contentHtml: """<p>See attached</p><a href="/files/sheet.pdf">Sheet</a>""");
        _http.RouteResponder("GET /files/sheet.pdf", _ => Pdf([5]));
        _pdf.ExtractText(Arg.Any<byte[]>(), Arg.Any<string>()).Returns("sheet text");
        var service = CreateService();

        var snapshot = await service.FetchEntriesAsync();
        foreach (var entry in snapshot.Entries)
        {
            var content = await service.FetchContentAsync(snapshot, entry);
            var docs = await service.FetchPdfAttachmentsAsync(content);
            Assert.Single(docs);
        }

        Assert.NotEmpty(_http.Requests);
        AssertNeverMarkedRead();
    }
}
