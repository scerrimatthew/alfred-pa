using Azure;
using Azure.Data.Tables;

namespace Alfred.Functions.Models;

// Single row of PortalMonitor bookkeeping (BackfillState table, portal/state).
public class PortalStateEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "portal";
    public string RowKey { get; set; } = "state";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    // Set on the first successful read: every entry that existed then (resource id up to
    // this one) is backlog — filed quietly, never alerting; later ones are genuinely new
    public DateTimeOffset? BaselineAt { get; set; }
    public long BaselineMaxResourceId { get; set; }

    // "resourceId=failures;…" for entries that failed; after MaxAttempts they're given up
    public string? FailureCounts { get; set; }
    // "resourceId@utc-time;…" entries given up on — retried after a week
    public string? GaveUpIds { get; set; }
    // "resourceId;…" entries already alerted on, so a re-read (after /school-rescan forgets
    // the entry to rebuild its events) never alerts twice; pruned when the entry leaves the portal
    public string? AlertedIds { get; set; }

    // When sign-in last failed (likely a wrong password): retries back off to once a day
    // so a bad credential doesn't hammer the portal towards locking the account
    public DateTimeOffset? SignInFailedAt { get; set; }

    // When the one-time "portal connected" confirmation was sent (null = not yet)
    public DateTimeOffset? ConnectedNotifiedAt { get; set; }

    // When a portal read failure during setup (before ConnectedNotifiedAt) was pinged
    // straight away; later setup failures fall back to the once-a-day ping
    public DateTimeOffset? SetupFailurePingedAt { get; set; }
}
