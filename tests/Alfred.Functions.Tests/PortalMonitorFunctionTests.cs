using Alfred.Functions.Configuration;
using Alfred.Functions.Functions;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.Portal;
using Alfred.Functions.Services.State;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

public class PortalMonitorFunctionTests
{
    private readonly IMySchoolPortalService _portal = Substitute.For<IMySchoolPortalService>();
    private readonly ISummarizerService _summarizer = Substitute.For<ISummarizerService>();
    private readonly ICalendarService _calendar = Substitute.For<ICalendarService>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly IStateService _state = Substitute.For<IStateService>();

    private static readonly PortalCourse Diary = new("8001", "Diary Year 2 Roses");
    private const string CourseUrl = "https://portal.example.test/content/course/course_diary.php?course_id=8001&student_id=4242";

    // Monday 14 Dec 2026, 10:20 UTC = 11:20 Malta (CET, +01:00)
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 20, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset PingHour = new(2026, 12, 14, 7, 20, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BaselineAt = new(2026, 11, 1, 9, 20, 0, TimeSpan.Zero);

    // Ids up to 1000 were on the portal when the monitor first read it (backlog); above are new
    private const long BaselineMax = 1000;

    // Default: an established monitor — baseline set, "connected" note already sent
    private PortalStateEntity? _portalState = new() { BaselineAt = BaselineAt, BaselineMaxResourceId = BaselineMax, ConnectedNotifiedAt = BaselineAt };
    private readonly List<SchoolEmail> _summarized = [];
    private readonly List<PortalStateEntity> _saves = [];

    public PortalMonitorFunctionTests()
    {
        _state.GetPortalStateAsync().Returns(_ => _portalState);
        // The function mutates and re-saves one object, so snapshot each save
        _state.When(s => s.SavePortalStateAsync(Arg.Any<PortalStateEntity>())).Do(ci =>
        {
            var s = ci.Arg<PortalStateEntity>();
            _saves.Add(new PortalStateEntity
            {
                BaselineAt = s.BaselineAt,
                BaselineMaxResourceId = s.BaselineMaxResourceId,
                FailureCounts = s.FailureCounts,
                GaveUpIds = s.GaveUpIds,
                AlertedIds = s.AlertedIds,
                SignInFailedAt = s.SignInFailedAt,
                ConnectedNotifiedAt = s.ConnectedNotifiedAt,
                SetupFailurePingedAt = s.SetupFailurePingedAt,
            });
        });

        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Any<PortalEntry>(), Arg.Any<CancellationToken>())
            .Returns(ci => new PortalEntryContent($"body of {ci.ArgAt<PortalEntry>(1).ResourceId}", []));
        _portal.FetchPdfAttachmentsAsync(Arg.Any<PortalEntryContent>(), Arg.Any<CancellationToken>()).Returns(new List<LinkedDocument>());
        _portal.CourseUrl(Arg.Any<PortalSnapshot>(), Arg.Any<PortalCourse>()).Returns(CourseUrl);
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest());
        _summarizer.When(s => s.SummarizeEmailAsync(Arg.Any<SchoolEmail>()))
            .Do(ci => _summarized.Add(ci.Arg<SchoolEmail>()));
    }

    private static PortalEntry Entry(string id, string title, PortalCourse? course = null) =>
        new(id, course ?? Diary, title, "8");

    private PortalSnapshot GivenEntries(params PortalEntry[] entries)
    {
        var snapshot = new PortalSnapshot("4242", entries.ToList());
        _portal.FetchEntriesAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return snapshot;
    }

    private void GivenFetchThrows(Exception ex) =>
        _portal.FetchEntriesAsync(Arg.Any<CancellationToken>()).Throws(ex);

    private PortalMonitorFunction CreateFunction(
        DateTimeOffset? now = null,
        Action<MySchoolOptions>? mutate = null,
        Action<AlfredOptions>? alfred = null,
        Func<TimeSpan>? elapsed = null)
    {
        var options = new MySchoolOptions { Email = "parent@example.test", Password = "secret" };
        mutate?.Invoke(options);
        var function = new PortalMonitorFunction(
            _portal, _summarizer, _calendar, _notifications, _state,
            Options(alfred), Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<PortalMonitorFunction>.Instance)
        {
            UtcNow = () => now ?? Now,
        };
        if (elapsed is not null)
            function.Elapsed = elapsed;
        return function;
    }

    private static Task Run(PortalMonitorFunction function) => function.Run(new TimerInfo());

    private Task ReceivedMarkProcessed(string key, DateTimeOffset processedAt) =>
        _state.Received(1).MarkEmailProcessedAsync(
            key, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            null, Arg.Is<DateTimeOffset?>(t => t == processedAt && t!.Value.Offset == processedAt.Offset));

    private Task DidNotMarkProcessed(string key) =>
        _state.DidNotReceive().MarkEmailProcessedAsync(
            key, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<DateTimeOffset?>());

    // GaveUpIds entry given up `daysAgo` before Now, in the stored "id@UTC" format
    private static string GaveUp(string id, double daysAgo = 1) =>
        $"{id}@{Now.AddDays(-daysAgo).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)}";

    // First read still to come, but the one-time "connected" note is out of the way
    private static PortalStateEntity NoBaselineYet() => new() { ConnectedNotifiedAt = BaselineAt };

    private static DateTimeOffset MaltaThreePm(int year, int month, int day, int offsetHours = 1) =>
        new(year, month, day, 15, 0, 0, TimeSpan.FromHours(offsetHours));

    // ---------- gating ----------

    [Theory]
    [InlineData("", "secret")]
    [InlineData("parent@example.test", "")]
    [InlineData("  ", "  ")]
    public async Task NotConfigured_DoesNothing(string email, string password)
    {
        await Run(CreateFunction(mutate: o => { o.Email = email; o.Password = password; }));

        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
        await _state.DidNotReceive().GetPortalStateAsync();
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task SummerBreak_DoesNothing()
    {
        GivenEntries(Entry("1001", "1/8/2026"));

        await Run(CreateFunction(
            now: new DateTimeOffset(2026, 8, 3, 9, 20, 0, TimeSpan.Zero),
            alfred: o => { o.SummerBreakStart = "07-01"; o.SummerBreakEnd = "09-20"; }));

        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
    }

    [Fact]
    public async Task SummerBreakUsesMaltaDate_RunsOnTheMorningAfterTheBreakEnds()
    {
        GivenEntries();

        // 22:30 UTC on 20 Sep is already 00:30 on 21 Sep in Malta — the break is over
        await Run(CreateFunction(
            now: new DateTimeOffset(2026, 9, 20, 22, 30, 0, TimeSpan.Zero),
            alfred: o => { o.SummerBreakStart = "07-01"; o.SummerBreakEnd = "09-20"; }));

        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
    }

    // ---------- sign-in failures ----------

    [Fact]
    public async Task FirstSignInFailure_RecordsItAndPingsStraightAway()
    {
        GivenFetchThrows(new PortalSignInException("MySchool sign-in failed — check the settings."));

        await Run(CreateFunction(now: Now));

        var saved = Assert.Single(_saves);
        Assert.Equal(Now, saved.SignInFailedAt);
        Assert.Equal(BaselineAt, saved.BaselineAt);
        await _notifications.Received(1).SendErrorAsync(
            "MySchool sign-in failed — check the settings. I'll retry once a day until it works.");
        await _summarizer.DidNotReceiveWithAnyArgs().SummarizeEmailAsync(default!);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(20)]
    public async Task AfterASignInFailure_RunsOutsideThePingHourDoNotTouchThePortal(int hour)
    {
        _portalState!.SignInFailedAt = Now.AddDays(-1);
        GivenEntries(Entry("1001", "14/12/2026"));

        await Run(CreateFunction(now: new DateTimeOffset(2026, 12, 14, hour, 20, 0, TimeSpan.Zero)));

        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task AfterASignInFailure_ThePingHourRetriesAndPingsAgainIfItStillFails()
    {
        _portalState!.SignInFailedAt = Now.AddDays(-1);
        GivenFetchThrows(new PortalSignInException("MySchool sign-in failed."));

        await Run(CreateFunction(now: PingHour));

        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
        Assert.Equal(PingHour, Assert.Single(_saves).SignInFailedAt);
        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.EndsWith("I'll retry once a day until it works.")));
    }

    [Fact]
    public async Task AfterASignInFailure_ASuccessfulRetryClearsTheFlagAndCarriesOn()
    {
        _portalState!.SignInFailedAt = Now.AddDays(-1);
        GivenEntries(Entry("1001", "14/12/2026"));

        await Run(CreateFunction(now: PingHour));

        Assert.Null(Assert.Single(_saves).SignInFailedAt);
        Assert.Equal(["portal-1001"], _summarized.Select(e => e.MessageId));
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task OtherFetchError_OutsideThePingHour_LogsOnly()
    {
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: Now));

        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        await _summarizer.DidNotReceiveWithAnyArgs().SummarizeEmailAsync(default!);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task OtherFetchError_AtThePingHour_PingsWithoutBlamingTheCredentials()
    {
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync("MySchool portal check failed: portal 502");
        Assert.Empty(_saves); // no sign-in back-off for a portal outage
    }

    // ---------- baseline ----------

    [Fact]
    public async Task FirstSuccessfulRead_SetsTheBaselineToTheHighestNumericId()
    {
        _portalState = NoBaselineYet();
        GivenEntries(Entry("17", "1/10/2026"), Entry("1203", "2/10/2026"), Entry("abc", "3/10/2026"), Entry("999", "4/10/2026"));

        await Run(CreateFunction());

        var first = _saves[0];
        Assert.Equal(Now, first.BaselineAt);
        Assert.Equal(1203, first.BaselineMaxResourceId);
        Assert.Single(_saves); // all four processed cleanly: one save at the end
    }

    [Fact]
    public async Task EmptyFirstRead_SetsNoBaselineSoTheNextNonEmptyReadDoes()
    {
        // A 0 baseline would make every old undated entry that shows up later look new
        _portalState = NoBaselineYet();
        GivenEntries();

        await Run(CreateFunction());

        Assert.Empty(_saves);
        Assert.Null(_portalState.BaselineAt);

        GivenEntries(Entry("40", "Show and tell schedule"), Entry("41", "1/10/2026"));
        var later = Now.AddHours(1);

        await Run(CreateFunction(now: later));

        var saved = Assert.Single(_saves);
        Assert.Equal(later, saved.BaselineAt);
        Assert.Equal(41, saved.BaselineMaxResourceId);
        // …so the undated entry already there is backlog: filed 8 days back, no alert
        await ReceivedMarkProcessed("portal-40", later - PortalMonitorFunction.UndatedBacklogAge);
    }

    [Fact]
    public async Task FirstSuccessfulRead_TreatsExistingUndatedEntriesAsQuietBacklog()
    {
        _portalState = NoBaselineYet();
        GivenEntries(Entry("50", "Show and tell schedule"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: true,
            calendarEvents: [Event("Show and tell", new DateTime(2026, 12, 18))]));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _calendar.Received(1).ProcessEventsAsync(Arg.Is<List<CalendarEventInfo>>(l => l.Count == 0), "portal-50");
        await ReceivedMarkProcessed("portal-50", Now - PortalMonitorFunction.UndatedBacklogAge);
    }

    [Fact]
    public async Task ExistingBaseline_IsKeptAndACleanRunSavesNothing()
    {
        GivenEntries(Entry("2000", "14/12/2026"), Entry("10", "1/10/2026"));

        await Run(CreateFunction());

        Assert.Equal(2, _summarized.Count);
        Assert.Empty(_saves);
        Assert.Equal(BaselineAt, _portalState!.BaselineAt);
        Assert.Equal(BaselineMax, _portalState.BaselineMaxResourceId);
    }

    // ---------- backlog / freshness rules ----------

    [Theory]
    [InlineData("999", true)]
    [InlineData("1000", true)]
    [InlineData("1001", false)]
    [InlineData("abc", true)]
    [InlineData("", true)]
    public void IsBacklog_IsANonNumericIdOrOneAtOrBelowTheBaseline(string id, bool expected)
    {
        var state = new PortalStateEntity { BaselineMaxResourceId = BaselineMax };

        Assert.Equal(expected, PortalMonitorFunction.IsBacklog(Entry(id, "x"), state));
    }

    [Theory]
    [InlineData("500", "13/12/2026 HW", true)] // yesterday — the date decides, not the id
    [InlineData("500", "14/12/2026", true)] // today
    [InlineData("500", "15/12/2026", true)] // tomorrow
    [InlineData("500", "12/12/2026", false)] // backlog two days old
    [InlineData("500", "16/12/2026", false)] // backlog: a far date in an old entry's title isn't news
    [InlineData("2000", "12/12/2026", false)] // new but dated before yesterday: not news
    [InlineData("2000", "13/12/2026", true)] // new and dated exactly yesterday
    [InlineData("2000", "16/12/2026", true)] // new since the baseline: any date from yesterday on
    [InlineData("2000", "4/1/2027", true)] // three weeks ahead: no upper cap for new entries
    [InlineData("2000", "Class photo day", true)] // undated and new since the baseline
    [InlineData("500", "Show and tell schedule", false)] // undated backlog
    [InlineData("abc", "Show and tell schedule", false)] // non-numeric id counts as backlog
    [InlineData("2000", "31/02/2026", true)] // invalid date reads as undated
    public void IsFresh_DatedWithinADayOfTodayOrUndatedButNew(string id, string title, bool expected)
    {
        var state = new PortalStateEntity { BaselineMaxResourceId = BaselineMax };

        Assert.Equal(expected, PortalMonitorFunction.IsFresh(Entry(id, title), new DateTime(2026, 12, 14), state));
    }

    [Theory]
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    [InlineData("101=1;102=2", new[] { "101=1", "102=2" })]
    [InlineData("101=1;garbage;102=x;=3;103=2;", new[] { "101=1", "103=2", "=3" })]
    public void ParseCounts_ReadsIdCountPairsAndSkipsMalformedOnes(string? raw, string[] expected)
    {
        var counts = PortalMonitorFunction.ParseCounts(raw);

        Assert.Equal(expected.OrderBy(x => x), counts.Select(kv => $"{kv.Key}={kv.Value}").OrderBy(x => x));
    }

    // ---------- selection ----------

    [Fact]
    public async Task AlreadyProcessedEntries_AreSkipped()
    {
        GivenEntries(Entry("1", "10/12/2026"), Entry("2", "11/12/2026"));
        _state.IsEmailProcessedAsync("portal-1").Returns(true);

        await Run(CreateFunction());

        await _portal.DidNotReceive().FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "1"), Arg.Any<CancellationToken>());
        Assert.Equal(["portal-2"], _summarized.Select(e => e.MessageId));
        await DidNotMarkProcessed("portal-1");
    }

    [Fact]
    public async Task RecentlyGivenUpEntries_AreSkipped()
    {
        _portalState!.GaveUpIds = $"{GaveUp("7")};{GaveUp("8", daysAgo: 6.9)}";
        GivenEntries(Entry("7", "1/10/2026"), Entry("8", "Timetable"), Entry("9", "2/10/2026"));

        await Run(CreateFunction());

        await _state.DidNotReceive().IsEmailProcessedAsync("portal-7");
        await _state.DidNotReceive().IsEmailProcessedAsync("portal-8");
        Assert.Equal(["portal-9"], _summarized.Select(e => e.MessageId));
    }

    [Fact]
    public async Task Entries_AreProcessedFreshFirstThenOldestBacklogThenUndated()
    {
        GivenEntries(
            Entry("1001", "14/12/2026"),
            Entry("500", "Show and tell schedule"), // undated backlog
            Entry("1500", "Class photo day"), // undated but new → fresh
            Entry("900", "30-11-2026"),
            Entry("800", "5/10/2026 HW, Maths chapter 1 notes batch"),
            Entry("1002", "13/12/2026 HW"),
            Entry("1003", "20/12/2026"), // new id dated well ahead → still fresh (new is news)
            Entry("950", "20/12/2026"), // backlog dated well ahead → not fresh
            Entry("400", "Reading list")); // undated backlog

        await Run(CreateFunction());

        Assert.Equal(
            ["portal-1002", "portal-1001", "portal-1003", "portal-1500", "portal-800", "portal-900", "portal-950", "portal-500", "portal-400"],
            _summarized.Select(e => e.MessageId));
    }

    [Fact]
    public async Task Batch_IsCappedAtMaxEntriesPerRun_FreshFirstThenTheOldest()
    {
        GivenEntries(
            Entry("1001", "14/12/2026"),
            Entry("10", "1/10/2026"),
            Entry("20", "1/11/2026"),
            Entry("30", "Timetable"));

        await Run(CreateFunction(mutate: o => o.MaxEntriesPerRun = 2));

        Assert.Equal(["portal-1001", "portal-10"], _summarized.Select(e => e.MessageId));
        await _portal.DidNotReceive().FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "20"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BigBacklog_NeverCrowdsOutTodaysEntries()
    {
        var backlog = Enumerable.Range(1, 30).Select(i => Entry($"{i}", $"{i}/10/2026"));
        GivenEntries([.. backlog, Entry("1001", "14/12/2026")]);

        await Run(CreateFunction(mutate: o => o.MaxEntriesPerRun = 3));

        Assert.Equal(["portal-1001", "portal-1", "portal-2"], _summarized.Select(e => e.MessageId));
    }

    [Fact]
    public async Task FailingBacklog_DoesNotBlockTheFreshEntry()
    {
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"), Entry("1001", "14/12/2026"));
        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId.Length == 1), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("portal 500"));

        await Run(CreateFunction(mutate: o => o.MaxEntriesPerRun = 2));

        await ReceivedMarkProcessed("portal-1001", Now);
    }

    [Fact]
    public async Task TimeBudget_StopsStartingNewEntries()
    {
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        var readings = new Queue<TimeSpan>([TimeSpan.Zero, TimeSpan.FromMinutes(4), PortalMonitorFunction.TimeBudget]);

        await Run(CreateFunction(elapsed: () => readings.Dequeue()));

        Assert.Equal(["portal-1", "portal-2"], _summarized.Select(e => e.MessageId));
        await DidNotMarkProcessed("portal-3");
    }

    [Fact]
    public async Task OneCancellableDeadlineToken_IsPassedToEveryPortalCall()
    {
        GivenEntries(Entry("1001", "14/12/2026"), Entry("10", "1/10/2026"));
        var tokens = new List<CancellationToken>();
        _portal.When(p => p.FetchEntriesAsync(Arg.Any<CancellationToken>())).Do(ci => tokens.Add(ci.Arg<CancellationToken>()));
        _portal.When(p => p.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Any<PortalEntry>(), Arg.Any<CancellationToken>()))
            .Do(ci => tokens.Add(ci.Arg<CancellationToken>()));
        _portal.When(p => p.FetchPdfAttachmentsAsync(Arg.Any<PortalEntryContent>(), Arg.Any<CancellationToken>()))
            .Do(ci => tokens.Add(ci.Arg<CancellationToken>()));

        await Run(CreateFunction());

        Assert.Equal(5, tokens.Count); // 1 listing + 2 × (content + PDFs)
        Assert.True(tokens[0].CanBeCanceled);
        Assert.False(tokens[0].IsCancellationRequested);
        Assert.All(tokens, t => Assert.Equal(tokens[0], t));
    }

    // ---------- the email handed to the summarizer ----------

    [Fact]
    public async Task Entry_IsWrappedAsASchoolEmailDatedAt3pmMaltaOnItsTitleDate()
    {
        var art = new PortalCourse("8002", "Art Year 2 Roses");
        var docs = new List<LinkedDocument>
        {
            new() { Title = "Sheet", Url = "https://bucket.example.test/sheet.pdf", Source = LinkedDocumentSource.BodyLink, ExtractedText = "sheet text" }
        };
        var content = new PortalEntryContent("Bring paints", []);
        GivenEntries(Entry("77", "11/12/2026 HW", art));
        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Any<PortalEntry>(), Arg.Any<CancellationToken>()).Returns(content);
        _portal.FetchPdfAttachmentsAsync(content, Arg.Any<CancellationToken>()).Returns(docs);

        await Run(CreateFunction());

        var email = Assert.Single(_summarized);
        Assert.Equal("portal-77", email.MessageId);
        Assert.Equal("Art Year 2 Roses: 11/12/2026 HW", email.Subject);
        Assert.Equal("MySchool portal – Art Year 2 Roses", email.SenderName);
        Assert.Equal("myschool-portal", email.SenderEmail);
        Assert.Equal("Bring paints", email.Body);
        Assert.Same(docs, email.Documents);
        Assert.Equal(MaltaThreePm(2026, 12, 11), email.ReceivedDate);
        Assert.Equal(TimeSpan.FromHours(1), email.ReceivedDate.Offset);
    }

    [Fact]
    public async Task SummerTimeEntry_IsDatedAt3pmMaltaWithTheDstOffset()
    {
        GivenEntries(Entry("5", "10/06/2026"));

        await Run(CreateFunction(now: new DateTimeOffset(2026, 6, 12, 9, 20, 0, TimeSpan.Zero)));

        var email = Assert.Single(_summarized);
        Assert.Equal(MaltaThreePm(2026, 6, 10, offsetHours: 2), email.ReceivedDate);
        Assert.Equal(TimeSpan.FromHours(2), email.ReceivedDate.Offset);
    }

    [Fact]
    public async Task NewUndatedEntry_IsDatedNow()
    {
        GivenEntries(Entry("1500", "Show and tell schedule"));

        await Run(CreateFunction());

        Assert.Equal(Now, Assert.Single(_summarized).ReceivedDate);
    }

    [Fact]
    public async Task UndatedBacklogEntry_IsDatedEightDaysBack()
    {
        GivenEntries(Entry("500", "Show and tell schedule"));

        await Run(CreateFunction());

        Assert.Equal(TimeSpan.FromDays(8), PortalMonitorFunction.UndatedBacklogAge);
        Assert.Equal(Now - TimeSpan.FromDays(8), Assert.Single(_summarized).ReceivedDate);
    }

    // ---------- calendar ----------

    private static CalendarEventInfo Event(string title, DateTime date) =>
        new() { Title = title, Description = "", Date = date, Action = CalendarEventAction.Create };

    private static List<CalendarEventInfo> MixedEvents() =>
    [
        Event("Past outing", new DateTime(2026, 12, 2)),
        Event("Yesterday", new DateTime(2026, 12, 13, 18, 0, 0)),
        Event("Today", new DateTime(2026, 12, 14, 9, 0, 0)),
        Event("Christmas show", new DateTime(2026, 12, 18)),
    ];

    [Theory]
    [InlineData("3", "1/12/2026")] // dated backlog
    [InlineData("1500", "Concert info")] // undated but new
    public async Task OnlyEventsFromTodayMaltaOnward_ReachTheCalendar(string id, string title)
    {
        GivenEntries(Entry(id, title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(calendarEvents: MixedEvents()));

        await Run(CreateFunction());

        await _calendar.Received(1).ProcessEventsAsync(
            Arg.Is<List<CalendarEventInfo>>(l => l.Select(e => e.Title).SequenceEqual(new[] { "Today", "Christmas show" })),
            $"portal-{id}");
    }

    [Fact]
    public async Task UndatedBacklogEntry_CreatesNoCalendarEvents()
    {
        // Its "next Friday" can't be anchored to a real date, so nothing is trusted
        GivenEntries(Entry("500", "Show and tell schedule"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(calendarEvents: MixedEvents()));

        await Run(CreateFunction());

        await _calendar.Received(1).ProcessEventsAsync(Arg.Is<List<CalendarEventInfo>>(l => l.Count == 0), "portal-500");
    }

    // ---------- alerts ----------

    [Theory]
    [InlineData("500", "14/12/2026")] // today
    [InlineData("500", "13/12/2026 HW")] // yesterday
    [InlineData("500", "15/12/2026")] // tomorrow
    [InlineData("1500", "Class photo day")] // undated but new since the baseline
    public async Task FreshUrgentEntry_AlertsWithAnOpenInMySchoolLink(string id, string title)
    {
        GivenEntries(Entry(id, title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a towel tomorrow", requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(
            "Bring a towel tomorrow\n\n<a href=\"https://portal.example.test/content/course/course_diary.php?course_id=8001&amp;student_id=4242\">Open in MySchool</a>");
    }

    [Fact]
    public async Task FreshEntryNotFlaggedUrgent_DoesNotAlert()
    {
        GivenEntries(Entry("1001", "14/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: false));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _state.ReceivedWithAnyArgs(1).MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    [Theory]
    [InlineData("900", "12/12/2026")] // backlog, two days old
    [InlineData("900", "5/10/2026 HW")]
    [InlineData("900", "16/12/2026")] // backlog dated beyond tomorrow
    [InlineData("500", "Show and tell schedule")] // undated backlog
    public async Task UrgentButNotFreshEntry_IsFiledQuietly(string id, string title)
    {
        GivenEntries(Entry(id, title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _state.ReceivedWithAnyArgs(1).MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task Freshness_IsJudgedOnTheMaltaDateAfterUtcMidnightRollover()
    {
        // 23:30 UTC on 14 Dec is 00:30 on 15 Dec in Malta: "today" is the 15th,
        // so a 14 Dec entry is yesterday (fresh) and a 13 Dec entry is not
        GivenEntries(Entry("1", "13/12/2026"), Entry("2", "14/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>())
            .Returns(ci => Digest($"msg {ci.Arg<SchoolEmail>().MessageId}", requiresImmediateAlert: true));

        await Run(CreateFunction(now: new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero)));

        await _notifications.Received(1).SendAlertAsync(Arg.Any<string>());
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("msg portal-2\n")));
    }

    // ---------- state ----------

    [Fact]
    public async Task BacklogEntry_IsRecordedWithEveryFieldAndBackdatedToItsEntryDate()
    {
        GivenEntries(Entry("55", "11/12/2026 HW"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>())
            .Returns(Digest("Maths p. 4", category: "homework", homework: "Maths p. 4"));

        await Run(CreateFunction());

        await _state.Received(1).MarkEmailProcessedAsync(
            "portal-55",
            "Diary Year 2 Roses: 11/12/2026 HW",
            "MySchool portal – Diary Year 2 Roses",
            "Maths p. 4",
            "Maths p. 4",
            "homework",
            null,
            MaltaThreePm(2026, 12, 11));
    }

    [Theory]
    [InlineData("14/12/2026", 14)] // today
    [InlineData("13/12/2026 HW", 13)] // yesterday
    [InlineData("15/12/2026", 15)] // tomorrow
    public async Task FreshEntry_IsRecordedAtNowButSummarizedAsOfItsTitleDate(string title, int day)
    {
        GivenEntries(Entry("57", title));

        await Run(CreateFunction());

        Assert.Equal(MaltaThreePm(2026, 12, day), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-57", Now);
    }

    [Fact]
    public async Task FreshEntryProcessedLateOnASummerDay_StaysInsideTheNextDigestWindow()
    {
        // 18:20 UTC run in June: 15:00 CEST on the title date would be 13:00 UTC, which the next
        // day's 14:00 UTC digest (25h lookback) would just miss. "now" keeps it in.
        var lateRun = new DateTimeOffset(2026, 6, 10, 18, 20, 0, TimeSpan.Zero);
        GivenEntries(Entry("58", "10/06/2026"));

        await Run(CreateFunction(now: lateRun));

        await ReceivedMarkProcessed("portal-58", lateRun);
        Assert.True(lateRun >= new DateTimeOffset(2026, 6, 11, 14, 0, 0, TimeSpan.Zero).AddHours(-25));
    }

    [Fact]
    public async Task NewUndatedEntry_IsRecordedAtNow()
    {
        GivenEntries(Entry("1500", "Timetable"));

        await Run(CreateFunction());

        await ReceivedMarkProcessed("portal-1500", Now);
    }

    [Fact]
    public async Task UndatedBacklogEntry_IsRecordedEightDaysBack()
    {
        GivenEntries(Entry("500", "Timetable"));

        await Run(CreateFunction());

        await ReceivedMarkProcessed("portal-500", Now - TimeSpan.FromDays(8));
    }

    // ---------- per-entry failures ----------

    private void GivenContentFails(params string[] ids) =>
        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => ids.Contains(e.ResourceId)), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("portal 500"));

    [Fact]
    public async Task PerEntryFailure_IsCountedAndTheRunContinues()
    {
        GivenEntries(Entry("101", "1/12/2026"), Entry("102", "2/12/2026"));
        GivenContentFails("101");

        await Run(CreateFunction(now: Now));

        Assert.Equal(["portal-102"], _summarized.Select(e => e.MessageId));
        await DidNotMarkProcessed("portal-101");
        var saved = Assert.Single(_saves);
        Assert.Equal("101=1", saved.FailureCounts);
        Assert.Null(saved.GaveUpIds);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task RepeatedFailure_IncrementsTheCount()
    {
        _portalState!.FailureCounts = "101=1";
        GivenEntries(Entry("101", "1/12/2026"));
        GivenContentFails("101");

        await Run(CreateFunction(now: Now));

        Assert.Equal("101=2", Assert.Single(_saves).FailureCounts);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task ThirdFailure_GivesUpAndReportsStraightAway()
    {
        Assert.Equal(3, PortalMonitorFunction.MaxAttempts);
        _portalState!.FailureCounts = "101=2;102=1";
        // 102 is still on the portal (so its count is kept) but outside this run's batch
        GivenEntries(Entry("101", "1/12/2026"), Entry("102", "2/12/2026"));
        GivenContentFails("101");

        await Run(CreateFunction(now: Now, mutate: o => o.MaxEntriesPerRun = 1));

        var saved = Assert.Single(_saves);
        Assert.Equal("101@2026-12-14T10:20:00Z", saved.GaveUpIds); // stamped now, in UTC
        Assert.Equal("102=1", saved.FailureCounts);
        await _notifications.Received(1).SendErrorAsync(
            "MySchool portal: gave up on 1 diary entry after 3 tries — check them on the portal:\n• Diary Year 2 Roses: 1/12/2026");
    }

    [Fact]
    public async Task GivingUpOnSeveral_ListsEachAndKeepsEarlierGiveUps()
    {
        var art = new PortalCourse("8002", "Art Year 2 Roses");
        _portalState!.FailureCounts = "101=2;102=2";
        _portalState.GaveUpIds = GaveUp("77");
        // 103 succeeds, so this isn't a run-wide outage and the strikes count
        GivenEntries(Entry("101", "1/12/2026"), Entry("102", "Paint list", art), Entry("103", "3/12/2026"));
        GivenContentFails("101", "102");

        await Run(CreateFunction(now: Now));

        var saved = Assert.Single(_saves);
        var giveUps = PortalMonitorFunction.ParseGiveUps(saved.GaveUpIds);
        Assert.Equal(new[] { "101", "102", "77" }, giveUps.Keys.OrderBy(x => x));
        Assert.Equal(Now, giveUps["101"]);
        Assert.Equal(Now.AddDays(-1), giveUps["77"]);
        Assert.Null(saved.FailureCounts);
        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m =>
            m.StartsWith("MySchool portal: gave up on 2 diary entries after 3 tries")
            && m.Contains("\n• Diary Year 2 Roses: 1/12/2026")
            && m.Contains("\n• Art Year 2 Roses: Paint list")));
    }

    [Fact]
    public async Task GiveUpReport_TakesPriorityOverThePingHourFailureCount()
    {
        _portalState!.FailureCounts = "101=2";
        GivenEntries(Entry("101", "1/12/2026"), Entry("102", "2/12/2026"), Entry("103", "3/12/2026"));
        GivenContentFails("101", "102");

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync(Arg.Any<string>());
        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.Contains("gave up on 1 diary entry")));
        Assert.Equal("102=1", Assert.Single(_saves).FailureCounts);
    }

    [Fact]
    public async Task Success_ClearsTheEntrysFailureCount()
    {
        _portalState!.FailureCounts = "101=2;999=1";
        GivenEntries(Entry("101", "1/12/2026"), Entry("999", "2/12/2026"));
        _state.IsEmailProcessedAsync("portal-999").Returns(true);

        await Run(CreateFunction(now: Now));

        await ReceivedMarkProcessed("portal-101", MaltaThreePm(2026, 12, 1));
        Assert.Equal("999=1", Assert.Single(_saves).FailureCounts);
    }

    [Fact]
    public async Task PerEntryFailures_AtThePingHour_SendOneCountedError()
    {
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Is<SchoolEmail>(e => e.MessageId != "portal-3"))
            .Throws(new InvalidOperationException("Claude overloaded"));

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.Contains("2 diary entries failed")));
        await _state.ReceivedWithAnyArgs(1).MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task SinglePerEntryFailure_AtThePingHour_UsesTheSingular()
    {
        GivenEntries(Entry("1", "1/12/2026"));
        _calendar.ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), Arg.Any<string>())
            .Throws(new InvalidOperationException("calendar down"));

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.Contains("1 diary entry failed")));
        await _state.DidNotReceiveWithAnyArgs().MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task CleanRun_AtThePingHour_SendsNoError()
    {
        GivenEntries(Entry("1", "1/12/2026"));

        await Run(CreateFunction(now: PingHour));

        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        await _state.ReceivedWithAnyArgs(1).MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    // ---------- run deadline ----------

    // A portal call that only returns once the run's deadline token fires
    private static async Task<T> WaitForDeadline<T>(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public async Task DeadlineMidEntry_StopsTheRunWithoutAStrikeOrPing()
    {
        _portalState!.FailureCounts = "1=2"; // one more strike would give it up
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"));
        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "1"), Arg.Any<CancellationToken>())
            .Returns(ci => WaitForDeadline<PortalEntryContent>(ci.Arg<CancellationToken>()));
        var function = CreateFunction(now: PingHour);
        function.RunDeadlineValue = TimeSpan.FromMilliseconds(50);

        await Run(function);

        // Entry 2 isn't started, entry 1 keeps its count, nothing is pinged or saved
        await _portal.DidNotReceive().FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "2"), Arg.Any<CancellationToken>());
        Assert.Empty(_summarized);
        Assert.Empty(_saves);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        await DidNotMarkProcessed("portal-1");
    }

    [Fact]
    public async Task DeadlineDuringPdfDownload_AlsoCostsNoStrike()
    {
        GivenEntries(Entry("1", "1/12/2026"));
        _portal.FetchPdfAttachmentsAsync(Arg.Any<PortalEntryContent>(), Arg.Any<CancellationToken>())
            .Returns(ci => WaitForDeadline<List<LinkedDocument>>(ci.Arg<CancellationToken>()));
        var function = CreateFunction(now: PingHour);
        function.RunDeadlineValue = TimeSpan.FromMilliseconds(50);

        await Run(function);

        Assert.Empty(_saves);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task CancellationNotCausedByTheDeadline_IsAnOrdinaryFailure()
    {
        // e.g. one request's HttpClient timeout: the run's own deadline is still live
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"));
        _portal.FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "1"), Arg.Any<CancellationToken>())
            .Throws(new TaskCanceledException("request timed out"));

        await Run(CreateFunction());

        Assert.Equal("1=1", Assert.Single(_saves).FailureCounts);
        Assert.Equal(["portal-2"], _summarized.Select(e => e.MessageId)); // the run carried on
    }

    [Fact]
    public async Task DeadlineAlreadyPassedBeforeTheFirstEntry_ProcessesNothing()
    {
        var snapshot = new PortalSnapshot("4242", [Entry("1", "1/12/2026")]);
        // The listing comes back just as the deadline fires
        _portal.FetchEntriesAsync(Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            try { await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>()); }
            catch (OperationCanceledException) { }
            return snapshot;
        });
        var function = CreateFunction();
        function.RunDeadlineValue = TimeSpan.FromMilliseconds(50);

        await Run(function);

        await _portal.DidNotReceiveWithAnyArgs().FetchContentAsync(default!, default!, default);
        Assert.Empty(_saves);
    }

    [Fact]
    public void RunDeadline_DefaultsToSevenMinutesInsideTheFunctionTimeout()
    {
        var function = CreateFunction();

        Assert.Equal(TimeSpan.FromMinutes(7), function.RunDeadlineValue);
        Assert.True(PortalMonitorFunction.TimeBudget < function.RunDeadlineValue);
    }

    // ---------- alert once ----------

    [Fact]
    public async Task AnAlertedEntry_IsRememberedAlongsideEarlierOnes()
    {
        _portalState!.AlertedIds = "900";
        GivenEntries(Entry("900", "13/12/2026"), Entry("1001", "14/12/2026"));
        _state.IsEmailProcessedAsync("portal-900").Returns(true);
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a towel", requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("Bring a towel")));
        Assert.Equal(new[] { "1001", "900" }, Assert.Single(_saves).AlertedIds!.Split(';').OrderBy(x => x));
    }

    [Fact]
    public async Task ReReadOfAnAlreadyAlertedEntry_IsProcessedButNeverAlertsTwice()
    {
        // e.g. /school-rescan forgot it so its calendar events get rebuilt
        _portalState!.AlertedIds = "1001";
        GivenEntries(Entry("1001", "14/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a towel", requiresImmediateAlert: true,
            calendarEvents: [Event("Swimming", new DateTime(2026, 12, 15))]));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _calendar.Received(1).ProcessEventsAsync(Arg.Is<List<CalendarEventInfo>>(l => l.Single().Title == "Swimming"), "portal-1001");
        await ReceivedMarkProcessed("portal-1001", Now);
        Assert.Empty(_saves); // nothing new to remember
    }

    [Fact]
    public async Task NewUndatedEntry_ReReadAfterAlerting_DoesNotAlertAgain()
    {
        _portalState!.AlertedIds = "1500";
        GivenEntries(Entry("1500", "Class photo day"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await ReceivedMarkProcessed("portal-1500", Now);
    }

    [Fact]
    public async Task StateWriteFailingAfterTheAlert_StillRemembersTheAlertThenRetriesQuietly()
    {
        GivenEntries(Entry("1001", "14/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a towel", requiresImmediateAlert: true));
        var writeFails = true;
        _state.When(s => s.MarkEmailProcessedAsync("portal-1001", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>()))
            .Do(_ => { if (writeFails) throw new TimeoutException("tables down"); });

        // Run 1: the alert goes out, then the state write fails
        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(Arg.Any<string>());
        var saved = Assert.Single(_saves);
        Assert.Equal("1001", saved.AlertedIds);
        Assert.Equal("1001=1", saved.FailureCounts);

        // Run 2 starts from what run 1 saved; the write now works
        _portalState = saved;
        writeFails = false;
        _saves.Clear();
        _notifications.ClearReceivedCalls();

        await Run(CreateFunction(now: Now.AddHours(1)));

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await ReceivedMarkProcessed("portal-1001", Now.AddHours(1));
        var second = Assert.Single(_saves);
        Assert.Null(second.FailureCounts); // success clears the strike
        Assert.Equal("1001", second.AlertedIds);
    }

    [Fact]
    public async Task NonUrgentFreshEntry_IsNotRecordedAsAlerted()
    {
        GivenEntries(Entry("1001", "14/12/2026"));

        await Run(CreateFunction());

        Assert.Empty(_saves);
    }

    [Fact]
    public async Task AlreadyAlertedFreshEntry_NoLongerJumpsTheQueue()
    {
        _portalState!.AlertedIds = "1001";
        GivenEntries(Entry("1001", "14/12/2026"), Entry("10", "1/10/2026"), Entry("1002", "13/12/2026"));

        await Run(CreateFunction(mutate: o => o.MaxEntriesPerRun = 2));

        // The un-alerted fresh entry first, then by date: the October backlog beats the alerted one
        Assert.Equal(["portal-1002", "portal-10"], _summarized.Select(e => e.MessageId));
    }

    // ---------- pruning ----------

    [Fact]
    public async Task BookkeepingForEntriesGoneFromThePortal_IsPrunedButGiveUpsStay()
    {
        _portalState!.FailureCounts = "5=1;6=2";
        _portalState.AlertedIds = "5;7";
        _portalState.GaveUpIds = GaveUp("8");
        GivenEntries(Entry("5", "1/12/2026"));
        _state.IsEmailProcessedAsync("portal-5").Returns(true);

        await Run(CreateFunction());

        var saved = Assert.Single(_saves);
        Assert.Equal("5=1", saved.FailureCounts);
        Assert.Equal("5", saved.AlertedIds);
        Assert.Equal(GaveUp("8"), saved.GaveUpIds);
        Assert.Empty(_summarized);
    }

    [Fact]
    public async Task NothingGone_NothingSaved()
    {
        _portalState!.FailureCounts = "5=1";
        _portalState.AlertedIds = "5";
        GivenEntries(Entry("5", "1/12/2026"));
        _state.IsEmailProcessedAsync("portal-5").Returns(true);

        await Run(CreateFunction());

        Assert.Empty(_saves);
    }

    // ---------- run-wide failures ----------

    [Fact]
    public async Task EveryEntryFailing_IsAnOutage_NoStrikesNoGiveUps()
    {
        _portalState!.FailureCounts = "1=2;2=1";
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Throws(new InvalidOperationException("credit balance too low"));

        await Run(CreateFunction(now: Now));

        // Entry 1 was one strike from being given up — an outage must not finish it off
        Assert.Empty(_saves);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().MarkEmailProcessedAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task TwoOfTwoFailing_IsAlreadyAnOutage()
    {
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"));
        GivenContentFails("1", "2");

        await Run(CreateFunction(now: Now));

        Assert.Empty(_saves);
    }

    [Fact]
    public async Task Outage_AtThePingHour_SendsTheOutagePing()
    {
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        GivenContentFails("1", "2", "3");

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m =>
            m.StartsWith("MySchool portal: every diary entry in this run failed (3) — likely an outage")
            && m.EndsWith("retrying next run.")));
    }

    [Fact]
    public async Task Outage_StillSavesOtherBookkeeping_ButLeavesCountsAlone()
    {
        _portalState!.FailureCounts = "1=1;gone=2";
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"));
        GivenContentFails("1", "2");

        await Run(CreateFunction(now: Now));

        // Pruning the departed entry still saves — but entry 1's count isn't bumped
        Assert.Equal("1=1", Assert.Single(_saves).FailureCounts);
    }

    [Fact]
    public async Task OutageCountsOnlyAttemptedEntries()
    {
        // The budget stops the run after two entries; both failed, so it's an outage even
        // though a third entry was in the batch
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        GivenContentFails("1", "2", "3");
        var readings = new Queue<TimeSpan>([TimeSpan.Zero, TimeSpan.Zero, PortalMonitorFunction.TimeBudget]);

        await Run(CreateFunction(now: Now, elapsed: () => readings.Dequeue()));

        await _portal.DidNotReceive().FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "3"), Arg.Any<CancellationToken>());
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task SingleEntryBatchFailing_StillGetsItsStrike()
    {
        _portalState!.FailureCounts = "1=2";
        GivenEntries(Entry("1", "1/12/2026"));
        GivenContentFails("1");

        await Run(CreateFunction(now: Now));

        Assert.Equal(["1"], PortalMonitorFunction.ParseGiveUps(Assert.Single(_saves).GaveUpIds).Keys);
        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.Contains("gave up on 1 diary entry")));
    }

    [Fact]
    public async Task MixedBatch_StrikesOnlyTheFailures()
    {
        GivenEntries(Entry("1", "1/12/2026"), Entry("2", "2/12/2026"), Entry("3", "3/12/2026"));
        GivenContentFails("1", "3");

        await Run(CreateFunction(now: Now));

        var counts = PortalMonitorFunction.ParseCounts(Assert.Single(_saves).FailureCounts);
        Assert.Equal(new[] { "1=1", "3=1" }, counts.Select(kv => $"{kv.Key}={kv.Value}").OrderBy(x => x));
    }

    // ---------- give-up expiry ----------

    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("", new string[0])]
    [InlineData("101@2026-12-14T07:20:00Z", new[] { "101|2026-12-14T07:20:00Z" })]
    [InlineData("101@2026-12-14T07:20:00Z;102@2026-12-01T00:00:00Z", new[] { "101|2026-12-14T07:20:00Z", "102|2026-12-01T00:00:00Z" })]
    [InlineData("77", new[] { "77|min" })] // legacy bare id
    [InlineData("77@not-a-date", new[] { "77|min" })]
    [InlineData("@2026-12-14T07:20:00Z;;78@", new[] { "78|min" })] // empty id skipped
    public void ParseGiveUps_ReadsIdAtUtcAndTreatsBadTimesAsLongAgo(string? raw, string[] expected)
    {
        var parsed = PortalMonitorFunction.ParseGiveUps(raw);

        Assert.Equal(expected.OrderBy(x => x), parsed
            .Select(kv => $"{kv.Key}|{(kv.Value == DateTimeOffset.MinValue ? "min" : kv.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))}")
            .OrderBy(x => x));
    }

    [Fact]
    public void ParseGiveUps_ReadsTheTimeAsUtc()
    {
        var parsed = PortalMonitorFunction.ParseGiveUps("5@2026-06-10T13:00:00Z");

        Assert.Equal(new DateTimeOffset(2026, 6, 10, 13, 0, 0, TimeSpan.Zero), parsed["5"]);
    }

    [Theory]
    [InlineData(7)] // exactly the expiry
    [InlineData(8)]
    [InlineData(400)]
    public async Task ExpiredGiveUp_IsDroppedAndTheEntryRetriedWithFreshStrikes(double daysAgo)
    {
        Assert.Equal(TimeSpan.FromDays(7), PortalMonitorFunction.GiveUpExpiry);
        _portalState!.GaveUpIds = $"{GaveUp("7", daysAgo)};{GaveUp("8", daysAgo: 2)}";
        GivenEntries(Entry("7", "1/10/2026"), Entry("8", "2/10/2026"));
        GivenContentFails("7");

        await Run(CreateFunction(now: Now));

        // 7 is tried again (and fails: its first fresh strike); 8's give-up still stands
        await _portal.Received(1).FetchContentAsync(Arg.Any<PortalSnapshot>(), Arg.Is<PortalEntry>(e => e.ResourceId == "7"), Arg.Any<CancellationToken>());
        await _state.DidNotReceive().IsEmailProcessedAsync("portal-8");
        var saved = Assert.Single(_saves);
        Assert.Equal(GaveUp("8", daysAgo: 2), saved.GaveUpIds);
        Assert.Equal("7=1", saved.FailureCounts);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task LegacyBareGiveUpId_ExpiresAndTheEntryIsProcessed()
    {
        _portalState!.GaveUpIds = "7";
        GivenEntries(Entry("7", "1/10/2026"));

        await Run(CreateFunction());

        await ReceivedMarkProcessed("portal-7", MaltaThreePm(2026, 10, 1, offsetHours: 2));
        Assert.Null(Assert.Single(_saves).GaveUpIds);
    }

    [Fact]
    public async Task ExpiryAloneSavesState_EvenWhenTheEntryIsGone()
    {
        _portalState!.GaveUpIds = GaveUp("7", daysAgo: 10);
        GivenEntries(Entry("9", "1/10/2026"));
        _state.IsEmailProcessedAsync("portal-9").Returns(true);

        await Run(CreateFunction());

        Assert.Null(Assert.Single(_saves).GaveUpIds);
    }

    // ---------- one-time "connected" note ----------

    private const string NotePrefix = "📚 <b>MySchool portal connected</b>\n\n";

    [Fact]
    public async Task FirstSuccessfulRun_SendsTheConnectedNoteOnceWithCounts()
    {
        _portalState = null;
        var art = new PortalCourse("8002", "Art Year 2 Roses");
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026", art), Entry("3", "3/10/2026"));
        _state.IsEmailProcessedAsync("portal-3").Returns(true); // 2 pending
        GivenContentFails("2");

        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m =>
            m.StartsWith(NotePrefix + "I can read the course diaries now: 3 entries across 2 courses. "
                + "Filed 1 this run; 1 still to go, up to 10 an hour, quietly — ")
            && m.Contains("Nothing is ever marked read on the portal.")));
        var saved = Assert.Single(_saves);
        Assert.Equal(Now, saved.ConnectedNotifiedAt);
        Assert.Equal(Now, saved.BaselineAt); // same save carries the baseline
    }

    [Fact]
    public async Task ConnectedNote_UsesTheSingularAndCountsWhatTheCapLeavesBehind()
    {
        _portalState = new PortalStateEntity();
        GivenEntries(Entry("1", "1/10/2026"));

        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m =>
            m.Contains("now: 1 entry across 1 course. Filed 1 this run; 0 still to go, up to 10 an hour")));

        // A bigger backlog than one batch: the rest is still to go
        _notifications.ClearReceivedCalls();
        _portalState = new PortalStateEntity();
        GivenEntries(Enumerable.Range(1, 5).Select(i => Entry($"{i}", $"{i}/10/2026")).ToArray());

        await Run(CreateFunction(mutate: o => o.MaxEntriesPerRun = 2));

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m =>
            m.Contains("now: 5 entries across 1 course. Filed 2 this run; 3 still to go, up to 2 an hour")));
    }

    [Fact]
    public async Task ConnectedNote_GoesToThePersonalChatWhenOneIsConfigured()
    {
        _portalState = null;
        GivenEntries(Entry("1", "1/10/2026"));

        await Run(CreateFunction(alfred: o => o.PersonalTelegramChatId = "777"));

        await _notifications.Received(1).SendPersonalAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix)), Arg.Any<IReadOnlyList<NotificationButton>?>());
        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ConnectedNote_FallsBackToTheSchoolChatWithoutAPersonalOne(string personalChat)
    {
        _portalState = null;
        GivenEntries(Entry("1", "1/10/2026"));

        await Run(CreateFunction(alfred: o => o.PersonalTelegramChatId = personalChat));

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix)));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!, default);
    }

    [Fact]
    public async Task ConnectedNote_IsNotSentAgainOnceRecorded()
    {
        // The fixture's state already has ConnectedNotifiedAt
        GivenEntries(Entry("1", "1/10/2026"));

        await Run(CreateFunction(alfred: o => o.PersonalTelegramChatId = "777"));

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!, default);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task ConnectedNoteSendFailure_LeavesItUnsetForNextRunAndTheRunCompletes()
    {
        _portalState = new PortalStateEntity();
        GivenEntries(Entry("1", "1/10/2026"));
        _notifications.SendAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix))).ThrowsAsync(new HttpRequestException("telegram down"));

        await Run(CreateFunction());

        await ReceivedMarkProcessed("portal-1", MaltaThreePm(2026, 10, 1, offsetHours: 2));
        var saved = Assert.Single(_saves); // the baseline still lands
        Assert.Null(saved.ConnectedNotifiedAt);
        Assert.Equal(Now, saved.BaselineAt);
    }

    [Theory]
    [InlineData(true)] // sign-in failure
    [InlineData(false)] // portal outage
    public async Task ConnectedNote_IsNotSentWhenTheFetchFails(bool signIn)
    {
        _portalState = null;
        GivenFetchThrows(signIn ? new PortalSignInException("MySchool sign-in failed.") : new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: PingHour, alfred: o => o.PersonalTelegramChatId = "777"));

        await _notifications.DidNotReceive().SendAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix)));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!, default);
        Assert.All(_saves, s => Assert.Null(s.ConnectedNotifiedAt));
    }

    // ---------- setup run: failures ping straight away ----------

    [Fact]
    public async Task SetupRun_FetchFailureOutsideThePingHour_PingsStraightAway()
    {
        _portalState = new PortalStateEntity(); // not connected yet
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: Now));

        await _notifications.Received(1).SendErrorAsync("MySchool portal check failed: portal 502");
        var saved = Assert.Single(_saves); // remembered, so the next hourly failure stays quiet
        Assert.Equal(Now, saved.SetupFailurePingedAt);
        Assert.Null(saved.ConnectedNotifiedAt);
    }

    [Fact]
    public async Task SetupRun_SecondFetchFailureOutsideThePingHour_StaysQuiet()
    {
        _portalState = new PortalStateEntity { SetupFailurePingedAt = Now.AddHours(-1) };
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: Now));

        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task SetupRun_LaterFetchFailureAtThePingHour_StillPingsWithoutSaving()
    {
        _portalState = new PortalStateEntity { SetupFailurePingedAt = Now.AddDays(-1) };
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: PingHour));

        await _notifications.Received(1).SendErrorAsync("MySchool portal check failed: portal 502");
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task ConnectedMonitor_FetchFailureOutsideThePingHour_StaysQuiet()
    {
        // Fixture state: ConnectedNotifiedAt already set
        GivenFetchThrows(new HttpRequestException("portal 502"));

        await Run(CreateFunction(now: Now));

        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task SetupRun_EntryFailureOutsideThePingHour_PingsAndStillSendsTheNote()
    {
        _portalState = new PortalStateEntity();
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1");

        await Run(CreateFunction(now: Now));

        await _notifications.Received(1).SendErrorAsync(
            "MySchool portal: 1 diary entry failed to process; retrying next run.");
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix) && m.Contains("Filed 1 this run")));
        Assert.Equal(Now, Assert.Single(_saves).ConnectedNotifiedAt);
    }

    [Fact]
    public async Task SetupRun_Outage_PingsWithTheOutageWording()
    {
        _portalState = new PortalStateEntity();
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1", "2");

        await Run(CreateFunction(now: Now));

        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m =>
            m.StartsWith("MySchool portal: every diary entry in this run failed (2) — likely an outage")));
        // The note itself still goes out (the login works) and is recorded
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith(NotePrefix) && m.Contains("Filed 0 this run")));
    }

    [Fact]
    public async Task AfterTheSetupRun_EntryFailuresOutsideThePingHourStayQuiet()
    {
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1");

        await Run(CreateFunction(now: Now));

        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    // ---------- /portal-scan: in-flight marker ----------

    // A one-row marker store: Save writes it, Get reads it, Clear removes it
    private NewsRequestStateEntity? _scanMarker;
    private int _markerClears;

    private void UseMarkerStore()
    {
        _state.GetPortalScanRequestAsync().Returns(_ => _scanMarker);
        _state.When(s => s.SavePortalScanRequestAsync(Arg.Any<NewsRequestStateEntity>())).Do(ci => _scanMarker = ci.Arg<NewsRequestStateEntity>());
        _state.When(s => s.ClearPortalScanRequestAsync()).Do(_ => { _scanMarker = null; _markerClears++; });
    }

    [Fact]
    public async Task Scan_NotConfigured_ReturnsSetupGuidanceWithoutAMarker()
    {
        var result = await CreateFunction(mutate: o => o.Password = "").ScanAsync(manual: true);

        Assert.StartsWith("The MySchool login isn't configured", result);
        await _state.DidNotReceiveWithAnyArgs().SavePortalScanRequestAsync(default!);
        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_AnotherScanInFlight_ReturnsWithoutTouchingThePortal(bool manual)
    {
        UseMarkerStore();
        _scanMarker = new NewsRequestStateEntity { RequestedAt = Now.AddMinutes(-5) };
        GivenEntries(Entry("1", "1/10/2026"));

        var result = await CreateFunction().ScanAsync(manual);

        Assert.Equal("A portal scan is already running (started about 5 min ago) — try again in a few minutes.", result);
        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
        await _state.DidNotReceiveWithAnyArgs().SavePortalScanRequestAsync(default!);
        Assert.Equal(0, _markerClears); // someone else's marker is left alone
    }

    [Fact]
    public async Task Scan_InFlightJustStarted_SaysAtLeastOneMinute()
    {
        UseMarkerStore();
        _scanMarker = new NewsRequestStateEntity { RequestedAt = Now.AddSeconds(-10) };

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.Contains("(started about 1 min ago)", result);
    }

    [Fact]
    public async Task Scan_StaleMarker_IsIgnoredAndReplaced()
    {
        UseMarkerStore();
        Assert.Equal(TimeSpan.FromMinutes(10), PortalMonitorFunction.ScanInFlightWindow);
        _scanMarker = new NewsRequestStateEntity { RequestedAt = Now.AddMinutes(-10) }; // exactly at the window: stale
        GivenEntries(Entry("1", "1/10/2026"));
        NewsRequestStateEntity? saved = null;
        _state.When(s => s.SavePortalScanRequestAsync(Arg.Any<NewsRequestStateEntity>())).Do(ci => saved = ci.Arg<NewsRequestStateEntity>());

        await CreateFunction().ScanAsync(manual: true);

        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
        Assert.Equal(Now, saved!.RequestedAt);
        Assert.Null(_scanMarker); // and cleared again at the end
    }

    [Fact]
    public async Task TimerRun_TakesAndReleasesTheMarker()
    {
        UseMarkerStore();
        GivenEntries(Entry("1", "1/10/2026"));
        NewsRequestStateEntity? duringFetch = null;
        _portal.When(p => p.FetchEntriesAsync(Arg.Any<CancellationToken>())).Do(_ => duringFetch = _scanMarker);

        await Run(CreateFunction());

        Assert.Equal(Now, duringFetch!.RequestedAt); // held while the portal is read
        Assert.Equal(1, _markerClears);
        Assert.Null(_scanMarker);
    }

    [Fact]
    public async Task Scan_MarkerTakenOverByAnotherScan_IsNotCleared()
    {
        UseMarkerStore();
        GivenEntries(Entry("1", "1/10/2026"));
        // While this scan runs, a newer one (e.g. after this one's marker looked stale) takes over
        _portal.When(p => p.FetchEntriesAsync(Arg.Any<CancellationToken>()))
            .Do(_ => _scanMarker = new NewsRequestStateEntity { RequestedAt = Now.AddSeconds(2) });

        await CreateFunction().ScanAsync(manual: true);

        Assert.Equal(0, _markerClears);
        Assert.Equal(Now.AddSeconds(2), _scanMarker!.RequestedAt);
    }

    [Fact]
    public async Task Scan_MarkerClearFailure_IsSwallowed()
    {
        UseMarkerStore();
        GivenEntries(Entry("1", "1/10/2026"));
        _state.ClearPortalScanRequestAsync().ThrowsAsync(new TimeoutException("tables down"));

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.StartsWith("📚 <b>MySchool portal checked</b>", result);
    }

    [Fact]
    public async Task Scan_CrashMidRun_StillReleasesTheMarker()
    {
        UseMarkerStore();
        _state.GetPortalStateAsync().ThrowsAsync(new TimeoutException("tables down"));

        await Assert.ThrowsAsync<TimeoutException>(() => CreateFunction().ScanAsync(manual: true));

        Assert.Equal(1, _markerClears);
    }

    // ---------- /portal-scan: manual mode ----------

    [Fact]
    public async Task ManualScan_RunsDuringTheSummerBreak()
    {
        GivenEntries();

        var result = await CreateFunction(
            now: new DateTimeOffset(2026, 8, 3, 9, 20, 0, TimeSpan.Zero),
            alfred: o => { o.SummerBreakStart = "07-01"; o.SummerBreakEnd = "09-20"; }).ScanAsync(manual: true);

        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
        Assert.StartsWith("📚 <b>MySchool portal checked</b>", result);
    }

    [Fact]
    public async Task ManualScan_IgnoresTheSignInBackOff()
    {
        _portalState!.SignInFailedAt = Now.AddHours(-3);
        GivenEntries(Entry("1", "1/10/2026"));

        await CreateFunction(now: Now).ScanAsync(manual: true);

        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
        Assert.Null(Assert.Single(_saves).SignInFailedAt); // a working login clears the back-off
    }

    [Fact]
    public async Task ManualScan_SignInFailure_RecordsItAndRepliesInsteadOfPinging()
    {
        GivenFetchThrows(new PortalSignInException("MySchool sign-in failed <check> & retry."));

        var result = await CreateFunction(now: PingHour).ScanAsync(manual: true);

        Assert.Equal(
            "⚠️ MySchool sign-in failed &lt;check&gt; &amp; retry. The hourly check will now retry once a day (07:20 UTC) — send /portal-scan once the login is fixed.",
            result);
        Assert.Equal(PingHour, Assert.Single(_saves).SignInFailedAt);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task ManualScan_OtherFetchError_RepliesWithoutPingOrSetupBookkeeping()
    {
        _portalState = new PortalStateEntity(); // setup: a timer run would ping and record it
        GivenFetchThrows(new HttpRequestException("portal <502>"));

        var result = await CreateFunction(now: Now).ScanAsync(manual: true);

        Assert.Equal("⚠️ MySchool portal check failed: portal &lt;502&gt;", result);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task ManualScan_FirstConnection_RecordsItButSendsNoSeparateNote()
    {
        _portalState = new PortalStateEntity();
        GivenEntries(Entry("1", "1/10/2026"));

        var result = await CreateFunction(alfred: o => o.PersonalTelegramChatId = "777").ScanAsync(manual: true);

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!, default);
        Assert.Equal(Now, Assert.Single(_saves).ConnectedNotifiedAt);
        Assert.StartsWith("📚 <b>MySchool portal checked</b>", result);
    }

    [Fact]
    public async Task ManualScan_NothingNew_SaysSo()
    {
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        _state.IsEmailProcessedAsync(Arg.Any<string>()).Returns(true);

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.Equal("📚 <b>MySchool portal checked</b>\n\n2 diary entries across 1 course; nothing new.", result);
    }

    [Fact]
    public async Task ManualScan_AllFiled_ReportsTheCountWithAFullStop()
    {
        GivenEntries(Entry("1", "1/10/2026"));

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.Equal("📚 <b>MySchool portal checked</b>\n\n1 diary entry across 1 course; 1 new to file. Filed 1 now.", result);
    }

    [Fact]
    public async Task ManualScan_ReportsAlertsAndWhatTheCapLeft()
    {
        var art = new PortalCourse("8002", "Art Year 2 Roses");
        GivenEntries(Entry("1001", "14/12/2026"), Entry("2", "2/10/2026", art), Entry("3", "3/10/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Is<SchoolEmail>(e => e.MessageId == "portal-1001"))
            .Returns(Digest("Bring a towel", requiresImmediateAlert: true));

        var result = await CreateFunction(mutate: o => o.MaxEntriesPerRun = 2).ScanAsync(manual: true);

        Assert.StartsWith(
            "📚 <b>MySchool portal checked</b>\n\n3 diary entries across 2 courses; 3 new to file. Filed 2 now (1 alert sent to the school chat); 1 still to go — ",
            result);
        // The entry alert itself still goes out as usual
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("Bring a towel")));
    }

    [Fact]
    public async Task ManualScan_PluralAlerts()
    {
        GivenEntries(Entry("1001", "14/12/2026"), Entry("1002", "13/12/2026"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Urgent", requiresImmediateAlert: true));

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.Contains("Filed 2 now (2 alerts sent to the school chat).", result);
    }

    [Fact]
    public async Task ManualScan_SomeFailures_AreReportedInTheReplyNotPinged()
    {
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1");

        var result = await CreateFunction(now: PingHour).ScanAsync(manual: true);

        Assert.EndsWith("Filed 1 now; 1 still to go — the hourly check carries on, or send /portal-scan again.\n\n⚠️ 1 entry failed; I'll retry them.", result);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
        Assert.Equal("1=1", Assert.Single(_saves).FailureCounts);
    }

    [Fact]
    public async Task ManualScan_Outage_IsReportedAsSuch()
    {
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1", "2");

        var result = await CreateFunction(now: PingHour).ScanAsync(manual: true);

        Assert.Contains("Filed 0 now; 2 still to go", result);
        Assert.EndsWith("\n\n⚠️ All 2 entries I tried failed — likely an outage (Claude API, portal or storage).", result);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task ManualScan_GiveUps_AreListedHtmlEncodedInTheReply()
    {
        _portalState!.FailureCounts = "1=2";
        GivenEntries(Entry("1", "<b>Notes</b> & sheets 1/10/2026"), Entry("2", "2/10/2026"));
        GivenContentFails("1");

        var result = await CreateFunction().ScanAsync(manual: true);

        // The given-up entry isn't also promised a retry
        Assert.DoesNotContain("I'll retry", result);
        Assert.EndsWith(
            "still to go — the hourly check carries on, or send /portal-scan again.\n\nGave up on these after 3 tries — check them on the portal:\n• Diary Year 2 Roses: &lt;b&gt;Notes&lt;/b&gt; &amp; sheets 1/10/2026",
            result);
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task ManualScan_GiveUpAndPlainFailure_ReportsEachOnce()
    {
        _portalState!.FailureCounts = "1=2";
        GivenEntries(Entry("1", "1/10/2026"), Entry("2", "2/10/2026"), Entry("3", "3/10/2026"));
        GivenContentFails("1", "2"); // 3 succeeds, so this isn't an outage

        var result = await CreateFunction().ScanAsync(manual: true);

        Assert.EndsWith(
            "\n\n⚠️ 1 entry failed; I'll retry them.\n\nGave up on these after 3 tries — check them on the portal:\n• Diary Year 2 Roses: 1/10/2026",
            result);
        Assert.DoesNotContain("2/10/2026", result); // the retried entry isn't in the give-up list
        Assert.Equal("2=1", Assert.Single(_saves).FailureCounts);
    }

    // ---------- spelled-out title dates (the Literacy notes) ----------

    [Theory]
    [InlineData("500", "Sunday 13th December", true)] // yesterday — the date decides, not the id
    [InlineData("500", "Monday 14th December", true)] // today
    [InlineData("500", "Tuesday 15th December", true)] // tomorrow
    [InlineData("500", "Wednesday 16th December", false)] // backlog beyond tomorrow
    [InlineData("500", "Friday 11th December", false)]
    [InlineData("2000", "Wednesday 16th December", true)] // new since the baseline, dated ahead: fresh
    [InlineData("2000", "Monday 4th January", true)] // three weeks ahead: still fresh
    [InlineData("2000", "Sunday 13th December", true)] // new, exactly yesterday
    [InlineData("2000", "Saturday 12th December", false)] // new, the day before yesterday
    [InlineData("2000", "Friday 11th December", false)]
    public void IsFresh_SpelledOutTitleDate_IsDatedAgainstToday(string id, string title, bool expected)
    {
        var state = new PortalStateEntity { BaselineMaxResourceId = BaselineMax };

        Assert.Equal(expected, PortalMonitorFunction.IsFresh(Entry(id, title), new DateTime(2026, 12, 14), state));
    }

    [Fact]
    public void IsFresh_YearlessTitleDate_IsResolvedAgainstTheGivenToday()
    {
        // A far-past "today" — nowhere near the wall clock — so only the passed date can make
        // "Friday 1st January" tomorrow (2021-01-01) rather than some later year's
        var state = new PortalStateEntity { BaselineMaxResourceId = BaselineMax };

        // (backlog ids, so only the title date can make them fresh)
        Assert.True(PortalMonitorFunction.IsFresh(Entry("500", "Friday 1st January"), new DateTime(2020, 12, 31), state));
        Assert.False(PortalMonitorFunction.IsFresh(Entry("500", "Monday 4th January"), new DateTime(2020, 12, 31), state));
    }

    [Fact]
    public async Task SpelledOutTomorrowEntry_AlertsAndIsSummarizedAsOf3pmOnItsDate()
    {
        GivenEntries(Entry("500", "Tuesday 15th December"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a towel tomorrow", requiresImmediateAlert: true));

        await Run(CreateFunction());

        Assert.Equal(MaltaThreePm(2026, 12, 15), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-500", Now); // fresh: filed now, for the next digest
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("Bring a towel tomorrow")));
    }

    [Fact]
    public async Task SpelledOutOldEntry_IsFiledQuietlyAndBackdatedTo3pmOnItsDate()
    {
        GivenEntries(Entry("900", "Friday 11th December"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: true));

        await Run(CreateFunction());

        Assert.Equal(MaltaThreePm(2026, 12, 11), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-900", MaltaThreePm(2026, 12, 11));
        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
    }

    [Fact]
    public async Task YearlessSpelledOutEntry_TakesItsYearFromTheRunsMaltaDate()
    {
        // 31 Dec 2020 run (far from the wall clock): "Friday 1st January" is tomorrow, 2021
        var run = new DateTimeOffset(2020, 12, 31, 10, 20, 0, TimeSpan.Zero);
        GivenEntries(Entry("500", "Friday 1st January"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("PE kit", requiresImmediateAlert: true));

        await Run(CreateFunction(now: run));

        Assert.Equal(MaltaThreePm(2021, 1, 1), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-500", run);
        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("PE kit")));
    }

    [Fact]
    public async Task YearlessSpelledOutBacklog_IsOrderedByTheDateResolvedAgainstTheRun()
    {
        // Run on 15 Mar 2020: "Tuesday 10th December" is 2019-12-10 and comes before "Sunday 1st
        // March" (2020-03-01). Read against December 2026 the order flips (2026-03-01, 2026-12-10).
        GivenEntries(Entry("101", "Sunday 1st March"), Entry("102", "Tuesday 10th December"));

        await Run(CreateFunction(now: new DateTimeOffset(2020, 3, 15, 10, 20, 0, TimeSpan.Zero), mutate: o => o.MaxEntriesPerRun = 1));

        Assert.Equal(["portal-102"], _summarized.Select(e => e.MessageId));
        await ReceivedMarkProcessed("portal-102", MaltaThreePm(2019, 12, 10));
    }

    // ---------- new entries are news whatever their date; filing time is never in the future ----------

    [Fact]
    public async Task NewEntryTitledForThreeDaysAhead_AlertsAndIsFiledNow()
    {
        // Friday 11 Dec: the teacher posts Monday's note
        var friday = new DateTimeOffset(2026, 12, 11, 10, 20, 0, TimeSpan.Zero);
        GivenEntries(Entry("1500", "Monday 14th December"));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Bring a recorder on Monday", requiresImmediateAlert: true));

        await Run(CreateFunction(now: friday));

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("Bring a recorder on Monday")));
        Assert.Equal(MaltaThreePm(2026, 12, 14), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-1500", friday);
    }

    [Theory]
    [InlineData("Wednesday 23rd December")]
    [InlineData("23/12/2026")]
    public async Task BacklogEntryDatedInTheFuture_IsFiledQuietlyAtNowNotItsFutureDate(string title)
    {
        var run = new DateTimeOffset(2026, 12, 15, 10, 20, 0, TimeSpan.Zero);
        GivenEntries(Entry("900", title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest(requiresImmediateAlert: true));

        await Run(CreateFunction(now: run));

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        Assert.Equal(MaltaThreePm(2026, 12, 23), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-900", run);
    }

    [Theory]
    [InlineData("Friday 4th December", 4)]
    [InlineData("4/12/2026", 4)]
    [InlineData("Saturday 12th December", 12)] // the day before yesterday
    public async Task NewEntryDatedBeforeYesterday_IsFiledQuietly(string title, int day)
    {
        // A new id with an old date (e.g. many old notes uploaded at once) must not storm the chat
        GivenEntries(Entry("1500", title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Late reminder", requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        Assert.Equal(MaltaThreePm(2026, 12, day), Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-1500", MaltaThreePm(2026, 12, day)); // backdated to 15:00 on its own date
    }

    [Theory]
    [InlineData("Sunday 13th December", 13)] // exactly yesterday
    [InlineData("13/12/2026", 13)]
    [InlineData("Monday 4th January", 4)] // three weeks ahead
    public async Task NewEntryDatedFromYesterdayOn_AlertsAndIsFiledNow(string title, int day)
    {
        GivenEntries(Entry("1500", title));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest("Heads up", requiresImmediateAlert: true));

        await Run(CreateFunction());

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m => m.StartsWith("Heads up")));
        var expected = day == 4 ? MaltaThreePm(2027, 1, 4) : MaltaThreePm(2026, 12, day);
        Assert.Equal(expected, Assert.Single(_summarized).ReceivedDate);
        await ReceivedMarkProcessed("portal-1500", Now);
    }
}
