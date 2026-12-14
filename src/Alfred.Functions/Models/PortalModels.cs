namespace Alfred.Functions.Models;

// A course on the MySchool portal ("Diary Year 2 Roses", "Maths Year 2 Roses", …)
public record PortalCourse(string Id, string Name);

// One course resource — a class-diary entry such as "14/12/2026" or "11/12/2026 HW".
// Condition is the third viewCourseResource() argument the portal's View button sends.
public record PortalEntry(string ResourceId, PortalCourse Course, string Title, string Condition)
{
    // State key in ProcessedEmails (school partition), alongside the school emails
    public string StateKey => $"portal-{ResourceId}";
}

// An entry's body as plain text, plus the links it carries (attachments live on S3)
public record PortalEntryContent(string Text, List<PortalLink> Links);

public record PortalLink(string Text, string Url);

// What a sign-in found: the student whose courses are listed, and every entry
public record PortalSnapshot(string StudentId, List<PortalEntry> Entries);
