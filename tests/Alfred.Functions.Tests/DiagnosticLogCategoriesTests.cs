using Alfred.Functions.Configuration;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.ApplicationInsights;
using Microsoft.Extensions.Options;
using Xunit;

namespace Alfred.Functions.Tests;

// Only the school/portal pipeline's Information logs may reach Application Insights; every
// other category (personal monitor, chat webhook, Gmail, calendar, state) logs inbox subjects,
// chat text and saved facts at Information and must stay at the AI provider's Warning default.
// These pin both the rules the extension registers and the level the logging rule selector
// actually picks per category once the SDK's own Warning default is in place.
public class DiagnosticLogCategoriesTests
{
    private static readonly string[] AllowedCategories =
    [
        "Alfred.Functions.Functions.PortalMonitorFunction",
        "Alfred.Functions.Services.Portal",
        "Alfred.Functions.Functions.EmailMonitorFunction",
    ];

    // Categories whose Information logs carry personal data — must never be forwarded.
    public static TheoryData<string> PersonalDataCategories => new()
    {
        "Alfred.Functions.Functions.PersonalEmailMonitorFunction",
        "Alfred.Functions.Functions.TelegramWebhookFunction",
        "Alfred.Functions.Functions.SnoozeCheckFunction",
        "Alfred.Functions.Functions.MorningReminderFunction",
        "Alfred.Functions.Functions.EveningDigestFunction",
        "Alfred.Functions.Functions.MailingListHygieneFunction",
        "Alfred.Functions.Services.State.TableStorageStateService",
        "Alfred.Functions.Services.Gmail.GmailReaderService",
        "Alfred.Functions.Services.Calendar.GoogleCalendarService",
        "Alfred.Functions.Services.AI.ClaudeSummarizerService",
        "Alfred.Functions.Services.Notifications.TelegramNotificationService",
    };

    // Categories the allowlist does cover — a class inside Services.Portal is matched by
    // the namespace prefix rule.
    public static TheoryData<string> ForwardedCategories => new()
    {
        "Alfred.Functions.Functions.PortalMonitorFunction",
        "Alfred.Functions.Services.Portal.MySchoolPortalService",
        "Alfred.Functions.Functions.EmailMonitorFunction",
    };

    private static ServiceProvider BuildServices(ApplicationInsightsLoggerProvider? provider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            // Mimics the Application Insights SDK's own default rule (Warning and above).
            b.AddFilter<ApplicationInsightsLoggerProvider>("", LogLevel.Warning);
            b.AddAlfredDiagnosticLogForwarding();
            if (provider is not null)
            {
                b.AddProvider(provider);
            }
        });
        return services.BuildServiceProvider();
    }

    private static List<LoggerFilterRule> AiProviderRules(LoggerFilterOptions options) =>
        options.Rules
            .Where(r => r.ProviderName == typeof(ApplicationInsightsLoggerProvider).FullName)
            .ToList();

    [Fact]
    public void Allowlist_IsExactlyTheSchoolAndPortalCategories()
    {
        Assert.Equal(AllowedCategories, DiagnosticLogCategories.ForwardedAtInformation);
    }

    [Theory]
    [MemberData(nameof(PersonalDataCategories))]
    public void Allowlist_DoesNotCoverAnyPersonalDataCategory(string category)
    {
        // The rule selector matches a rule's category as a plain case-insensitive prefix of the
        // logger category, so no entry may be a prefix of a personal-data category.
        Assert.DoesNotContain(
            DiagnosticLogCategories.ForwardedAtInformation,
            allowed => category.StartsWith(allowed, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Allowlist_PrefixesMatchOnlyTheIntendedTypes()
    {
        // Rules are plain string prefixes, so "...EmailMonitorFunction" would also forward a
        // future "...EmailMonitorFunctionPersonal" class. Every Alfred type whose name any entry
        // prefixes must be one of the two school functions or live in the Portal namespace.
        var assembly = typeof(DiagnosticLogCategories).Assembly;
        var matched = assembly.GetTypes()
            .Where(t => !t.IsNested && t.FullName is not null)
            .Where(t => DiagnosticLogCategories.ForwardedAtInformation.Any(
                allowed => t.FullName!.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.Contains(matched, t => t.FullName == "Alfred.Functions.Functions.PortalMonitorFunction");
        Assert.Contains(matched, t => t.FullName == "Alfred.Functions.Functions.EmailMonitorFunction");
        Assert.Contains(matched, t => t.FullName == "Alfred.Functions.Services.Portal.MySchoolPortalService");
        Assert.All(matched, t => Assert.True(
            t.FullName == "Alfred.Functions.Functions.PortalMonitorFunction"
            || t.FullName == "Alfred.Functions.Functions.EmailMonitorFunction"
            || t.Namespace == "Alfred.Functions.Services.Portal",
            $"{t.FullName} is unintentionally forwarded to App Insights at Information"));
    }

    [Fact]
    public void Allowlist_ContainsNoBroadPrefix()
    {
        // A bare "Alfred.Functions" / "Alfred.Functions.Functions" / "Alfred.Functions.Services"
        // entry would forward every category in that tree, personal ones included.
        Assert.DoesNotContain("", DiagnosticLogCategories.ForwardedAtInformation);
        Assert.DoesNotContain("Alfred", DiagnosticLogCategories.ForwardedAtInformation);
        Assert.DoesNotContain("Alfred.Functions", DiagnosticLogCategories.ForwardedAtInformation);
        Assert.DoesNotContain("Alfred.Functions.Functions", DiagnosticLogCategories.ForwardedAtInformation);
        Assert.DoesNotContain("Alfred.Functions.Services", DiagnosticLogCategories.ForwardedAtInformation);
    }

    [Fact]
    public void Extension_AddsOneAiProviderInformationRulePerAllowlistedCategory()
    {
        using var sp = BuildServices();
        var options = sp.GetRequiredService<IOptions<LoggerFilterOptions>>().Value;

        var informationRules = AiProviderRules(options)
            .Where(r => r.LogLevel == LogLevel.Information)
            .ToList();

        Assert.Equal(AllowedCategories.Length, informationRules.Count);
        foreach (var category in AllowedCategories)
        {
            var rule = Assert.Single(informationRules, r => r.CategoryName == category);
            Assert.Null(rule.Filter);
        }
    }

    [Fact]
    public void Extension_AddsNoRuleBeyondTheAllowlist()
    {
        using var sp = BuildServices();
        var options = sp.GetRequiredService<IOptions<LoggerFilterOptions>>().Value;

        // Every rule besides the SDK-default Warning rule must be an allowlisted AI-provider rule.
        var extra = options.Rules
            .Where(r => !(r.ProviderName == typeof(ApplicationInsightsLoggerProvider).FullName
                          && r.CategoryName == "" && r.LogLevel == LogLevel.Warning))
            .ToList();

        Assert.All(extra, r =>
        {
            Assert.Equal(typeof(ApplicationInsightsLoggerProvider).FullName, r.ProviderName);
            Assert.Contains(r.CategoryName, AllowedCategories);
            Assert.Equal(LogLevel.Information, r.LogLevel);
        });
        // No provider-agnostic rule: other providers (console) are untouched by the extension.
        Assert.DoesNotContain(options.Rules, r => r.ProviderName is null && r.CategoryName is not null);
    }

    [Fact]
    public void Extension_ReturnsTheSameBuilderForChaining()
    {
        var services = new ServiceCollection();
        ILoggingBuilder? returned = null;
        ILoggingBuilder? original = null;
        services.AddLogging(b =>
        {
            original = b;
            returned = b.AddAlfredDiagnosticLogForwarding();
        });

        Assert.NotNull(original);
        Assert.Same(original, returned);
    }

    [Theory]
    [MemberData(nameof(ForwardedCategories))]
    public void EffectiveLevel_AllowlistedCategories_ReachAppInsightsAtInformation(string category)
    {
        using var telemetryConfig = new TelemetryConfiguration();
        using var provider = NewAiProvider(telemetryConfig);
        using var sp = BuildServices(provider);

        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        Assert.True(logger.IsEnabled(LogLevel.Information));
        Assert.False(logger.IsEnabled(LogLevel.Debug));
    }

    [Theory]
    [MemberData(nameof(PersonalDataCategories))]
    [InlineData("Microsoft.Azure.Functions.Worker.Host")]
    public void EffectiveLevel_OtherCategories_StayAtWarningForAppInsights(string category)
    {
        using var telemetryConfig = new TelemetryConfiguration();
        using var provider = NewAiProvider(telemetryConfig);
        using var sp = BuildServices(provider);

        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
    }

    private static ApplicationInsightsLoggerProvider NewAiProvider(TelemetryConfiguration config) =>
        new(Options.Create(config), Options.Create(new ApplicationInsightsLoggerOptions()));
}
