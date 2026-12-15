using Alfred.Functions.Configuration;
using Alfred.Functions.Functions;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Gmail;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.State;
using Google.Apis.Calendar.v3.Data;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// Valentina's and Aurora's school mail share EmailMonitor. Mail from Aurora's school is
// marked as hers before summarizing: subject "[Aurora] …" (flows into the alert, stored
// summary, digest and chat context) and calendar titles "Aurora: …" (so the shared school
// calendar shows whose event it is). Valentina's mail is left exactly as it always was.
public class EmailMonitorChildTaggingTests
{
    private const string AuroraSender = "mis.noreply@gov.mt";
    private const string ValentinaSender = "noreply@myschoolmanagement.com";

    private readonly IGmailReaderService _gmail = Substitute.For<IGmailReaderService>();
    private readonly ISummarizerService _summarizer = Substitute.For<ISummarizerService>();
    private readonly ICalendarService _calendar = Substitute.For<ICalendarService>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly IStateService _state = Substitute.For<IStateService>();

    // What the summarizer saw (subject + child at call time) and the titles the calendar got
    private readonly List<(string Subject, string? Child)> _summarized = [];
    private readonly List<List<string>> _calendarTitles = [];

    public EmailMonitorChildTaggingTests()
    {
        _calendar.When(c => c.ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), Arg.Any<string>()))
            .Do(ci => _calendarTitles.Add(ci.Arg<List<CalendarEventInfo>>().Select(e => e.Title).ToList()));
        _state.GetAllCalendarEventMappingsAsync().Returns(_ => new List<CalendarEventEntity>());
        _calendar.GetSchoolEventsAsync(default, default).ReturnsForAnyArgs(_ => new List<Event>());
    }

    private EmailMonitorFunction CreateFunction(Action<AlfredOptions>? mutate = null) =>
        new(_gmail, _summarizer, _calendar, _notifications, _state,
            Options(o =>
            {
                o.PersonalTelegramChatId = "777";
                mutate?.Invoke(o);
            }),
            NullLogger<EmailMonitorFunction>.Instance);

    private static TimerInfo Timer => new();

    // Records what the summarizer saw at call time (subject + child), then answers with the digest
    private void Summarizes(SchoolEmail email, EmailDigest digest) =>
        _summarizer.SummarizeEmailAsync(email).Returns(_ =>
        {
            _summarized.Add((email.Subject, email.Child));
            return digest;
        });

    private static CalendarEventInfo Event(string title, DateTime date) =>
        new() { Title = title, Description = "", Date = date, Action = CalendarEventAction.Create };

    private static DateTime TodayMalta() =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;

    // ---- TagChild ----

    [Fact]
    public void TagChild_AurorasSchool_MarksTheEmailAndTagsTheSubject()
    {
        var email = Email(subject: "Kinder outing", senderEmail: AuroraSender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions());

        Assert.Equal("Aurora", email.Child);
        Assert.Equal("[Aurora] Kinder outing", email.Subject);
    }

    [Theory]
    [InlineData("MIS.NoReply@Gov.MT")]
    [InlineData(" mis.noreply@gov.mt ")]
    public void TagChild_SenderCaseAndWhitespaceDoNotMatter(string sender)
    {
        var email = Email(subject: "Notice", senderEmail: sender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions());

        Assert.Equal("Aurora", email.Child);
        Assert.Equal("[Aurora] Notice", email.Subject);
    }

    [Fact]
    public void TagChild_ValentinasSchool_LeavesTheEmailUntagged()
    {
        var email = Email(subject: "Weekly plan", senderEmail: ValentinaSender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions());

        Assert.Null(email.Child);
        Assert.Equal("Weekly plan", email.Subject);
    }

    [Fact]
    public void TagChild_ValentinasEmail_ClearsAStaleChild()
    {
        var email = Email(subject: "Weekly plan", senderEmail: ValentinaSender);
        email.Child = "Aurora";

        EmailMonitorFunction.TagChild(email, new AlfredOptions());

        Assert.Null(email.Child);
        Assert.Equal("Weekly plan", email.Subject);
    }

    [Theory]
    [InlineData("[Aurora] Kinder outing")]
    [InlineData("[aurora] Kinder outing")]
    public void TagChild_AlreadyTaggedSubject_IsNotTaggedTwice(string subject)
    {
        var email = Email(subject: subject, senderEmail: AuroraSender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions());
        EmailMonitorFunction.TagChild(email, new AlfredOptions());

        Assert.Equal("Aurora", email.Child);
        Assert.Equal(subject, email.Subject);
    }

    [Fact]
    public void TagChild_AuroraSenderNotConfigured_LeavesMinistryMailUntagged()
    {
        var email = Email(subject: "Notice", senderEmail: AuroraSender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions { AuroraSchoolEmailSender = "" });

        Assert.Null(email.Child);
        Assert.Equal("Notice", email.Subject);
    }

    [Fact]
    public void TagChild_AuroraSenderSameAsValentinas_TagsNothing()
    {
        var email = Email(subject: "Weekly plan", senderEmail: ValentinaSender);

        EmailMonitorFunction.TagChild(email, new AlfredOptions { AuroraSchoolEmailSender = ValentinaSender });

        Assert.Null(email.Child);
        Assert.Equal("Weekly plan", email.Subject);
    }

    // ---- TagEventTitles ----

    [Fact]
    public void TagEventTitles_ForAurora_PrefixesEveryTitle()
    {
        var events = new List<CalendarEventInfo>
        {
            Event("Outing: Zoo", new DateTime(2027, 3, 1)),
            Event("Carnival Party", new DateTime(2027, 3, 2))
        };

        EmailMonitorFunction.TagEventTitles(events, "Aurora");

        Assert.Equal(new[] { "Aurora: Outing: Zoo", "Aurora: Carnival Party" }, events.Select(e => e.Title));
    }

    [Theory]
    [InlineData("Aurora: Outing: Zoo")]
    [InlineData("aurora: Outing: Zoo")]
    public void TagEventTitles_AlreadyTagged_IsNotTaggedTwice(string title)
    {
        var events = new List<CalendarEventInfo> { Event(title, new DateTime(2027, 3, 1)) };

        EmailMonitorFunction.TagEventTitles(events, "Aurora");

        Assert.Equal(title, Assert.Single(events).Title);
    }

    [Fact]
    public void TagEventTitles_ForValentina_LeavesTitlesUntouched()
    {
        // Her existing events are matched by a hash of the title — tagging would orphan them
        var events = new List<CalendarEventInfo> { Event("Outing: Zoo Year 2", new DateTime(2027, 3, 1)) };

        EmailMonitorFunction.TagEventTitles(events, null);

        Assert.Equal("Outing: Zoo Year 2", Assert.Single(events).Title);
    }

    [Fact]
    public void TagEventTitles_NoEvents_IsHarmless()
    {
        var events = new List<CalendarEventInfo>();

        EmailMonitorFunction.TagEventTitles(events, "Aurora");

        Assert.Empty(events);
    }

    // ---- Fresh mail ----

    [Fact]
    public async Task AurorasEmail_IsSummarizedAsHersAndStoredWithTheTaggedSubject()
    {
        var email = Email(messageId: "a1", threadId: "ta1", subject: "Kinder outing", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        Summarizes(email, Digest("outing summary", category: "outing"));

        await CreateFunction().Run(Timer);

        // The summarizer must already know whose email it is — it picks the prompt by child
        Assert.Equal(("[Aurora] Kinder outing", "Aurora"), Assert.Single(_summarized));
        await _state.Received(1).MarkEmailProcessedAsync(
            "a1", "[Aurora] Kinder outing", email.SenderName, "outing summary", null, "outing", "ta1");
    }

    [Fact]
    public async Task AurorasEmail_CalendarEventsAreTaggedBeforeReachingTheCalendar()
    {
        var email = Email(messageId: "a1", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        Summarizes(email, Digest(calendarEvents:
        [
            Event("Outing: Zoo", new DateTime(2100, 3, 1)),
            Event("Holiday: Carnival", new DateTime(2100, 3, 2))
        ]));

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { "Aurora: Outing: Zoo", "Aurora: Holiday: Carnival" }, Assert.Single(_calendarTitles));
        await _calendar.Received(1).ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "a1");
    }

    [Fact]
    public async Task AurorasEmail_UpdatesAndCancellationsAreTaggedToo()
    {
        // Updates and deletes find her existing events by title hash; an untagged title
        // would miss the "Aurora: …" event created earlier (or hit Valentina's)
        var email = Email(messageId: "a2", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        var moved = Event("Outing: Zoo", new DateTime(2100, 3, 5));
        moved.Action = CalendarEventAction.Update;
        var cancelled = Event("Carnival Party", new DateTime(2100, 3, 2));
        cancelled.Action = CalendarEventAction.Delete;
        List<(string Title, CalendarEventAction Action)>? seen = null;
        _calendar.When(c => c.ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "a2"))
            .Do(ci => seen = ci.Arg<List<CalendarEventInfo>>().Select(e => (e.Title, e.Action)).ToList());
        Summarizes(email, Digest(calendarEvents: [moved, cancelled]));

        await CreateFunction().Run(Timer);

        Assert.Equal(new[]
        {
            ("Aurora: Outing: Zoo", CalendarEventAction.Update),
            ("Aurora: Carnival Party", CalendarEventAction.Delete)
        }, seen);
    }

    [Fact]
    public void TagEventTitles_TagsEveryActionNotJustCreates()
    {
        var update = Event("Outing: Zoo", new DateTime(2027, 3, 1));
        update.Action = CalendarEventAction.Update;
        var delete = Event("Carnival Party", new DateTime(2027, 3, 2));
        delete.Action = CalendarEventAction.Delete;
        var events = new List<CalendarEventInfo> { update, delete };

        EmailMonitorFunction.TagEventTitles(events, "Aurora");

        Assert.Equal(new[] { "Aurora: Outing: Zoo", "Aurora: Carnival Party" }, events.Select(e => e.Title));
        Assert.Equal(new[] { CalendarEventAction.Update, CalendarEventAction.Delete }, events.Select(e => e.Action));
    }

    [Fact]
    public async Task Rescan_AurorasUpcomingUpdatesAndCancellations_AreTagged()
    {
        StartRescan();
        _gmail.GetNewEmailsAsync().Returns([]);
        var email = Email(messageId: "r2", senderEmail: AuroraSender);
        _gmail.GetSchoolRescanBatchAsync(default, default, default)
            .ReturnsForAnyArgs(new SchoolRescanBatch([email], "r2", HasMore: true));
        var moved = Event("Outing: Farm", TodayMalta().AddDays(12));
        moved.Action = CalendarEventAction.Update;
        var cancelled = Event("Sports Day", TodayMalta().AddDays(20));
        cancelled.Action = CalendarEventAction.Delete;
        Summarizes(email, Digest(calendarEvents: [moved, cancelled]));

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { "Aurora: Outing: Farm", "Aurora: Sports Day" }, Assert.Single(_calendarTitles));
    }

    [Fact]
    public async Task AurorasUrgentEmail_AlertsWithTheSummary()
    {
        var email = Email(messageId: "a1", threadId: "ta1", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        Summarizes(email, Digest("AURORA URGENT", requiresImmediateAlert: true));

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendAlertAsync(Arg.Is<string>(m =>
            m.StartsWith("AURORA URGENT") && m.Contains(GmailLinks.ForThread("ta1"))));
        await _gmail.Received(1).MarkAsReadAndLabelAsync("a1", Arg.Any<string>());
    }

    [Fact]
    public async Task ValentinasEmail_IsUntouched()
    {
        var email = Email(messageId: "v1", threadId: "tv1", subject: "Weekly plan", senderEmail: ValentinaSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        Summarizes(email, Digest("plan", category: "weekly-plan",
            calendarEvents: [Event("Outing: Zoo Year 2", new DateTime(2100, 3, 1))]));

        await CreateFunction().Run(Timer);

        Assert.Equal(("Weekly plan", (string?)null), Assert.Single(_summarized));
        Assert.Equal(new[] { "Outing: Zoo Year 2" }, Assert.Single(_calendarTitles));
        await _state.Received(1).MarkEmailProcessedAsync(
            "v1", "Weekly plan", email.SenderName, "plan", null, "weekly-plan", "tv1");
    }

    [Fact]
    public async Task MixedBatch_TagsOnlyAurorasEmail()
    {
        var valentina = Email(messageId: "v1", subject: "Weekly plan", senderEmail: ValentinaSender);
        var aurora = Email(messageId: "a1", subject: "Kinder notice", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([valentina, aurora]);
        Summarizes(valentina, Digest(calendarEvents: [Event("Sports Day", new DateTime(2100, 3, 1))]));
        Summarizes(aurora, Digest(calendarEvents: [Event("Sports Day", new DateTime(2100, 3, 1))]));

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { ("Weekly plan", (string?)null), ("[Aurora] Kinder notice", "Aurora") }, _summarized);
        Assert.Equal(new[] { "Sports Day" }, _calendarTitles[0]);
        Assert.Equal(new[] { "Aurora: Sports Day" }, _calendarTitles[1]);
    }

    [Fact]
    public async Task AuroraSenderBlank_MinistryMailIsTreatedAsValentinas()
    {
        var email = Email(messageId: "a1", subject: "Notice", senderEmail: AuroraSender);
        _gmail.GetNewEmailsAsync().Returns([email]);
        Summarizes(email, Digest(calendarEvents: [Event("Open Day", new DateTime(2100, 3, 1))]));

        await CreateFunction(o => o.AuroraSchoolEmailSender = "").Run(Timer);

        Assert.Equal(("Notice", (string?)null), Assert.Single(_summarized));
        Assert.Equal(new[] { "Open Day" }, Assert.Single(_calendarTitles));
    }

    // ---- /school-rescan batch ----

    private void StartRescan() =>
        _state.GetSchoolRescanStateAsync().Returns(_ => new SchoolRescanStateEntity
        {
            WindowStart = new DateTimeOffset(2026, 8, 31, 22, 0, 0, TimeSpan.Zero),
            RequestedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
        });

    [Fact]
    public async Task Rescan_AurorasEmail_IsReReadAsHersWithTaggedUpcomingEvents()
    {
        StartRescan();
        _gmail.GetNewEmailsAsync().Returns([]);
        var received = new DateTimeOffset(2026, 10, 5, 9, 0, 0, TimeSpan.Zero);
        var email = Email(messageId: "r1", threadId: "tr1", subject: "Kinder calendar", senderEmail: AuroraSender, receivedDate: received);
        _gmail.GetSchoolRescanBatchAsync(default, default, default)
            .ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        var today = TodayMalta();
        Summarizes(email, Digest("re-read", category: "event", calendarEvents:
        [
            Event("Outing: Farm", today.AddDays(-5)),   // past: dropped
            Event("Holiday: Carnival", today.AddDays(30))
        ]));

        await CreateFunction().Run(Timer);

        Assert.Equal(("[Aurora] Kinder calendar", "Aurora"), Assert.Single(_summarized));
        Assert.Equal(new[] { "Aurora: Holiday: Carnival" }, Assert.Single(_calendarTitles));
        await _state.Received(1).MarkEmailProcessedAsync(
            "r1", "[Aurora] Kinder calendar", email.SenderName, "re-read", null, "event", "tr1", received);
        // A rescan is quiet regardless of whose email it is
        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
    }

    [Fact]
    public async Task Rescan_ValentinasEmail_IsUntouched()
    {
        StartRescan();
        _gmail.GetNewEmailsAsync().Returns([]);
        var email = Email(messageId: "r1", subject: "Weekly plan", senderEmail: ValentinaSender);
        _gmail.GetSchoolRescanBatchAsync(default, default, default)
            .ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        Summarizes(email, Digest(calendarEvents:
            [Event("Concert Year 2", TodayMalta().AddDays(10))]));

        await CreateFunction().Run(Timer);

        Assert.Equal(("Weekly plan", (string?)null), Assert.Single(_summarized));
        Assert.Equal(new[] { "Concert Year 2" }, Assert.Single(_calendarTitles));
    }
}
