using System.Text.Json;
using Alfred.Functions.Services.AI;
using Alfred.Functions.Tests.Support;
using Anthropic.SDK;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Alfred.Functions.Tests.Support.TestData;

namespace Alfred.Functions.Tests;

// The school pipeline serves two girls. The summarize prompt switches to Aurora's context
// when EmailMonitor marked the email as hers (Child == "Aurora"); Valentina's prompt is
// unchanged. The prompts that see both girls' data at once (digest, school chat Q&A,
// personal chat) introduce both and explain the tagging, so items are never mixed up.
public class ClaudeSummarizerChildPromptTests
{
    private static string SummarizePrompt(string? child)
    {
        var email = Email(subject: "Notice", body: "Please bring a spare change of clothes");
        email.Child = child;
        return ClaudeSummarizerService.BuildSummarizePrompt(email, "Tuesday, 2 March 2027", "", "");
    }

    // ---- Summarize: Aurora's email ----

    [Fact]
    public void SummarizePrompt_ForAurora_IntroducesHerAndHerStage()
    {
        var prompt = SummarizePrompt("Aurora");

        Assert.Contains($"helping parents of Aurora, {AuroraSchoolProfile.StudentDescription()}.", prompt);
        Assert.Contains("Her older sister Valentina goes to a different school", prompt);
        Assert.Contains("a parent needs to know for Aurora", prompt);

        // The relevance rule follows the real Malta date: before she joins, start-of-school
        // admin is what matters; from February 2027 it's her kindergarten level
        if (SchoolProfileClock.TodayMalta() < AuroraSchoolProfile.StartDate)
        {
            Assert.Contains("Aurora hasn't started school yet: she joins Kinder 1 (KG1) in February 2027", prompt);
            Assert.Contains("registration, induction/orientation, uniform, start dates", prompt);
            Assert.DoesNotContain("(kindergarten). Only include information relevant", prompt);
        }
        else
        {
            Assert.Contains($"Aurora is in {AuroraSchoolProfile.Stage()} (kindergarten)", prompt);
            Assert.Contains("Only include information relevant to her kindergarten class/level", prompt);
            Assert.DoesNotContain("hasn't started school yet", prompt);
        }
    }

    [Fact]
    public void SummarizePrompt_ForAurora_ExplainsTheMinistryMisAndAsksForEnglish()
    {
        var prompt = SummarizePrompt("Aurora");

        Assert.Contains("Maltese state school (St Theresa College)", prompt);
        Assert.Contains("Ministry's MIS", prompt);
        Assert.Contains("English or Maltese", prompt);
        Assert.Contains("always summarize in English", prompt);
    }

    [Fact]
    public void SummarizePrompt_ForAurora_KeepsHerNameOutOfEventTitles()
    {
        // Alfred tags her titles "Aurora: …" itself; a model-written name would double it
        var prompt = SummarizePrompt("Aurora");

        Assert.Contains("Do NOT put Aurora's name in the title (Alfred adds it)", prompt);
        Assert.Contains("include her level (e.g. \"KG1\")", prompt);
        Assert.DoesNotContain("in the title when the event is year-specific", prompt);
    }

    [Fact]
    public void SummarizePrompt_ForAurora_DropsValentinasYearGroupRules()
    {
        var prompt = SummarizePrompt("Aurora");

        Assert.DoesNotContain("Valentina is in", prompt);
        Assert.DoesNotContain($"Only include information relevant to Year {SchoolProfile.YearGroup()}", prompt);
        Assert.DoesNotContain("a parent needs to know for Valentina", prompt);
        Assert.DoesNotContain(SchoolProfile.StudentDescription(), prompt);
    }

    [Fact]
    public void SummarizePrompt_ForAurora_KeepsTheSharedRulesAndEmail()
    {
        var prompt = SummarizePrompt("Aurora");

        Assert.Contains("Do NOT create calendar events for homework", prompt);
        Assert.Contains("Email Subject: Notice", prompt);
        Assert.Contains("Please bring a spare change of clothes", prompt);
    }

    // ---- Summarize: Valentina's email ----

    [Fact]
    public void SummarizePrompt_ForValentina_IsHerUsualPromptWithNoMentionOfAurora()
    {
        var prompt = SummarizePrompt(null);

        Assert.Contains($"helping parents of Valentina, {SchoolProfile.StudentDescription()}.", prompt);
        Assert.Contains($"Valentina is in {SchoolProfile.YearAndClass()}.", prompt);
        Assert.Contains("a parent needs to know for Valentina", prompt);
        Assert.Contains($"Always include \"Year {SchoolProfile.YearGroup()}\" in the title", prompt);
        Assert.DoesNotContain("Aurora", prompt);
        Assert.DoesNotContain("Maltese", prompt);
    }

    [Fact]
    public void SummarizePrompt_UnknownChildValue_FallsBackToValentina()
    {
        Assert.DoesNotContain("Aurora", SummarizePrompt("Someone"));
    }

    // ---- Digest: both girls ----

    [Fact]
    public void DigestPrompt_IntroducesBothGirlsAndAsksToNameTheChild()
    {
        var (system, _) = ClaudeSummarizerService.BuildDigestPrompt("Tuesday, 2 March 2027", "", 0, "", "");

        Assert.Contains("parents of two girls", system);
        Assert.Contains(SchoolFamily.Describe(), system);
        Assert.Contains("name the child on every item", system);
    }

    // ---- Chat Q&A (system prompt goes over the wire) ----

    private readonly FakeHttpHandler _http = new();

    private ClaudeSummarizerService Service() =>
        new(NullLogger<ClaudeSummarizerService>.Instance)
        {
            ClientFactory = () => new AnthropicClient("test-key", new HttpClient(_http))
        };

    private static string TextResponse(string text) =>
        JsonSerializer.Serialize(new
        {
            id = "msg_1",
            type = "message",
            role = "assistant",
            model = "claude-test",
            content = new object[] { new { type = "text", text } },
            stop_reason = "end_turn",
            usage = new { input_tokens = 10, output_tokens = 20 }
        });

    // The system prompt may be sent as a plain string or as text blocks
    private string SystemText()
    {
        var system = JsonDocument.Parse(_http.Requests[0].Body!).RootElement.GetProperty("system");
        return system.ValueKind == JsonValueKind.String
            ? system.GetString()!
            : string.Concat(system.EnumerateArray().Select(b => b.GetProperty("text").GetString()));
    }

    private string UserText()
    {
        var content = JsonDocument.Parse(_http.Requests[0].Body!).RootElement.GetProperty("messages")[0].GetProperty("content");
        return content.ValueKind == JsonValueKind.String
            ? content.GetString()!
            : string.Concat(content.EnumerateArray()
                .Where(b => b.TryGetProperty("text", out _))
                .Select(b => b.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task EveningDigest_HomeworkLinesNameTheEmailSoAurorasAreTellable()
    {
        _http.EnqueueJson(TextResponse("THE DIGEST"));
        var valentina = ProcessedEmail(messageId: "v1", subject: "Weekly plan", summary: "plan", partition: "school");
        valentina.Homework = "Read pages 1-3";
        var aurora = ProcessedEmail(messageId: "a1", subject: "[Aurora] Kinder news", summary: "news", partition: "school");
        aurora.Homework = "Bring a family photo";

        await Service().BuildEveningDigestAsync([valentina, aurora], []);

        var prompt = UserText();
        // Without the subject, Aurora's homework would read as Valentina's
        Assert.Contains("- [Aurora] Kinder news: Bring a family photo", prompt);
        Assert.Contains("- Weekly plan: Read pages 1-3", prompt);
    }

    [Fact]
    public async Task SchoolChatAnswer_SystemPromptCoversBothGirls()
    {
        _http.EnqueueJson(TextResponse("PE kit."));

        await Service().AnswerQuestionAsync("what does Aurora need tomorrow?", [], [], []);

        var system = SystemText();
        Assert.Contains("parents of two girls", system);
        Assert.Contains(SchoolFamily.Describe(), system);
    }

    [Fact]
    public async Task SchoolChatAnswer_PeScheduleIsLabelledValentinas()
    {
        _http.EnqueueJson(TextResponse("PE kit."));

        await Service().AnswerQuestionAsync("PE tomorrow?", [], [], []);

        // Aurora's kindergarten has no such schedule — it must not be applied to her
        Assert.Contains("VALENTINA'S DEFAULT SCHEDULE (not Aurora's)", SystemText());
    }

    [Fact]
    public async Task PersonalChatAnswer_SchoolContextCoversBothDaughters()
    {
        _http.EnqueueJson(TextResponse("ok"));

        await Service().AnswerPersonalQuestionAsync("anything for the girls?", [], [], [], [], [], [], [],
            (_, _) => Task.FromResult(""));

        var system = SystemText();
        Assert.Contains("SCHOOL: school emails and calendar events for his two daughters.", system);
        Assert.Contains("an untagged item is Valentina's, a tagged one Aurora's", system);
    }
}
