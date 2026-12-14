using Azure;
using Azure.Data.Tables;

namespace Alfred.Functions.Models;

// Single-row marker for an in-progress re-summarization of the current school year's
// school emails after the school calendar was reset (Valentina moved up a year), so the
// calendar is rebuilt from the emails under the current year-group prompt. While
// present, each EmailMonitor run works through one batch, oldest first; the row is deleted when the sweep completes.
public class SchoolRescanStateEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "school";
    public string RowKey { get; set; } = "rescan";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public DateTimeOffset WindowStart { get; set; } // start of the school year being rescanned
    public DateTimeOffset RequestedAt { get; set; }
    // Gmail id of the last email re-summarized; the next batch starts after it
    public string? LastMessageId { get; set; }
    public int ProcessedCount { get; set; }
    // True while "/school-rescan confirm" is still deleting Alfred's events — the sweep
    // waits, and a re-sent confirm resumes the wipe with this WindowStart (or earlier)
    public bool DeletionPending { get; set; }
    // "Subject (d MMM)" lines for emails the sweep couldn't re-read, newline-separated —
    // their events may be missing, so the completion message names them
    public string? FailedEmails { get; set; }
}
