using Alfred.Functions.Configuration;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.Portal;
using Alfred.Functions.Services.State;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alfred.Functions.Functions;

// Hourly read of the MySchool portal's course diaries (the class teacher's daily notes:
// homework, things to bring, classwork for absentees). New entries go through the same
// school summarizer as school emails and are stored in the school partition of
// ProcessedEmails (keyed "portal-<resource id>"), so they feed the evening digest and
// chat Q&A exactly like emails; dated items become school-calendar events. The first
// runs drain the existing backlog a batch at a time — quietly, since only entries dated
// yesterday, today or tomorrow (or undated but new) can alert. Never marks anything read on the portal.
public class PortalMonitorFunction
{
    private readonly IMySchoolPortalService _portal;
    private readonly ISummarizerService _summarizer;
    private readonly ICalendarService _calendarService;
    private readonly INotificationService _notificationService;
    private readonly IStateService _stateService;
    private readonly AlfredOptions _alfredOptions;
    private readonly MySchoolOptions _options;
    private readonly ILogger<PortalMonitorFunction> _logger;

    // Stop starting new entries well inside the 10-minute functionTimeout
    internal static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(5);

    // Failures are logged every run but only pinged on one run a day, so a wrong password
    // or a portal outage doesn't page Matthew every hour
    internal const int ErrorPingHourUtc = 7;

    // Test seams
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<TimeSpan>? Elapsed { get; set; }
    internal TimeSpan RunDeadlineValue { get; set; } = RunDeadline;

    public PortalMonitorFunction(
        IMySchoolPortalService portal,
        ISummarizerService summarizer,
        ICalendarService calendarService,
        INotificationService notificationService,
        IStateService stateService,
        IOptions<AlfredOptions> alfredOptions,
        IOptions<MySchoolOptions> options,
        ILogger<PortalMonitorFunction> logger)
    {
        _portal = portal;
        _summarizer = summarizer;
        _calendarService = calendarService;
        _notificationService = notificationService;
        _stateService = stateService;
        _alfredOptions = alfredOptions.Value;
        _options = options.Value;
        _logger = logger;
    }

    [Function("PortalMonitor")]
    public async Task Run([TimerTrigger("0 20 5-20 * * *")] TimerInfo timerInfo) => await ScanAsync(manual: false);

    // A scan marker younger than this means a scan (timer or /portal-scan) is still going
    internal static readonly TimeSpan ScanInFlightWindow = TimeSpan.FromMinutes(10);

    // One portal scan. The timer runs it hourly; /portal-scan runs it on demand (manual),
    // which ignores the summer break and the sign-in back-off (he's just fixed something or
    // wants it now) and reports through its return value instead of error pings. Returns a
    // Telegram-ready summary of what happened.
    internal async Task<string> ScanAsync(bool manual)
    {
        if (!_options.IsConfigured)
        {
            _logger.LogInformation("PortalMonitor: MySchool login not configured, skipping");
            return "The MySchool login isn't configured — set <b>MySchool__Email</b> and <b>MySchool__Password</b> in the app settings.";
        }

        var now = UtcNow();
        var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
        var todayMalta = TimeZoneInfo.ConvertTime(now, maltaTz).Date;
        if (!manual && _alfredOptions.IsInSummerBreak(todayMalta))
        {
            _logger.LogInformation("PortalMonitor: summer break, skipping");
            return "Summer break — skipped.";
        }

        // The timer and /portal-scan must never overlap: both would process (and maybe
        // alert on) the same entries and overwrite each other's bookkeeping
        var inFlight = await _stateService.GetPortalScanRequestAsync();
        if (inFlight is not null && inFlight.RequestedAt > now - ScanInFlightWindow)
        {
            _logger.LogInformation("PortalMonitor: a scan started at {At} is still running, skipping", inFlight.RequestedAt);
            var minutes = Math.Max(1, (int)(now - inFlight.RequestedAt).TotalMinutes);
            return $"A portal scan is already running (started about {minutes} min ago) — try again in a few minutes.";
        }
        await _stateService.SavePortalScanRequestAsync(new NewsRequestStateEntity { RequestedAt = now });

        try
        {
            return await ScanCoreAsync(manual, now, maltaTz, todayMalta);
        }
        finally
        {
            // Only clear this scan's own marker; a leaked one expires on its own
            try
            {
                var current = await _stateService.GetPortalScanRequestAsync();
                if (current is not null && Math.Abs((current.RequestedAt - now).TotalSeconds) < 1)
                    await _stateService.ClearPortalScanRequestAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PortalMonitor: couldn't clear the scan marker — it will expire on its own");
            }
        }
    }

    private async Task<string> ScanCoreAsync(bool manual, DateTimeOffset now, TimeZoneInfo maltaTz, DateTime todayMalta)
    {

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var elapsed = Elapsed ?? (() => clock.Elapsed);
        // One deadline across every portal call, well inside the 10-minute functionTimeout
        // (a timeout restarts the worker and takes concurrent functions down with it)
        using var deadline = new CancellationTokenSource(RunDeadlineValue);

        var state = await _stateService.GetPortalStateAsync() ?? new PortalStateEntity();

        // After a failed sign-in (likely a wrong password) only retry once a day, so a bad
        // credential doesn't hammer the portal towards locking Matthew's account
        if (!manual && state.SignInFailedAt is not null && now.UtcDateTime.Hour != ErrorPingHourUtc)
        {
            _logger.LogInformation("PortalMonitor: sign-in failed at {At}; next retry at {Hour}:20 UTC", state.SignInFailedAt, ErrorPingHourUtc);
            return "Waiting out a failed sign-in.";
        }

        PortalSnapshot snapshot;
        try
        {
            snapshot = await _portal.FetchEntriesAsync(deadline.Token);
        }
        catch (PortalSignInException ex)
        {
            _logger.LogError(ex, "PortalMonitor: sign-in failed");
            var firstFailure = state.SignInFailedAt is null;
            state.SignInFailedAt = now;
            await _stateService.SavePortalStateAsync(state);
            if (manual)
                return $"⚠️ {System.Net.WebUtility.HtmlEncode(ex.Message)} The hourly check will now retry once a day (07:20 UTC) — send /portal-scan once the login is fixed.";
            if (firstFailure || now.UtcDateTime.Hour == ErrorPingHourUtc)
                await _notificationService.SendErrorAsync($"{ex.Message} I'll retry once a day until it works.");
            return "Sign-in failed.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PortalMonitor: couldn't read the portal");
            if (manual)
                return $"⚠️ MySchool portal check failed: {System.Net.WebUtility.HtmlEncode(ex.Message)}";
            // Until the portal has been read successfully once (setup), the first failure pings
            // straight away — otherwise a broken first run would stay silent until the next
            // morning; a failure that persists then falls back to the once-a-day ping
            var firstSetupFailure = state.ConnectedNotifiedAt is null && state.SetupFailurePingedAt is null;
            if (now.UtcDateTime.Hour == ErrorPingHourUtc || firstSetupFailure)
            {
                await _notificationService.SendErrorAsync($"MySchool portal check failed: {ex.Message}");
                if (firstSetupFailure)
                {
                    state.SetupFailurePingedAt = now;
                    await _stateService.SavePortalStateAsync(state);
                }
            }
            return "Portal read failed.";
        }

        var stateChanged = false;
        if (state.SignInFailedAt is not null)
        {
            state.SignInFailedAt = null;
            stateChanged = true;
        }

        // First successful read: everything already on the portal is backlog. An empty read
        // (courses but no entries yet) sets nothing — a 0 baseline would make every old
        // undated entry that appears later look new
        if (state.BaselineAt is null && snapshot.Entries.Count > 0)
        {
            state.BaselineAt = now;
            state.BaselineMaxResourceId = snapshot.Entries
                .Select(e => long.TryParse(e.ResourceId, out var id) ? id : 0)
                .DefaultIfEmpty(0)
                .Max();
            stateChanged = true;
            _logger.LogInformation("PortalMonitor: baseline set — {Count} existing entries are backlog", snapshot.Entries.Count);
        }

        var failureCounts = ParseCounts(state.FailureCounts);
        // Give-ups expire after a week, so entries lost to a long outage come back on their own
        var gaveUp = ParseGiveUps(state.GaveUpIds);
        if (gaveUp.Where(kv => now - kv.Value >= GiveUpExpiry).Select(kv => kv.Key).ToList() is { Count: > 0 } expired)
        {
            foreach (var id in expired) gaveUp.Remove(id);
            stateChanged = true;
        }
        var alerted = (state.AlertedIds ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

        // Forget bookkeeping for entries no longer on the portal (deleted, or last year's)
        var liveIds = snapshot.Entries.Select(e => e.ResourceId).ToHashSet();
        if (failureCounts.Keys.Where(id => !liveIds.Contains(id)).ToList() is { Count: > 0 } goneFailures)
        {
            foreach (var id in goneFailures) failureCounts.Remove(id);
            stateChanged = true;
        }
        if (alerted.RemoveWhere(id => !liveIds.Contains(id)) > 0) stateChanged = true;

        var pending = new List<PortalEntry>();
        foreach (var entry in snapshot.Entries)
        {
            if (gaveUp.ContainsKey(entry.ResourceId)) continue;
            if (!await _stateService.IsEmailProcessedAsync(entry.StateKey))
                pending.Add(entry);
        }

        // Fresh entries first, so a backlog entry that keeps failing can never hold up
        // today's homework; then the backlog oldest first, with undated entries ("Show and
        // tell schedule") after the dated ones
        var batch = pending
            .OrderBy(e => IsFresh(e, todayMalta, state) && !alerted.Contains(e.ResourceId) ? 0 : 1)
            .ThenBy(e => MySchoolPortalService.ParseTitleDate(e.Title, todayMalta) ?? DateTime.MaxValue)
            .Take(_options.MaxEntriesPerRun)
            .ToList();
        _logger.LogInformation("PortalMonitor: {Pending} new entries, processing {Batch}", pending.Count, batch.Count);

        var attempted = 0;
        var alertsSent = 0;
        var failed = new List<PortalEntry>();
        foreach (var entry in batch)
        {
            if (elapsed() >= TimeBudget || deadline.IsCancellationRequested)
            {
                _logger.LogInformation("PortalMonitor: time budget used, the rest waits for the next run");
                break;
            }

            attempted++;
            try
            {
                // Recorded the moment the alert goes out, so a later failure (calendar,
                // state write) and the retry that follows can't alert a second time
                await ProcessEntryAsync(snapshot, entry, state, maltaTz, todayMalta, now,
                    alreadyAlerted: alerted.Contains(entry.ResourceId),
                    onAlerted: () => { alertsSent++; if (alerted.Add(entry.ResourceId)) stateChanged = true; },
                    deadline.Token);
                if (failureCounts.Remove(entry.ResourceId)) stateChanged = true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // The run ran out of time mid-entry — not the entry's fault, so no strike
                _logger.LogInformation("PortalMonitor: run deadline hit on {Course} / {Title}; retrying next run", entry.Course.Name, entry.Title);
                break;
            }
            catch (Exception ex)
            {
                failed.Add(entry);
                _logger.LogError(ex, "PortalMonitor: failed on {Course} / {Title}", entry.Course.Name, entry.Title);
            }
        }

        // When every entry in a run fails, the cause is the run (Anthropic outage, credit
        // exhausted, portal or storage down, layout change), not the entries — no strikes,
        // so a few bad hours can't get today's homework given up on
        var runWideFailure = failed.Count >= 2 && failed.Count == attempted;
        var newlyGivenUp = new List<PortalEntry>();
        if (!runWideFailure)
        {
            foreach (var entry in failed)
            {
                stateChanged = true;
                // Give up after a few tries — each retry may cost a Sonnet call
                var count = failureCounts.GetValueOrDefault(entry.ResourceId) + 1;
                if (count >= MaxAttempts)
                {
                    failureCounts.Remove(entry.ResourceId);
                    gaveUp[entry.ResourceId] = now;
                    newlyGivenUp.Add(entry);
                }
                else
                {
                    failureCounts[entry.ResourceId] = count;
                }
            }
        }
        var failures = failed.Count;

        var isSetupRun = state.ConnectedNotifiedAt is null;

        // One-time confirmation that the portal login works — a healthy first run is
        // otherwise silent (the backlog is filed quietly). Best-effort: retried next run
        if (state.ConnectedNotifiedAt is null)
        {
            var filed = attempted - failed.Count;
            var courseCount = snapshot.Entries.Select(e => e.Course.Id).Distinct().Count();
            var message =
                $"📚 <b>MySchool portal connected</b>\n\nI can read the course diaries now: {snapshot.Entries.Count} entr{(snapshot.Entries.Count == 1 ? "y" : "ies")} across {courseCount} course{(courseCount == 1 ? "" : "s")}. "
                + $"Filed {filed} this run; {Math.Max(0, pending.Count - filed)} still to go, up to {_options.MaxEntriesPerRun} an hour, quietly — they feed the digest, calendar and chat. "
                + "New diary notes for yesterday, today or tomorrow will alert in the school chat. Nothing is ever marked read on the portal.";
            try
            {
                if (manual)
                {
                    // The /portal-scan reply carries the same news
                }
                else if (!string.IsNullOrWhiteSpace(_alfredOptions.PersonalTelegramChatId))
                    await _notificationService.SendPersonalAlertAsync(message);
                else
                    await _notificationService.SendAlertAsync(message);
                state.ConnectedNotifiedAt = now;
                stateChanged = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PortalMonitor: couldn't send the connected message; retrying next run");
            }
        }

        if (stateChanged)
        {
            state.FailureCounts = failureCounts.Count == 0 ? null : string.Join(";", failureCounts.Select(kv => $"{kv.Key}={kv.Value}"));
            state.GaveUpIds = gaveUp.Count == 0 ? null : string.Join(";", gaveUp.Select(kv => kv.Key + "@" + kv.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)));
            state.AlertedIds = alerted.Count == 0 ? null : string.Join(";", alerted);
            await _stateService.SavePortalStateAsync(state);
        }

        var givenUpLines = string.Join("\n", newlyGivenUp.Select(e => $"• {e.Course.Name}: {e.Title}"));
        var filedCount = attempted - failures;
        var left = Math.Max(0, pending.Count - filedCount);
        if (manual)
        {
            var courses = snapshot.Entries.Select(e => e.Course.Id).Distinct().Count();
            var summary = new System.Text.StringBuilder(
                $"📚 <b>MySchool portal checked</b>\n\n{snapshot.Entries.Count} diary entr{(snapshot.Entries.Count == 1 ? "y" : "ies")} across {courses} course{(courses == 1 ? "" : "s")}; "
                + (pending.Count == 0
                    ? "nothing new."
                    : $"{pending.Count} new to file. Filed {filedCount} now"
                      + (alertsSent > 0 ? $" ({alertsSent} alert{(alertsSent == 1 ? "" : "s")} sent to the school chat)" : "")
                      + (left > 0 ? $"; {left} still to go — the hourly check carries on, or send /portal-scan again." : ".")));
            // Entries given up on this run are listed below, not promised a retry
            var retrying = failures - newlyGivenUp.Count;
            if (runWideFailure)
                summary.Append($"\n\n⚠️ All {failures} entries I tried failed — likely an outage (Claude API, portal or storage).");
            else if (retrying > 0)
                summary.Append($"\n\n⚠️ {retrying} entr{(retrying == 1 ? "y" : "ies")} failed; I'll retry them.");
            if (newlyGivenUp.Count > 0)
                summary.Append($"\n\nGave up on these after {MaxAttempts} tries — check them on the portal:\n{System.Net.WebUtility.HtmlEncode(givenUpLines)}");
            return summary.ToString();
        }

        // Giving up is reported once, straight away; plain failures once a day
        if (newlyGivenUp.Count > 0)
        {
            await _notificationService.SendErrorAsync(
                $"MySchool portal: gave up on {newlyGivenUp.Count} diary entr{(newlyGivenUp.Count == 1 ? "y" : "ies")} after {MaxAttempts} tries — check them on the portal:\n"
                + givenUpLines);
        }
        else if (failures > 0 && (now.UtcDateTime.Hour == ErrorPingHourUtc || isSetupRun))
        {
            await _notificationService.SendErrorAsync(runWideFailure
                ? $"MySchool portal: every diary entry in this run failed ({failures}) — likely an outage (Claude API, portal or storage); retrying next run."
                : $"MySchool portal: {failures} diary entr{(failures == 1 ? "y" : "ies")} failed to process; retrying next run.");
        }
        return $"Filed {filedCount}, {failures} failed, {left} left.";
    }

    // Attempts before an entry is given up on
    internal const int MaxAttempts = 3;

    // Deadline for all portal calls in one run
    internal static readonly TimeSpan RunDeadline = TimeSpan.FromMinutes(7);

    // Undated backlog entries are filed this far back: outside the digest's window, inside chat's
    internal static readonly TimeSpan UndatedBacklogAge = TimeSpan.FromDays(8);

    // Given-up entries are retried (with fresh strikes) after this long
    internal static readonly TimeSpan GiveUpExpiry = TimeSpan.FromDays(7);

    // "id@2026-12-14T07:20:00Z;…" → id → when it was given up on. An unparseable time
    // counts as given up long ago, so it expires rather than sticking forever
    internal static Dictionary<string, DateTimeOffset> ParseGiveUps(string? raw)
    {
        var result = new Dictionary<string, DateTimeOffset>();
        foreach (var part in (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = part.IndexOf('@');
            var id = at < 0 ? part : part[..at];
            if (id.Length == 0) continue;
            result[id] = at >= 0 && DateTimeOffset.TryParse(part[(at + 1)..], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
                ? when
                : DateTimeOffset.MinValue;
        }
        return result;
    }

    internal static Dictionary<string, int> ParseCounts(string? raw) =>
        (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('='))
            .Where(p => p.Length == 2 && int.TryParse(p[1], out _))
            .ToDictionary(p => p[0], p => int.Parse(p[1]));

    // Backlog = already on the portal when the monitor first read it
    internal static bool IsBacklog(PortalEntry entry, PortalStateEntity state) =>
        !long.TryParse(entry.ResourceId, out var id) || id <= state.BaselineMaxResourceId;

    // Fresh = worth alerting about. An entry new since the baseline is news unless its title
    // dates it before yesterday: a Friday note "Monday 14th December" is exactly the alert that
    // matters, but after an outage or a give-up retry, a note for a day already past is stale.
    // A backlog entry is fresh only when its title dates it yesterday, today or tomorrow.
    internal static bool IsFresh(PortalEntry entry, DateTime todayMalta, PortalStateEntity state)
    {
        var date = MySchoolPortalService.ParseTitleDate(entry.Title, todayMalta);
        return !IsBacklog(entry, state)
            ? date is not { } d || d >= todayMalta.AddDays(-1)
            : date is { } b && b >= todayMalta.AddDays(-1) && b <= todayMalta.AddDays(1);
    }

    private async Task ProcessEntryAsync(PortalSnapshot snapshot, PortalEntry entry, PortalStateEntity state,
        TimeZoneInfo maltaTz, DateTime todayMalta, DateTimeOffset now, bool alreadyAlerted, Action onAlerted,
        CancellationToken cancellationToken)
    {
        var content = await _portal.FetchContentAsync(snapshot, entry, cancellationToken);
        var documents = await _portal.FetchPdfAttachmentsAsync(content, cancellationToken);

        // The entry's own date (in its title) is its "sent" date: the summarizer resolves
        // "tomorrow" etc. against it. Undated backlog entries have no knowable date, so
        // they're filed as old and their relative dates aren't trusted for the calendar
        var titleDate = MySchoolPortalService.ParseTitleDate(entry.Title, todayMalta);
        var undatedBacklog = titleDate is null && IsBacklog(entry, state);
        var sentAt = titleDate is { } d
            ? new DateTimeOffset(d.AddHours(15), maltaTz.GetUtcOffset(d.AddHours(15)))
            : undatedBacklog ? now - UndatedBacklogAge : now;

        var email = new SchoolEmail
        {
            MessageId = entry.StateKey,
            Subject = $"{entry.Course.Name}: {entry.Title}",
            SenderName = $"MySchool portal – {entry.Course.Name}",
            SenderEmail = "myschool-portal",
            ReceivedDate = sentAt,
            Body = content.Text,
            Documents = documents,
        };

        var digest = await _summarizer.SummarizeEmailAsync(email);

        // Backlog entries can mention long-gone dates — only what's still ahead is useful
        var upcoming = undatedBacklog
            ? []
            : digest.CalendarEvents.Where(e => e.Date.Date >= todayMalta).ToList();
        await _calendarService.ProcessEventsAsync(upcoming, email.MessageId);

        // Only fresh entries alert; the backlog is filed quietly for the digest and chat.
        // An entry re-read after /school-rescan forgot it never alerts twice
        var isFresh = IsFresh(entry, todayMalta, state);
        var alert = digest.RequiresImmediateAlert && isFresh && !alreadyAlerted;
        if (alert)
        {
            var link = $"\n\n<a href=\"{System.Net.WebUtility.HtmlEncode(_portal.CourseUrl(snapshot, entry.Course))}\">Open in MySchool</a>";
            await _notificationService.SendAlertAsync(digest.TelegramMessage + link);
            onAlerted();
        }

        // Fresh entries are stamped now so the next evening digest's window includes them
        // (15:00 on the title date can fall just outside it); the backlog is backdated so
        // old entries never show up as "today's"
        await _stateService.MarkEmailProcessedAsync(
            email.MessageId, email.Subject, email.SenderName, digest.TelegramMessage, digest.Homework,
            // never in the future, or a note titled for next week would sit in every digest until then
            digest.Category, threadId: null, processedAt: isFresh || sentAt > now ? now : sentAt);

        _logger.LogInformation("PortalMonitor: processed {Course} / {Title}", entry.Course.Name, entry.Title);
    }
}
