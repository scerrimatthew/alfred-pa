using System.Net;
using System.Text.RegularExpressions;
using Alfred.Functions.Configuration;
using Alfred.Functions.Models;
using Alfred.Functions.Services.Pdf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alfred.Functions.Services.Portal;

// Talks to the portal the way its own pages do (no public API exists):
//   POST /login_check                                   — email/password form sign-in
//   GET  /content/course_diary/course_diary_for_parents — course list (#course_id select)
//                                                         + student (_switch_student select)
//   POST /data/common_handler.php?action=Course_Resource::AJAX_U_BuildCourseDiaryTable
//                                                       — a course's entries (HTML rows)
//   GET  /content/course/course_diary.php               — selected_year_id for content calls
//   POST /data/common_handler.php?action=Course_Resource::AJAX_U_GetCourseContent
//                                                       — one entry's body (HTML)
// It must NEVER call Course_Resource_Student::AJAX_U_SetReadStatus: that is the portal's
// "Mark as read", and Matthew's unread counts are his to clear.
public partial class MySchoolPortalService : IMySchoolPortalService
{
    private const int MaxPdfAttachments = 3;
    // Broken links don't use up the 3 slots, but each try costs a request — cap the tries too
    private const int MaxPdfAttempts = 5;
    private const long MaxPdfBytes = 10 * 1024 * 1024;

    private readonly MySchoolOptions _options;
    private readonly IPdfExtractorService _pdfExtractor;
    private readonly ILogger<MySchoolPortalService> _logger;
    private HttpClient? _http;
    private string? _yearId;

    // Test seam: swap the network for a fake handler
    internal Func<HttpMessageHandler>? HandlerFactory { get; set; }

    public MySchoolPortalService(IOptions<MySchoolOptions> options, IPdfExtractorService pdfExtractor, ILogger<MySchoolPortalService> logger)
    {
        _options = options.Value;
        _pdfExtractor = pdfExtractor;
        _logger = logger;
    }

    private string BaseUrl => _options.BaseUrl.TrimEnd('/');

    private HttpClient Http => _http ??= CreateClient();

    private HttpClient CreateClient()
    {
        var client = new HttpClient(
            HandlerFactory?.Invoke() ?? new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = true },
            disposeHandler: true)
        {
            // Short per request — the caller's deadline token bounds the run as a whole
            Timeout = TimeSpan.FromSeconds(20),
        };
        // Look like the browser the portal was built for: its signed-in pages answer a
        // header-less client with a 500
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-GB,en;q=0.9");
        return client;
    }

    internal const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // EnsureSuccessStatusCode, but naming the page — "500 on /login_check → /dashboard"
    // says where the portal broke, a bare "500 (Internal Server Error)" doesn't
    private static void EnsureSuccess(HttpResponseMessage response, string requested)
    {
        if (response.IsSuccessStatusCode) return;
        // Only the page and, for AJAX calls, the action — never the query's ids
        var requestedPath = requested.Split('?')[0];
        var action = System.Text.RegularExpressions.Regex.Match(requested, @"[?&]action=([^&]*)");
        var requestedLabel = action.Success ? $"{requestedPath}?action={action.Groups[1].Value}" : requestedPath;
        var landed = response.RequestMessage?.RequestUri?.AbsolutePath;
        var where = landed is not null && landed != requestedPath ? $"{requestedLabel} → {landed}" : requestedLabel;
        throw new HttpRequestException(
            $"MySchool returned {(int)response.StatusCode} ({response.ReasonPhrase}) for {where}",
            inner: null, response.StatusCode);
    }

    public async Task<PortalSnapshot> FetchEntriesAsync(CancellationToken cancellationToken = default)
    {
        await SignInAsync(cancellationToken);

        var diaryPage = await GetStringAsync("/content/course_diary/course_diary_for_parents.php", cancellationToken);
        var studentId = ParseStudentId(diaryPage)
            ?? throw new InvalidOperationException("MySchool: couldn't find the student on the course diary page — has the portal layout changed?");
        var courses = ParseCourses(diaryPage);
        if (courses.Count == 0)
            throw new InvalidOperationException("MySchool: no courses found on the course diary page — has the portal layout changed?");

        var entries = new List<PortalEntry>();
        foreach (var course in courses)
        {
            var table = await PostAsync("Course_Resource::AJAX_U_BuildCourseDiaryTable", new()
            {
                ["course_id"] = course.Id,
                ["student_id"] = studentId,
                ["read_only"] = "1",
            }, cancellationToken);
            // A table that's really the login page (session dropped mid-run) would read as
            // "no entries" and skew the baseline and bookkeeping — fail the run instead
            if (table.Contains("login_form", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"MySchool: the session expired while reading the {course.Name} diary");
            entries.AddRange(ParseEntries(table, course));
        }

        _logger.LogInformation("MySchool: {Entries} entries across {Courses} courses", entries.Count, courses.Count);
        return new PortalSnapshot(studentId, entries);
    }

    public async Task<PortalEntryContent> FetchContentAsync(PortalSnapshot snapshot, PortalEntry entry, CancellationToken cancellationToken = default)
    {
        // The content call wants the school year id the course page declares; it's the
        // same for every course in a year, so one lookup per session does
        if (_yearId is null)
        {
            var coursePage = await GetStringAsync(CoursePath(snapshot, entry.Course), cancellationToken);
            _yearId = YearIdRegex().Match(coursePage) is { Success: true } m
                ? m.Groups[1].Value
                : throw new InvalidOperationException("MySchool: couldn't find selected_year_id on the course page — has the portal layout changed?");
        }

        var html = await PostAsync("Course_Resource::AJAX_U_GetCourseContent", new()
        {
            ["course_resource_id"] = entry.ResourceId,
            ["student_id"] = snapshot.StudentId,
            ["courseResourceCondition"] = entry.Condition,
            ["selected_year_id"] = _yearId,
        }, cancellationToken);
        return ParseContent(html, BaseUrl);
    }

    public async Task<List<LinkedDocument>> FetchPdfAttachmentsAsync(PortalEntryContent content, CancellationToken cancellationToken = default)
    {
        var documents = new List<LinkedDocument>();

        // PDFs and office documents (.odt — the daily Literacy notes — .odp, .docx, .pptx) are
        // read; record what else an entry links to (host + file type only — the query string
        // carries signed S3 tokens) so unread attachment kinds show up in the logs
        foreach (var link in content.Links.Where(l => !IsReadable(l.Url)))
        {
            var (host, type) = Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
                ? (uri.Host, Path.GetExtension(uri.AbsolutePath) is { Length: > 0 } ext ? ext.ToLowerInvariant() : "(none)")
                : ("(relative)", "(unknown)");
            _logger.LogInformation("MySchool: not reading attachment {Title} ({Host}, type {Type})", link.Text, host, type);
        }

        foreach (var link in content.Links.Where(l => IsReadable(l.Url)).Take(MaxPdfAttempts))
        {
            // The cap counts PDFs actually read, so a broken link doesn't use up a slot
            if (documents.Count >= MaxPdfAttachments) break;

            try
            {
                using var response = await Http.GetAsync(link.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxPdfBytes)
                {
                    _logger.LogInformation("MySchool: skipping oversized attachment {Title}", link.Text);
                    continue;
                }

                // Read at most the cap even when the server sends no Content-Length
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxPdfBytes) break;
                }
                if (buffer.Length > MaxPdfBytes)
                {
                    _logger.LogInformation("MySchool: skipping oversized attachment {Title}", link.Text);
                    continue;
                }

                var bytes = buffer.ToArray();
                var isPdf = IsPdf(link.Url);
                var text = isPdf
                    ? _pdfExtractor.ExtractText(bytes, link.Text)
                    : OfficeDocumentTextExtractor.ExtractText(bytes, FileExtension(link.Url));
                if (string.IsNullOrWhiteSpace(text))
                {
                    // A PDF without a text layer is likely a scanned page; an office file that
                    // yields nothing is damaged or image-only
                    _logger.LogInformation("MySchool: {Kind} {Title} has no extractable text ({Bytes} bytes)",
                        isPdf ? "PDF" : "document", link.Text, bytes.Length);
                }
                documents.Add(new LinkedDocument
                {
                    Title = link.Text,
                    Url = link.Url,
                    Source = LinkedDocumentSource.BodyLink,
                    ExtractedText = text,
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // An unreadable attachment shouldn't lose the entry itself
                _logger.LogWarning(ex, "MySchool: couldn't read attachment {Title}", link.Text);
            }
        }
        return documents;
    }

    public string CourseUrl(PortalSnapshot snapshot, PortalCourse course) => BaseUrl + CoursePath(snapshot, course);

    public void Dispose()
    {
        _http?.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string CoursePath(PortalSnapshot snapshot, PortalCourse course) =>
        $"/content/course/course_diary.php?course_id={Uri.EscapeDataString(course.Id)}&student_id={Uri.EscapeDataString(snapshot.StudentId)}";

    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        // The login page sets the session cookie; carry any hidden form fields it adds
        var loginPage = await GetStringAsync("/login", cancellationToken);
        var form = new Dictionary<string, string>();
        foreach (Match input in HiddenInputRegex().Matches(LoginFormRegex().Match(loginPage).Value))
        {
            var name = AttrRegex("name").Match(input.Value);
            if (name.Success)
                form[WebUtility.HtmlDecode(name.Groups[1].Value)] = WebUtility.HtmlDecode(AttrRegex("value").Match(input.Value).Groups[1].Value);
        }
        form["login[user_email]"] = _options.Email;
        form["login[user_password]"] = _options.Password;

        using var response = await Http.PostAsync($"{BaseUrl}/login_check", new FormUrlEncodedContent(form), cancellationToken);
        // A server error is the portal's problem, not a bad password — don't blame the credentials
        EnsureSuccess(response, "/login_check");
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        // A wrong password redirects to /auth/login (the login form plus an "invalid" note)
        var landedPath = response.RequestMessage?.RequestUri?.AbsolutePath.TrimEnd('/') ?? "";
        var landedOnLogin = landedPath.EndsWith("/login", StringComparison.OrdinalIgnoreCase);
        if (landedOnLogin || body.Contains("id=\"login_form\""))
            throw new PortalSignInException("MySchool sign-in failed — check the MySchool__Email / MySchool__Password app settings.");

        _logger.LogInformation("MySchool: signed in");
    }

    private async Task<string> GetStringAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(BaseUrl + path, cancellationToken);
        EnsureSuccess(response, path);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<string> PostAsync(string action, Dictionary<string, string> data, CancellationToken cancellationToken = default)
    {
        if (action.Contains("SetReadStatus", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Alfred never marks portal entries as read.");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/data/common_handler.php?action={action}")
        {
            Content = new FormUrlEncodedContent(data),
        };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        // The browser makes these calls from the diary page
        request.Headers.TryAddWithoutValidation("Referer", $"{BaseUrl}/content/course_diary/course_diary_for_parents.php");
        using var response = await Http.SendAsync(request, cancellationToken);
        EnsureSuccess(response, $"/data/common_handler.php?action={action}");
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    // ---------- parsing (internal for tests) ----------

    internal static string? ParseStudentId(string html)
    {
        var select = SwitchStudentRegex().Match(html);
        if (!select.Success) return null;
        var options = OptionRegex().Matches(select.Groups[1].Value).ToList();
        var chosen = options.FirstOrDefault(o => o.Value.Contains("selected", StringComparison.OrdinalIgnoreCase)) ?? options.FirstOrDefault();
        return chosen?.Groups["value"].Value;
    }

    internal static List<PortalCourse> ParseCourses(string html)
    {
        var select = CourseSelectRegex().Match(html);
        if (!select.Success) return [];
        return OptionRegex().Matches(select.Groups[1].Value)
            .Select(o => new PortalCourse(o.Groups["value"].Value, CleanText(o.Groups["label"].Value)))
            .Where(c => c.Id != "0" && c.Id.Length > 0)
            .ToList();
    }

    internal static List<PortalEntry> ParseEntries(string html, PortalCourse course)
    {
        var entries = new List<PortalEntry>();
        // Each entry is a <div class="row course_resource" id="resource_N"> row
        var starts = ResourceRowRegex().Matches(html).Select(m => m.Index).ToList();
        for (var i = 0; i < starts.Count; i++)
        {
            var block = html[starts[i]..(i + 1 < starts.Count ? starts[i + 1] : html.Length)];
            var view = ViewCallRegex().Match(block);
            if (!view.Success) continue;

            // Title: the row's text minus the icon ligature and the View button
            var text = CleanText(block);
            text = Regex.Replace(text, @"^\s*local_library\s*", "");
            text = Regex.Replace(text, @"\s*View\s*$", "");
            entries.Add(new PortalEntry(view.Groups[1].Value, course, text.Trim(), view.Groups[2].Value));
        }
        return entries;
    }

    internal static PortalEntryContent ParseContent(string html, string baseUrl)
    {
        var links = LinkRegex().Matches(html)
            .Select(m => new PortalLink(CleanText(m.Groups[2].Value), ResolveUrl(WebUtility.HtmlDecode(m.Groups[1].Value), baseUrl)))
            .Where(l => l.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(l => l.Url)
            .ToList();
        return new PortalEntryContent(HtmlToText(html), links);
    }

    // Title dates are written "14/12/2026", "30-11-2026", "HW 21/10/2026" …
    internal static DateTime? ParseTitleDate(string title)
    {
        var m = TitleDateRegex().Match(title);
        if (!m.Success) return null;
        try
        {
            var year = int.Parse(m.Groups[3].Value);
            if (year < 100) year += 2000; // "14/12/26"
            return new DateTime(year, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[1].Value));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static string HtmlToText(string html)
    {
        var text = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<br\s*/?>|</p>|</div>|</li>|</h\d>|</tr>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<li[^>]*>", "\n• ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", "");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t ]+", " ");
        text = Regex.Replace(text, @"\s*\n\s*", "\n");
        return text.Trim();
    }

    private static string CleanText(string html)
    {
        var withoutCode = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(withoutCode, "<[^>]+>", " ")), @"\s+", " ").Trim();
    }

    private static string ResolveUrl(string href, string baseUrl) =>
        Uri.TryCreate(new Uri(baseUrl + "/"), href, out var uri) ? uri.ToString() : href;

    private static bool IsReadable(string url) =>
        IsPdf(url) || OfficeDocumentTextExtractor.IsSupported(FileExtension(url));

    private static string FileExtension(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetExtension(uri.AbsolutePath) : string.Empty;

    private static bool IsPdf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    private static Regex AttrRegex(string name) =>
        new($@"(?<![\w-]){name}\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"<form[^>]*id=[""']login_form[""'].*?</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LoginFormRegex();

    [GeneratedRegex(@"<input[^>]*type=[""']hidden[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInputRegex();

    [GeneratedRegex(@"<select[^>]*name=[""']_switch_student[""'][^>]*>(.*?)</select>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SwitchStudentRegex();

    [GeneratedRegex(@"<select[^>]*id=[""']course_id[""'][^>]*>(.*?)</select>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CourseSelectRegex();

    [GeneratedRegex(@"<option[^>]*value=[""'](?<value>[^""']*)[""'][^>]*>(?<label>.*?)</option>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex OptionRegex();

    [GeneratedRegex(@"<div[^>]*class=[""'][^""']*\bcourse_resource\b[^""']*[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ResourceRowRegex();

    [GeneratedRegex(@"viewCourseResource\(\s*(\d+)\s*,\s*'[^']*'\s*,\s*(\d+)\s*\)")]
    private static partial Regex ViewCallRegex();

    [GeneratedRegex(@"selected_year_id\s*=\s*(\d+)")]
    private static partial Regex YearIdRegex();

    [GeneratedRegex(@"<a[^>]*href=[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})[/\-.](\d{1,2})[/\-.](\d{4}|\d{2})(?!\d)")]
    private static partial Regex TitleDateRegex();
}
