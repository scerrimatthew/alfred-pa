using Alfred.Functions.Models;

namespace Alfred.Functions.Services.State;

public interface IStateService
{
    Task<bool> IsEmailProcessedAsync(string messageId);
    Task MarkEmailProcessedAsync(string messageId, string subject, string senderName, string summary, string? homework = null, string? category = null, string? threadId = null, DateTimeOffset? processedAt = null);
    Task<bool> IsPersonalEmailProcessedAsync(string messageId);
    Task MarkPersonalEmailProcessedAsync(string messageId, string subject, string senderName, string summary, string? category = null, bool suppressed = false, string? threadId = null, string? senderEmail = null, bool needsReply = false, DateTimeOffset? processedAt = null);
    Task<BackfillStateEntity?> GetBackfillStateAsync();
    Task SaveBackfillStateAsync(BackfillStateEntity entity);
    Task ClearBackfillStateAsync();
    Task<SchoolRescanStateEntity?> GetSchoolRescanStateAsync();
    Task SaveSchoolRescanStateAsync(SchoolRescanStateEntity entity);
    Task ClearSchoolRescanStateAsync();
    Task<PortalStateEntity?> GetPortalStateAsync();
    Task SavePortalStateAsync(PortalStateEntity entity);
    Task ForgetSchoolEmailAsync(string messageId);
    Task<List<ProcessedEmailEntity>> GetPersonalEmailsNeedingReplyAsync(DateTimeOffset since);
    Task ClearNeedsReplyAsync(string messageId);
    Task<ProcessedEmailEntity?> GetPersonalEmailAsync(string messageId);
    Task<List<ProcessedEmailEntity>> GetPersonalEmailsByThreadAsync(string threadId);
    Task UpdatePersonalEmailCategoryAsync(string messageId, string category);
    Task SaveSnoozeAsync(string messageId, string subject, string senderName, string summary, string? threadId, DateTimeOffset dueAt);
    Task<List<SnoozedEmailEntity>> GetDueSnoozesAsync(DateTimeOffset now);
    Task<List<SnoozedEmailEntity>> GetSnoozesAsync();
    Task DeleteSnoozeAsync(string messageId);
    Task<List<SuppressionRuleEntity>> GetSuppressionRulesAsync();
    Task SaveSuppressionRuleAsync(string ruleId, string pattern, string? exampleSender, string? exampleSubject);
    Task DeleteSuppressionRuleAsync(string ruleId);
    Task RecordSenderSeenAsync(string senderEmail, string senderName, bool wasQuiet, string? listUnsubscribe, bool oneClick);
    Task<List<SenderStatsEntity>> GetUnsubscribeCandidatesAsync(int minEmails, int maxCandidates);
    Task<SenderStatsEntity?> GetSenderStatAsync(string rowKey);
    Task UpsertSenderStatAsync(SenderStatsEntity entity);
    Task<List<AttentionRuleEntity>> GetAttentionRulesAsync();
    Task SaveAttentionRuleAsync(string ruleId, string pattern, string? exampleSender, string? exampleSubject);
    Task DeleteAttentionRuleAsync(string ruleId);
    Task<List<NewsRuleEntity>> GetNewsRulesAsync();
    Task SaveNewsRuleAsync(string ruleId, string instruction);
    Task DeleteNewsRuleAsync(string ruleId);
    Task<List<UserFactEntity>> GetUserFactsAsync();
    Task SaveUserFactAsync(string factId, string fact);
    Task DeleteUserFactAsync(string factId);
    Task<List<ReportedNewsEntity>> GetReportedNewsSinceAsync(DateTimeOffset since);
    Task<ReportedNewsEntity?> GetReportedNewsAsync(string rowKey);
    Task SaveReportedNewsAsync(List<AiNewsItem> items);
    Task SaveNewsCandidatesAsync(List<NewsCandidateEntity> candidates);
    Task<List<NewsCandidateEntity>> GetNewsCandidatesSinceAsync(DateTimeOffset since);
    Task<NewsRequestStateEntity?> GetNewsRequestAsync();
    Task SaveNewsRequestAsync(NewsRequestStateEntity entity);
    Task ClearNewsRequestAsync();
    Task<List<EtfHoldingEntity>> GetEtfHoldingsAsync();
    Task SaveEtfHoldingAsync(string symbol, string? name, string? notes);
    Task DeleteEtfHoldingAsync(string symbol);
    Task SaveEtfSnapshotsAsync(List<EtfPerformance> items);
    Task<bool> TryClaimEtfNudgeAsync();
    Task ReleaseEtfNudgeAsync();
    Task<NewsRequestStateEntity?> GetEtfRequestAsync();
    Task SaveEtfRequestAsync(NewsRequestStateEntity entity);
    Task ClearEtfRequestAsync();

    // In-flight marker shared by the PortalMonitor timer and /portal-scan
    Task<NewsRequestStateEntity?> GetPortalScanRequestAsync();
    Task SavePortalScanRequestAsync(NewsRequestStateEntity entity);
    Task ClearPortalScanRequestAsync();
    Task<bool> TryClaimUpdateAsync(long updateId);
    Task<List<ProcessedEmailEntity>> GetEmailsSinceAsync(DateTimeOffset since);
    Task<List<ProcessedEmailEntity>> GetPersonalEmailsSinceAsync(DateTimeOffset since);
    Task SaveChatTurnAsync(long chatId, string question, string answer);
    Task<List<ChatTurnEntity>> GetRecentChatTurnsAsync(long chatId, DateTimeOffset since, int maxCount);
    Task ClearChatTurnsAsync(long chatId);
    Task<CalendarEventEntity?> GetCalendarEventMappingAsync(string subjectHash);
    Task SaveCalendarEventMappingAsync(string subjectHash, string googleEventId, string emailId, string title, DateTimeOffset eventDate);
    Task DeleteCalendarEventMappingAsync(string subjectHash);
    Task<List<CalendarEventEntity>> GetAllCalendarEventMappingsAsync();
}
