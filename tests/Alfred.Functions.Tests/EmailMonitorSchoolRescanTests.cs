using Alfred.Functions.Configuration;
using Alfred.Functions.Functions;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Gmail;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.State;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Google.Apis.Calendar.v3.Data;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NSubstitute.ExceptionExtensions;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// The "/school-rescan" sweep piggybacks on EmailMonitor: each run re-summarizes one
// batch of this school year's school emails, quietly — only upcoming events are fed to
// the calendar, summaries are stored backdated to the receive date, nothing alerts and
// nothing is relabeled. The marker row carries the cursor between runs.
public class EmailMonitorSchoolRescanTests
{
    private const long PersonalChatId = 777;

    private readonly IGmailReaderService _gmail = Substitute.For<IGmailReaderService>();
    private readonly ISummarizerService _summarizer = Substitute.For<ISummarizerService>();
    private readonly ICalendarService _calendar = Substitute.For<ICalendarService>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly IStateService _state = Substitute.For<IStateService>();

    private static readonly DateTimeOffset WindowStart = new(2026, 8, 31, 22, 0, 0, TimeSpan.Zero); // 1 Sep 2026, Malta

    // Backing store for the single-row marker, so Get/Save/Clear behave like the real table
    private SchoolRescanStateEntity? _marker;

    // (LastMessageId, ProcessedCount) at the moment of each save, in order
    private readonly List<(string? Cursor, int Count)> _saves = [];

    public EmailMonitorSchoolRescanTests()
    {
        _gmail.GetNewEmailsAsync().Returns([]);
        // Each read hands out a copy, like a real table read, so only an explicit Save persists progress
        _state.GetSchoolRescanStateAsync().Returns(_ => _marker is null ? null : Copy(_marker));
        _state.When(s => s.SaveSchoolRescanStateAsync(Arg.Any<SchoolRescanStateEntity>()))
            .Do(ci =>
            {
                var saved = ci.Arg<SchoolRescanStateEntity>();
                _saves.Add((saved.LastMessageId, saved.ProcessedCount));
                _marker = Copy(saved);
            });
        _state.When(s => s.ClearSchoolRescanStateAsync()).Do(_ => _marker = null);
        // An empty calendar and mapping table unless a test says otherwise (the real services never return null)
        _state.GetAllCalendarEventMappingsAsync().Returns(_ => new List<CalendarEventEntity>());
        _calendar.GetSchoolEventsAsync(default, default).ReturnsForAnyArgs(_ => new List<Event>());
    }

    private EmailMonitorFunction CreateFunction(string personalChatId = "777") =>
        new(_gmail, _summarizer, _calendar, _notifications, _state,
            Options(o => o.PersonalTelegramChatId = personalChatId),
            NullLogger<EmailMonitorFunction>.Instance);

    private static TimerInfo Timer => new();

    private static SchoolRescanStateEntity Copy(SchoolRescanStateEntity e) => new()
    {
        WindowStart = e.WindowStart,
        RequestedAt = e.RequestedAt,
        LastMessageId = e.LastMessageId,
        ProcessedCount = e.ProcessedCount,
        DeletionPending = e.DeletionPending,
        FailedEmails = e.FailedEmails
    };

    private void StartRescan(string? lastMessageId = null, int processedCount = 0, string? failedEmails = null) =>
        _marker = new SchoolRescanStateEntity
        {
            WindowStart = WindowStart,
            RequestedAt = WindowStart.AddDays(100),
            LastMessageId = lastMessageId,
            ProcessedCount = processedCount,
            FailedEmails = failedEmails
        };

    // A "/school-rescan confirm" landing mid-batch: a brand-new marker from the start
    private void RestartRescan() =>
        _marker = new SchoolRescanStateEntity
        {
            WindowStart = WindowStart,
            RequestedAt = WindowStart.AddDays(100).AddHours(1),
        };

    private static DateTime TodayMalta()
    {
        var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
        return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, maltaTz).Date;
    }

    private static CalendarEventInfo Event(string title, DateTime date, CalendarEventAction action = CalendarEventAction.Create) =>
        new() { Title = title, Description = "", Date = date, Action = action };

    private static Event AllDay(string id, string? summary, string date) =>
        new() { Id = id, Summary = summary, Start = new EventDateTime { Date = date } };

    private static Event Timed(string id, string? summary, DateTimeOffset start) =>
        new() { Id = id, Summary = summary, Start = new EventDateTime { DateTimeDateTimeOffset = start } };

    // Marks these Google event ids as Alfred's: the CalendarEvents table has a mapping pointing at each
    private void MapAsAlfreds(params string[] eventIds) =>
        _state.GetAllCalendarEventMappingsAsync().Returns(_ => eventIds
            .Select((id, i) => new CalendarEventEntity { RowKey = $"hash-{i}", GoogleEventId = id })
            .ToList());

    [Fact]
    public async Task NoRescanRunning_NeverFetchesARescanBatch()
    {
        await CreateFunction().Run(Timer);

        await _gmail.DidNotReceiveWithAnyArgs().GetSchoolRescanBatchAsync(default, default, default);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
    }

    [Fact]
    public async Task WipeStillPending_TheSweepWaits()
    {
        StartRescan();
        _marker!.DeletionPending = true;

        await CreateFunction().Run(Timer);

        // Rebuilding on a half-wiped calendar would duplicate the events still to be deleted
        await _gmail.DidNotReceiveWithAnyArgs().GetSchoolRescanBatchAsync(default, default, default);
        await _summarizer.DidNotReceiveWithAnyArgs().SummarizeEmailAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        Assert.NotNull(_marker);
    }

    [Fact]
    public async Task RescanBatch_AsksForTheNextBatchAfterTheCursor()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 8);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], "m-prev", HasMore: true));

        await CreateFunction().Run(Timer);

        await _gmail.Received(1).GetSchoolRescanBatchAsync(WindowStart, "m-prev", EmailMonitorFunction.SchoolRescanBatchSize);
    }

    [Fact]
    public async Task RescanBatch_RunsEvenWhenThereIsNoNewMail()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest("re-read"));

        await CreateFunction().Run(Timer);

        await _summarizer.Received(1).SummarizeEmailAsync(email);
    }

    [Fact]
    public async Task RescanBatch_StillRunsWhenTheFreshMailFetchFails()
    {
        StartRescan();
        _gmail.GetNewEmailsAsync().ThrowsAsync(new HttpRequestException("gmail 500"));
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: true));

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendErrorAsync(Arg.Is<string>(m => m.Contains("gmail 500")));
        await _gmail.ReceivedWithAnyArgs(1).GetSchoolRescanBatchAsync(default, default, default);
    }

    [Fact]
    public async Task RescanEmail_OnlyUpcomingEventsReachTheCalendar()
    {
        StartRescan();
        var today = TodayMalta();
        var past = Event("Outing: Zoo Year 2", today.AddDays(-3));
        var dueToday = Event("Mufti Day", today);
        var future = Event("Concert Year 2", today.AddDays(20));
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest(calendarEvents: [past, dueToday, future]));

        await CreateFunction().Run(Timer);

        await _calendar.Received(1).ProcessEventsAsync(
            Arg.Is<List<CalendarEventInfo>>(l => l.Count == 2 && l.Contains(dueToday) && l.Contains(future)),
            "r1");
    }

    [Fact]
    public async Task RescanEmail_ReplaysUpcomingUpdatesAndCancellationsThroughTheNormalPipeline()
    {
        StartRescan();
        var today = TodayMalta();
        var create = Event("Concert Year 2", today.AddDays(10));
        var moved = Event("Outing: Zoo Year 2", today.AddDays(12), CalendarEventAction.Update);
        var cancelled = Event("Mufti Day", today.AddDays(14), CalendarEventAction.Delete);
        var pastCancellation = Event("Bake Sale", today.AddDays(-1), CalendarEventAction.Delete);
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest(calendarEvents: [create, moved, cancelled, pastCancellation]));

        await CreateFunction().Run(Timer);

        // The calendar was wiped first, so each email's actions are replayed in order — not create-only
        await _calendar.Received(1).ProcessEventsAsync(
            Arg.Is<List<CalendarEventInfo>>(l => l.SequenceEqual(new[] { create, moved, cancelled })), "r1");
    }

    [Fact]
    public async Task RescanEmails_ReplayTheirCalendarActionsInReceiveOrder()
    {
        StartRescan();
        var today = TodayMalta();
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        _summarizer.SummarizeEmailAsync(a).Returns(Digest(calendarEvents: [Event("Concert Year 2", today.AddDays(10))]));
        _summarizer.SummarizeEmailAsync(b).Returns(Digest(calendarEvents:
            [Event("Concert Year 2", today.AddDays(11), CalendarEventAction.Update)]));

        await CreateFunction().Run(Timer);

        // A later email's change must land after the earlier email created the event
        Received.InOrder(() =>
        {
            _calendar.ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "r1");
            _calendar.ProcessEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "r2");
        });
    }

    [Fact]
    public async Task RescanEmail_CalendarFailure_KeepsTheOldSummaryButMovesTheCursorOn()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest(calendarEvents: [Event("Concert Year 2", TodayMalta().AddDays(3))]));
        _calendar.ProcessEventsAsync(default!, default!).ThrowsAsyncForAnyArgs(new HttpRequestException("calendar 500"));

        await CreateFunction().Run(Timer);

        await _state.DidNotReceiveWithAnyArgs().MarkEmailProcessedAsync(default!, default!, default!, default!);
        Assert.NotNull(_marker);
        Assert.Equal("r1", _marker.LastMessageId);
        Assert.Equal(0, _marker.ProcessedCount);
    }

    [Fact]
    public async Task RescanEmail_RefreshesTheSummaryBackdatedToTheReceiveDate_Quietly()
    {
        StartRescan();
        var received = new DateTimeOffset(2026, 9, 15, 7, 30, 0, TimeSpan.Zero);
        var email = Email(messageId: "r1", threadId: "t1", subject: "Weekly plan", receivedDate: received);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(
            Digest("fresh summary", requiresImmediateAlert: true, category: "weekly-plan", homework: "Read p.4"));

        await CreateFunction().Run(Timer);

        await _state.Received(1).MarkEmailProcessedAsync(
            "r1", "Weekly plan", email.SenderName, "fresh summary", "Read p.4", "weekly-plan", "t1", received);
        // Even an "urgent" digest never alerts during a rescan, and the email's labels/read state stay put
        await _notifications.DidNotReceiveWithAnyArgs().SendAlertAsync(default!);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
        await _gmail.DidNotReceiveWithAnyArgs().MarkAsReadAndLabelAsync(default!, default!);
        await _gmail.DidNotReceiveWithAnyArgs().LabelWithoutMarkingReadAsync(default!, default!);
    }

    [Fact]
    public async Task BatchWithMoreRemaining_SavesTheAdvancedCursorAndCount()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 8);
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        _summarizer.SummarizeEmailAsync(Arg.Any<SchoolEmail>()).Returns(Digest());

        await CreateFunction().Run(Timer);

        // Saved after each email, then once more for the finished slice
        Assert.Equal(new[] { ("r1", 9), ("r2", 10), ("r2", 10) }, _saves.Select(x => (x.Cursor!, x.Count)).ToArray());
        Assert.NotNull(_marker);
        Assert.Equal("r2", _marker.LastMessageId);
        Assert.Equal(10, _marker.ProcessedCount);
        Assert.Equal(WindowStart, _marker.WindowStart);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public async Task OneFailingEmail_IsSkippedWithoutStallingTheSweep()
    {
        StartRescan(processedCount: 0);
        var bad = Email(messageId: "bad");
        var good = Email(messageId: "good");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([bad, good], "good", HasMore: true));
        _summarizer.SummarizeEmailAsync(bad).ThrowsAsync(new InvalidOperationException("claude down"));
        _summarizer.SummarizeEmailAsync(good).Returns(Digest());

        await CreateFunction().Run(Timer);

        await _state.Received(1).MarkEmailProcessedAsync(
            "good", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<DateTimeOffset?>());
        await _state.DidNotReceive().MarkEmailProcessedAsync(
            "bad", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<DateTimeOffset?>());
        // The cursor still moves past the bad email (saved right away); only the good one counts
        Assert.Equal(new[] { ("bad", 0), ("good", 1), ("good", 1) }, _saves.Select(x => (x.Cursor!, x.Count)).ToArray());
        Assert.NotNull(_marker);
        Assert.Equal("good", _marker.LastMessageId);
        Assert.Equal(1, _marker.ProcessedCount);
        // Quiet by design: no error ping for a rescan hiccup
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task FailingEmail_IsRecordedWithItsMaltaDateAndSavedWithTheProgress()
    {
        StartRescan(failedEmails: "Earlier fail (3 Sep)");
        // 23:30 UTC on 14 Oct is already 15 Oct in Malta
        var bad = Email(messageId: "bad", subject: "Trip & <Form>", receivedDate: new DateTimeOffset(2026, 10, 14, 23, 30, 0, TimeSpan.Zero));
        var good = Email(messageId: "good");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([bad, good], "good", HasMore: true));
        _summarizer.SummarizeEmailAsync(bad).ThrowsAsync(new InvalidOperationException("claude down"));
        string? failedWhenSecondStarted = null;
        _summarizer.SummarizeEmailAsync(good).Returns(_ =>
        {
            failedWhenSecondStarted = _marker?.FailedEmails;
            return Digest();
        });

        await CreateFunction().Run(Timer);

        // Persisted straight away with the cursor, appended to earlier runs' failures
        Assert.Equal($"Earlier fail (3 Sep)\nTrip & <Form> ({new DateTime(2026, 10, 15):d MMM})", failedWhenSecondStarted);
        Assert.NotNull(_marker);
        Assert.Equal($"Earlier fail (3 Sep)\nTrip & <Form> ({new DateTime(2026, 10, 15):d MMM})", _marker.FailedEmails);
        Assert.Equal("good", _marker.LastMessageId);
    }

    [Fact]
    public async Task FirstFailingEmail_StartsTheList()
    {
        StartRescan();
        var bad = Email(messageId: "bad", subject: "Mufti Day", receivedDate: new DateTimeOffset(2026, 9, 7, 8, 0, 0, TimeSpan.Zero));
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([bad], "bad", HasMore: true));
        _summarizer.SummarizeEmailAsync(bad).ThrowsAsync(new InvalidOperationException("claude down"));

        await CreateFunction().Run(Timer);

        Assert.NotNull(_marker);
        Assert.Equal($"Mufti Day ({new DateTime(2026, 9, 7):d MMM})", _marker.FailedEmails);
    }

    [Fact]
    public async Task FinalBatch_CompletionNamesTheEmailsThatFailedToReRead()
    {
        StartRescan(processedCount: 4, failedEmails: "Trip & <Form> (15 Oct)");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.Contains("⚠️ I couldn't re-read 1 email(s)") && m.Contains("• Trip &amp; &lt;Form&gt; (15 Oct)")));
        await _state.Received(1).ClearSchoolRescanStateAsync();
    }

    [Fact]
    public async Task RestartedWhileSendingTheCompletion_DoesNotClearTheNewSweep()
    {
        StartRescan(processedCount: 6);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));
        // "/school-rescan confirm" lands between the completion send and the clear
        _notifications.When(n => n.SendMessageAsync(PersonalChatId, Arg.Any<string>())).Do(_ => RestartRescan());

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Any<string>());
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        Assert.NotNull(_marker);
        Assert.Equal(WindowStart.AddDays(100).AddHours(1), _marker.RequestedAt);
    }

    [Fact]
    public async Task CancelledWhileSendingTheCompletion_DoesNotClearAgain()
    {
        StartRescan();
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));
        _notifications.When(n => n.SendMessageAsync(PersonalChatId, Arg.Any<string>())).Do(_ => _marker = null);

        await CreateFunction().Run(Timer);

        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
    }

    [Fact]
    public async Task FinalBatch_ClearsTheMarkerAndReportsCompletionToThePersonalChat()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 41);
        var last = Email(messageId: "r-last");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([last], "r-last", HasMore: false));
        _summarizer.SummarizeEmailAsync(last).Returns(Digest());

        await CreateFunction().Run(Timer);

        await _state.Received(1).ClearSchoolRescanStateAsync();
        // The per-email progress save happens before the slice is known to be the last
        Assert.Equal(new[] { ("r-last", 42) }, _saves.Select(x => (x.Cursor!, x.Count)).ToArray());
        Assert.Null(_marker);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.Contains("School calendar rebuilt")
            && m.Contains("<b>42</b>")
            && m.Contains(SchoolProfile.YearAndClass(SchoolProfile.PlanningDate(TodayMalta())))
            && m.EndsWith("No upcoming school events came out of them.")));
    }

    [Fact]
    public async Task FinalBatch_CompletionListsTheUpcomingAlfredEventsNowOnTheCalendar()
    {
        StartRescan(processedCount: 3);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));
        _calendar.GetSchoolEventsAsync(default, default).ReturnsForAnyArgs(
        [
            AllDay("gev-concert", "Concert Year 2", "2100-05-10"),
            // 23:30 UTC is already the next day in Malta
            Timed("gev-bake", "Bake & Sell <Year 2>", new DateTimeOffset(2100, 5, 11, 23, 30, 0, TimeSpan.Zero)),
            // Hand-added by Matthew: no mapping points at it
            AllDay("hand-added", "Piano Recital", "2100-05-20"),
        ]);
        MapAsAlfreds("gev-concert", "gev-bake", "gev-already-gone");

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.Contains("Upcoming school events on the calendar now (2):")
            && m.Contains($"• {new DateTime(2100, 5, 10):ddd d MMM}: Concert Year 2")
            && m.Contains($"• {new DateTime(2100, 5, 12):ddd d MMM}: Bake &amp; Sell &lt;Year 2&gt;")
            && !m.Contains("Piano Recital")));
    }

    [Fact]
    public async Task FinalBatch_CompletionListsFromStartOfTodayInMaltaThirteenMonthsAhead()
    {
        StartRescan();
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));

        await CreateFunction().Run(Timer);

        var call = _calendar.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(ICalendarService.GetSchoolEventsAsync));
        var from = (DateTimeOffset)call.GetArguments()[0]!;
        var to = (DateTimeOffset)call.GetArguments()[1]!;
        var today = TodayMalta();
        Assert.Equal(today, from.DateTime);                       // midnight, Malta wall clock
        Assert.Equal(MaltaTz.GetUtcOffset(today), from.Offset);
        Assert.Equal(from.AddMonths(13), to);
    }

    [Fact]
    public async Task FinalBatch_CalendarListingFails_KeepsTheMarkerForTheNextRun()
    {
        StartRescan(processedCount: 9);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));
        _calendar.GetSchoolEventsAsync(default, default).ThrowsAsyncForAnyArgs(new HttpRequestException("calendar 500"));

        await CreateFunction().Run(Timer);

        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        Assert.NotNull(_marker);
        Assert.Equal(9, _marker.ProcessedCount);
    }

    [Fact]
    public async Task ProgressIsSavedBeforeTheNextEmailStarts()
    {
        StartRescan(processedCount: 4);
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        _summarizer.SummarizeEmailAsync(a).Returns(Digest());
        (string? Cursor, int Count)? storedWhenSecondStarted = null;
        _summarizer.SummarizeEmailAsync(b).Returns(_ =>
        {
            // A host kill from here on must resume after r1, not repeat it
            storedWhenSecondStarted = (_marker?.LastMessageId, _marker?.ProcessedCount ?? -1);
            return Digest();
        });

        await CreateFunction().Run(Timer);

        Assert.Equal(("r1", 5), storedWhenSecondStarted);
    }

    [Fact]
    public async Task FullyProcessedSlice_AdvancesTheCursorPastTrailingSkippedMessages()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        // r2/r3 were in the scanned slice but skipped (unprocessed or unparseable)
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r3", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest());

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { "r1", "r3" }, _saves.Select(x => x.Cursor).ToArray());
        Assert.NotNull(_marker);
        Assert.Equal("r3", _marker.LastMessageId);
    }

    [Fact]
    public async Task SliceWithNoEmailsButMoreRemaining_SavesTheScannedCursor()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 2);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], "m-next", HasMore: true));

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { ("m-next", 2) }, _saves.Select(x => (x.Cursor!, x.Count)).ToArray());
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        await _summarizer.DidNotReceiveWithAnyArgs().SummarizeEmailAsync(default!);
    }

    [Fact]
    public async Task FinalBatch_SendsTheCompletionMessageBeforeClearingTheMarker()
    {
        StartRescan(processedCount: 5);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));

        await CreateFunction().Run(Timer);

        Received.InOrder(() =>
        {
            _notifications.SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("School calendar rebuilt")));
            _state.ClearSchoolRescanStateAsync();
        });
    }

    [Fact]
    public async Task FinalBatch_CompletionSendFails_KeepsTheMarkerSoTheNextRunResends()
    {
        StartRescan(processedCount: 5);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));
        _calendar.GetSchoolEventsAsync(default, default).ReturnsForAnyArgs([AllDay("gev-concert", "Concert Year 2", "2100-10-05")]);
        MapAsAlfreds("gev-concert");
        _notifications.SendMessageAsync(default, default!).ThrowsAsyncForAnyArgs(new HttpRequestException("telegram down"));

        await CreateFunction().Run(Timer);

        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        Assert.NotNull(_marker);
        Assert.Equal(5, _marker!.ProcessedCount);

        // Next run: Telegram is back, the completion goes out with the rebuilt list, then the marker clears
        _notifications.ClearSubstitute();
        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.Contains("School calendar rebuilt") && m.Contains($"• {new DateTime(2100, 10, 5):ddd d MMM}: Concert Year 2")));
        await _state.Received(1).ClearSchoolRescanStateAsync();
        Assert.Null(_marker);
    }

    [Fact]
    public async Task FinalBatch_WithoutAPersonalChat_ClearsQuietly()
    {
        StartRescan();
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([], null, HasMore: false));

        await CreateFunction(personalChatId: "").Run(Timer);

        await _state.Received(1).ClearSchoolRescanStateAsync();
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public async Task CancelledMidBatch_IsNotResurrectedBySavingProgress()
    {
        StartRescan(processedCount: 3);
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        // "/school-rescan cancel" lands while the email is being summarized
        _summarizer.SummarizeEmailAsync(email).Returns(_ =>
        {
            _marker = null;
            return Digest();
        });

        await CreateFunction().Run(Timer);

        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
        Assert.Null(_marker);
    }

    [Fact]
    public async Task CancelledMidFinalBatch_SendsNoCompletionMessage()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: false));
        _summarizer.SummarizeEmailAsync(email).Returns(_ =>
        {
            _marker = null;
            return Digest();
        });

        await CreateFunction().Run(Timer);

        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public async Task CancelledDuringTheFirstEmail_DoesNotStartTheNextOne()
    {
        StartRescan();
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        _summarizer.SummarizeEmailAsync(a).Returns(_ =>
        {
            _marker = null;
            return Digest();
        });

        await CreateFunction().Run(Timer);

        await _summarizer.DidNotReceive().SummarizeEmailAsync(b);
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task RestartedMidBatch_LeavesTheNewSweepUntouched()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 20);
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        // "/school-rescan confirm" lands while r1 is being summarized
        _summarizer.SummarizeEmailAsync(a).Returns(_ =>
        {
            RestartRescan();
            return Digest();
        });

        await CreateFunction().Run(Timer);

        // The old run neither overwrites the fresh marker with its stale cursor nor carries on
        Assert.Empty(_saves);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        await _summarizer.DidNotReceive().SummarizeEmailAsync(b);
        Assert.NotNull(_marker);
        Assert.Null(_marker.LastMessageId);
        Assert.Equal(0, _marker.ProcessedCount);
        Assert.Equal(WindowStart.AddDays(100).AddHours(1), _marker.RequestedAt);
    }

    [Fact]
    public async Task RestartedMidFinalBatch_NeitherClearsTheNewSweepNorReportsCompletion()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: false));
        _summarizer.SummarizeEmailAsync(email).Returns(_ =>
        {
            RestartRescan();
            return Digest();
        });

        await CreateFunction().Run(Timer);

        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
        Assert.NotNull(_marker);
    }

    [Fact]
    public async Task MarkerReadBackWithSubSecondDrift_IsStillThisSweep()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        // Storage round-trips can shave sub-second precision off the timestamp
        _summarizer.SummarizeEmailAsync(email).Returns(_ =>
        {
            _marker!.RequestedAt = _marker.RequestedAt.AddMilliseconds(-400);
            return Digest();
        });

        await CreateFunction().Run(Timer);

        Assert.Equal(new[] { "r1", "r1" }, _saves.Select(x => x.Cursor).ToArray());
    }

    [Fact]
    public async Task BatchFetchFailure_LeavesTheMarkerForTheNextRunToRetry()
    {
        StartRescan(lastMessageId: "m-prev", processedCount: 5);
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ThrowsAsyncForAnyArgs(new HttpRequestException("gmail 503"));

        await CreateFunction().Run(Timer);

        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
        Assert.NotNull(_marker);
        Assert.Equal("m-prev", _marker.LastMessageId);
        Assert.Equal(5, _marker.ProcessedCount);
    }

    [Fact]
    public async Task StateReadFailure_SkipsTheRescanWithoutThrowing()
    {
        _state.GetSchoolRescanStateAsync().ThrowsAsync(new InvalidOperationException("table down"));

        await CreateFunction().Run(Timer);

        await _gmail.DidNotReceiveWithAnyArgs().GetSchoolRescanBatchAsync(default, default, default);
    }

    // ---- Completion message ----

    private static readonly TimeZoneInfo MaltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");

    private static SchoolRescanStateEntity Finished(int processed) => new()
    {
        WindowStart = WindowStart,
        ProcessedCount = processed
    };

    [Fact]
    public void CompletionMessage_WithNoUpcomingEvents_SaysNoneCameOutOfThem()
    {
        var today = new DateTime(2026, 12, 14);

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(7), MaltaTz, today, []);

        // Window start is 31 Aug 22:00 UTC, i.e. 1 Sep in Malta
        Assert.StartsWith($"🏫 School calendar rebuilt — I re-read <b>7</b> school emails since {new DateTime(2026, 9, 1):d MMM yyyy} as Year 2 (Roses class)", message);
        Assert.EndsWith("No upcoming school events came out of them.", message);
        Assert.DoesNotContain("•", message);
    }

    [Fact]
    public void CompletionMessage_InTheSummerBreak_NamesTheComingYearGroup()
    {
        var july = new DateTime(2026, 7, 20);

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(3), MaltaTz, july, []);

        // July 2026 is still Year 1 on the calendar, but the rescan planned for Year 2
        Assert.Contains("as Year 2 (Roses class)", message);
        Assert.DoesNotContain("Year 1", message);
    }

    [Fact]
    public void CompletionMessage_NamesBothGirlsLevels()
    {
        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(4), MaltaTz, new DateTime(2026, 12, 14), []);

        Assert.Contains("as Year 2 (Roses class) for Valentina (Aurora's as Kinder 1 (KG1)) and refreshed", message);
    }

    [Fact]
    public void CompletionMessage_InTheSummerBreak_NamesBothGirlsComingLevels()
    {
        // July 2027: the rescan plans for 2027/28 — Valentina's Year 3, Aurora's KG2
        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(4), MaltaTz, new DateTime(2027, 7, 20), []);

        Assert.Contains("as Year 3 for Valentina (Aurora's as Kinder 2 (KG2))", message);
        Assert.DoesNotContain("Kinder 1", message);
    }

    [Fact]
    public void CompletionMessage_ListsTheEventsHtmlEncoded()
    {
        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(12), MaltaTz, new DateTime(2026, 12, 14), ["Fri 7 May: Bake & Sell <Year 2>", "Mon 10 May: Mufti Day"]);

        Assert.Contains("Upcoming school events on the calendar now (2):\n", message);
        Assert.EndsWith("• Fri 7 May: Bake &amp; Sell &lt;Year 2&gt;\n• Mon 10 May: Mufti Day", message);
        Assert.DoesNotContain("<Year 2>", message);
        Assert.DoesNotContain("No upcoming school events", message);
    }

    [Fact]
    public void CompletionMessage_ListsFailedEmailsEncodedBeforeTheEvents()
    {
        var rescan = Finished(9);
        rescan.FailedEmails = "Trip & <Form> (15 Oct)\n\nMufti Day (7 Sep)";

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            rescan, MaltaTz, new DateTime(2026, 12, 14), ["Fri 7 May: Concert"]);

        // Blank lines aren't emails
        Assert.Contains("⚠️ I couldn't re-read 2 email(s), so their events may be missing — check these by hand:\n"
            + "• Trip &amp; &lt;Form&gt; (15 Oct)\n• Mufti Day (7 Sep)\n\n", message);
        Assert.True(message.IndexOf("couldn't re-read", StringComparison.Ordinal)
            < message.IndexOf("Upcoming school events on the calendar now", StringComparison.Ordinal));
        Assert.DoesNotContain("<Form>", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n")]
    public void CompletionMessage_WithoutFailures_HasNoWarning(string? failedEmails)
    {
        var rescan = Finished(9);
        rescan.FailedEmails = failedEmails;

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(rescan, MaltaTz, new DateTime(2026, 12, 14), []);

        Assert.DoesNotContain("⚠️", message);
        Assert.DoesNotContain("couldn't re-read", message);
    }

    [Fact]
    public void CompletionMessage_CapsTheListAndCountsTheRest()
    {
        var lines = Enumerable.Range(1, EmailMonitorFunction.MaxListedRescanEvents + 5).Select(i => $"Mon 1 Jun: Event {i}").ToList();

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(80), MaltaTz, new DateTime(2026, 12, 14), lines);

        Assert.Contains($"on the calendar now ({EmailMonitorFunction.MaxListedRescanEvents + 5})", message);
        Assert.Equal(EmailMonitorFunction.MaxListedRescanEvents, message.Split('\n').Count(l => l.StartsWith("• ")));
        Assert.Contains($"• Mon 1 Jun: Event {EmailMonitorFunction.MaxListedRescanEvents}\n", message);
        Assert.DoesNotContain($"Event {EmailMonitorFunction.MaxListedRescanEvents + 1}", message);
        Assert.EndsWith("…and 5 more.", message);
    }

    [Fact]
    public void CompletionMessage_ExactlyAtTheCap_ListsEverythingWithoutAnOverflowLine()
    {
        var lines = Enumerable.Range(1, EmailMonitorFunction.MaxListedRescanEvents).Select(i => $"Mon 1 Jun: Event {i}").ToList();

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(30), MaltaTz, new DateTime(2026, 12, 14), lines);

        Assert.EndsWith($"• Mon 1 Jun: Event {EmailMonitorFunction.MaxListedRescanEvents}", message);
        Assert.DoesNotContain("more.", message);
    }

    // ---- Event description ----

    [Fact]
    public void DescribeEvent_TimedEvent_UsesTheMaltaDate()
    {
        // 23:30 UTC on 11 May is 01:30 on 12 May in Malta (CEST)
        var ev = Timed("e1", "Concert", new DateTimeOffset(2100, 5, 11, 23, 30, 0, TimeSpan.Zero));

        Assert.Equal($"{new DateTime(2100, 5, 12):ddd d MMM}: Concert", EmailMonitorFunction.DescribeEvent(ev, MaltaTz));
    }

    [Fact]
    public void DescribeEvent_TimedEventInWinter_UsesTheMaltaDate()
    {
        // 23:30 UTC on 31 Dec is 00:30 on 1 Jan in Malta (CET, +1)
        var ev = Timed("e1", "New Year Mass", new DateTimeOffset(2099, 12, 31, 23, 30, 0, TimeSpan.Zero));

        Assert.Equal($"{new DateTime(2100, 1, 1):ddd d MMM}: New Year Mass", EmailMonitorFunction.DescribeEvent(ev, MaltaTz));
    }

    [Fact]
    public void DescribeEvent_AllDayEvent_UsesItsDateAsIs()
    {
        var ev = AllDay("e1", "Field Day", "2100-05-10");

        Assert.Equal($"{new DateTime(2100, 5, 10):ddd d MMM}: Field Day", EmailMonitorFunction.DescribeEvent(ev, MaltaTz));
    }

    [Fact]
    public void DescribeEvent_UntitledEvent_SaysSo()
    {
        Assert.Equal($"{new DateTime(2100, 5, 10):ddd d MMM}: (untitled)",
            EmailMonitorFunction.DescribeEvent(AllDay("e1", null, "2100-05-10"), MaltaTz));
    }

    [Fact]
    public void DescribeEvent_WithoutAUsableStart_ShowsAQuestionMark()
    {
        Assert.Equal("?: Disco", EmailMonitorFunction.DescribeEvent(new Event { Id = "e1", Summary = "Disco" }, MaltaTz));
        Assert.Equal("?: Disco", EmailMonitorFunction.DescribeEvent(AllDay("e2", "Disco", "not-a-date"), MaltaTz));
    }

    [Fact]
    public void DescribeEvent_LeavesHtmlEncodingToTheCaller()
    {
        // Callers encode the whole line once; encoding here too would double-escape
        Assert.EndsWith(": A & B", EmailMonitorFunction.DescribeEvent(AllDay("e1", "A & B", "2100-05-10"), MaltaTz));
    }
}
