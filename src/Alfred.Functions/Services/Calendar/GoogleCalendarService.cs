using System.Security.Cryptography;
using System.Text;
using Alfred.Functions.Configuration;
using Alfred.Functions.Models;
using Alfred.Functions.Services.State;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alfred.Functions.Services.Calendar;

public class GoogleCalendarService : ICalendarService
{
    // How far ahead of "now" a reminder is placed when its ideal time has already passed
    private const int ImminentReminderLeadMinutes = 5;

    // Stand-in email id for events Matthew asked for in chat rather than ones derived from an email
    private const string ChatOriginId = "chat";

    private readonly AlfredOptions _alfredOptions;
    private readonly GoogleOptions _googleOptions;
    private readonly IStateService _stateService;
    private readonly ILogger<GoogleCalendarService> _logger;

    public GoogleCalendarService(
        IOptions<AlfredOptions> alfredOptions,
        IOptions<GoogleOptions> googleOptions,
        IStateService stateService,
        ILogger<GoogleCalendarService> logger)
    {
        _alfredOptions = alfredOptions.Value;
        _googleOptions = googleOptions.Value;
        _stateService = stateService;
        _logger = logger;
    }

    public Task ProcessEventsAsync(List<CalendarEventInfo> events, string emailId) =>
        ProcessEventsCoreAsync(events, emailId, _alfredOptions.SharedCalendarId, tagAsAlfred: false);

    public Task ProcessPersonalEventsAsync(List<CalendarEventInfo> events, string emailId) =>
        ProcessEventsCoreAsync(events, emailId, _alfredOptions.PersonalCalendarId, tagAsAlfred: true);

    private async Task ProcessEventsCoreAsync(List<CalendarEventInfo> events, string emailId, string calendarId, bool tagAsAlfred)
    {
        if (events.Count == 0) return;

        var calendarService = CreateCalendarService();

        foreach (var eventInfo in events)
        {
            var subjectHash = ComputeHash($"{eventInfo.Title}_{eventInfo.Date:yyyy-MM-dd}");
            eventInfo.SubjectHash = subjectHash;

            switch (eventInfo.Action)
            {
                case CalendarEventAction.Create:
                    await CreateEventAsync(calendarService, eventInfo, emailId, calendarId, tagAsAlfred);
                    break;
                case CalendarEventAction.Update:
                    await UpdateEventAsync(calendarService, eventInfo, emailId, calendarId, tagAsAlfred);
                    break;
                case CalendarEventAction.Delete:
                    await DeleteEventAsync(calendarService, eventInfo, calendarId);
                    break;
            }
        }
    }

    public async Task<List<Event>> GetUpcomingEventsAsync(int schoolDaysAhead)
    {
        var calendarService = CreateCalendarService();
        var now = DateTime.Now;
        var endDate = GetSchoolDaysFromNow(now, schoolDaysAhead);

        var request = calendarService.Events.List(_alfredOptions.SharedCalendarId);
        request.TimeMinDateTimeOffset = new DateTimeOffset(now);
        request.TimeMaxDateTimeOffset = new DateTimeOffset(endDate.AddDays(1));
        request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
        request.SingleEvents = true;
        request.MaxResults = 50;

        var response = await request.ExecuteAsync();
        return response.Items?.ToList() ?? [];
    }

    public async Task<List<Event>> GetUpcomingPersonalEventsAsync(int daysAhead)
    {
        var calendarService = CreateCalendarService();
        var now = DateTime.Now;

        var request = calendarService.Events.List(_alfredOptions.PersonalCalendarId);
        request.TimeMinDateTimeOffset = new DateTimeOffset(now);
        request.TimeMaxDateTimeOffset = new DateTimeOffset(now.AddDays(daysAhead));
        request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
        request.SingleEvents = true;
        request.MaxResults = 50;
        // Only events Alfred created (tagged at creation) — not the user's own appointments
        request.PrivateExtendedProperty = new Google.Apis.Util.Repeatable<string>(["alfred=true"]);

        var response = await request.ExecuteAsync();
        return response.Items?.ToList() ?? [];
    }

    public async Task<string> CreatePersonalEventAsync(string title, DateTime date, TimeSpan? startTime, TimeSpan? endTime, string? description)
    {
        var calendarService = CreateCalendarService();

        // Google rejects an end that isn't after the start; fall back to the default one-hour block
        if (startTime is not null && endTime <= startTime) endTime = null;

        var eventInfo = new CalendarEventInfo
        {
            Title = title,
            Description = description ?? string.Empty,
            Date = date.Date,
            StartTime = startTime,
            EndTime = endTime,
            Action = CalendarEventAction.Create
        };

        var created = await calendarService.Events
            .Insert(BuildCalendarEvent(eventInfo, tagAsAlfred: true), _alfredOptions.PersonalCalendarId)
            .ExecuteAsync();

        // Recorded like an email-derived event, so a later triage of the same subject dedupes against it
        await _stateService.SaveCalendarEventMappingAsync(
            ComputeHash($"{title}_{date:yyyy-MM-dd}"), created.Id, ChatOriginId, title,
            new DateTimeOffset(date.Date));

        _logger.LogInformation("Created personal event from chat: {Title} on {Date}", title, date);
        return created.Id;
    }

    public async Task<string> UpdatePersonalEventAsync(string eventId, string? title, DateTime? date, TimeSpan? startTime, TimeSpan? endTime, string? description)
    {
        var calendarService = CreateCalendarService();
        var ev = await GetAlfredEventOrThrowAsync(calendarService, eventId);

        if (title is not null) ev.Summary = title;
        if (description is not null) ev.Description = description;

        if (date is not null || startTime is not null || endTime is not null)
        {
            var existingDate = ev.Start?.Date is not null
                ? DateTime.Parse(ev.Start.Date)
                : ev.Start?.DateTimeDateTimeOffset?.Date ?? DateTime.Today;
            var newDate = date ?? existingDate;
            var newStart = startTime ?? ev.Start?.DateTimeDateTimeOffset?.TimeOfDay;

            if (newStart is null)
            {
                // All-day event (stays all-day unless a start time was provided)
                ev.Start = new EventDateTime { Date = newDate.ToString("yyyy-MM-dd"), DateTimeDateTimeOffset = null };
                ev.End = new EventDateTime { Date = newDate.AddDays(1).ToString("yyyy-MM-dd"), DateTimeDateTimeOffset = null };
                ev.Reminders = BuildReminder(newDate.Date);
            }
            else
            {
                var startDt = newDate.Date.Add(newStart.Value);
                var endDt = newDate.Date.Add(endTime
                    ?? ev.End?.DateTimeDateTimeOffset?.TimeOfDay
                    ?? newStart.Value.Add(TimeSpan.FromHours(1)));
                if (endDt <= startDt) endDt = startDt.AddHours(1);

                var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
                var offset = maltaTz.GetUtcOffset(startDt);
                ev.Start = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(startDt, offset), TimeZone = "Europe/Malta", Date = null };
                ev.End = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(endDt, offset), TimeZone = "Europe/Malta", Date = null };
                ev.Reminders = BuildReminder(startDt);
            }
        }

        await calendarService.Events.Update(ev, _alfredOptions.PersonalCalendarId, eventId).ExecuteAsync();
        _logger.LogInformation("Updated personal event {EventId}: {Title}", eventId, ev.Summary);
        return ev.Summary ?? "event";
    }

    public async Task<string> DeletePersonalEventAsync(string eventId)
    {
        var calendarService = CreateCalendarService();
        var ev = await GetAlfredEventOrThrowAsync(calendarService, eventId);

        await calendarService.Events.Delete(_alfredOptions.PersonalCalendarId, eventId).ExecuteAsync();
        _logger.LogInformation("Deleted personal event {EventId}: {Title}", eventId, ev.Summary);
        return ev.Summary ?? "event";
    }

    // Every event on the shared school calendar in [from, to), paging past the 250-per-page cap
    public async Task<List<Event>> GetSchoolEventsAsync(DateTimeOffset from, DateTimeOffset to)
    {
        var calendarService = CreateCalendarService();
        var events = new List<Event>();
        string? pageToken = null;
        do
        {
            var request = calendarService.Events.List(_alfredOptions.SharedCalendarId);
            request.TimeMinDateTimeOffset = from;
            request.TimeMaxDateTimeOffset = to;
            request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
            request.SingleEvents = true;
            request.MaxResults = 250;
            request.PageToken = pageToken;

            var response = await request.ExecuteAsync();
            if (response.Items is not null)
                events.AddRange(response.Items);
            pageToken = response.NextPageToken;
        } while (pageToken is not null);

        return events;
    }

    // Reused across calls — a reset deletes events one by one, and a fresh service per
    // call would pay an OAuth token refresh for every event
    private CalendarService? _schoolDeleteService;

    public async Task DeleteSchoolEventAsync(string eventId)
    {
        var calendarService = _schoolDeleteService ??= CreateCalendarService();
        await calendarService.Events.Delete(_alfredOptions.SharedCalendarId, eventId).ExecuteAsync();
        _logger.LogInformation("Deleted school event {EventId}", eventId);
    }

    private async Task<Event> GetAlfredEventOrThrowAsync(CalendarService calendarService, string eventId)
    {
        var ev = await calendarService.Events.Get(_alfredOptions.PersonalCalendarId, eventId).ExecuteAsync();

        var isAlfredEvent = ev.ExtendedProperties?.Private__ is not null
            && ev.ExtendedProperties.Private__.TryGetValue("alfred", out var tag)
            && tag == "true";

        if (!isAlfredEvent)
            throw new InvalidOperationException("This event was not created by Alfred — refusing to modify the user's own calendar entries.");

        return ev;
    }

    // True when a new event was inserted, false when a duplicate was skipped
    private async Task<bool> CreateEventAsync(CalendarService calendarService, CalendarEventInfo eventInfo, string emailId, string calendarId, bool tagAsAlfred)
    {
        // Check state table first
        var existing = await _stateService.GetCalendarEventMappingAsync(eventInfo.SubjectHash!);
        if (existing is not null)
        {
            _logger.LogInformation("Calendar event already exists in state for {Title}, skipping", eventInfo.Title);
            return false;
        }

        // Check Google Calendar directly for duplicates on the same date
        if (await HasExistingCalendarEventAsync(calendarService, eventInfo, calendarId))
        {
            _logger.LogInformation("Similar calendar event already exists on {Date} for {Title}, skipping",
                eventInfo.Date, eventInfo.Title);
            return false;
        }

        var calendarEvent = BuildCalendarEvent(eventInfo, tagAsAlfred);
        var created = await calendarService.Events
            .Insert(calendarEvent, calendarId)
            .ExecuteAsync();

        await _stateService.SaveCalendarEventMappingAsync(
            eventInfo.SubjectHash!, created.Id, emailId, eventInfo.Title,
            new DateTimeOffset(eventInfo.Date));

        _logger.LogInformation("Created calendar event: {Title} on {Date}", eventInfo.Title, eventInfo.Date);
        return true;
    }

    private async Task<bool> HasExistingCalendarEventAsync(CalendarService calendarService, CalendarEventInfo eventInfo, string calendarId)
    {
        // Check the target date plus 1 day on either side to catch off-by-one date errors
        var request = calendarService.Events.List(calendarId);
        request.TimeMinDateTimeOffset = new DateTimeOffset(eventInfo.Date.AddDays(-1));
        request.TimeMaxDateTimeOffset = new DateTimeOffset(eventInfo.Date.AddDays(2));
        request.SingleEvents = true;
        request.MaxResults = 50;

        var response = await request.ExecuteAsync();
        if (response.Items is null) return false;

        return response.Items.Any(e => TitlesAreSimilar(eventInfo.Title, e.Summary ?? ""));
    }

    internal static bool TitlesAreSimilar(string a, string b)
    {
        // Both girls' school events share one calendar: Aurora's carry an "Aurora: " tag,
        // Valentina's none. Events for different children are never the same event, even
        // when the rest matches (a public holiday on both school calendars is two entries)
        var (childA, restA) = SplitChildTag(a);
        var (childB, restB) = SplitChildTag(b);
        if (!string.Equals(childA, childB, StringComparison.OrdinalIgnoreCase)) return false;

        var wordsA = ExtractSignificantWords(StripCategoryPrefix(restA));
        var wordsB = ExtractSignificantWords(StripCategoryPrefix(restB));

        if (wordsA.Count == 0 || wordsB.Count == 0) return false;

        var shared = wordsA.Intersect(wordsB).Count();
        var smaller = Math.Min(wordsA.Count, wordsB.Count);

        // Two thirds of the distinctive words must match. Half was loose enough that two
        // unrelated entries in the same window ("Pay GO invoice" / "Pay Melita invoice")
        // looked like one event, and the second one's reminder was silently dropped
        return shared >= Math.Ceiling(smaller * 2 / 3.0);
    }

    // Every title Alfred writes opens with one of these, so the prefix says nothing about
    // whether two events are the same — comparing it only inflates the similarity score
    private static readonly HashSet<string> CategoryPrefixes = new(StringComparer.OrdinalIgnoreCase)
        { "Outing", "Activity", "Meeting", "Deadline", "Holiday", "Appointment" };

    // "Aurora: Outing: Zoo" → ("Aurora", "Outing: Zoo"); untagged titles (Valentina's) → (null, title)
    internal static (string? Child, string Remainder) SplitChildTag(string title)
    {
        var tag = $"{Alfred.Functions.Services.AI.AuroraSchoolProfile.Name}:";
        var trimmed = title.TrimStart();
        return trimmed.StartsWith(tag, StringComparison.OrdinalIgnoreCase)
            ? (Alfred.Functions.Services.AI.AuroraSchoolProfile.Name, trimmed[tag.Length..])
            : (null, title);
    }

    internal static string StripCategoryPrefix(string title)
    {
        var colon = title.IndexOf(':');
        if (colon < 0) return title;

        return CategoryPrefixes.Contains(title[..colon].Trim()) ? title[(colon + 1)..] : title;
    }

    private static readonly HashSet<string> StopWords =
        ["year", "1", "2", "3", "4", "5", "6", "the", "a", "an", "for", "and", "of", "to", "in", "at", "on", "by", "all"];

    internal static HashSet<string> ExtractSignificantWords(string text)
    {
        var words = text
            .ToLowerInvariant()
            .Split([' ', '-', ':', '(', ')', ',', '.', '\'', '\u2019'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !StopWords.Contains(w) && w.Length > 1)
            .ToHashSet();
        return words;
    }

    private async Task UpdateEventAsync(CalendarService calendarService, CalendarEventInfo eventInfo, string emailId, string calendarId, bool tagAsAlfred)
    {
        var existing = await _stateService.GetCalendarEventMappingAsync(eventInfo.SubjectHash!);
        if (existing is null)
        {
            _logger.LogInformation("No existing event found for update, creating instead: {Title}", eventInfo.Title);
            await CreateEventAsync(calendarService, eventInfo, emailId, calendarId, tagAsAlfred);
            return;
        }

        var calendarEvent = BuildCalendarEvent(eventInfo, tagAsAlfred);
        await calendarService.Events
            .Update(calendarEvent, calendarId, existing.GoogleEventId)
            .ExecuteAsync();

        await _stateService.SaveCalendarEventMappingAsync(
            eventInfo.SubjectHash!, existing.GoogleEventId, emailId, eventInfo.Title,
            new DateTimeOffset(eventInfo.Date));

        _logger.LogInformation("Updated calendar event: {Title}", eventInfo.Title);
    }

    private async Task DeleteEventAsync(CalendarService calendarService, CalendarEventInfo eventInfo, string calendarId)
    {
        var existing = await _stateService.GetCalendarEventMappingAsync(eventInfo.SubjectHash!);
        if (existing is null)
        {
            _logger.LogInformation("No existing event found to delete: {Title}", eventInfo.Title);
            return;
        }

        await calendarService.Events
            .Delete(calendarId, existing.GoogleEventId)
            .ExecuteAsync();

        await _stateService.DeleteCalendarEventMappingAsync(eventInfo.SubjectHash!);

        _logger.LogInformation("Deleted calendar event: {Title}", eventInfo.Title);
    }

    internal static Event BuildCalendarEvent(CalendarEventInfo eventInfo, bool tagAsAlfred)
    {
        var calendarEvent = new Event
        {
            Summary = eventInfo.Title,
            Description = eventInfo.Description,
        };

        if (tagAsAlfred)
        {
            // Lets GetUpcomingPersonalEventsAsync filter Alfred-created events from the user's own
            calendarEvent.ExtendedProperties = new Event.ExtendedPropertiesData
            {
                Private__ = new Dictionary<string, string> { ["alfred"] = "true" }
            };
        }

        if (eventInfo.IsAllDay)
        {
            calendarEvent.Start = new EventDateTime { Date = eventInfo.Date.ToString("yyyy-MM-dd") };
            calendarEvent.End = new EventDateTime { Date = eventInfo.Date.AddDays(1).ToString("yyyy-MM-dd") };

            // All-day events start at midnight
            calendarEvent.Reminders = BuildReminder(eventInfo.Date.Date);
        }
        else
        {
            var startDt = eventInfo.Date.Add(eventInfo.StartTime!.Value);
            var endDt = eventInfo.Date.Add(eventInfo.EndTime ?? eventInfo.StartTime.Value.Add(TimeSpan.FromHours(1)));

            var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
            var offset = maltaTz.GetUtcOffset(startDt);

            calendarEvent.Start = new EventDateTime
            {
                DateTimeDateTimeOffset = new DateTimeOffset(startDt, offset),
                TimeZone = "Europe/Malta"
            };
            calendarEvent.End = new EventDateTime
            {
                DateTimeDateTimeOffset = new DateTimeOffset(endDt, offset),
                TimeZone = "Europe/Malta"
            };

            calendarEvent.Reminders = BuildReminder(startDt);
        }

        return calendarEvent;
    }

    // Google stores a reminder as an offset from the event start, so an offset pointing at a
    // moment that has already gone simply never fires. Anything created or moved after the
    // usual nudge time gets pulled forward instead of being lost.
    internal static Event.RemindersData BuildReminder(DateTime startMalta)
    {
        var maltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");
        var nowMalta = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, maltaTz).DateTime;

        var reminderTime = startMalta.Date.AddDays(-1).AddHours(18);
        if (reminderTime < nowMalta)
            reminderTime = nowMalta.AddMinutes(ImminentReminderLeadMinutes);

        // Negative offsets are rejected by the API; an already-started event can't be nudged
        var minutesBefore = Math.Max(0, (int)Math.Round((startMalta - reminderTime).TotalMinutes));

        return new Event.RemindersData
        {
            UseDefault = false,
            Overrides = [new EventReminder { Method = "popup", Minutes = minutesBefore }]
        };
    }

    internal static DateTime GetSchoolDaysFromNow(DateTime start, int schoolDays)
    {
        var current = start.Date;
        var count = 0;
        while (count < schoolDays)
        {
            current = current.AddDays(1);
            if (current.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                count++;
        }
        return current;
    }

    internal static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    // Test seam: when set, replaces the fully-built CalendarService (tests back it
    // with a fake HTTP handler). Never set in production.
    internal CalendarService? CalendarServiceOverride { get; set; }

    private CalendarService CreateCalendarService()
    {
        if (CalendarServiceOverride is not null) return CalendarServiceOverride;

        var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = _googleOptions.ClientId,
                ClientSecret = _googleOptions.ClientSecret
            },
            Scopes = [CalendarService.Scope.Calendar]
        });

        var credential = new UserCredential(flow, "user", new TokenResponse
        {
            RefreshToken = _googleOptions.RefreshToken
        });

        return new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "Alfred"
        });
    }
}
