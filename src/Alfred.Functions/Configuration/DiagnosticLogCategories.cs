using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.ApplicationInsights;

namespace Alfred.Functions.Configuration;

// Which of Alfred's own Information logs reach Application Insights.
//
// The Application Insights worker SDK only forwards Warning and above (its own default rule,
// left in place). The school/portal pipeline is allowlisted at Information so a run's
// progress — entries read, attachments skipped, batches filed — can be read back from App
// Insights when checking that it works. Deliberately NOT global: the personal monitor, chat
// webhook, Gmail, calendar and state services log inbox subjects, chat text and saved facts
// at Information, and those must never be shipped there. Only add categories whose
// Information logs carry school content or counts, never personal data.
public static class DiagnosticLogCategories
{
    public static readonly IReadOnlyList<string> ForwardedAtInformation =
    [
        "Alfred.Functions.Functions.PortalMonitorFunction",
        "Alfred.Functions.Services.Portal",
        "Alfred.Functions.Functions.EmailMonitorFunction",
    ];

    public static ILoggingBuilder AddAlfredDiagnosticLogForwarding(this ILoggingBuilder logging)
    {
        foreach (var category in ForwardedAtInformation)
        {
            logging.AddFilter<ApplicationInsightsLoggerProvider>(category, LogLevel.Information);
        }
        return logging;
    }
}
