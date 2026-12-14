using Alfred.Functions.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace Alfred.Functions.Services.State;

public class TableStorageStateService : IStateService
{
    private const string ProcessedEmailsTable = "ProcessedEmails";
    private const string CalendarEventsTable = "CalendarEvents";
    private const string SuppressionRulesTable = "SuppressionRules";
    private const string SnoozedEmailsTable = "SnoozedEmails";
    private const string AttentionRulesTable = "AttentionRules";
    private const string SenderStatsTable = "SenderStats";
    private const string BackfillStateTable = "BackfillState";
    private const string ChatHistoryTable = "ChatHistory";
    private const string NewsRulesTable = "NewsRules";
    private const string ReportedNewsTable = "ReportedNews";
    private const string NewsCandidatesTable = "NewsCandidates";
    private const string NewsRequestsTable = "NewsRequests";
    private const string ProcessedUpdatesTable = "ProcessedUpdates";
    private const string UserFactsTable = "UserFacts";
    private const string EtfHoldingsTable = "EtfHoldings";
    private const string SchoolPartition = "emails";
    private const string PersonalPartition = "personal";
    private const string RulesPartition = "rules";
    private const string NewsPartition = "news";
    private const string FactsPartition = "facts";
    private const string EtfPartition = "etfs";
    private const string NewsRequestRow = "news-request";
    private const string EtfRequestRow = "etf-request";
    private const string PortalScanRequestRow = "portal-scan";

    private readonly TableServiceClient _tableServiceClient;
    private readonly ILogger<TableStorageStateService> _logger;

    public TableStorageStateService(TableServiceClient tableServiceClient, ILogger<TableStorageStateService> logger)
    {
        _tableServiceClient = tableServiceClient;
        _logger = logger;
    }

    public Task<bool> IsEmailProcessedAsync(string messageId) =>
        IsProcessedAsync(SchoolPartition, messageId);

    public Task<bool> IsPersonalEmailProcessedAsync(string messageId) =>
        IsProcessedAsync(PersonalPartition, messageId);

    private async Task<bool> IsProcessedAsync(string partition, string messageId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.GetEntityAsync<ProcessedEmailEntity>(partition, messageId);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    public Task MarkEmailProcessedAsync(string messageId, string subject, string senderName, string summary, string? homework = null, string? category = null, string? threadId = null, DateTimeOffset? processedAt = null) =>
        MarkProcessedAsync(SchoolPartition, messageId, subject, senderName, summary, homework, category, suppressed: false, threadId, processedAt: processedAt);

    public Task MarkPersonalEmailProcessedAsync(string messageId, string subject, string senderName, string summary, string? category = null, bool suppressed = false, string? threadId = null, string? senderEmail = null, bool needsReply = false, DateTimeOffset? processedAt = null) =>
        MarkProcessedAsync(PersonalPartition, messageId, subject, senderName, summary, homework: null, category, suppressed, threadId, senderEmail, needsReply, processedAt);

    private async Task MarkProcessedAsync(string partition, string messageId, string subject, string senderName, string summary, string? homework, string? category, bool suppressed = false, string? threadId = null, string? senderEmail = null, bool needsReply = false, DateTimeOffset? processedAt = null)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new ProcessedEmailEntity
        {
            PartitionKey = partition,
            RowKey = messageId,
            Subject = subject,
            SenderName = senderName,
            SenderEmail = senderEmail,
            Summary = summary,
            Homework = homework,
            Category = category,
            Suppressed = suppressed,
            GmailThreadId = threadId,
            NeedsReply = needsReply,
            // Backfills backdate ProcessedAt to the email's receive date so historical
            // mail never shows up in "today's" digest or the needs-reply window
            ProcessedAt = processedAt ?? DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Marked email {MessageId} as processed: {Subject}", messageId, subject);
    }

    public async Task<ProcessedEmailEntity?> GetPersonalEmailAsync(string messageId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            var response = await tableClient.GetEntityAsync<ProcessedEmailEntity>(PersonalPartition, messageId);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public Task<List<ProcessedEmailEntity>> GetEmailsSinceAsync(DateTimeOffset since) =>
        GetEmailsSinceCoreAsync(SchoolPartition, since);

    public Task<List<ProcessedEmailEntity>> GetPersonalEmailsSinceAsync(DateTimeOffset since) =>
        GetEmailsSinceCoreAsync(PersonalPartition, since);

    private async Task<List<ProcessedEmailEntity>> GetEmailsSinceCoreAsync(string partition, DateTimeOffset since)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<ProcessedEmailEntity>();
        var query = tableClient.QueryAsync<ProcessedEmailEntity>(
            e => e.PartitionKey == partition && e.ProcessedAt >= since);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task UpdatePersonalEmailCategoryAsync(string messageId, string category)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            var response = await tableClient.GetEntityAsync<ProcessedEmailEntity>(PersonalPartition, messageId);
            var entity = response.Value;
            entity.Category = category;
            await tableClient.UpsertEntityAsync(entity);
            _logger.LogInformation("Updated category of {MessageId} to {Category}", messageId, category);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _logger.LogWarning("Cannot update category — personal email {MessageId} not found in state", messageId);
        }
    }

    public async Task<List<ProcessedEmailEntity>> GetPersonalEmailsNeedingReplyAsync(DateTimeOffset since)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<ProcessedEmailEntity>();
        // Explicit == true: rows written before the NeedsReply column existed lack the
        // property entirely and must not match
        var query = tableClient.QueryAsync<ProcessedEmailEntity>(
            e => e.PartitionKey == PersonalPartition && e.NeedsReply == true && e.ProcessedAt >= since);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results.OrderBy(e => e.ProcessedAt).ToList();
    }

    public async Task ClearNeedsReplyAsync(string messageId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            var response = await tableClient.GetEntityAsync<ProcessedEmailEntity>(PersonalPartition, messageId);
            var entity = response.Value;
            entity.NeedsReply = false;
            await tableClient.UpsertEntityAsync(entity);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Gone from state — nothing to clear
        }
    }

    public async Task<List<ProcessedEmailEntity>> GetPersonalEmailsByThreadAsync(string threadId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<ProcessedEmailEntity>();
        var query = tableClient.QueryAsync<ProcessedEmailEntity>(
            e => e.PartitionKey == PersonalPartition && e.GmailThreadId == threadId);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results.OrderBy(e => e.ProcessedAt).ToList();
    }

    public async Task SaveSnoozeAsync(string messageId, string subject, string senderName, string summary, string? threadId, DateTimeOffset dueAt)
    {
        var tableClient = _tableServiceClient.GetTableClient(SnoozedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new SnoozedEmailEntity
        {
            PartitionKey = PersonalPartition,
            RowKey = messageId,
            Subject = subject,
            SenderName = senderName,
            Summary = summary,
            ThreadId = threadId,
            DueAt = dueAt,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Snoozed email {MessageId} until {DueAt}: {Subject}", messageId, dueAt, subject);
    }

    public async Task<List<SnoozedEmailEntity>> GetDueSnoozesAsync(DateTimeOffset now)
    {
        var tableClient = _tableServiceClient.GetTableClient(SnoozedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<SnoozedEmailEntity>();
        var query = tableClient.QueryAsync<SnoozedEmailEntity>(
            e => e.PartitionKey == PersonalPartition && e.DueAt <= now);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task<List<SnoozedEmailEntity>> GetSnoozesAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(SnoozedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<SnoozedEmailEntity>();
        var query = tableClient.QueryAsync<SnoozedEmailEntity>(e => e.PartitionKey == PersonalPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results.OrderBy(s => s.DueAt).ToList();
    }

    public async Task DeleteSnoozeAsync(string messageId)
    {
        var tableClient = _tableServiceClient.GetTableClient(SnoozedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(PersonalPartition, messageId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task<List<SuppressionRuleEntity>> GetSuppressionRulesAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(SuppressionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<SuppressionRuleEntity>();
        var query = tableClient.QueryAsync<SuppressionRuleEntity>(e => e.PartitionKey == RulesPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task SaveSuppressionRuleAsync(string ruleId, string pattern, string? exampleSender, string? exampleSubject)
    {
        var tableClient = _tableServiceClient.GetTableClient(SuppressionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new SuppressionRuleEntity
        {
            RowKey = ruleId,
            Pattern = pattern,
            ExampleSender = exampleSender,
            ExampleSubject = exampleSubject,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved suppression rule {RuleId}: {Pattern}", ruleId, pattern);
    }

    public async Task DeleteSuppressionRuleAsync(string ruleId)
    {
        var tableClient = _tableServiceClient.GetTableClient(SuppressionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(RulesPartition, ruleId);
            _logger.LogInformation("Deleted suppression rule {RuleId}", ruleId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    // The school rescan marker shares the BackfillState table under its own keys
    private static readonly string RescanPartition = new SchoolRescanStateEntity().PartitionKey;
    private static readonly string RescanRowKey = new SchoolRescanStateEntity().RowKey;

    public async Task<SchoolRescanStateEntity?> GetSchoolRescanStateAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            return (await tableClient.GetEntityAsync<SchoolRescanStateEntity>(RescanPartition, RescanRowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveSchoolRescanStateAsync(SchoolRescanStateEntity entity)
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();
        await tableClient.UpsertEntityAsync(entity);
    }

    public async Task ClearSchoolRescanStateAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(RescanPartition, RescanRowKey);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    // PortalMonitor bookkeeping shares the BackfillState table under its own keys
    public async Task<PortalStateEntity?> GetPortalStateAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();

        var keys = new PortalStateEntity();
        try
        {
            return (await tableClient.GetEntityAsync<PortalStateEntity>(keys.PartitionKey, keys.RowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SavePortalStateAsync(PortalStateEntity entity)
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();
        await tableClient.UpsertEntityAsync(entity);
    }

    // Removes a school-partition ProcessedEmails row so it's picked up again (used by the
    // school-calendar reset to hand portal entries back to the PortalMonitor)
    public async Task ForgetSchoolEmailAsync(string messageId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedEmailsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(SchoolPartition, messageId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone
        }
    }

    public async Task<BackfillStateEntity?> GetBackfillStateAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            return (await tableClient.GetEntityAsync<BackfillStateEntity>(PersonalPartition, "backfill")).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveBackfillStateAsync(BackfillStateEntity entity)
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();
        await tableClient.UpsertEntityAsync(entity);
    }

    public async Task ClearBackfillStateAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(BackfillStateTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(PersonalPartition, "backfill");
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task RecordSenderSeenAsync(string senderEmail, string senderName, bool wasQuiet, string? listUnsubscribe, bool oneClick)
    {
        var tableClient = _tableServiceClient.GetTableClient(SenderStatsTable);
        await tableClient.CreateIfNotExistsAsync();

        var rowKey = SenderStatsEntity.RowKeyFor(senderEmail);
        SenderStatsEntity entity;
        try
        {
            entity = (await tableClient.GetEntityAsync<SenderStatsEntity>(PersonalPartition, rowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            entity = new SenderStatsEntity { RowKey = rowKey, SenderEmail = senderEmail };
        }

        entity.SenderName = senderName;
        entity.TotalCount++;
        if (wasQuiet) entity.QuietCount++;
        entity.LastSeen = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(listUnsubscribe))
        {
            entity.ListUnsubscribe = listUnsubscribe;
            entity.ListUnsubscribeOneClick = oneClick;
        }

        await tableClient.UpsertEntityAsync(entity);
    }

    public async Task<List<SenderStatsEntity>> GetUnsubscribeCandidatesAsync(int minEmails, int maxCandidates)
    {
        var tableClient = _tableServiceClient.GetTableClient(SenderStatsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<SenderStatsEntity>();
        var query = tableClient.QueryAsync<SenderStatsEntity>(
            e => e.PartitionKey == PersonalPartition && e.Unsubscribed == false);

        await foreach (var entity in query)
        {
            // A candidate: enough volume, never once attention-worthy, offers an
            // unsubscribe mechanism, and not already proposed to Matthew
            if (entity.TotalCount >= minEmails
                && entity.QuietCount == entity.TotalCount
                && !string.IsNullOrWhiteSpace(entity.ListUnsubscribe)
                && entity.ProposedAt is null)
            {
                results.Add(entity);
            }
        }

        return results.OrderByDescending(e => e.TotalCount).Take(maxCandidates).ToList();
    }

    public async Task<SenderStatsEntity?> GetSenderStatAsync(string rowKey)
    {
        var tableClient = _tableServiceClient.GetTableClient(SenderStatsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            return (await tableClient.GetEntityAsync<SenderStatsEntity>(PersonalPartition, rowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task UpsertSenderStatAsync(SenderStatsEntity entity)
    {
        var tableClient = _tableServiceClient.GetTableClient(SenderStatsTable);
        await tableClient.CreateIfNotExistsAsync();
        await tableClient.UpsertEntityAsync(entity);
    }

    public async Task<List<AttentionRuleEntity>> GetAttentionRulesAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(AttentionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<AttentionRuleEntity>();
        var query = tableClient.QueryAsync<AttentionRuleEntity>(e => e.PartitionKey == RulesPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task SaveAttentionRuleAsync(string ruleId, string pattern, string? exampleSender, string? exampleSubject)
    {
        var tableClient = _tableServiceClient.GetTableClient(AttentionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new AttentionRuleEntity
        {
            RowKey = ruleId,
            Pattern = pattern,
            ExampleSender = exampleSender,
            ExampleSubject = exampleSubject,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved attention rule {RuleId}: {Pattern}", ruleId, pattern);
    }

    public async Task DeleteAttentionRuleAsync(string ruleId)
    {
        var tableClient = _tableServiceClient.GetTableClient(AttentionRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(RulesPartition, ruleId);
            _logger.LogInformation("Deleted attention rule {RuleId}", ruleId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task<List<NewsRuleEntity>> GetNewsRulesAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<NewsRuleEntity>();
        var query = tableClient.QueryAsync<NewsRuleEntity>(e => e.PartitionKey == RulesPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task SaveNewsRuleAsync(string ruleId, string instruction)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new NewsRuleEntity
        {
            RowKey = ruleId,
            Instruction = instruction,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved news rule {RuleId}: {Instruction}", ruleId, instruction);
    }

    public async Task DeleteNewsRuleAsync(string ruleId)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRulesTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(RulesPartition, ruleId);
            _logger.LogInformation("Deleted news rule {RuleId}", ruleId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task<List<UserFactEntity>> GetUserFactsAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(UserFactsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<UserFactEntity>();
        var query = tableClient.QueryAsync<UserFactEntity>(e => e.PartitionKey == FactsPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task SaveUserFactAsync(string factId, string fact)
    {
        var tableClient = _tableServiceClient.GetTableClient(UserFactsTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new UserFactEntity
        {
            RowKey = factId,
            Fact = fact,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved user fact {FactId}: {Fact}", factId, fact);
    }

    public async Task DeleteUserFactAsync(string factId)
    {
        var tableClient = _tableServiceClient.GetTableClient(UserFactsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(FactsPartition, factId);
            _logger.LogInformation("Deleted user fact {FactId}", factId);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task<List<ReportedNewsEntity>> GetReportedNewsSinceAsync(DateTimeOffset since)
    {
        var tableClient = _tableServiceClient.GetTableClient(ReportedNewsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<ReportedNewsEntity>();
        var query = tableClient.QueryAsync<ReportedNewsEntity>(
            e => e.PartitionKey == NewsPartition && e.ReportedAt >= since);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task<ReportedNewsEntity?> GetReportedNewsAsync(string rowKey)
    {
        var tableClient = _tableServiceClient.GetTableClient(ReportedNewsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            return (await tableClient.GetEntityAsync<ReportedNewsEntity>(NewsPartition, rowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveReportedNewsAsync(List<AiNewsItem> items)
    {
        var tableClient = _tableServiceClient.GetTableClient(ReportedNewsTable);
        await tableClient.CreateIfNotExistsAsync();

        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            var entity = new ReportedNewsEntity
            {
                PartitionKey = NewsPartition,
                // Keyed by URL hash so re-reporting the same story overwrites, not duplicates
                RowKey = HashUrl(item.Url),
                Headline = item.Headline,
                Url = item.Url,
                Category = item.Category,
                Summary = item.Summary,
                WhyItMatters = item.WhyItMatters,
                ReportedAt = now
            };
            await tableClient.UpsertEntityAsync(entity);
        }

        // Prune entries past any dedup window so the table never accumulates
        var cutoff = now.AddDays(-60);
        var stale = tableClient.QueryAsync<ReportedNewsEntity>(
            e => e.PartitionKey == NewsPartition && e.ReportedAt < cutoff);
        await foreach (var old in stale)
        {
            await tableClient.DeleteEntityAsync(old.PartitionKey, old.RowKey);
        }
    }

    internal static string HashUrl(string url)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public async Task SaveNewsCandidatesAsync(List<NewsCandidateEntity> candidates)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsCandidatesTable);
        await tableClient.CreateIfNotExistsAsync();

        var now = DateTimeOffset.UtcNow;
        foreach (var candidate in candidates)
        {
            candidate.PartitionKey = NewsPartition;
            // Keyed by URL (or headline when the newsletter gave no link) so the same story
            // mentioned by two newsletters lands once
            candidate.RowKey = HashUrl(!string.IsNullOrWhiteSpace(candidate.Url)
                ? candidate.Url
                : candidate.Headline);
            candidate.SeenAt = now;
            await tableClient.UpsertEntityAsync(candidate);
        }

        // Candidates only matter until the next digest or two — prune anything older than a week
        var cutoff = now.AddDays(-7);
        var stale = tableClient.QueryAsync<NewsCandidateEntity>(
            e => e.PartitionKey == NewsPartition && e.SeenAt < cutoff);
        await foreach (var old in stale)
        {
            await tableClient.DeleteEntityAsync(old.PartitionKey, old.RowKey);
        }
    }

    public async Task<List<NewsCandidateEntity>> GetNewsCandidatesSinceAsync(DateTimeOffset since)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsCandidatesTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<NewsCandidateEntity>();
        var query = tableClient.QueryAsync<NewsCandidateEntity>(
            e => e.PartitionKey == NewsPartition && e.SeenAt >= since);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public Task<NewsRequestStateEntity?> GetNewsRequestAsync() => GetRequestMarkerAsync(NewsRequestRow);

    public Task SaveNewsRequestAsync(NewsRequestStateEntity entity)
    {
        entity.RowKey = NewsRequestRow;
        return SaveRequestMarkerAsync(entity);
    }

    public Task ClearNewsRequestAsync() => ClearRequestMarkerAsync(NewsRequestRow);

    // The on-demand ETF report uses the same single-row marker mechanism as /ai-news,
    // under its own row key, so an impatient re-send doesn't start a second research run
    public Task<NewsRequestStateEntity?> GetEtfRequestAsync() => GetRequestMarkerAsync(EtfRequestRow);

    public Task SaveEtfRequestAsync(NewsRequestStateEntity entity)
    {
        entity.RowKey = EtfRequestRow;
        return SaveRequestMarkerAsync(entity);
    }

    public Task ClearEtfRequestAsync() => ClearRequestMarkerAsync(EtfRequestRow);

    public Task<NewsRequestStateEntity?> GetPortalScanRequestAsync() => GetRequestMarkerAsync(PortalScanRequestRow);

    public Task SavePortalScanRequestAsync(NewsRequestStateEntity entity)
    {
        entity.RowKey = PortalScanRequestRow;
        return SaveRequestMarkerAsync(entity);
    }

    public Task ClearPortalScanRequestAsync() => ClearRequestMarkerAsync(PortalScanRequestRow);

    private async Task<NewsRequestStateEntity?> GetRequestMarkerAsync(string rowKey)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRequestsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            return (await tableClient.GetEntityAsync<NewsRequestStateEntity>(PersonalPartition, rowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task SaveRequestMarkerAsync(NewsRequestStateEntity entity)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRequestsTable);
        await tableClient.CreateIfNotExistsAsync();
        await tableClient.UpsertEntityAsync(entity);
    }

    private async Task ClearRequestMarkerAsync(string rowKey)
    {
        var tableClient = _tableServiceClient.GetTableClient(NewsRequestsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(PersonalPartition, rowKey);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    public async Task<List<EtfHoldingEntity>> GetEtfHoldingsAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<EtfHoldingEntity>();
        var query = tableClient.QueryAsync<EtfHoldingEntity>(e => e.PartitionKey == EtfPartition);

        await foreach (var entity in query)
        {
            results.Add(entity);
        }

        return results;
    }

    public async Task SaveEtfHoldingAsync(string symbol, string? name, string? notes)
    {
        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        var rowKey = EtfKey(symbol);
        // Re-adding an ETF (to fill in a name or note) must not wipe the reported history
        var existing = await GetEtfHoldingAsync(tableClient, rowKey);

        var entity = new EtfHoldingEntity
        {
            PartitionKey = EtfPartition,
            RowKey = rowKey,
            Symbol = symbol.Trim(),
            Name = string.IsNullOrWhiteSpace(name) ? existing?.Name : name.Trim(),
            Notes = string.IsNullOrWhiteSpace(notes) ? existing?.Notes : notes.Trim(),
            CreatedAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow,
            LastQuote = existing?.LastQuote,
            LastWeekChangePercent = existing?.LastWeekChangePercent,
            LastReportedAt = existing?.LastReportedAt
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved ETF holding {Symbol}", entity.Symbol);
    }

    public async Task DeleteEtfHoldingAsync(string symbol)
    {
        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync(EtfPartition, EtfKey(symbol));
            _logger.LogInformation("Deleted ETF holding {Symbol}", symbol);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone, ignore
        }
    }

    // Stores what was just reported on each tracked ETF so the next report can frame the
    // move as continuation or reversal. Symbols that aren't tracked (an ad-hoc "/etf VUSA")
    // are ignored rather than added to the watchlist behind Matthew's back.
    public async Task SaveEtfSnapshotsAsync(List<EtfPerformance> items)
    {
        if (items.Count == 0)
            return;

        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            var existing = await GetEtfHoldingAsync(tableClient, EtfKey(item.Symbol));
            if (existing is null)
                continue;

            existing.LastQuote = item.Quote;
            existing.LastWeekChangePercent = item.WeekChangePercent;
            existing.LastReportedAt = now;
            if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(item.Name))
                existing.Name = item.Name;

            await tableClient.UpsertEntityAsync(existing);
        }
    }

    // Claims the one-time "which ETFs should I follow?" nudge: true for the first caller,
    // false forever after, so an empty watchlist is asked about once and not every week
    public async Task<bool> TryClaimEtfNudgeAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            // Add (not upsert) — a 409 means the nudge already went out
            await tableClient.AddEntityAsync(new EtfNudgeEntity { SentAt = DateTimeOffset.UtcNow });
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }
    }

    // Hands the claim back when the nudge couldn't actually be delivered — a spent claim
    // would mean Matthew is never asked again
    public async Task ReleaseEtfNudgeAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(EtfHoldingsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            var marker = new EtfNudgeEntity();
            await tableClient.DeleteEntityAsync(marker.PartitionKey, marker.RowKey);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Never claimed, ignore
        }
    }

    private static async Task<EtfHoldingEntity?> GetEtfHoldingAsync(TableClient tableClient, string rowKey)
    {
        try
        {
            return (await tableClient.GetEntityAsync<EtfHoldingEntity>(EtfPartition, rowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // Tickers are keyed case-insensitively, with anything a Table Storage row key can't
    // hold stripped, so "vwce" and "VWCE " are the same holding
    internal static string EtfKey(string symbol)
    {
        var cleaned = new string((symbol ?? "").Trim().ToUpperInvariant()
            .Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return cleaned.Length > 0 ? cleaned : "UNKNOWN";
    }

    public async Task<bool> TryClaimUpdateAsync(long updateId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ProcessedUpdatesTable);
        await tableClient.CreateIfNotExistsAsync();

        var now = DateTimeOffset.UtcNow;
        try
        {
            // Add (not upsert) — a 409 means this update was already claimed by an
            // earlier delivery, so the caller must drop it
            await tableClient.AddEntityAsync(new ProcessedUpdateEntity
            {
                RowKey = updateId.ToString(),
                ClaimedAt = now
            });
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }

        // Telegram gives up on redelivery within hours — day-old claims are dead weight
        var cutoff = now.AddDays(-1);
        var stale = tableClient.QueryAsync<ProcessedUpdateEntity>(
            e => e.PartitionKey == PersonalPartition && e.ClaimedAt < cutoff);
        await foreach (var old in stale)
        {
            await tableClient.DeleteEntityAsync(old.PartitionKey, old.RowKey);
        }

        return true;
    }

    public async Task SaveChatTurnAsync(long chatId, string question, string answer)
    {
        var tableClient = _tableServiceClient.GetTableClient(ChatHistoryTable);
        await tableClient.CreateIfNotExistsAsync();

        var now = DateTimeOffset.UtcNow;
        var partition = chatId.ToString();
        var entity = new ChatTurnEntity
        {
            PartitionKey = partition,
            RowKey = (long.MaxValue - now.UtcTicks).ToString("D19"),
            Question = question,
            Answer = answer,
            AskedAt = now
        };

        await tableClient.UpsertEntityAsync(entity);

        // Prune turns older than a day so the table never accumulates
        var cutoff = now.AddDays(-1);
        var stale = tableClient.QueryAsync<ChatTurnEntity>(
            e => e.PartitionKey == partition && e.AskedAt < cutoff);
        await foreach (var old in stale)
        {
            await tableClient.DeleteEntityAsync(old.PartitionKey, old.RowKey);
        }
    }

    public async Task<List<ChatTurnEntity>> GetRecentChatTurnsAsync(long chatId, DateTimeOffset since, int maxCount)
    {
        var tableClient = _tableServiceClient.GetTableClient(ChatHistoryTable);
        await tableClient.CreateIfNotExistsAsync();

        var partition = chatId.ToString();
        var results = new List<ChatTurnEntity>();
        var query = tableClient.QueryAsync<ChatTurnEntity>(
            e => e.PartitionKey == partition && e.AskedAt >= since);

        // RowKey is inverted ticks, so entities arrive newest first
        await foreach (var entity in query)
        {
            results.Add(entity);
            if (results.Count >= maxCount)
                break;
        }

        results.Reverse(); // chronological order for the prompt
        return results;
    }

    public async Task ClearChatTurnsAsync(long chatId)
    {
        var tableClient = _tableServiceClient.GetTableClient(ChatHistoryTable);
        await tableClient.CreateIfNotExistsAsync();

        var partition = chatId.ToString();
        var query = tableClient.QueryAsync<ChatTurnEntity>(e => e.PartitionKey == partition);
        await foreach (var entity in query)
        {
            await tableClient.DeleteEntityAsync(entity.PartitionKey, entity.RowKey);
        }

        _logger.LogInformation("Cleared chat history for chat {ChatId}", chatId);
    }

    public async Task<CalendarEventEntity?> GetCalendarEventMappingAsync(string subjectHash)
    {
        var tableClient = _tableServiceClient.GetTableClient(CalendarEventsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            var response = await tableClient.GetEntityAsync<CalendarEventEntity>("events", subjectHash);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task SaveCalendarEventMappingAsync(string subjectHash, string googleEventId, string emailId, string title, DateTimeOffset eventDate)
    {
        var tableClient = _tableServiceClient.GetTableClient(CalendarEventsTable);
        await tableClient.CreateIfNotExistsAsync();

        var entity = new CalendarEventEntity
        {
            RowKey = subjectHash,
            GoogleEventId = googleEventId,
            OriginalEmailId = emailId,
            Title = title,
            EventDate = eventDate,
            LastUpdatedAt = DateTimeOffset.UtcNow
        };

        await tableClient.UpsertEntityAsync(entity);
        _logger.LogInformation("Saved calendar event mapping: {Title} -> {EventId}", title, googleEventId);
    }

    public async Task<List<CalendarEventEntity>> GetAllCalendarEventMappingsAsync()
    {
        var tableClient = _tableServiceClient.GetTableClient(CalendarEventsTable);
        await tableClient.CreateIfNotExistsAsync();

        var results = new List<CalendarEventEntity>();
        await foreach (var entity in tableClient.QueryAsync<CalendarEventEntity>(e => e.PartitionKey == "events"))
            results.Add(entity);
        return results;
    }

    public async Task DeleteCalendarEventMappingAsync(string subjectHash)
    {
        var tableClient = _tableServiceClient.GetTableClient(CalendarEventsTable);
        await tableClient.CreateIfNotExistsAsync();

        try
        {
            await tableClient.DeleteEntityAsync("events", subjectHash);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already deleted, ignore
        }
    }
}
