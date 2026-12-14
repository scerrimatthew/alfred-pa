using System.Net;
using System.Text.Json;
using Alfred.Functions.Configuration;
using Alfred.Functions.Functions;
using Alfred.Functions.Models;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Services.Calendar;
using Alfred.Functions.Services.Gmail;
using Alfred.Functions.Services.Notifications;
using Alfred.Functions.Services.Portal;
using Alfred.Functions.Services.State;
using Alfred.Functions.Tests.Support;
using Google.Apis.Calendar.v3.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// /portal-scan from the personal DM: the webhook runs a real PortalMonitorFunction (manual
// mode) over a substituted portal and relays its summary.
public class PortalScanCommandTests
{
    private const string Secret = "s3cret";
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
    private readonly IMySchoolPortalService _portal = Substitute.For<IMySchoolPortalService>();

    private readonly List<string> _sent = [];

    public PortalScanCommandTests()
    {
        _state.TryClaimUpdateAsync(Arg.Any<long>()).Returns(true);
        _state.GetEmailsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<ProcessedEmailEntity>());
        _state.GetPersonalEmailsSinceAsync(Arg.Any<DateTimeOffset>()).Returns(new List<ProcessedEmailEntity>());
        _state.GetRecentChatTurnsAsync(Arg.Any<long>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>()).Returns(new List<ChatTurnEntity>());
        _state.GetPortalStateAsync().Returns(new PortalStateEntity
        {
            BaselineAt = DateTimeOffset.UtcNow.AddDays(-30),
            BaselineMaxResourceId = 1000,
            ConnectedNotifiedAt = DateTimeOffset.UtcNow.AddDays(-30),
        });
        _calendar.GetUpcomingEventsAsync(Arg.Any<int>()).Returns(new List<Event>());
        _summarizer.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>())
            .Returns("an answer");
        _notifications.When(n => n.SendMessageAsync(Arg.Any<long>(), Arg.Any<string>()))
            .Do(ci => _sent.Add(ci.ArgAt<string>(1)));
        _portal.FetchEntriesAsync(Arg.Any<CancellationToken>())
            .Returns(new PortalSnapshot("4242", [new PortalEntry("1", new PortalCourse("8001", "Diary Year 2 Roses"), "1/10/2026", "8")]));
        _state.IsEmailProcessedAsync(Arg.Any<string>()).Returns(true);
    }

    private PortalMonitorFunction PortalMonitor() =>
        new(_portal, _summarizer, _calendar, _notifications, _state,
            Options(), Microsoft.Extensions.Options.Options.Create(new MySchoolOptions { Email = "parent@example.test", Password = "secret" }),
            NullLogger<PortalMonitorFunction>.Instance);

    private TelegramWebhookFunction Webhook(PortalMonitorFunction? monitor) =>
        new(_state, _calendar, _summarizer, _notifications, _gmail, _newsResearch, _etfResearch, _cost,
            Options(o =>
            {
                o.TelegramWebhookSecret = Secret;
                o.PersonalTelegramChatId = PersonalChatId.ToString();
            }),
            NullLogger<TelegramWebhookFunction>.Instance,
            monitor);

    private static string Update(long chatId, string text) =>
        JsonSerializer.Serialize(new { message = new { chat = new { id = chatId }, from = new { id = UserId }, text } });

    private static async Task<HttpStatusCode> RunAsync(TelegramWebhookFunction function, string body) =>
        (await function.RunAsync(new FakeHttpRequestData(body), Secret)).StatusCode;

    [Theory]
    [InlineData("/portal-scan")]
    [InlineData("/portal_scan")]
    [InlineData("/PORTAL-SCAN")]
    [InlineData("/portal-scan@AlfredBot")]
    [InlineData("  /portal_scan   ")]
    public async Task PersonalChat_AcksThenRepliesWithTheScanSummary(string command)
    {
        var status = await RunAsync(Webhook(PortalMonitor()), Update(PersonalChatId, command));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, _sent.Count);
        Assert.StartsWith("🔎 Checking MySchool now — ", _sent[0]);
        Assert.Equal("📚 <b>MySchool portal checked</b>\n\n1 diary entry across 1 course; nothing new.", _sent[1]);
        await _notifications.Received(2).SendMessageAsync(PersonalChatId, Arg.Any<string>());
        await _portal.Received(1).FetchEntriesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManualScan_ReportsProblemsInTheReplyNotAsErrorPings()
    {
        _portal.FetchEntriesAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("portal 502"));

        await RunAsync(Webhook(PortalMonitor()), Update(PersonalChatId, "/portal-scan"));

        Assert.Equal("⚠️ MySchool portal check failed: portal 502", _sent.Last());
        await _notifications.DidNotReceiveWithAnyArgs().SendErrorAsync(default!);
    }

    [Fact]
    public async Task WithoutAPortalMonitor_SaysItIsUnavailable()
    {
        await RunAsync(Webhook(null), Update(PersonalChatId, "/portal-scan"));

        Assert.Equal(["The MySchool portal check isn't available in this deployment."], _sent);
    }

    [Fact]
    public async Task ScanCrash_IsReportedAfterTheAck()
    {
        _state.GetPortalScanRequestAsync().ThrowsAsync(new TimeoutException("tables down"));

        var status = await RunAsync(Webhook(PortalMonitor()), Update(PersonalChatId, "/portal-scan"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, _sent.Count);
        Assert.StartsWith("🔎 Checking MySchool now", _sent[0]);
        Assert.StartsWith("⚠️ The portal check crashed — ", _sent[1]);
    }

    [Fact]
    public async Task SchoolChat_DoesNotRunTheScan_ItIsJustAQuestion()
    {
        await RunAsync(Webhook(PortalMonitor()), Update(SchoolChatId, "/portal-scan"));

        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
        Assert.DoesNotContain(_sent, m => m.StartsWith("🔎"));
        await _summarizer.Received(1).AnswerQuestionAsync("/portal-scan", Arg.Any<List<ProcessedEmailEntity>>(), Arg.Any<List<Event>>(), Arg.Any<List<ChatTurnEntity>>());
    }

    [Theory]
    [InlineData("/portal-scan foo")]
    [InlineData("/portal-scanner")]
    [InlineData("please /portal-scan")]
    public async Task CommandWithExtraText_IsNotMatched(string text)
    {
        await RunAsync(Webhook(PortalMonitor()), Update(PersonalChatId, text));

        await _portal.DidNotReceiveWithAnyArgs().FetchEntriesAsync(default);
        Assert.DoesNotContain(_sent, m => m.StartsWith("🔎") || m.Contains("portal check isn't available"));
    }
}
