using System.Net;
using System.Text.Json;
using Alfred.Functions.Configuration;
using Alfred.Functions.Functions;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Gmail;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.State;
using Alfred.Functions.Tests.Support;
using Google.Apis.Calendar.v3.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

public class TelegramWebhookFunctionTests
{
    private const string Secret = "sekrit";
    private const long PersonalChatId = 777;
    private const long SchoolChatId = 555;
    private const long UserId = 42;

    private readonly IStateService _state = Substitute.For<IStateService>();
    private readonly ICalendarService _calendar = Substitute.For<ICalendarService>();
    private readonly ISummarizerService _summarizer = Substitute.For<ISummarizerService>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly IGmailReaderService _gmail = Substitute.For<IGmailReaderService>();
    private readonly INewsResearchService _newsResearch = Substitute.For<INewsResearchService>();
    private readonly IEtfResearchService _etfResearch = Substitute.For<IEtfResearchService>();
    private readonly IAnthropicCostService _cost = Substitute.For<IAnthropicCostService>();

    // Backing store for the /news in-flight marker, so Save/Get/Clear behave like the
    // real single-row table and the finally-block ownership check sees its own write
    private NewsRequestStateEntity? _newsMarker;

    // Same idea for the /etf marker, which lives under its own row key
    private NewsRequestStateEntity? _etfMarker;

    public TelegramWebhookFunctionTests()
    {
        _state.GetEmailsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<ProcessedEmailEntity>());
        _state.GetPersonalEmailsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<ProcessedEmailEntity>());
        _state.GetRecentChatTurnsAsync(Arg.Any<long>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>())
            .Returns(new List<ChatTurnEntity>());
        _state.GetBackfillStateAsync().Returns((BackfillStateEntity?)null);
        _state.GetReportedNewsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<ReportedNewsEntity>());
        _state.GetNewsCandidatesSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<NewsCandidateEntity>());
        _state.GetNewsRulesAsync().Returns(new List<NewsRuleEntity>());
        _state.GetUserFactsAsync().Returns(new List<UserFactEntity>());
        _state.GetNewsRequestAsync().Returns(_ => _newsMarker);
        _state.When(s => s.SaveNewsRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => _newsMarker = ci.Arg<NewsRequestStateEntity>());
        _state.When(s => s.ClearNewsRequestAsync()).Do(_ => _newsMarker = null);
        _state.GetEtfHoldingsAsync().Returns(new List<EtfHoldingEntity>());
        _state.GetEtfRequestAsync().Returns(_ => _etfMarker);
        _state.When(s => s.SaveEtfRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => _etfMarker = ci.Arg<NewsRequestStateEntity>());
        _state.When(s => s.ClearEtfRequestAsync()).Do(_ => _etfMarker = null);
        _etfResearch.ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), Arg.Any<bool>())
            .Returns(new EtfReport());
        _state.TryClaimUpdateAsync(Arg.Any<long>()).Returns(true);
        _calendar.GetUpcomingEventsAsync(Arg.Any<int>()).Returns(new List<Event>());
        _calendar.GetUpcomingPersonalEventsAsync(Arg.Any<int>()).Returns(new List<Event>());
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .Returns("school answer");
        _summarizer.AnswerPersonalQuestionAsync(
                Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
                Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
                Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>())
            .Returns("personal answer");
        _newsResearch.ResearchDailyNewsAsync(
                Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<NewsCandidateEntity>>(), Arg.Any<string?>())
            .Returns(new AiNewsDigest());
        _summarizer.TellJokeAsync(Arg.Any<string>(), Arg.Any<List<string>>()).Returns("a joke");
        _cost.GetCostSummaryAsync().Returns("💳 the spend summary");
    }

    private TelegramWebhookFunction CreateFunction(Action<AlfredOptions>? mutate = null) =>
        new(_state, _calendar, _summarizer, _notifications, _gmail, _newsResearch, _etfResearch, _cost,
            Options(o =>
            {
                o.TelegramWebhookSecret = Secret;
                o.PersonalTelegramChatId = PersonalChatId.ToString();
                // Both features default to off in production; the enabled path is the baseline here
                o.AiNewsEnabled = true;
                o.EtfReportEnabled = true;
                mutate?.Invoke(o);
            }),
            NullLogger<TelegramWebhookFunction>.Instance);

    private static string MessageUpdate(long chatId, long userId, string text) =>
        JsonSerializer.Serialize(new { message = new { chat = new { id = chatId }, from = new { id = userId }, text } });

    private static string MessageUpdateWithId(long updateId, long chatId, long userId, string text) =>
        JsonSerializer.Serialize(new { update_id = updateId, message = new { chat = new { id = chatId }, from = new { id = userId }, text } });

    private static string CallbackUpdate(string id, long userId, string? data) =>
        JsonSerializer.Serialize(new { callback_query = new { id, from = new { id = userId }, data } });

    private static string CallbackUpdateWithId(long updateId, string id, long userId, string? data) =>
        JsonSerializer.Serialize(new { update_id = updateId, callback_query = new { id, from = new { id = userId }, data } });

    private Task<HttpStatusCode> RunAsync(string body, string secret = Secret, Action<AlfredOptions>? mutate = null) =>
        RunAsync(CreateFunction(mutate), body, secret);

    private static async Task<HttpStatusCode> RunAsync(TelegramWebhookFunction function, string body, string secret = Secret)
    {
        var response = await function.RunAsync(new FakeHttpRequestData(body), secret);
        return response.StatusCode;
    }

    // ---- Request plumbing ----

    [Fact]
    public async Task WrongSecret_IsRejectedWith401()
    {
        var status = await RunAsync(MessageUpdate(SchoolChatId, UserId, "hi"), secret: "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("{}")]
    [InlineData("""{"message":{"chat":{"id":1}}}""")] // no text
    [InlineData("""{"message":{"chat":{"id":1},"from":{"id":2},"text":"   "}}""")] // blank text
    public async Task UnusableUpdates_AreAcknowledgedWith200(string body)
    {
        var status = await RunAsync(body);

        Assert.Equal(HttpStatusCode.OK, status);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    // ---- Update dedup (Telegram re-deliveries) ----

    [Fact]
    public async Task FreshUpdate_IsClaimedOnceAndProcessedNormally()
    {
        var status = await RunAsync(MessageUpdateWithId(777001, SchoolChatId, UserId, "hi"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _state.Received(1).TryClaimUpdateAsync(777001);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Fact]
    public async Task DuplicateMessageDelivery_IsDroppedBeforeAnyProcessing()
    {
        _state.TryClaimUpdateAsync(777001).Returns(false);

        var status = await RunAsync(MessageUpdateWithId(777001, PersonalChatId, UserId, "any bills due?"));

        // Telegram still gets its 200 (or it would retry forever), but nothing ran
        Assert.Equal(HttpStatusCode.OK, status);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public async Task DuplicateCommandDelivery_NeverReachesTheCommandHandlers()
    {
        _state.TryClaimUpdateAsync(777002).Returns(false);

        await RunAsync(MessageUpdateWithId(777002, PersonalChatId, UserId, "/ai-news"));

        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveNewsRequestAsync(default!);
    }

    [Fact]
    public async Task DuplicateCallbackDelivery_IsDroppedBeforeTheButtonAction()
    {
        _state.TryClaimUpdateAsync(777003).Returns(false);

        var status = await RunAsync(CallbackUpdateWithId(777003, "cb1", UserId, "mu:m1"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _gmail.DidNotReceiveWithAnyArgs().MarkAsUnreadAsync(default!);
        await _notifications.DidNotReceiveWithAnyArgs().AnswerCallbackAsync(default!, default);
    }

    [Theory]
    [InlineData("""{"message":{"chat":{"id":555},"from":{"id":42},"text":"hi"}}""")] // no update_id at all
    [InlineData("""{"update_id":0,"message":{"chat":{"id":555},"from":{"id":42},"text":"hi"}}""")] // sentinel zero
    public async Task UpdateWithoutAUsableId_SkipsTheClaimAndStillProcesses(string body)
    {
        await RunAsync(body);

        await _state.DidNotReceiveWithAnyArgs().TryClaimUpdateAsync(default);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Fact]
    public async Task ClaimStorageFailure_FailsOpen_TheMessageIsStillAnswered()
    {
        // A rare double answer beats a dropped message
        _state.TryClaimUpdateAsync(Arg.Any<long>()).ThrowsAsync(new TimeoutException("tables down"));

        var status = await RunAsync(MessageUpdateWithId(777004, SchoolChatId, UserId, "hi"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    // ---- Authorization ----

    [Fact]
    public async Task UnknownUser_GetsRefusedWhenAllowlistIsSet()
    {
        var status = await RunAsync(
            MessageUpdate(SchoolChatId, 999, "hi"),
            mutate: o => o.AllowedTelegramUserIds = "42, 43");

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "Sorry, you're not authorized to use this bot.");
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task ListedUser_IsAllowedThrough()
    {
        await RunAsync(
            MessageUpdate(SchoolChatId, 43, "hi"),
            mutate: o => o.AllowedTelegramUserIds = "42, 43");

        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Fact]
    public async Task EmptyAllowlist_AllowsEveryone()
    {
        await RunAsync(MessageUpdate(SchoolChatId, 12345, "hi"));

        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    // ---- Q&A routing ----

    [Fact]
    public async Task SchoolChatQuestion_UsesTheSchoolOnlyPath()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "what's on tomorrow?"));

        await _summarizer.Received(1).AnswerQuestionAsync(
            "what's on tomorrow?", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
        await _state.Received(1).SaveChatTurnAsync(SchoolChatId, "what's on tomorrow?", "school answer");
    }

    [Fact]
    public async Task PersonalChatQuestion_UsesThePersonalPathWithTools()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "any bills due?"));

        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            "any bills due?",
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ReportedNewsEntity>>(), Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "personal answer");
    }

    [Fact]
    public async Task PersonalChatQuestion_LoadsAWeekOfReportedNewsIntoTheContext()
    {
        var recentNews = new List<ReportedNewsEntity> { new() { RowKey = "s1", Headline = "DORA lands" } };
        _state.GetReportedNewsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(recentNews);

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "what was that DORA story?"));

        var expected = DateTimeOffset.UtcNow.AddDays(-7);
        await _state.Received(1).GetReportedNewsSinceAsync(
            Arg.Is<DateTimeOffset>(since => (since - expected).Duration() < TimeSpan.FromMinutes(5)));
        // The loaded stories must reach the summarizer verbatim
        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            "what was that DORA story?",
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            recentNews, Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    [Fact]
    public async Task SchoolChatQuestion_NeverLoadsReportedNews()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "what's on tomorrow?"));

        await _state.DidNotReceiveWithAnyArgs().GetReportedNewsSinceAsync(default);
    }

    [Fact]
    public async Task PersonalChatQuestion_LoadsSavedFactsIntoTheContext()
    {
        var facts = new List<UserFactEntity> { new() { RowKey = "f1", Fact = "Matthew's apartment is A5 in Block A." } };
        _state.GetUserFactsAsync().Returns(facts);

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "which block am I in?"));

        // The saved facts must reach the summarizer verbatim
        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            "which block am I in?",
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ReportedNewsEntity>>(), facts, Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    [Fact]
    public async Task SchoolChatQuestion_NeverLoadsUserFacts()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "what's on tomorrow?"));

        await _state.DidNotReceive().GetUserFactsAsync();
    }

    [Fact]
    public async Task SavedChatTurn_IsStrippedOfHtmlAndCapped()
    {
        var longTail = new string('x', 800);
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .Returns($"<b>Bold</b> and <a href=\"u\">link</a> {longTail}");

        string? saved = null;
        _state.When(s => s.SaveChatTurnAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => saved = ci.ArgAt<string>(2));

        await RunAsync(MessageUpdate(SchoolChatId, UserId, "q"));

        Assert.NotNull(saved);
        Assert.StartsWith("Bold and link x", saved);
        Assert.DoesNotContain("<b>", saved);
        Assert.Equal(701, saved.Length); // 700 chars + ellipsis
        Assert.EndsWith("…", saved);
    }

    [Fact]
    public async Task HistorySaveFailure_DoesNotBreakTheReply()
    {
        _state.SaveChatTurnAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>())
            .ThrowsAsync(new TimeoutException("tables down"));

        var status = await RunAsync(MessageUpdate(SchoolChatId, UserId, "q"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Theory]
    [InlineData("/new")]
    [InlineData("/reset")]
    [InlineData("/NEW")]
    public async Task NewCommand_ClearsConversationMemory(string command)
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, command));

        await _state.Received(1).ClearChatTurnsAsync(SchoolChatId);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, Arg.Is<string>(m => m.Contains("Fresh start")));
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
    }

    // ---- Outer-catch apology (silence is the worst failure mode) ----

    [Fact]
    public async Task FailureAfterAnAuthorizedSenderIsKnown_SendsAnApologyCarryingTheDiagnosticSignature()
    {
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .ThrowsAsync(new InvalidOperationException("model down"));

        var status = await RunAsync(MessageUpdate(SchoolChatId, UserId, "what's on?"));

        Assert.Equal(HttpStatusCode.OK, status);
        // The signature makes production failures debuggable from the chat itself
        await _notifications.Received(1).SendMessageAsync(SchoolChatId,
            "Something went wrong on my end while handling that — try again in a moment. (InvalidOperationException: model down)");
    }

    [Fact]
    public async Task ApologySignature_WithHtmlCharactersInTheMessage_ArrivesEncoded()
    {
        // The apology goes out in HTML mode — a raw < > & in an exception message
        // would make the apology itself fail to send
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .ThrowsAsync(new InvalidOperationException("expected <b> tag & got > instead"));

        await RunAsync(MessageUpdate(SchoolChatId, UserId, "q"));

        await _notifications.Received(1).SendMessageAsync(SchoolChatId,
            Arg.Is<string>(m =>
                m.StartsWith("Something went wrong on my end while handling that — try again in a moment. (")
                && m.Contains("expected &lt;b&gt; tag &amp; got &gt; instead")
                && !m.Contains("<b>")));
    }

    [Fact]
    public async Task ApologySendFailingToo_IsSwallowed_TelegramStillGets200()
    {
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .ThrowsAsync(new InvalidOperationException("model down"));
        _notifications.SendMessageAsync(Arg.Any<long>(), Arg.Any<string>())
            .ThrowsAsync(new HttpRequestException("telegram down"));

        var status = await RunAsync(MessageUpdate(SchoolChatId, UserId, "q"));

        Assert.Equal(HttpStatusCode.OK, status); // never bounce the webhook into Telegram retries
    }

    [Fact]
    public async Task FailureOnTheCallbackPath_StaysSilent_NoChatWasIdentifiedForAReply()
    {
        // The callback handler's own error answer is the last resort there — when even
        // that throws, the outer catch must not message anyone
        _gmail.MarkAsUnreadAsync("m1").ThrowsAsync(new HttpRequestException("gmail down"));
        _notifications.AnswerCallbackAsync(Arg.Any<string>(), Arg.Any<string?>())
            .ThrowsAsync(new HttpRequestException("telegram down"));

        var status = await RunAsync(CallbackUpdate("cb1", UserId, "mu:m1"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public async Task FailureBeforeAuth_UnparseableBody_NeverApologizes()
    {
        var status = await RunAsync("{\"update_id\": \"not a number\"}"); // GetInt64 throws

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.DidNotReceiveWithAnyArgs().SendMessageAsync(default, default!);
    }

    [Fact]
    public void ErrorSignature_IsTypeNameColonMessage()
    {
        Assert.Equal("TimeoutException: tables down",
            TelegramWebhookFunction.ErrorSignature(new TimeoutException("tables down")));
    }

    [Fact]
    public void ErrorSignature_HtmlEncodesTheWholeSignature()
    {
        Assert.Equal("InvalidOperationException: &lt;b&gt; &amp; friends",
            TelegramWebhookFunction.ErrorSignature(new InvalidOperationException("<b> & friends")));
    }

    [Fact]
    public void ErrorSignature_CapsTheMessageAtTwoHundredChars()
    {
        var signature = TelegramWebhookFunction.ErrorSignature(new InvalidOperationException(new string('a', 250)));

        Assert.Equal("InvalidOperationException: " + new string('a', 200) + "…", signature);
    }

    [Fact]
    public void ErrorSignature_CapsBeforeEncoding_SoEntitiesNeverEatTheBudget()
    {
        // 250 raw '<' chars: capped to 200 FIRST, then each becomes a four-char entity —
        // if the cap ran after encoding instead, only 50 of them would survive
        var signature = TelegramWebhookFunction.ErrorSignature(new InvalidOperationException(new string('<', 250)));

        Assert.Equal(
            "InvalidOperationException: " + string.Concat(Enumerable.Repeat("&lt;", 200)) + "…",
            signature);
    }

    // ---- /backfill command ----

    [Fact]
    public async Task BackfillStatus_WithoutARunningSweep_SaysSo()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/backfill status"));

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "No backfill is running.");
    }

    [Fact]
    public async Task BackfillStatus_WithARunningSweep_ReportsProgress()
    {
        _state.GetBackfillStateAsync().Returns(new BackfillStateEntity
        {
            OldestDate = new DateTimeOffset(2026, 6, 20, 0, 0, 0, TimeSpan.Zero),
            ProcessedCount = 123
        });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/backfill status"));

        // Date formatting is culture-sensitive, so pin the stable parts only
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Backfill running") && m.Contains("123 emails filed") && m.Contains("2026")));
    }

    [Fact]
    public async Task BackfillCancel_ClearsTheMarker()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/backfill cancel"));

        await _state.Received(1).ClearBackfillStateAsync();
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("cancelled")));
    }

    [Theory]
    [InlineData("/backfill abc")]
    [InlineData("/backfill 0")]
    [InlineData("/backfill 366")]
    [InlineData("/backfill -5")]
    public async Task BackfillWithBadArgument_ShowsUsage(string command)
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, command));

        await _state.DidNotReceiveWithAnyArgs().SaveBackfillStateAsync(default!);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.StartsWith("Usage:")));
    }

    [Fact]
    public async Task BackfillWithDays_StartsAWindowThatFarBack()
    {
        BackfillStateEntity? saved = null;
        _state.When(s => s.SaveBackfillStateAsync(Arg.Any<BackfillStateEntity>()))
            .Do(ci => saved = ci.Arg<BackfillStateEntity>());

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/backfill 30"));

        Assert.NotNull(saved);
        var expectedOldest = DateTimeOffset.UtcNow.AddDays(-30);
        Assert.True(Math.Abs((saved.OldestDate - expectedOldest).TotalMinutes) < 5,
            $"OldestDate {saved.OldestDate} should be ~30 days ago");
        Assert.Equal(0, saved.ProcessedCount);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("<b>30 days</b>")));
    }

    [Fact]
    public async Task BackfillReRequest_KeepsCreditForWorkAlreadyDone()
    {
        _state.GetBackfillStateAsync().Returns(new BackfillStateEntity { ProcessedCount = 55 });

        BackfillStateEntity? saved = null;
        _state.When(s => s.SaveBackfillStateAsync(Arg.Any<BackfillStateEntity>()))
            .Do(ci => saved = ci.Arg<BackfillStateEntity>());

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/backfill"));

        Assert.NotNull(saved);
        Assert.Equal(55, saved.ProcessedCount);
        // Default window is 60 days
        var expectedOldest = DateTimeOffset.UtcNow.AddDays(-60);
        Assert.True(Math.Abs((saved.OldestDate - expectedOldest).TotalMinutes) < 5);
    }

    [Fact]
    public async Task BackfillFromTheSchoolChat_IsTreatedAsAnOrdinaryQuestion()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/backfill 30"));

        await _state.DidNotReceiveWithAnyArgs().SaveBackfillStateAsync(default!);
        await _summarizer.Received(1).AnswerQuestionAsync(
            "/backfill 30", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
    }

    // ---- /school-rescan command ----

    private static readonly TimeZoneInfo MaltaTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Malta");

    private static DateTime TodayMalta() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;

    private static Event AllDaySchoolEvent(string id, string summary, string date = "2100-05-10") =>
        new() { Id = id, Summary = summary, Start = new EventDateTime { Date = date } };

    private void SetUpSchoolEvents(params Event[] events) =>
        _calendar.GetSchoolEventsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(events.ToList());

    [Theory]
    [InlineData("/school-rescan status")]
    [InlineData("/school_rescan status")]
    [InlineData("/School-Rescan STATUS")]
    [InlineData("/school_rescan@AlfredBot status")]
    public async Task SchoolRescanStatus_WithoutARunningSweep_SaysSo(string command)
    {
        _state.GetSchoolRescanStateAsync().Returns((SchoolRescanStateEntity?)null);

        await RunAsync(MessageUpdate(PersonalChatId, UserId, command));

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "No school rescan is running.");
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
    }

    [Fact]
    public async Task SchoolRescanStatus_WithARunningSweep_ReportsProgress()
    {
        _state.GetSchoolRescanStateAsync().Returns(new SchoolRescanStateEntity
        {
            WindowStart = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.FromHours(2)),
            ProcessedCount = 12
        });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan status"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("School rescan running") && m.Contains("12 school emails")));
    }

    [Theory]
    [InlineData("/school-rescan cancel")]
    [InlineData("/school_rescan stop")]
    [InlineData("/school-rescan CANCEL")]
    public async Task SchoolRescanCancel_ClearsTheMarkerWithoutTouchingTheCalendar(string command)
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, command));

        await _state.Received(1).ClearSchoolRescanStateAsync();
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.StartsWith("School rescan cancelled")));
        await _calendar.DidNotReceiveWithAnyArgs().GetSchoolEventsAsync(default, default);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
    }

    [Theory]
    [InlineData("/school-rescan now")]
    [InlineData("/school-rescan 30")]
    [InlineData("/school-rescan confirm please")]
    public async Task SchoolRescanWithUnknownArgument_ShowsUsage(string command)
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, command));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.StartsWith("Usage: /school-rescan")));
        await _calendar.DidNotReceiveWithAnyArgs().GetSchoolEventsAsync(default, default);
        await _calendar.DidNotReceiveWithAnyArgs().DeleteSchoolEventAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
    }

    [Fact]
    public async Task SchoolRescan_ListsUpcomingEventsFromStartOfTodayInMalta()
    {
        SetUpSchoolEvents();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan"));

        var call = _calendar.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(ICalendarService.GetSchoolEventsAsync));
        var from = (DateTimeOffset)call.GetArguments()[0]!;
        var to = (DateTimeOffset)call.GetArguments()[1]!;
        var today = TodayMalta();
        Assert.Equal(today, from.DateTime);                // midnight, Malta wall clock
        Assert.Equal(MaltaTz.GetUtcOffset(today), from.Offset);
        Assert.Equal(from.AddMonths(13), to);
    }

    // The year group the rescan plans for: next year's during July/August, else today's
    private static DateTime PlanningDate() => SchoolProfile.PlanningDate(TodayMalta());

    private static string HashFor(string title, DateTime date) =>
        GoogleCalendarService.ComputeHash($"{title}_{date:yyyy-MM-dd}");

    // Marks an event as Alfred-created: the CalendarEvents mapping for its title/date points at its id
    private void MapAsAlfreds(string eventId, string title, DateTime date) =>
        _state.GetCalendarEventMappingAsync(HashFor(title, date))
            .Returns(new CalendarEventEntity { RowKey = HashFor(title, date), GoogleEventId = eventId, Title = title });

    private string? _lastRescanReply;

    private void CaptureReply() =>
        _notifications.When(n => n.SendMessageAsync(PersonalChatId, Arg.Any<string>())).Do(ci => _lastRescanReply = ci.ArgAt<string>(1));

    // A mix of candidates and non-candidates: only the first two are Alfred's other-year events
    private (int Year, int Other) SetUpMixedSchoolCalendar()
    {
        var year = SchoolProfile.YearGroup(PlanningDate());
        var other = year + 1;
        SetUpSchoolEvents(
            AllDaySchoolEvent("stale-allday", $"Outing: Zoo Year {other}", "2100-05-10"),
            new Event
            {
                Id = "stale-timed",
                Summary = $"Year {other} Bake & Sell",
                // 23:30 UTC is already the next day in Malta
                Start = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(2100, 5, 11, 23, 30, 0, TimeSpan.Zero) }
            },
            AllDaySchoolEvent("joint", $"Years {year} & {other} Sports Day"),
            AllDaySchoolEvent("open-ended", $"Swimming (Year {year - 1} onwards)"),
            AllDaySchoolEvent("whole-school", "Field Day"),
            AllDaySchoolEvent("hers", $"Year {year} Mass"),
            new Event { Id = "untitled", Summary = null, Start = new EventDateTime { Date = "2100-05-10" } },
            // Hand-added by Matthew: no mapping at all
            AllDaySchoolEvent("hand-added", $"Year {other} Piano Recital", "2100-05-20"),
            // Same title/date as an Alfred mapping, but the mapping points at a different event
            AllDaySchoolEvent("lookalike", $"Year {other} Choir", "2100-05-21"),
            // No start at all: can't be dated, so can't be proven Alfred's
            new Event { Id = "no-start", Summary = $"Year {other} Disco" });

        MapAsAlfreds("stale-allday", $"Outing: Zoo Year {other}", new DateTime(2100, 5, 10));
        MapAsAlfreds("stale-timed", $"Year {other} Bake & Sell", new DateTime(2100, 5, 12));
        MapAsAlfreds("someone-else", $"Year {other} Choir", new DateTime(2100, 5, 21));
        // Mappings exist for the non-candidates too, so only the title filter can exclude them
        MapAsAlfreds("joint", $"Years {year} & {other} Sports Day", new DateTime(2100, 5, 10));
        MapAsAlfreds("open-ended", $"Swimming (Year {year - 1} onwards)", new DateTime(2100, 5, 10));
        MapAsAlfreds("hers", $"Year {year} Mass", new DateTime(2100, 5, 10));
        return (year, other);
    }

    [Fact]
    public async Task SchoolRescanPreview_ListsAlfredsOtherYearEventsWithoutDeletingOrStartingAnything()
    {
        var (_, other) = SetUpMixedSchoolCalendar();
        CaptureReply();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan"));

        // A preview changes nothing
        await _calendar.DidNotReceiveWithAnyArgs().DeleteSchoolEventAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().DeleteCalendarEventMappingAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);

        var reply = _lastRescanReply;
        Assert.NotNull(reply);
        Assert.Contains($"These 2 upcoming school event(s) Alfred added aren't for {SchoolProfile.YearAndClass(PlanningDate())} and would be removed", reply);
        Assert.Contains($"• {new DateTime(2100, 5, 10):ddd d MMM}: Outing: Zoo Year {other}", reply);
        // Timed events are dated in Malta time, and titles are HTML-escaped for Telegram
        Assert.Contains($"• {new DateTime(2100, 5, 12):ddd d MMM}: Year {other} Bake &amp; Sell", reply);
        Assert.DoesNotContain("Piano Recital", reply);
        Assert.DoesNotContain("Choir", reply);
        Assert.DoesNotContain("Disco", reply);
        Assert.DoesNotContain("Sports Day", reply);
        Assert.DoesNotContain("Swimming", reply);
        Assert.Contains($"since {SchoolProfile.SchoolYearStart(TodayMalta()):d MMM yyyy}", reply);
        Assert.Contains("/school-rescan confirm", reply);
    }

    [Fact]
    public async Task SchoolRescanPreview_WithNothingToClear_SaysSoAndAsksForConfirmation()
    {
        SetUpSchoolEvents(AllDaySchoolEvent("whole-school", "Field Day"));

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan"));

        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.StartsWith("No upcoming school events from Alfred are specific to other year groups — "
                + $"nothing to clear for {SchoolProfile.YearAndClass(PlanningDate())}")
            && m.Contains("/school-rescan confirm")));
    }

    [Fact]
    public async Task SchoolRescanConfirm_DeletesOnlyAlfredCreatedOtherYearEventsAndTheirMappings()
    {
        var (_, other) = SetUpMixedSchoolCalendar();
        CaptureReply();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan confirm"));

        await _calendar.Received(1).DeleteSchoolEventAsync("stale-allday");
        await _calendar.Received(1).DeleteSchoolEventAsync("stale-timed");
        await _calendar.Received(2).DeleteSchoolEventAsync(Arg.Any<string>());
        // Each deleted event's mapping goes too, so a re-read can recreate it if it is hers after all
        await _state.Received(1).DeleteCalendarEventMappingAsync(HashFor($"Outing: Zoo Year {other}", new DateTime(2100, 5, 10)));
        await _state.Received(1).DeleteCalendarEventMappingAsync(HashFor($"Year {other} Bake & Sell", new DateTime(2100, 5, 12)));
        await _state.Received(2).DeleteCalendarEventMappingAsync(Arg.Any<string>());

        var reply = _lastRescanReply;
        Assert.NotNull(reply);
        Assert.Contains($"Removed 2 upcoming school event(s) not for {SchoolProfile.YearAndClass(PlanningDate())}", reply);
        Assert.Contains($"• {new DateTime(2100, 5, 12):ddd d MMM}: Year {other} Bake &amp; Sell", reply);
        Assert.DoesNotContain("Couldn't remove", reply);
        await _state.ReceivedWithAnyArgs(1).SaveSchoolRescanStateAsync(default!);
    }

    [Fact]
    public async Task SchoolRescanConfirm_TimedEventMappedUnderItsUtcDate_IsNotProvenAlfreds()
    {
        var other = SchoolProfile.YearGroup(PlanningDate()) + 1;
        SetUpSchoolEvents(new Event
        {
            Id = "timed",
            Summary = $"Year {other} Concert",
            Start = new EventDateTime { DateTimeDateTimeOffset = new DateTimeOffset(2100, 5, 11, 23, 30, 0, TimeSpan.Zero) }
        });
        // Alfred keys mappings on the Malta date (12 May); a mapping under the UTC date isn't this event's
        MapAsAlfreds("timed", $"Year {other} Concert", new DateTime(2100, 5, 11));

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan confirm"));

        await _calendar.DidNotReceiveWithAnyArgs().DeleteSchoolEventAsync(default!);
    }

    [Theory]
    [InlineData("/school_rescan confirm")]
    [InlineData("/school-rescan CONFIRM")]
    [InlineData("/school-rescan@AlfredBot confirm")]
    public async Task SchoolRescanConfirm_StartsAFreshSweepFromTheStartOfTheSchoolYear(string command)
    {
        SetUpSchoolEvents();
        SchoolRescanStateEntity? saved = null;
        _state.When(s => s.SaveSchoolRescanStateAsync(Arg.Any<SchoolRescanStateEntity>()))
            .Do(ci => saved = ci.Arg<SchoolRescanStateEntity>());

        await RunAsync(MessageUpdate(PersonalChatId, UserId, command));

        Assert.NotNull(saved);
        var schoolYearStart = SchoolProfile.SchoolYearStart(TodayMalta());
        Assert.Equal(9, schoolYearStart.Month);
        Assert.Equal(1, schoolYearStart.Day);
        Assert.Equal(new DateTimeOffset(schoolYearStart, MaltaTz.GetUtcOffset(schoolYearStart)), saved.WindowStart);
        Assert.Null(saved.LastMessageId);  // from the beginning, even if a sweep was already part-way through
        Assert.Equal(0, saved.ProcessedCount);
        Assert.Null(saved.AddedEvents);
        Assert.True(Math.Abs((saved.RequestedAt - DateTimeOffset.UtcNow).TotalMinutes) < 5);
    }

    [Fact]
    public async Task SchoolRescanConfirm_WithNothingToClear_SaysSoAndStillStartsTheSweep()
    {
        SetUpSchoolEvents(AllDaySchoolEvent("whole-school", "Field Day"));

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan confirm"));

        await _calendar.DidNotReceiveWithAnyArgs().DeleteSchoolEventAsync(default!);
        await _state.ReceivedWithAnyArgs(1).SaveSchoolRescanStateAsync(default!);
        var schoolYearStart = SchoolProfile.SchoolYearStart(TodayMalta());
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m =>
            m.StartsWith($"Nothing to clear for {SchoolProfile.YearAndClass(PlanningDate())}")
            && m.Contains($"since {schoolYearStart:d MMM yyyy}")));
    }

    [Fact]
    public async Task SchoolRescanConfirm_ReportsEventsItCouldNotDeleteAndKeepsTheirMappings()
    {
        var other = SchoolProfile.YearGroup(PlanningDate()) + 1;
        SetUpSchoolEvents(
            AllDaySchoolEvent("ok", $"Year {other} Outing", "2100-05-10"),
            AllDaySchoolEvent("stuck", $"Year {other} Concert", "2100-06-01"));
        MapAsAlfreds("ok", $"Year {other} Outing", new DateTime(2100, 5, 10));
        MapAsAlfreds("stuck", $"Year {other} Concert", new DateTime(2100, 6, 1));
        _calendar.DeleteSchoolEventAsync("stuck").ThrowsAsync(new InvalidOperationException("403"));
        CaptureReply();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan confirm"));

        var reply = _lastRescanReply;
        Assert.NotNull(reply);
        Assert.Contains("Removed 1 upcoming school event(s)", reply);
        Assert.Contains($"Couldn't remove 1:\n• {new DateTime(2100, 6, 1):ddd d MMM}: Year {other} Concert", reply);
        await _state.Received(1).DeleteCalendarEventMappingAsync(HashFor($"Year {other} Outing", new DateTime(2100, 5, 10)));
        // The event is still on the calendar, so its mapping must stay
        await _state.DidNotReceive().DeleteCalendarEventMappingAsync(HashFor($"Year {other} Concert", new DateTime(2100, 6, 1)));
        // A partial clean-up still starts the re-read
        await _state.ReceivedWithAnyArgs(1).SaveSchoolRescanStateAsync(default!);
    }

    [Fact]
    public async Task SchoolRescanConfirm_CalendarListingFailure_DoesNotStartTheSweep()
    {
        _calendar.GetSchoolEventsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>())
            .ThrowsAsync(new HttpRequestException("calendar 500"));

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescan confirm"));

        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _calendar.DidNotReceiveWithAnyArgs().DeleteSchoolEventAsync(default!);
    }

    [Fact]
    public async Task SchoolRescanFromTheSchoolChat_IsTreatedAsAnOrdinaryQuestion()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/school-rescan"));

        await _calendar.DidNotReceiveWithAnyArgs().GetSchoolEventsAsync(default, default);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _summarizer.Received(1).AnswerQuestionAsync(
            "/school-rescan", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
    }

    [Fact]
    public async Task SchoolRescanLookalikeCommand_IsNotTheRescan()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/school-rescanner"));

        await _calendar.DidNotReceiveWithAnyArgs().GetSchoolEventsAsync(default, default);
        await _state.DidNotReceiveWithAnyArgs().SaveSchoolRescanStateAsync(default!);
        await _state.DidNotReceive().ClearSchoolRescanStateAsync();
    }

    // ---- /news command ----

    private AiNewsDigest SetUpNewsResult(string message = "🗞 One story tonight.")
    {
        var digest = new AiNewsDigest
        {
            TelegramMessage = message,
            Items = [new AiNewsItem { Headline = "DORA lands", Url = "https://dora.dev/2026" }]
        };
        _newsResearch.ResearchDailyNewsAsync(
                Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<NewsCandidateEntity>>(), Arg.Any<string?>())
            .Returns(digest);
        return digest;
    }

    [Fact]
    public async Task News_Bare_MarksTheRunInFlight_ResearchesWithoutATopic_SendsWithButtons_ThenClearsTheMarker()
    {
        var digest = SetUpNewsResult();

        NewsRequestStateEntity? marker = null;
        _state.When(s => s.SaveNewsRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => marker = ci.Arg<NewsRequestStateEntity>());

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        // The in-flight marker dedups Telegram's re-deliveries while research runs
        Assert.NotNull(marker);
        Assert.Null(marker.Topic);
        Assert.True((DateTimeOffset.UtcNow - marker.RequestedAt).Duration() < TimeSpan.FromMinutes(1));

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("sweeping the AI news")));
        await _newsResearch.Received(1).ResearchDailyNewsAsync(
            Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<NewsCandidateEntity>>(), null);

        // The digest goes out with the standard 👍/👎 feedback buttons and is recorded
        await _notifications.Received(1).SendPersonalAlertAsync(
            "🗞 One story tonight.",
            Arg.Is<IReadOnlyList<NotificationButton>?>(b =>
                b != null && b.Count == 2 && b[0].CallbackData.StartsWith("nf:+:")));
        await _state.Received(1).SaveReportedNewsAsync(digest.Items);
        await _state.Received(1).ClearNewsRequestAsync();
        // A command is not a question — the Q&A path must stay untouched
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    [Fact]
    public async Task News_WithTopic_RunsATargetedSweep()
    {
        SetUpNewsResult();

        NewsRequestStateEntity? marker = null;
        _state.When(s => s.SaveNewsRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => marker = ci.Arg<NewsRequestStateEntity>());

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news EU AI Act"));

        Assert.NotNull(marker);
        Assert.Equal("EU AI Act", marker.Topic);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("targeted sweep") && m.Contains("<b>EU AI Act</b>")));
        await _newsResearch.Received(1).ResearchDailyNewsAsync(
            Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<NewsCandidateEntity>>(), "EU AI Act");
    }

    [Fact]
    public async Task News_TopicWithHtmlCharacters_IsEscapedInTheAck()
    {
        SetUpNewsResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news <agents & tools>"));

        // Raw user text goes into an HTML-mode message — it must arrive escaped
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("&lt;agents &amp; tools&gt;") && !m.Contains("<agents")));
    }

    [Fact]
    public async Task News_WhileARunIsInFlight_SaysStillWorkingInsteadOfResearchingAgain()
    {
        // A true Telegram redelivery is already dropped upstream by the update_id claim,
        // so reaching here means Matthew asked again mid-run — he gets an answer with the
        // elapsed time, not silence
        _newsMarker = new NewsRequestStateEntity
        {
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId,
            Arg.Is<string>(m => m.Contains("Still working on the previous sweep") && m.Contains("5 min ago")));
        // No second research run, no new marker — and the in-flight run's own finally
        // must not be preempted by clearing its marker here
        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveNewsRequestAsync(default!);
        await _state.DidNotReceive().ClearNewsRequestAsync();
    }

    [Fact]
    public async Task News_MarkerSecondsOld_ReportsAtLeastOneMinute()
    {
        // "started about 0 min ago" would read like a bug — the floor is one minute
        _newsMarker = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow };

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("about 1 min ago")));
    }

    [Fact]
    public async Task News_ResearchCutOff_TellsMatthewAndStillClearsTheMarker()
    {
        _newsResearch.ResearchDailyNewsAsync(
                Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<NewsCandidateEntity>>(), Arg.Any<string?>())
            .Returns(new AiNewsDigest { Incomplete = true });

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        Assert.Equal(HttpStatusCode.OK, status);
        // Told apart from a quiet day: a cut-off run apologizes instead of "nothing new"
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("ran long") && m.Contains("cut it off")));
        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Nothing new")));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveReportedNewsAsync(default!);
        // The finally still cleans up its own marker so the next /news isn't locked out
        await _state.Received(1).ClearNewsRequestAsync();
    }

    [Fact]
    public async Task News_StaleMarkerFromACrashedRun_IsIgnoredAndTheSweepProceeds()
    {
        _newsMarker = new NewsRequestStateEntity
        {
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };
        SetUpNewsResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        await _newsResearch.Received(1).ResearchDailyNewsAsync(
            Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<NewsCandidateEntity>>(), null);
    }

    [Theory]
    [InlineData("/ai-news@AlfredBot", null)]              // bot-mention form
    [InlineData("/ai-news@AlfredBot EU AI Act", "EU AI Act")]
    [InlineData("/ai_news", null)]                        // underscore form (Telegram's command menu)
    [InlineData("/ai_news@AlfredBot EU AI Act", "EU AI Act")]
    [InlineData("/AI-NEWS", null)]                        // case-insensitive
    public async Task News_UnderscoreMentionAndCaseVariants_AllTriggerTheCommand(string text, string? expectedTopic)
    {
        SetUpNewsResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _newsResearch.Received(1).ResearchDailyNewsAsync(
            Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<NewsCandidateEntity>>(), expectedTopic);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    [Fact]
    public async Task News_MarkerReplacedByASuccessorRun_IsLeftForTheSuccessorToClear()
    {
        // This run outlives the 10-minute timeout; a successor takes over and writes its
        // own marker while the research is still in flight
        var successor = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow.AddMinutes(5), Topic = "successor" };
        var digest = new AiNewsDigest
        {
            TelegramMessage = "🗞 One story tonight.",
            Items = [new AiNewsItem { Headline = "H", Url = "https://u" }]
        };
        _newsResearch.ResearchDailyNewsAsync(
                Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<NewsCandidateEntity>>(), Arg.Any<string?>())
            .Returns(ci =>
            {
                _newsMarker = successor;
                return digest;
            });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        // The finally must recognize the marker is no longer its own and leave it alone
        await _state.DidNotReceive().ClearNewsRequestAsync();
        Assert.Same(successor, _newsMarker);
        // The run itself still completed normally
        await _notifications.Received(1).SendPersonalAlertAsync(
            "🗞 One story tonight.", Arg.Any<IReadOnlyList<NotificationButton>?>());
    }

    [Fact]
    public async Task News_ClearFailingInTheFinally_IsAWarningNotAnError()
    {
        SetUpNewsResult();
        _state.ClearNewsRequestAsync().ThrowsAsync(new TimeoutException("tables down"));

        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<TelegramWebhookFunction>>();
        var function = new TelegramWebhookFunction(
            _state, _calendar, _summarizer, _notifications, _gmail, _newsResearch, _etfResearch, _cost,
            Options(o =>
            {
                o.TelegramWebhookSecret = Secret;
                o.AiNewsEnabled = true;
                o.PersonalTelegramChatId = PersonalChatId.ToString();
            }),
            logger);

        var status = await RunAsync(function, MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        Assert.Equal(HttpStatusCode.OK, status);
        // The digest went out untouched by the cleanup failure
        await _notifications.Received(1).SendPersonalAlertAsync(
            "🗞 One story tonight.", Arg.Any<IReadOnlyList<NotificationButton>?>());
        // ...and the failure never bubbled to the outer error handler
        Assert.DoesNotContain(logger.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == "Log"
            && Equals(c.GetArguments()[0], Microsoft.Extensions.Logging.LogLevel.Error));
    }

    [Fact]
    public async Task News_MarkerReadFailingInTheFinally_DoesNotSurfaceEither()
    {
        SetUpNewsResult();
        // First read is the in-flight check; the second (in the finally) blows up
        _state.GetNewsRequestAsync().Returns(
            _ => _newsMarker,
            _ => throw new TimeoutException("tables down"));

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendPersonalAlertAsync(
            "🗞 One story tonight.", Arg.Any<IReadOnlyList<NotificationButton>?>());
        // Without the ownership check completing, the marker must be left alone
        await _state.DidNotReceive().ClearNewsRequestAsync();
    }

    [Fact]
    public async Task News_QuietResult_StillAnswers_UnlikeTheEveningTimer()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Nothing new worth your time")));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveReportedNewsAsync(default!);
        await _state.Received(1).ClearNewsRequestAsync();
    }

    [Fact]
    public async Task News_QuietTopicResult_NamesTheTopic()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news DORA"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Nothing substantial on") && m.Contains("DORA")));
    }

    [Fact]
    public async Task News_ResearchFailure_ApologizesAndStillClearsTheMarker()
    {
        _newsResearch.ResearchDailyNewsAsync(
                Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
                Arg.Any<List<NewsCandidateEntity>>(), Arg.Any<string?>())
            .ThrowsAsync(new InvalidOperationException("search exploded"));

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("hit a snag")));
        // The finally must clear the marker, or /news would be dead for ten minutes
        await _state.Received(1).ClearNewsRequestAsync();
    }

    [Theory]
    [InlineData("/ai-news")]
    [InlineData("/news")] // the old name gets no redirect in the school chat either
    public async Task News_FromTheSchoolChat_IsTreatedAsAnOrdinaryQuestion(string text)
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, text));

        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        await _summarizer.Received(1).AnswerQuestionAsync(
            text, Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
    }

    [Theory]
    [InlineData("/newsletter about what?")] // old-name prefix word
    [InlineData("/ai-newsy question")]      // new-name prefix word
    public async Task NewsPrefixedWords_AreNotTheNewsCommand(string text)
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        // No redirect notice either — it goes straight to Q&A
        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("command moved")));
        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            text,
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ReportedNewsEntity>>(), Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    [Theory]
    [InlineData("/news")]
    [InlineData("/news EU AI Act")]
    [InlineData("/news@AlfredBot")]
    public async Task News_OldName_GetsARedirectNoticeInsteadOfResearch(string text)
    {
        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, "That command moved — it's /ai-news now.");
        // The redirect is a dead end: no research, no marker, no Q&A
        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveNewsRequestAsync(default!);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    // ---- /etf command ----

    private EtfReport SetUpEtfResult(string? message = "📈 Week of 10-14 Aug")
    {
        var report = new EtfReport
        {
            TelegramMessage = message,
            Items = [new EtfPerformance { Symbol = "VWCE", Quote = "€128.42", WeekChangePercent = -1.4 }]
        };
        _etfResearch.ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), Arg.Any<bool>())
            .Returns(report);
        return report;
    }

    private void TrackEtfs(params string[] symbols) =>
        _state.GetEtfHoldingsAsync().Returns(symbols.Select(s => EtfHolding(s)).ToList());

    [Fact]
    public async Task Etf_Bare_MarksTheRunInFlight_ResearchesOnDemand_SendsAndSavesSnapshots_ThenClearsTheMarker()
    {
        TrackEtfs("VWCE");
        var report = SetUpEtfResult();

        NewsRequestStateEntity? marker = null;
        _state.When(s => s.SaveEtfRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => marker = ci.Arg<NewsRequestStateEntity>());

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(marker);
        Assert.True((DateTimeOffset.UtcNow - marker.RequestedAt).Duration() < TimeSpan.FromMinutes(1));

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("On it")));
        // A chat request is an on-demand run, which shifts the window framing in the prompt
        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Count == 1 && h[0].Symbol == "VWCE"), true);
        await _notifications.Received(1).SendPersonalAlertAsync("📈 Week of 10-14 Aug");
        await _state.Received(1).SaveEtfSnapshotsAsync(report.Items);
        await _state.Received(1).ClearEtfRequestAsync();
        // A command is not a question — the Q&A path must stay untouched
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    [Fact]
    public async Task Etf_WithTickers_NarrowsTheRunToThoseFundsAndKeepsWhatIsAlreadyKnownAboutThem()
    {
        _state.GetEtfHoldingsAsync().Returns(new List<EtfHoldingEntity>
        {
            EtfHolding("VWCE", name: "Vanguard FTSE All-World", notes: "core holding", lastQuote: "€130.00"),
            EtfHolding("SXR8", name: "iShares Core S&P 500")
        });
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf VWCE, IWDA"));

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h =>
                h.Select(x => x.Symbol).SequenceEqual(new[] { "VWCE", "IWDA" })
                // the saved fund keeps its name, notes and last snapshot; the ad-hoc one is bare
                && h[0].Notes == "core holding" && h[0].LastQuote == "€130.00"
                && h[1].Name == null),
            true);
    }

    [Theory]
    [InlineData("/etf what happened to the S&P this week?")]
    [InlineData("/etf how is my portfolio doing?")]
    [InlineData("/etf tell me about the extraordinarily bad week")]
    [InlineData("/etf how are mine doing")]      // every token is ticker-shaped, but they're words
    [InlineData("/etf what about this week")]
    [InlineData("/etf and")]                     // nothing left once the connective is dropped
    [InlineData("/etf the S&P 500 one")]         // not a ticker list, connectives or not
    public async Task Etf_NonTickerArgument_GetsUsageGuidanceInsteadOfResearchingJunk(string text)
    {
        TrackEtfs("VWCE");

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("<b>/etf VWCE, IWDA</b>") && m.Contains("just ask me in plain words")));
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfRequestAsync(default!);
        await _state.DidNotReceive().GetEtfHoldingsAsync();
    }

    [Fact]
    public async Task Etf_NothingTracked_ExplainsHowToStartInsteadOfResearchingNothing()
    {
        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("not following any ETFs yet")));
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfRequestAsync(default!);
    }

    [Fact]
    public async Task Etf_ConfiguredTickersAlone_AreEnoughToRun()
    {
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"), mutate: o => o.EtfTickers = "VWCE IWDA");

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Select(x => x.Symbol).SequenceEqual(new[] { "VWCE", "IWDA" })), true);
    }

    [Fact]
    public async Task Etf_WhileARunIsInFlight_SaysStillPullingInsteadOfResearchingAgain()
    {
        TrackEtfs("VWCE");
        _etfMarker = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-4) };

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Still pulling the ETF numbers") && m.Contains("4 min ago")));
        // No second run, and the in-flight run's marker must survive for its own finally
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfRequestAsync(default!);
        await _state.DidNotReceive().ClearEtfRequestAsync();
    }

    [Fact]
    public async Task Etf_MarkerJustInsideTheSharedWindow_IsStillTreatedAsInFlight()
    {
        // The webhook and the timer must agree on what "in flight" means, or one path
        // researches over the other and the same chat gets two reports
        TrackEtfs("VWCE");
        _etfMarker = new NewsRequestStateEntity
        {
            RequestedAt = DateTimeOffset.UtcNow - EtfWeeklyReportFunction.ResearchInFlightWindow + TimeSpan.FromMinutes(1)
        };

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Still pulling the ETF numbers")));
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
    }

    [Fact]
    public async Task Etf_MarkerSecondsOld_ReportsAtLeastOneMinute()
    {
        TrackEtfs("VWCE");
        _etfMarker = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow };

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("about 1 min ago")));
    }

    [Fact]
    public async Task Etf_StaleMarkerFromACrashedRun_IsIgnoredAndTheRunProceeds()
    {
        TrackEtfs("VWCE");
        // Just past the shared window, so this follows the constant rather than a copy of it
        _etfMarker = new NewsRequestStateEntity
        {
            RequestedAt = DateTimeOffset.UtcNow - EtfWeeklyReportFunction.ResearchInFlightWindow - TimeSpan.FromMinutes(1)
        };
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), true);
        await _notifications.Received(1).SendPersonalAlertAsync("📈 Week of 10-14 Aug");
    }

    [Fact]
    public async Task Etf_NewsRunInFlight_DoesNotBlockTheEtfCommand()
    {
        // The two commands use separate marker rows — an /ai-news sweep must not lock out /etf
        TrackEtfs("VWCE");
        _newsMarker = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2) };
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), true);
        await _state.DidNotReceiveWithAnyArgs().SaveNewsRequestAsync(default!);
    }

    [Fact]
    public async Task Etf_ResearchCutOff_TellsMatthewAndStillClearsTheMarker()
    {
        TrackEtfs("VWCE");
        _etfResearch.ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), Arg.Any<bool>())
            .Returns(new EtfReport { Incomplete = true });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("ran long") && m.Contains("cut it off")));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfSnapshotsAsync(default!);
        await _state.Received(1).ClearEtfRequestAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Etf_ReportWithoutAMessage_ApologizesRatherThanSendingABlank(string? message)
    {
        TrackEtfs("VWCE");
        SetUpEtfResult(message);

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("couldn't get reliable numbers")));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
        await _state.Received(1).ClearEtfRequestAsync();
    }

    [Fact]
    public async Task Etf_ReportWithoutAnyFunds_ApologizesAndSavesNoSnapshots()
    {
        TrackEtfs("VWCE");
        var report = SetUpEtfResult();
        report.Items.Clear();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("couldn't get reliable numbers")));
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfSnapshotsAsync(default!);
        await _state.Received(1).ClearEtfRequestAsync();
    }

    [Fact]
    public async Task Etf_ResearchThrowing_ApologizesAndStillClearsTheMarker()
    {
        TrackEtfs("VWCE");
        _etfResearch.ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), Arg.Any<bool>())
            .ThrowsAsync(new InvalidOperationException("model down"));

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("hit a snag")));
        await _state.Received(1).ClearEtfRequestAsync();
        Assert.Null(_etfMarker);
    }

    [Fact]
    public async Task Etf_MarkerReplacedByASuccessorRun_IsLeftForTheSuccessorToClear()
    {
        TrackEtfs("VWCE");
        var successor = new NewsRequestStateEntity { RequestedAt = DateTimeOffset.UtcNow.AddMinutes(5) };
        var report = new EtfReport
        {
            TelegramMessage = "📈 Week of 10-14 Aug",
            Items = [new EtfPerformance { Symbol = "VWCE" }]
        };
        _etfResearch.ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), Arg.Any<bool>())
            .Returns(_ =>
            {
                _etfMarker = successor;
                return report;
            });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _state.DidNotReceive().ClearEtfRequestAsync();
        Assert.Same(successor, _etfMarker);
        await _notifications.Received(1).SendPersonalAlertAsync("📈 Week of 10-14 Aug");
    }

    [Fact]
    public async Task Etf_MoreFundsThanOneRunCovers_SaysSoInTheReportItSends()
    {
        TrackEtfs("VWCE", "IWDA", "SXR8");
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"), mutate: o => o.EtfMaxHoldings = 2);

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Count == 2), true);
        await _notifications.Received(1).SendPersonalAlertAsync(
            Arg.Is<string>(m => m.StartsWith("📈 Week of 10-14 Aug") && m.Contains("1 more fund is")));
    }

    [Theory]
    [InlineData("/etf ALL")]   // Allstate — also a question word, but alone it's the ticker he meant
    [InlineData("/etf SO")]
    public async Task Etf_LoneTickerThatIsAlsoAnOrdinaryWord_IsStillResearched(string text)
    {
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("just ask me in plain words")));
        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Count == 1), true);
    }

    [Theory]
    [InlineData("/etf VWCE and IWDA")]
    [InlineData("/etf VWCE & IWDA")]
    [InlineData("/etf VWCE plus IWDA")]
    [InlineData("/etf VWCE + IWDA")]
    public async Task Etf_TickersJoinedByAConnective_AreReadAsTheListTheyObviouslyAre(string text)
    {
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("just ask me in plain words")));
        // The connective is dropped, not researched as a fund
        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Select(x => x.Symbol).SequenceEqual(new[] { "VWCE", "IWDA" })),
            true);
    }

    [Fact]
    public async Task Etf_ConnectiveDoesNotRescueASentence()
    {
        // Dropping "and" must not turn a question into a ticker list
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf how are mine doing and what next"));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("just ask me in plain words")));
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
    }

    [Fact]
    public async Task Etf_RequestedTickers_KeepTheOrderHeTypedThemIn()
    {
        // The saved fund is substituted in place rather than promoted to the front
        _state.GetEtfHoldingsAsync().Returns(new List<EtfHoldingEntity>
        {
            EtfHolding("SXR8", name: "iShares Core S&P 500", notes: "US sleeve")
        });
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf VWCE, SXR8, IWDA"));

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h =>
                h.Select(x => x.Symbol).SequenceEqual(new[] { "VWCE", "SXR8", "IWDA" })
                && h[1].Notes == "US sleeve"),
            true);
    }

    [Fact]
    public async Task Etf_MoreTickersThanOneRunCovers_IsResearchedCappedWithTheOverflowNote()
    {
        // A long, well-formed list is a legitimate request: cap it and say so rather than
        // bouncing it back as usage guidance
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf VWCE IWDA SXR8 VUSA EUNL VUAA IUSQ VHYL VFEM"));

        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("just ask me in plain words")));
        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h =>
                h.Count == 8 && h[0].Symbol == "VWCE" && h[7].Symbol == "VHYL"),
            true);
        await _notifications.Received(1).SendPersonalAlertAsync(
            Arg.Is<string>(m => m.Contains("1 more fund is")));
    }

    [Fact]
    public async Task Etf_MarkerReadBackWithSubSecondDrift_IsStillRecognizedAsItsOwn()
    {
        // Table Storage need not preserve sub-millisecond ticks, so the marker read back in
        // the finally can differ slightly from the one written — an exact comparison would
        // leak it and answer "still pulling…" for the next ten minutes
        TrackEtfs("VWCE");
        SetUpEtfResult();
        _state.When(s => s.SaveEtfRequestAsync(Arg.Any<NewsRequestStateEntity>()))
            .Do(ci => _etfMarker = new NewsRequestStateEntity
            {
                RequestedAt = ci.Arg<NewsRequestStateEntity>().RequestedAt.AddMilliseconds(200)
            });

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"));

        await _state.Received(1).ClearEtfRequestAsync();
        Assert.Null(_etfMarker);
    }

    [Fact]
    public async Task Etf_MarkerCleanupFailing_DoesNotUndoADeliveredReport()
    {
        TrackEtfs("VWCE");
        SetUpEtfResult();
        _state.ClearEtfRequestAsync().ThrowsAsync(new TimeoutException("tables down"));

        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<TelegramWebhookFunction>>();
        var function = new TelegramWebhookFunction(
            _state, _calendar, _summarizer, _notifications, _gmail, _newsResearch, _etfResearch, _cost,
            Options(o =>
            {
                o.TelegramWebhookSecret = Secret;
                o.EtfReportEnabled = true;
                o.PersonalTelegramChatId = PersonalChatId.ToString();
            }),
            logger);

        var status = await RunAsync(function, MessageUpdate(PersonalChatId, UserId, "/etf"));

        Assert.Equal(HttpStatusCode.OK, status);
        // The report went out untouched by the cleanup failure...
        await _notifications.Received(1).SendPersonalAlertAsync("📈 Week of 10-14 Aug");
        await _notifications.DidNotReceive().SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("hit a snag")));
        // ...and the failure never bubbled to the outer error handler
        Assert.DoesNotContain(logger.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == "Log"
            && Equals(c.GetArguments()[0], Microsoft.Extensions.Logging.LogLevel.Error));
    }

    [Theory]
    [InlineData("/etfs")]
    [InlineData("/etf@AlfredBot")]
    [InlineData("/ETF")]
    [InlineData("/Etfs@AlfredBot")]
    public async Task Etf_CommandVariants_AllTriggerTheRun(string text)
    {
        TrackEtfs("VWCE");
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(Arg.Any<List<EtfHoldingEntity>>(), true);
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    [Theory]
    [InlineData("/etfsomething")]  // prefixed word, not the command
    [InlineData("what does /etf do?")]
    public async Task Etf_LookalikeText_IsTreatedAsAQuestion(string text)
    {
        TrackEtfs("VWCE");

        await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            text, Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    [Theory]
    [InlineData("/ai-news")]
    [InlineData("/ai_news")]
    [InlineData("/ai-news EU AI Act")]
    public async Task AiNews_WhenDisabled_RepliesSwitchedOff_WithoutResearchOrMarker(string text)
    {
        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text), mutate: o => o.AiNewsEnabled = false);

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "AI news is switched off.");
        await _newsResearch.DidNotReceiveWithAnyArgs().ResearchDailyNewsAsync(default!, default!, default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveNewsRequestAsync(default!);
    }

    [Fact]
    public async Task AiNews_WhenEnabled_ResearchesAndDoesNotReplySwitchedOff()
    {
        SetUpNewsResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/ai-news"), mutate: o => o.AiNewsEnabled = true);

        await _newsResearch.Received(1).ResearchDailyNewsAsync(
            Arg.Any<List<NewsRuleEntity>>(), Arg.Any<List<ReportedNewsEntity>>(),
            Arg.Any<List<NewsCandidateEntity>>(), null);
        await _notifications.DidNotReceive().SendMessageAsync(PersonalChatId, "AI news is switched off.");
    }

    [Theory]
    [InlineData("/etf")]
    [InlineData("/etfs")]
    [InlineData("/etf VWCE, IWDA")]
    public async Task Etf_WhenDisabled_RepliesSwitchedOff_WithoutResearchOrMarker(string text)
    {
        TrackEtfs("VWCE");

        var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text), mutate: o => o.EtfReportEnabled = false);

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "The ETF report is switched off.");
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _state.DidNotReceiveWithAnyArgs().SaveEtfRequestAsync(default!);
    }

    [Fact]
    public async Task Etf_WhenEnabled_ResearchesAndDoesNotReplySwitchedOff()
    {
        TrackEtfs("VWCE");
        SetUpEtfResult();

        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/etf"), mutate: o => o.EtfReportEnabled = true);

        await _etfResearch.Received(1).ResearchWeeklyPerformanceAsync(
            Arg.Is<List<EtfHoldingEntity>>(h => h.Count == 1), true);
        await _notifications.DidNotReceive().SendMessageAsync(PersonalChatId, "The ETF report is switched off.");
    }

    [Fact]
    public async Task Etf_InTheSchoolChat_IsNotACommand()
    {
        TrackEtfs("VWCE");

        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/etf"));

        // The ETF report is personal-chat only — the school chat gets the plain Q&A path
        await _etfResearch.DidNotReceiveWithAnyArgs().ResearchWeeklyPerformanceAsync(default!, default);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Theory]
    [InlineData(new[] { "VWCE" }, true)]
    [InlineData(new[] { "SXR8.DE", "0P0000KSPA" }, true)]
    [InlineData(new[] { "VWCE", "IWDA", "SXR8" }, true)]
    [InlineData(new string[0], false)]                            // nothing to research
    [InlineData(new[] { "how", "are", "mine", "doing" }, false)]  // ticker-shaped words, but a sentence
    [InlineData(new[] { "VWCE", "and", "IWDA" }, false)]          // one ordinary word poisons the list
    [InlineData(new[] { "extraordinarily" }, false)]              // too long for a ticker
    [InlineData(new[] { ".VWCE" }, false)]                        // tickers don't open with punctuation
    [InlineData(new[] { "doing?" }, false)]                       // punctuation is not ticker-shaped
    [InlineData(new[] { "VWCE", "doing?" }, false)]               // one wrong shape is enough
    public void LooksLikeSymbols_TellsATickerListFromASentence(string[] tokens, bool expected)
    {
        Assert.Equal(expected, TelegramWebhookFunction.LooksLikeSymbols(tokens.ToList()));
    }

    [Theory]
    [InlineData("ALL")]   // Allstate
    [InlineData("SO")]    // Southern Company
    [InlineData("IT")]    // Gartner
    [InlineData("how")]
    public void LooksLikeSymbols_ALoneToken_IsTakenAtFaceValueEvenIfItIsAnOrdinaryWord(string token)
    {
        // Real tickers collide with common words; with nothing else in the argument there
        // is no sentence to detect, so a single token is treated as the ticker he meant
        Assert.True(TelegramWebhookFunction.LooksLikeSymbols([token]));
    }

    [Fact]
    public void LooksLikeSymbols_LongButWellFormedList_IsAccepted()
    {
        // No count cap: the watchlist cap trims the excess and the report says so, which
        // beats answering a perfectly good ticker list with usage guidance
        var tokens = Enumerable.Range(1, 12).Select(i => $"ETF{i}").ToList();

        Assert.True(TelegramWebhookFunction.LooksLikeSymbols(tokens));
    }

    [Theory]
    [InlineData("VWCE", true)]
    [InlineData("sxr8.de", true)]
    [InlineData("0P0000KSPA", true)]
    [InlineData("BRK-B", true)]
    [InlineData("ETF_1", true)]            // underscores survive EtfKey, so they're ticker-shaped
    [InlineData("how", true)]              // shape only — the question-word rule lives elsewhere
    [InlineData("week", true)]
    [InlineData("extraordinarily", false)] // 15 chars — past the ticker length
    [InlineData("VW CE", false)]           // a space is not ticker-shaped
    [InlineData(".VWCE", false)]
    [InlineData("$$$", false)]
    [InlineData("", false)]
    public void HasTickerShape_ChecksTheShapeAndNothingElse(string token, bool expected)
    {
        Assert.Equal(expected, TelegramWebhookFunction.HasTickerShape(token));
    }

    // ---- /joke command ----

    [Fact]
    public async Task Joke_InTheSchoolChat_TellsAJokeAndSavesADeformattedTurn()
    {
        // Unlike the other commands, /joke works in both chats — the school chat included
        _summarizer.TellJokeAsync("", Arg.Any<List<string>>())
            .Returns("Why did the fish blush? It saw the <b>sea weed</b>.");

        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/joke"));

        await _notifications.Received(1).SendMessageAsync(
            SchoolChatId, "Why did the fish blush? It saw the <b>sea weed</b>.");
        // Saved into history (HTML stripped) so the next /joke knows not to repeat it
        await _state.Received(1).SaveChatTurnAsync(
            SchoolChatId, "/joke", "Why did the fish blush? It saw the sea weed.");
        // A command, not a question — the Q&A path must stay untouched
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task Joke_InThePersonalChat_AlsoWorks_WithoutThePersonalQAPath()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/joke"));

        await _summarizer.Received(1).TellJokeAsync("", Arg.Any<List<string>>());
        await _notifications.Received(1).SendMessageAsync(PersonalChatId, "a joke");
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
            default!, default!, default!, default!, default!, default!, default!, default!, default!);
    }

    [Fact]
    public async Task Joke_WithTopic_PassesTheTopicAndRecordsItInTheSavedQuestion()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/joke penguins in hats"));

        await _summarizer.Received(1).TellJokeAsync("penguins in hats", Arg.Any<List<string>>());
        await _state.Received(1).SaveChatTurnAsync(SchoolChatId, "/joke penguins in hats", "a joke");
    }

    [Theory]
    [InlineData("/joke@alfred_bot", "")]                // group-chat command-menu form
    [InlineData("/joke@alfred_bot penguins", "penguins")]
    [InlineData("/JOKE", "")]                           // case-insensitive
    [InlineData("  /joke  ", "")]                       // surrounding whitespace trimmed
    public async Task Joke_MentionCaseAndWhitespaceVariants_AllParse(string text, string expectedTopic)
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, text));

        await _summarizer.Received(1).TellJokeAsync(expectedTopic, Arg.Any<List<string>>());
        await _summarizer.DidNotReceiveWithAnyArgs().AnswerQuestionAsync(default!, default!, default!, default!);
    }

    [Fact]
    public async Task JokePrefixedWord_IsNotTheJokeCommand()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/jokes"));

        await _summarizer.DidNotReceiveWithAnyArgs().TellJokeAsync(default!, default!);
        await _summarizer.Received(1).AnswerQuestionAsync(
            "/jokes", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
    }

    [Fact]
    public async Task Joke_FeedsBackOnlyEarlierJokeAnswers_AsTheDoNotRepeatList()
    {
        _state.GetRecentChatTurnsAsync(SchoolChatId, Arg.Any<DateTimeOffset>(), Arg.Any<int>())
            .Returns(new List<ChatTurnEntity>
            {
                new() { Question = "/joke", Answer = "Old joke 1" },
                new() { Question = "/joke cats", Answer = "Old joke 2" },
                new() { Question = "/JOKE", Answer = "Old joke 3" }, // case-insensitive match
                new() { Question = "what's due tomorrow?", Answer = "The GO bill." } // not a joke
            });

        List<string>? recentJokes = null;
        _summarizer.TellJokeAsync(Arg.Any<string>(), Arg.Do<List<string>>(j => recentJokes = j))
            .Returns("a fresh joke");

        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/joke"));

        // A day of history, capped at 20 turns, mined for previous punchlines
        var expectedSince = DateTimeOffset.UtcNow.AddDays(-1);
        await _state.Received(1).GetRecentChatTurnsAsync(
            SchoolChatId,
            Arg.Is<DateTimeOffset>(since => (since - expectedSince).Duration() < TimeSpan.FromMinutes(5)),
            20);
        Assert.Equal(new[] { "Old joke 1", "Old joke 2", "Old joke 3" }, recentJokes);
    }

    [Fact]
    public async Task Joke_HistorySaveFailure_DoesNotBreakTheJoke()
    {
        _state.SaveChatTurnAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>())
            .ThrowsAsync(new TimeoutException("tables down"));

        var status = await RunAsync(MessageUpdate(SchoolChatId, UserId, "/joke"));

        Assert.Equal(HttpStatusCode.OK, status);
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "a joke");
    }

    // ---- /evolve command ----

    [Fact]
    public async Task EvolveWithoutInstruction_AsksForOne()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/evolve"));

        await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("Tell me what to change")));
    }

    [Fact]
    public async Task EvolveWithoutGitHubToken_ExplainsTheMissingConfig()
    {
        var original = Environment.GetEnvironmentVariable("GitHub__Token");
        try
        {
            Environment.SetEnvironmentVariable("GitHub__Token", null);

            await RunAsync(MessageUpdate(PersonalChatId, UserId, "/evolve add a pony"));

            await _notifications.Received(1).SendMessageAsync(PersonalChatId, Arg.Is<string>(m => m.Contains("GitHub__Token")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GitHub__Token", original);
        }
    }

    // ---- /deploy command ----

    // The GitHub dispatch POST uses a locally constructed HttpClient, so only the paths
    // short of the network call are coverable — same limitation as /evolve above.

    [Theory]
    [InlineData("/deploy")]
    [InlineData("/deploy@AlfredBot")] // bot-mention form routes the same way
    [InlineData("/DEPLOY")]           // case-insensitive
    public async Task DeployWithoutGitHubToken_ExplainsTheMissingConfig(string text)
    {
        var original = Environment.GetEnvironmentVariable("GitHub__Token");
        try
        {
            Environment.SetEnvironmentVariable("GitHub__Token", null);

            var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

            Assert.Equal(HttpStatusCode.OK, status);
            await _notifications.Received(1).SendMessageAsync(
                PersonalChatId, Arg.Is<string>(m => m.Contains("GitHub__Token") && m.Contains("deploy")));
            // Routed as a command, never as a question
            await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
                default!, default!, default!, default!, default!, default!, default!, default!, default!);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GitHub__Token", original);
        }
    }

    [Fact]
    public async Task DeployFromTheSchoolChat_IsTreatedAsAnOrdinaryQuestion()
    {
        await RunAsync(MessageUpdate(SchoolChatId, UserId, "/deploy"));

        await _summarizer.Received(1).AnswerQuestionAsync(
            "/deploy", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
        await _notifications.Received(1).SendMessageAsync(SchoolChatId, "school answer");
    }

    [Fact]
    public async Task DeployPrefixedWord_IsNotTheDeployCommand()
    {
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/deployment status?"));

        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            "/deployment status?",
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ReportedNewsEntity>>(), Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    // ---- GitHub workflow dispatch (via the GitHubHttpFactory seam) ----

    private readonly FakeHttpHandler _gitHubHttp = new();

    private TelegramWebhookFunction CreateFunctionWithGitHubSeam()
    {
        var function = CreateFunction();
        // The handlers dispose the client after each dispatch — hand out a fresh one
        // per call, all backed by the same recording handler
        function.GitHubHttpFactory = () => new HttpClient(_gitHubHttp, disposeHandler: false);
        return function;
    }

    private static async Task WithGitHubEnvAsync(string? token, string? repo, Func<Task> body)
    {
        var originalToken = Environment.GetEnvironmentVariable("GitHub__Token");
        var originalRepo = Environment.GetEnvironmentVariable("GitHub__Repo");
        try
        {
            Environment.SetEnvironmentVariable("GitHub__Token", token);
            Environment.SetEnvironmentVariable("GitHub__Repo", repo);
            await body();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GitHub__Token", originalToken);
            Environment.SetEnvironmentVariable("GitHub__Repo", originalRepo);
        }
    }

    [Fact]
    public async Task Deploy_DispatchesTheDeployWorkflowOnMain_AndConfirms()
    {
        string? authorization = null, accept = null, userAgent = null;
        _gitHubHttp.EnqueueResponder(req =>
        {
            authorization = req.Headers.Authorization?.ToString();
            accept = string.Join(",", req.Headers.Accept);
            userAgent = string.Join(" ", req.Headers.UserAgent);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, "/deploy")));

        var request = Assert.Single(_gitHubHttp.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(
            "https://api.github.com/repos/scerrimatthew/alfred-pa/actions/workflows/deploy.yml/dispatches",
            request.Uri.ToString());
        var payload = JsonDocument.Parse(request.Body!).RootElement;
        Assert.Equal("main", payload.GetProperty("ref").GetString());
        Assert.False(payload.TryGetProperty("inputs", out _)); // plain deploy carries no inputs

        Assert.Equal("Bearer test-token-123", authorization);
        Assert.Contains("application/vnd.github+json", accept);
        Assert.Contains("Alfred", userAgent);

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Deploying current main")));
    }

    [Fact]
    public async Task Deploy_GitHubRejectsTheDispatch_ReportsTheStatusCode()
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"message":"nope"}""")
        });

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, "/deploy")));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, "Couldn't start the deploy — GitHub returned 403.");
    }

    [Fact]
    public async Task Deploy_HonorsTheConfiguredRepoOverride()
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await WithGitHubEnvAsync("test-token-123", "someone/fork", () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, "/deploy")));

        Assert.StartsWith("https://api.github.com/repos/someone/fork/",
            Assert.Single(_gitHubHttp.Requests).Uri.ToString());
    }

    [Fact]
    public async Task Evolve_DispatchesTheInstructionToTheEvolveWorkflow_AndConfirms()
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(),
                MessageUpdate(PersonalChatId, UserId, "/evolve make the digest shorter")));

        var request = Assert.Single(_gitHubHttp.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(
            "https://api.github.com/repos/scerrimatthew/alfred-pa/actions/workflows/evolve.yml/dispatches",
            request.Uri.ToString());
        var payload = JsonDocument.Parse(request.Body!).RootElement;
        Assert.Equal("main", payload.GetProperty("ref").GetString());
        Assert.Equal("make the digest shorter",
            payload.GetProperty("inputs").GetProperty("instruction").GetString());
        // Plain /evolve rides the cheap default tier
        Assert.Equal("sonnet", payload.GetProperty("inputs").GetProperty("model").GetString());

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("started a coding session") && !m.Contains("Opus")));
    }

    [Theory]
    [InlineData("/evolve opus make the digest shorter", "make the digest shorter")]
    [InlineData("/evolve OPUS   make the digest shorter", "make the digest shorter")] // case-insensitive, extra spaces trimmed
    [InlineData("/evolve opus\nrework the digest", "rework the digest")]  // multi-line Telegram message: newline separates too
    [InlineData("/evolve opus\tfix the snooze parser", "fix the snooze parser")] // ...as does any other whitespace
    public async Task Evolve_OpusPrefix_OptsTheSessionIntoOpusAndSaysSo(string text, string expectedInstruction)
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, text)));

        var payload = JsonDocument.Parse(Assert.Single(_gitHubHttp.Requests).Body!).RootElement;
        Assert.Equal("opus", payload.GetProperty("inputs").GetProperty("model").GetString());
        // The prefix is routing, not part of the instruction — stripped clean, with no
        // leftover "opus" token and no leading whitespace
        Assert.Equal(expectedInstruction,
            payload.GetProperty("inputs").GetProperty("instruction").GetString());

        // The ack must confirm the more expensive model was deliberately chosen
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("(running it on Opus as asked)")));
    }

    [Theory]
    [InlineData("/evolve opus")]
    [InlineData("/evolve OPUS")]    // any casing
    [InlineData("/evolve opus   ")] // trailing whitespace trims away to the same bare form
    public async Task Evolve_BareOpus_AsksForAnInstructionInsteadOfDispatchingARunNamedOpus(string text)
    {
        // Token configured and the GitHub seam recording: if the handler wrongly treated
        // "opus" as the instruction, the dispatch would land in _gitHubHttp.Requests
        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, text)));

        Assert.Empty(_gitHubHttp.Requests); // no workflow dispatch
        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, Arg.Is<string>(m => m.Contains("Tell me what to change")));
    }

    [Fact]
    public async Task Evolve_WordMerelyStartingWithOpus_IsAnOrdinaryInstruction()
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(),
                MessageUpdate(PersonalChatId, UserId, "/evolve opus-tier jokes should be rarer")));

        var payload = JsonDocument.Parse(Assert.Single(_gitHubHttp.Requests).Body!).RootElement;
        Assert.Equal("sonnet", payload.GetProperty("inputs").GetProperty("model").GetString());
        Assert.Equal("opus-tier jokes should be rarer",
            payload.GetProperty("inputs").GetProperty("instruction").GetString());
    }

    // ---- /cost command ----

    private static async Task WithAdminKeyEnvAsync(string? value, Func<Task> body)
    {
        var original = Environment.GetEnvironmentVariable("Anthropic__AdminApiKey");
        try
        {
            Environment.SetEnvironmentVariable("Anthropic__AdminApiKey", value);
            await body();
        }
        finally
        {
            Environment.SetEnvironmentVariable("Anthropic__AdminApiKey", original);
        }
    }

    [Theory]
    [InlineData("/cost")]
    [InlineData("/cost@AlfredBot")] // bot-mention form
    [InlineData("/COST")]           // case-insensitive
    public async Task Cost_RepliesWithTheSpendSummary(string text)
    {
        await WithAdminKeyEnvAsync("sk-ant-admin-test", async () =>
        {
            var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, text));

            Assert.Equal(HttpStatusCode.OK, status);
            await _notifications.Received(1).SendMessageAsync(PersonalChatId, "💳 the spend summary");
            // Routed as a command, never as a question
            await _summarizer.DidNotReceiveWithAnyArgs().AnswerPersonalQuestionAsync(
                default!, default!, default!, default!, default!, default!, default!, default!, default!);
        });
    }

    [Fact]
    public async Task Cost_WithoutTheAdminKey_ExplainsWhereToCreateOne()
    {
        await WithAdminKeyEnvAsync(null, async () =>
        {
            await RunAsync(MessageUpdate(PersonalChatId, UserId, "/cost"));

            await _notifications.Received(1).SendMessageAsync(
                PersonalChatId, Arg.Is<string>(m =>
                    m.Contains("Anthropic__AdminApiKey") && m.Contains("Admin keys") && m.Contains("separate key")));
            await _cost.DidNotReceive().GetCostSummaryAsync();
        });
    }

    [Fact]
    public async Task Cost_ServiceFailure_RepliesWithTheDiagnosticSignature()
    {
        _cost.GetCostSummaryAsync().ThrowsAsync(new InvalidOperationException("Cost API returned 401: nope"));

        await WithAdminKeyEnvAsync("sk-ant-admin-test", async () =>
        {
            var status = await RunAsync(MessageUpdate(PersonalChatId, UserId, "/cost"));

            Assert.Equal(HttpStatusCode.OK, status);
            await _notifications.Received(1).SendMessageAsync(PersonalChatId,
                "Couldn't fetch the cost report. (InvalidOperationException: Cost API returned 401: nope)");
        });
    }

    [Fact]
    public async Task CostPrefixedWord_IsNotTheCostCommand()
    {
        // "/costs" has an 's' where the matcher demands whitespace or end-of-text
        await RunAsync(MessageUpdate(PersonalChatId, UserId, "/costs anyone?"));

        await _cost.DidNotReceive().GetCostSummaryAsync();
        await _summarizer.Received(1).AnswerPersonalQuestionAsync(
            "/costs anyone?",
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(),
            Arg.Any<List<ReportedNewsEntity>>(), Arg.Any<List<UserFactEntity>>(), Arg.Any<List<ChatTurnEntity>>(),
            Arg.Any<Func<string, System.Text.Json.Nodes.JsonNode?, Task<string>>>());
    }

    [Fact]
    public async Task CostFromTheSchoolChat_IsTreatedAsAnOrdinaryQuestion()
    {
        await WithAdminKeyEnvAsync("sk-ant-admin-test", async () =>
        {
            await RunAsync(MessageUpdate(SchoolChatId, UserId, "/cost"));

            await _cost.DidNotReceive().GetCostSummaryAsync();
            await _summarizer.Received(1).AnswerQuestionAsync(
                "/cost", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
        });
    }

    [Fact]
    public async Task Evolve_GitHubRejectsTheDispatch_ReportsTheStatusCode()
    {
        _gitHubHttp.EnqueueResponder(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom")
        });

        await WithGitHubEnvAsync("test-token-123", null, () =>
            RunAsync(CreateFunctionWithGitHubSeam(), MessageUpdate(PersonalChatId, UserId, "/evolve add a pony")));

        await _notifications.Received(1).SendMessageAsync(
            PersonalChatId, "Couldn't start the coding session — GitHub returned 500.");
    }

    // ---- Callback queries (inline buttons) ----

    [Fact]
    public async Task Callback_MarkUnread_RestoresTheEmailAndConfirms()
    {
        await RunAsync(CallbackUpdate("cb1", UserId, "mu:m1"));

        await _gmail.Received(1).MarkAsUnreadAsync("m1");
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Marked unread — it's back in your inbox.");
    }

    [Fact]
    public async Task Callback_FromUnauthorizedUser_IsRefused()
    {
        var status = await RunAsync(
            CallbackUpdate("cb1", 999, "mu:m1"),
            mutate: o => o.AllowedTelegramUserIds = "42");

        Assert.Equal(HttpStatusCode.OK, status);
        await _gmail.DidNotReceiveWithAnyArgs().MarkAsUnreadAsync(default!);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Not authorized.");
    }

    [Fact]
    public async Task Callback_WithoutData_IsAcknowledgedQuietly()
    {
        await RunAsync(CallbackUpdate("cb1", UserId, null));

        await _notifications.Received(1).AnswerCallbackAsync("cb1", null);
    }

    [Fact]
    public async Task Callback_ActionFailure_AnswersWithAFriendlyError()
    {
        _gmail.MarkAsUnreadAsync("m1").ThrowsAsync(new HttpRequestException("gmail down"));

        await RunAsync(CallbackUpdate("cb1", UserId, "mu:m1"));

        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Sorry, that didn't work — try asking me in chat.");
    }

    [Fact]
    public async Task Callback_UnknownAction_SaysTheButtonExpired()
    {
        await RunAsync(CallbackUpdate("cb1", UserId, "zzz:1"));

        await _notifications.Received(1).AnswerCallbackAsync("cb1", "I don't recognize that button anymore.");
    }

    [Fact]
    public async Task Callback_MuteSender_CreatesASuppressionRuleForTheSender()
    {
        _state.GetPersonalEmailAsync("m1").Returns(ProcessedEmail(
            messageId: "m1", subject: "Report July", senderName: "Bolt", senderEmail: "reports@bolt.eu"));

        await RunAsync(CallbackUpdate("cb1", UserId, "sup:m1"));

        await _state.Received(1).SaveSuppressionRuleAsync(
            Arg.Is<string>(id => id.Length == 8),
            "All emails from reports@bolt.eu",
            "reports@bolt.eu",
            "Report July");
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("Muted") && m.Contains("Bolt")));
    }

    [Fact]
    public async Task Callback_MuteSender_UnknownEmail_Apologizes()
    {
        _state.GetPersonalEmailAsync("m1").Returns((ProcessedEmailEntity?)null);

        await RunAsync(CallbackUpdate("cb1", UserId, "sup:m1"));

        await _state.DidNotReceiveWithAnyArgs().SaveSuppressionRuleAsync(default!, default!, default, default);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("can't find")));
    }

    [Fact]
    public async Task Callback_SnoozeTomorrow_SchedulesForEightInTheMorningMaltaTime()
    {
        _state.GetPersonalEmailAsync("m1").Returns(ProcessedEmail(
            messageId: "m1", subject: "GO bill", senderName: "GO", summary: "pay it", threadId: "t1"));

        DateTimeOffset dueAt = default;
        _state.When(s => s.SaveSnoozeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset>()))
            .Do(ci => dueAt = ci.ArgAt<DateTimeOffset>(5));

        var beforeMaltaDate = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;
        await RunAsync(CallbackUpdate("cb1", UserId, "sn1:m1"));
        var afterMaltaDate = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MaltaTz).Date;

        await _state.Received(1).SaveSnoozeAsync("m1", "GO bill", "GO", "pay it", "t1", Arg.Any<DateTimeOffset>());
        var dueMalta = TimeZoneInfo.ConvertTime(dueAt, MaltaTz);
        Assert.Equal(new TimeSpan(8, 0, 0), dueMalta.TimeOfDay);
        Assert.True(dueMalta.Date == beforeMaltaDate.AddDays(1) || dueMalta.Date == afterMaltaDate.AddDays(1),
            "snooze must land on tomorrow morning, Malta time");
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("Snoozed")));
    }

    [Fact]
    public async Task Callback_SnoozeUntriagedEmail_FallsBackToGmail()
    {
        _state.GetPersonalEmailAsync("m9").Returns((ProcessedEmailEntity?)null);
        _gmail.GetEmailAsync("m9").Returns(Email(messageId: "m9", threadId: "t9", subject: "Old one", senderName: "Old Sender"));

        await RunAsync(CallbackUpdate("cb1", UserId, "sn1:m9"));

        await _state.Received(1).SaveSnoozeAsync("m9", "Old one", "Old Sender", "", "t9", Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Callback_SnoozeVanishedEmail_Apologizes()
    {
        _state.GetPersonalEmailAsync("gone").Returns((ProcessedEmailEntity?)null);
        _gmail.GetEmailAsync("gone").Returns((SchoolEmail?)null);

        await RunAsync(CallbackUpdate("cb1", UserId, "sn1:gone"));

        await _state.DidNotReceiveWithAnyArgs().SaveSnoozeAsync(default!, default!, default!, default!, default, default);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "I can't find that email anymore.");
    }

    // ---- News feedback callbacks (👍/👎 under digest stories) ----

    [Fact]
    public async Task Callback_NewsThumbsUp_SavesAMoreLikeThisRuleKeyedByTheStory()
    {
        _state.GetReportedNewsAsync("abc123").Returns(new ReportedNewsEntity
        {
            RowKey = "abc123",
            Headline = "DORA 2026 lands",
            Category = "thesis-evidence"
        });

        await RunAsync(CallbackUpdate("cb1", UserId, "nf:+:abc123"));

        // Keyed by the story hash so a second press replaces the rule instead of stacking
        await _state.Received(1).SaveNewsRuleAsync(
            "fb-abc123",
            Arg.Is<string>(i => i.StartsWith("More stories like \"DORA 2026 lands\"")
                && i.Contains("(topic: thesis-evidence)")));
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Noted — more like that one.");
    }

    [Fact]
    public async Task Callback_NewsThumbsDown_SavesAFewerLikeThisRuleThatDropsTheTopic()
    {
        _state.GetReportedNewsAsync("abc123").Returns(new ReportedNewsEntity
        {
            RowKey = "abc123",
            Headline = "Funding round frenzy"
        });

        await RunAsync(CallbackUpdate("cb1", UserId, "nf:-:abc123"));

        await _state.Received(1).SaveNewsRuleAsync(
            "fb-abc123",
            Arg.Is<string>(i => i.StartsWith("Fewer stories like \"Funding round frenzy\"")
                && i.Contains("drop this topic")
                && !i.Contains("(topic:"))); // no category -> no topic tag
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Noted — I'll steer away from that topic.");
    }

    [Fact]
    public async Task Callback_NewsFeedback_OnAStoryThatAgedOut_ApologizesWithoutSavingARule()
    {
        _state.GetReportedNewsAsync("gone12").Returns((ReportedNewsEntity?)null);

        await RunAsync(CallbackUpdate("cb1", UserId, "nf:+:gone12"));

        await _state.DidNotReceiveWithAnyArgs().SaveNewsRuleAsync(default!, default!);
        await _notifications.Received(1).AnswerCallbackAsync(
            "cb1", "That story has aged out of my records — tell me in chat instead.");
    }

    // ---- Unsubscribe callbacks (List-Unsubscribe parsing) ----

    private SenderStatsEntity SetUpSenderStat(string? listUnsubscribe, bool unsubscribed = false)
    {
        var stats = new SenderStatsEntity
        {
            RowKey = "s1",
            SenderName = "Shop News",
            SenderEmail = "news@shop.com",
            ListUnsubscribe = listUnsubscribe,
            ListUnsubscribeOneClick = false,
            Unsubscribed = unsubscribed
        };
        _state.GetSenderStatAsync("s1").Returns(stats);
        return stats;
    }

    [Fact]
    public async Task Unsubscribe_MailtoTarget_SendsTheUnsubscribeEmail()
    {
        var stats = SetUpSenderStat("<mailto:unsub@shop.com?subject=stop-mailing>");

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _gmail.Received(1).SendUnsubscribeEmailAsync("unsub@shop.com", "stop-mailing");
        Assert.True(stats.Unsubscribed);
        await _state.Received(1).UpsertSenderStatAsync(stats);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("sent the unsubscribe email")));
    }

    [Fact]
    public async Task Unsubscribe_MailtoWinsOverPlainHttpLink()
    {
        SetUpSenderStat("<https://shop.com/unsub>, <mailto:unsub@shop.com>");

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _gmail.Received(1).SendUnsubscribeEmailAsync("unsub@shop.com", null);
        await _notifications.DidNotReceiveWithAnyArgs().SendPersonalAlertAsync(default!);
    }

    [Fact]
    public async Task Unsubscribe_PlainHttpLink_IsHandedToMatthew()
    {
        var stats = SetUpSenderStat("<https://shop.com/unsub?u=1>");

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _gmail.DidNotReceiveWithAnyArgs().SendUnsubscribeEmailAsync(default!, default);
        await _notifications.Received(1).SendPersonalAlertAsync(
            Arg.Is<string>(m => m.Contains("https://shop.com/unsub?u=1") && m.Contains("Shop News")));
        Assert.True(stats.Unsubscribed);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("sent you the link")));
    }

    [Fact]
    public async Task Unsubscribe_OneClick_PostsTheRfc8058FormAndConfirms()
    {
        // RFC 8058: a single POST with body "List-Unsubscribe=One-Click", no interaction.
        // The webhook news up its own HttpClient, so a loopback server plays the list host.
        using var server = new LoopbackHttpServer();
        var stats = SetUpSenderStat($"<{server.Url}>");
        stats.ListUnsubscribeOneClick = true;

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        Assert.NotNull(server.RequestText);
        Assert.StartsWith("POST /unsubscribe HTTP/1.1", server.RequestText);
        Assert.Contains("application/x-www-form-urlencoded", server.RequestText);
        Assert.EndsWith("List-Unsubscribe=One-Click", server.RequestText);

        Assert.True(stats.Unsubscribed);
        await _state.Received(1).UpsertSenderStatAsync(stats);
        await _gmail.DidNotReceiveWithAnyArgs().SendUnsubscribeEmailAsync(default!, default);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Done — unsubscribed from Shop News.");
    }

    [Fact]
    public async Task Unsubscribe_OneClickRejected_FallsBackToTheMailtoAddress()
    {
        using var server = new LoopbackHttpServer { ResponseStatusCode = 500 };
        var stats = SetUpSenderStat($"<{server.Url}>, <mailto:unsub@shop.com>");
        stats.ListUnsubscribeOneClick = true;

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _gmail.Received(1).SendUnsubscribeEmailAsync("unsub@shop.com", null);
        Assert.True(stats.Unsubscribed);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", Arg.Is<string>(m => m.Contains("sent the unsubscribe email")));
    }

    [Fact]
    public async Task Unsubscribe_NoUsableMechanism_SaysSo()
    {
        SetUpSenderStat(null);

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _notifications.Received(1).AnswerCallbackAsync(
            "cb1", "That sender doesn't offer a usable unsubscribe mechanism.");
    }

    [Fact]
    public async Task Unsubscribe_AlreadyDone_IsIdempotent()
    {
        SetUpSenderStat("<mailto:unsub@shop.com>", unsubscribed: true);

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _gmail.DidNotReceiveWithAnyArgs().SendUnsubscribeEmailAsync(default!, default);
        await _notifications.Received(1).AnswerCallbackAsync("cb1", "Already unsubscribed from Shop News.");
    }

    [Fact]
    public async Task Unsubscribe_UnknownSender_Apologizes()
    {
        _state.GetSenderStatAsync("s1").Returns((SenderStatsEntity?)null);

        await RunAsync(CallbackUpdate("cb1", UserId, "unsub:s1"));

        await _notifications.Received(1).AnswerCallbackAsync("cb1", "I can't find that sender anymore.");
    }

    [Fact]
    public async Task KeepThem_AcknowledgesWithoutChangingAnything()
    {
        SetUpSenderStat("<mailto:unsub@shop.com>");

        await RunAsync(CallbackUpdate("cb1", UserId, "keep:s1"));

        await _state.DidNotReceiveWithAnyArgs().UpsertSenderStatAsync(default!);
        await _notifications.Received(1).AnswerCallbackAsync(
            "cb1", Arg.Is<string>(m => m.Contains("keep Shop News coming")));
    }
}
