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
using NSubstitute;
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
        // Nothing inserted unless a test says otherwise (the real service never returns null)
        _calendar.CreateSchoolEventsAsync(default!, default!).ReturnsForAnyArgs(_ => new List<CalendarEventInfo>());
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
        AddedEvents = e.AddedEvents
    };

    private void StartRescan(string? lastMessageId = null, int processedCount = 0, string? addedEvents = null) =>
        _marker = new SchoolRescanStateEntity
        {
            WindowStart = WindowStart,
            RequestedAt = WindowStart.AddDays(100),
            LastMessageId = lastMessageId,
            ProcessedCount = processedCount,
            AddedEvents = addedEvents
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

    private static CalendarEventInfo Event(string title, DateTime date) =>
        new() { Title = title, Description = "", Date = date, Action = CalendarEventAction.Create };

    [Fact]
    public async Task NoRescanRunning_NeverFetchesARescanBatch()
    {
        await CreateFunction().Run(Timer);

        await _gmail.DidNotReceiveWithAnyArgs().GetSchoolRescanBatchAsync(default, default, default);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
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

        await _calendar.Received(1).CreateSchoolEventsAsync(
            Arg.Is<List<CalendarEventInfo>>(l => l.Count == 2 && l.Contains(dueToday) && l.Contains(future)),
            "r1");
        // Create-only mode: an old email's updates/deletions never go through the full pipeline
        await _calendar.DidNotReceiveWithAnyArgs().ProcessEventsAsync(default!, default!);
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
            m.Contains("School rescan finished")
            && m.Contains("<b>42</b>")
            && m.Contains(SchoolProfile.YearAndClass(SchoolProfile.PlanningDate(TodayMalta())))
            && m.Contains("No upcoming events were missing")));
    }

    [Fact]
    public async Task FinalBatch_CompletionListsEveryEventTheSweepAdded()
    {
        StartRescan(processedCount: 3, addedEvents: "Mon 5 Oct: Concert Year 2");
        var last = Email(messageId: "r-last");
        var ev = Event("Bake & Sell Year 2", new DateTime(2100, 5, 10));
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([last], "r-last", HasMore: false));
        _summarizer.SummarizeEmailAsync(last).Returns(Digest(calendarEvents: [ev]));
        _calendar.CreateSchoolEventsAsync(default!, default!).ReturnsForAnyArgs([ev]);

        await CreateFunction().Run(Timer);

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.Contains("Added 2 upcoming event(s)")
            && m.Contains("• Mon 5 Oct: Concert Year 2")
            && m.Contains($"• {new DateTime(2100, 5, 10):ddd d MMM}: Bake &amp; Sell Year 2")));
    }

    [Fact]
    public async Task AddedEvents_AreAppendedAcrossEmailsAndRuns()
    {
        StartRescan(addedEvents: "Mon 5 Oct: Earlier run");
        var a = Email(messageId: "r1");
        var b = Email(messageId: "r2");
        var evA = Event("Outing: Zoo Year 2", new DateTime(2100, 5, 10));
        var evB1 = Event("Concert Year 2", new DateTime(2100, 6, 1));
        var evB2 = Event("Mufti Day", new DateTime(2100, 6, 2));
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([a, b], "r2", HasMore: true));
        _summarizer.SummarizeEmailAsync(a).Returns(Digest(calendarEvents: [evA]));
        _summarizer.SummarizeEmailAsync(b).Returns(Digest(calendarEvents: [evB1, evB2]));
        _calendar.CreateSchoolEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "r1").Returns([evA]);
        _calendar.CreateSchoolEventsAsync(Arg.Any<List<CalendarEventInfo>>(), "r2").Returns([evB1, evB2]);

        await CreateFunction().Run(Timer);

        Assert.NotNull(_marker);
        Assert.Equal(
            string.Join("\n",
                "Mon 5 Oct: Earlier run",
                $"{new DateTime(2100, 5, 10):ddd d MMM}: Outing: Zoo Year 2",
                $"{new DateTime(2100, 6, 1):ddd d MMM}: Concert Year 2",
                $"{new DateTime(2100, 6, 2):ddd d MMM}: Mufti Day"),
            _marker.AddedEvents);
    }

    [Fact]
    public async Task AddedEvents_OnlyRecordsWhatTheCalendarActuallyInserted()
    {
        StartRescan();
        var email = Email(messageId: "r1");
        var inserted = Event("Concert Year 2", new DateTime(2100, 6, 1));
        var duplicate = Event("Mufti Day", new DateTime(2100, 6, 2));
        _gmail.GetSchoolRescanBatchAsync(default, default, default).ReturnsForAnyArgs(new SchoolRescanBatch([email], "r1", HasMore: true));
        _summarizer.SummarizeEmailAsync(email).Returns(Digest(calendarEvents: [inserted, duplicate]));
        _calendar.CreateSchoolEventsAsync(default!, default!).ReturnsForAnyArgs([inserted]);

        await CreateFunction().Run(Timer);

        Assert.NotNull(_marker);
        Assert.Equal($"{new DateTime(2100, 6, 1):ddd d MMM}: Concert Year 2", _marker.AddedEvents);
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

    private static SchoolRescanStateEntity Finished(int processed, string? addedEvents) => new()
    {
        WindowStart = WindowStart,
        ProcessedCount = processed,
        AddedEvents = addedEvents
    };

    [Fact]
    public void CompletionMessage_WithNothingAdded_SaysTheCalendarWasComplete()
    {
        var today = new DateTime(2026, 12, 14);

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(7, null), MaltaTz, today);

        // Window start is 31 Aug 22:00 UTC, i.e. 1 Sep in Malta
        Assert.StartsWith($"🏫 School rescan finished — I re-read <b>7</b> school emails since {new DateTime(2026, 9, 1):d MMM yyyy} as Year 2 (Roses class)", message);
        Assert.EndsWith("No upcoming events were missing from the school calendar.", message);
        Assert.DoesNotContain("•", message);
    }

    [Fact]
    public void CompletionMessage_InTheSummerBreak_NamesTheComingYearGroup()
    {
        var july = new DateTime(2026, 7, 20);

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(Finished(3, ""), MaltaTz, july);

        // July 2026 is still Year 1 on the calendar, but the rescan planned for Year 2
        Assert.Contains("as Year 2 (Roses class)", message);
        Assert.DoesNotContain("Year 1", message);
        Assert.Contains("No upcoming events were missing", message);
    }

    [Fact]
    public void CompletionMessage_ListsAddedEventsHtmlEncoded()
    {
        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(12, "Fri 7 May: Bake & Sell <Year 2>\n\nMon 10 May: Mufti Day"), MaltaTz, new DateTime(2026, 12, 14));

        // Blank lines don't count as events
        Assert.Contains("Added 2 upcoming event(s) to the school calendar", message);
        Assert.Contains("• Fri 7 May: Bake &amp; Sell &lt;Year 2&gt;\n• Mon 10 May: Mufti Day", message);
        Assert.DoesNotContain("<Year 2>", message);
        Assert.DoesNotContain("more.", message);
    }

    [Fact]
    public void CompletionMessage_CapsTheListAndCountsTheRest()
    {
        var lines = Enumerable.Range(1, EmailMonitorFunction.MaxListedRescanEvents + 5).Select(i => $"Mon 1 Jun: Event {i}");

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(80, string.Join("\n", lines)), MaltaTz, new DateTime(2026, 12, 14));

        Assert.Contains($"Added {EmailMonitorFunction.MaxListedRescanEvents + 5} upcoming event(s)", message);
        Assert.Equal(EmailMonitorFunction.MaxListedRescanEvents, message.Split('\n').Count(l => l.StartsWith("• ")));
        Assert.Contains($"• Mon 1 Jun: Event {EmailMonitorFunction.MaxListedRescanEvents}\n", message);
        Assert.DoesNotContain($"Event {EmailMonitorFunction.MaxListedRescanEvents + 1}", message);
        Assert.EndsWith("…and 5 more.", message);
    }

    [Fact]
    public void CompletionMessage_ExactlyAtTheCap_ListsEverythingWithoutAnOverflowLine()
    {
        var lines = Enumerable.Range(1, EmailMonitorFunction.MaxListedRescanEvents).Select(i => $"Mon 1 Jun: Event {i}");

        var message = EmailMonitorFunction.BuildSchoolRescanCompletionMessage(
            Finished(30, string.Join("\n", lines)), MaltaTz, new DateTime(2026, 12, 14));

        Assert.EndsWith($"• Mon 1 Jun: Event {EmailMonitorFunction.MaxListedRescanEvents}", message);
        Assert.DoesNotContain("more.", message);
    }
}
