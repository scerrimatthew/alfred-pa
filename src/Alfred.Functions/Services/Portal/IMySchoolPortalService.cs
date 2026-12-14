using Alfred.Functions.Models;

namespace Alfred.Functions.Services.Portal;

// Read-only client for the MySchool portal. One instance = one signed-in session
// (registered transient, so every PortalMonitor run gets a fresh cookie jar).
public interface IMySchoolPortalService : IDisposable
{
    // Signs in, finds the student and their courses, and lists every course's entries
    Task<PortalSnapshot> FetchEntriesAsync(CancellationToken cancellationToken = default);

    // The body of one entry from the snapshot — the same call the portal's View button
    // makes, which does NOT mark it read (only the separate "Mark as read" call does)
    Task<PortalEntryContent> FetchContentAsync(PortalSnapshot snapshot, PortalEntry entry, CancellationToken cancellationToken = default);

    // PDF attachments among the links, downloaded and text-extracted (others skipped)
    Task<List<LinkedDocument>> FetchPdfAttachmentsAsync(PortalEntryContent content, CancellationToken cancellationToken = default);

    // Link to the course's page on the portal, for alerts
    string CourseUrl(PortalSnapshot snapshot, PortalCourse course);
}

public class PortalSignInException(string message) : Exception(message);
