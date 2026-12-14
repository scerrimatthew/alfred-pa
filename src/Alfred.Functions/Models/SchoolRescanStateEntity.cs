using Azure;
using Azure.Data.Tables;

namespace Alfred.Functions.Models;

// Single-row marker for an in-progress re-summarization of the current school year's
// school emails (after Valentina moves up a year, so events the old year-group prompt
// filtered out get picked up). While present, each EmailMonitor run works through one
// batch, oldest first; the row is deleted when the sweep completes.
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
    // "ddd d MMM: title" lines for events the sweep added, newline-separated, for the completion message
    public string? AddedEvents { get; set; }
}
