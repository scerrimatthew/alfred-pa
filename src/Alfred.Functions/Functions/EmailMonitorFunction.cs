using Alfred.Functions.Configuration;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Gmail;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.State;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alfred.Functions.Functions;

public class EmailMonitorFunction
{
    private readonly IGmailReaderService _gmailReader;
    private readonly ISummarizerService _summarizer;
    private readonly ICalendarService _calendarService;
    private readonly INotificationService _notificationService;
    private readonly IStateService _stateService;
    private readonly AlfredOptions _options;
    private readonly ILogger<EmailMonitorFunction> _logger;

    public EmailMonitorFunction(
        IGmailReaderService gmailReader,
        ISummarizerService summarizer,
        ICalendarService calendarService,
        INotificationService notificationService,
        IStateService stateService,
        IOptions<AlfredOptions> options,
        ILogger<EmailMonitorFunction> logger)
    {
        _gmailReader = gmailReader;
        _summarizer = summarizer;
        _calendarService = calendarService;
        _notificationService = notificationService;
        _stateService = stateService;
        _options = options.Value;
        _logger = logger;
    }

    [Function("EmailMonitor")]
    public async Task Run([TimerTrigger("0 */30 * * * *")] TimerInfo timerInfo)
    {
        _logger.LogInformation("EmailMonitor triggered at {Time}", DateTime.UtcNow);
        var runClock = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var newEmails = await _gmailReader.GetNewEmailsAsync();

            if (newEmails.Count == 0)
                _logger.LogInformation("No new school emails found");

            // During summer break the evening digest is paused, so every school email
            // must alert immediately or it would never be seen
            var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
            var todayMalta = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, maltaTz).Date;
            var inSummerBreak = _options.IsInSummerBreak(todayMalta);

            foreach (var email in newEmails)
            {
                try
                {
                    TagChild(email, _options);
                    _logger.LogInformation("Processing email: {Subject}", email.Subject);

                    var digest = await _summarizer.SummarizeEmailAsync(email);
                    TagEventTitles(digest.CalendarEvents, email.Child);

                    await _calendarService.ProcessEventsAsync(digest.CalendarEvents, email.MessageId);

                    // An email the parents already read never alerts — it still feeds the
                    // evening digest, calendar, and chat context
                    if ((digest.RequiresImmediateAlert || inSummerBreak) && email.WasUnread)
                    {
                        var gmailLink = $"\n\n<a href=\"{GmailLinks.ForThread(email.ThreadId)}\">Open in Gmail</a>";
                        await _notificationService.SendAlertAsync(digest.TelegramMessage + gmailLink);
                    }
                    else
                    {
                        _logger.LogInformation("Skipping immediate notification ({Reason}), will appear in evening digest: {Subject}",
                            email.WasUnread ? "not urgent" : "already read", email.Subject);
                    }

                    await _stateService.MarkEmailProcessedAsync(
                        email.MessageId, email.Subject, email.SenderName, digest.TelegramMessage, digest.Homework, digest.Category, email.ThreadId);

                    await _gmailReader.MarkAsReadAndLabelAsync(email.MessageId, LabelNames.ForSchool(digest.Category));

                    _logger.LogInformation("Successfully processed email: {Subject}", email.Subject);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process email: {Subject} ({MessageId})",
                        email.Subject, email.MessageId);

                    await _notificationService.SendErrorAsync(
                        $"Failed to process: {email.Subject}\n{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EmailMonitor failed");
            await _notificationService.SendErrorAsync($"EmailMonitor failed: {ex.Message}");
        }

        // After fresh mail, so a rescan never delays a new email's alert
        await ProcessSchoolRescanBatchAsync(runClock);
    }

    // Valentina's and Aurora's school mail share this pipeline. An email from Aurora's
    // school is marked as hers and its subject tagged "[Aurora] …" — the tag flows into the
    // alert, the stored summary, the digest and chat context, so every reader can tell the
    // two girls apart. Valentina's mail stays untagged (as it always was).
    internal static void TagChild(SchoolEmail email, AlfredOptions options)
    {
        email.Child = options.ChildForSender(email.SenderEmail);
        if (email.Child is { } child && !email.Subject.StartsWith($"[{child}]", StringComparison.OrdinalIgnoreCase))
        {
            email.Subject = $"[{child}] {email.Subject}";
        }
    }

    // Aurora's calendar events are titled "Aurora: …" so the shared school calendar shows
    // whose they are; Valentina's titles stay untagged so updates to her existing events
    // (matched by a hash of the title) keep working
    internal static void TagEventTitles(List<CalendarEventInfo> events, string? child)
    {
        if (child is null) return;
        foreach (var calendarEvent in events)
        {
            if (!calendarEvent.Title.StartsWith($"{child}:", StringComparison.OrdinalIgnoreCase))
            {
                calendarEvent.Title = $"{child}: {calendarEvent.Title}";
            }
        }
    }

    // Each batch re-summarizes a few emails (PDFs and linked docs included)
    internal const int SchoolRescanBatchSize = 4;

    // No new rescan email starts once the run has used this much of the 10-minute
    // functionTimeout — a host kill mid-batch would fire no catch and repeat the batch
    internal static readonly TimeSpan SchoolRescanTimeBudget = TimeSpan.FromMinutes(5);

    // "/school-rescan" sweep: after the school calendar is wiped of Alfred's events,
    // re-summarize this school year's (already processed) school emails under the current
    // year-group prompt, quietly, replaying each email's calendar actions for upcoming
    // dates in order — so the calendar ends up as if Alfred had been right all along. Stored summaries are refreshed with ProcessedAt
    // backdated to the receive date, so old mail never shows up as "today's" in the
    // digest. No alerts, no label or read-state changes. Progress is saved after every
    // email, and only while the marker is still this sweep's (cancel/restart win).
    private async Task ProcessSchoolRescanBatchAsync(System.Diagnostics.Stopwatch runClock)
    {
        SchoolRescanStateEntity? rescan;
        try
        {
            rescan = await _stateService.GetSchoolRescanStateAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "School rescan state check failed");
            return;
        }

        // A reset whose wipe hasn't finished must not start rebuilding
        if (rescan is null || rescan.DeletionPending) return;

        try
        {
            var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
            var todayMalta = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, maltaTz).Date;

            // Fetching a batch downloads PDFs/linked docs — not worth it with no time left
            if (runClock.Elapsed >= SchoolRescanTimeBudget)
            {
                _logger.LogInformation("School rescan: time budget already used this run, resuming next run");
                return;
            }

            var batch = await _gmailReader.GetSchoolRescanBatchAsync(rescan.WindowStart, rescan.LastMessageId, SchoolRescanBatchSize);
            var cutShort = false;

            foreach (var email in batch.Emails)
            {
                if (runClock.Elapsed >= SchoolRescanTimeBudget)
                {
                    _logger.LogInformation("School rescan: time budget used, resuming next run");
                    cutShort = true;
                    break;
                }

                try
                {
                    TagChild(email, _options);
                    _logger.LogInformation("School rescan: {Subject} ({Date})", email.Subject, email.ReceivedDate);

                    var digest = await _summarizer.SummarizeEmailAsync(email);
                    TagEventTitles(digest.CalendarEvents, email.Child);

                    // Past events stay as they are — only what's still ahead is worth adding
                    var upcoming = digest.CalendarEvents.Where(e => e.Date.Date >= todayMalta).ToList();
                    // The calendar was wiped of Alfred's events first, so replaying each
                    // email's creates/updates/cancellations in order rebuilds it faithfully
                    await _calendarService.ProcessEventsAsync(upcoming, email.MessageId);

                    await _stateService.MarkEmailProcessedAsync(
                        email.MessageId, email.Subject, email.SenderName, digest.TelegramMessage, digest.Homework,
                        digest.Category, email.ThreadId, processedAt: email.ReceivedDate);

                    rescan.ProcessedCount++;
                }
                catch (Exception ex)
                {
                    // One bad email shouldn't stall the sweep; it keeps its old summary, but
                    // the calendar was wiped, so its events may be missing — say so at the end
                    _logger.LogError(ex, "School rescan failed on {Subject} ({MessageId})", email.Subject, email.MessageId);
                    var line = $"{email.Subject} ({TimeZoneInfo.ConvertTime(email.ReceivedDate, maltaTz):d MMM})";
                    rescan.FailedEmails = string.IsNullOrEmpty(rescan.FailedEmails) ? line : $"{rescan.FailedEmails}\n{line}";
                }

                rescan.LastMessageId = email.MessageId;
                if (!await IsStillThisSweepAsync(rescan)) return;
                await _stateService.SaveSchoolRescanStateAsync(rescan);
            }

            if (cutShort) return;

            // The whole slice is done — move past any skipped/unparseable trailing messages too
            rescan.LastMessageId = batch.LastMessageId;
            if (!await IsStillThisSweepAsync(rescan)) return;

            if (batch.HasMore)
            {
                await _stateService.SaveSchoolRescanStateAsync(rescan);
                _logger.LogInformation("School rescan progress: {Count} emails so far, more remaining", rescan.ProcessedCount);
                return;
            }

            _logger.LogInformation("School rescan complete: {Count} emails re-read", rescan.ProcessedCount);

            // Sent before clearing, so a failed send is retried next run
            if (long.TryParse(_options.PersonalTelegramChatId.Trim(), out var personalChatId))
            {
                var startOfToday = new DateTimeOffset(todayMalta, maltaTz.GetUtcOffset(todayMalta));
                var alfredIds = (await _stateService.GetAllCalendarEventMappingsAsync())
                    .Select(m => m.GoogleEventId).ToHashSet();
                var rebuilt = (await _calendarService.GetSchoolEventsAsync(startOfToday, startOfToday.AddMonths(13)))
                    .Where(e => alfredIds.Contains(e.Id))
                    .Select(e => DescribeEvent(e, maltaTz))
                    .ToList();

                await _notificationService.SendMessageAsync(personalChatId,
                    BuildSchoolRescanCompletionMessage(rescan, maltaTz, todayMalta, rebuilt));
            }

            // A "/school-rescan confirm" that landed while finishing owns the marker now
            if (!await IsStillThisSweepAsync(rescan)) return;
            await _stateService.ClearSchoolRescanStateAsync();
        }
        catch (Exception ex)
        {
            // Progress up to the last finished email is saved; the next run resumes from there
            _logger.LogError(ex, "School rescan batch failed; will retry next run");
        }
    }

    // A cancel (marker gone) or a fresh "/school-rescan confirm" (new RequestedAt) during
    // the batch must not be overwritten by this run's save or completion
    private async Task<bool> IsStillThisSweepAsync(SchoolRescanStateEntity rescan)
    {
        var current = await _stateService.GetSchoolRescanStateAsync();
        if (current is not null && Math.Abs((current.RequestedAt - rescan.RequestedAt).TotalSeconds) < 1)
            return true;

        _logger.LogInformation("School rescan was cancelled or restarted mid-batch; leaving the marker alone");
        return false;
    }

    internal const int MaxListedRescanEvents = 30;

    // "Mon 5 Oct: Concert" — Malta date for timed events, the all-day date otherwise
    internal static string DescribeEvent(Google.Apis.Calendar.v3.Data.Event ev, TimeZoneInfo maltaTz)
    {
        var when = ev.Start?.DateTimeDateTimeOffset is { } dt
            ? TimeZoneInfo.ConvertTime(dt, maltaTz).ToString("ddd d MMM")
            : DateTime.TryParse(ev.Start?.Date, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d) ? d.ToString("ddd d MMM") : "?";
        return $"{when}: {ev.Summary ?? "(untitled)"}";
    }

    internal static string BuildSchoolRescanCompletionMessage(SchoolRescanStateEntity rescan, TimeZoneInfo maltaTz, DateTime todayMalta, List<string> upcomingAlfredEvents)
    {
        var message = new System.Text.StringBuilder(
            $"🏫 School calendar rebuilt — I re-read <b>{rescan.ProcessedCount}</b> school emails since "
            + $"{TimeZoneInfo.ConvertTime(rescan.WindowStart, maltaTz):d MMM yyyy} as "
            + $"{SchoolProfile.YearAndClass(SchoolProfile.PlanningDate(todayMalta))} for Valentina "
            + $"(Aurora's as {AuroraSchoolProfile.Stage(SchoolProfile.PlanningDate(todayMalta))}) and refreshed the summaries I answer questions from.\n\n");

        var failed = (rescan.FailedEmails ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (failed.Length > 0)
        {
            message.Append($"⚠️ I couldn't re-read {failed.Length} email(s), so their events may be missing — check these by hand:\n");
            message.Append(string.Join("\n", failed.Select(l => $"• {System.Net.WebUtility.HtmlEncode(l)}")));
            message.Append("\n\n");
        }

        if (upcomingAlfredEvents.Count == 0)
        {
            message.Append("No upcoming school events came out of them.");
        }
        else
        {
            message.Append($"Upcoming school events on the calendar now ({upcomingAlfredEvents.Count}):\n");
            message.Append(string.Join("\n", upcomingAlfredEvents.Take(MaxListedRescanEvents).Select(l => $"• {System.Net.WebUtility.HtmlEncode(l)}")));
            if (upcomingAlfredEvents.Count > MaxListedRescanEvents)
                message.Append($"\n…and {upcomingAlfredEvents.Count - MaxListedRescanEvents} more.");
        }
        return message.ToString();
    }
}
