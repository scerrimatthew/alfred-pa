namespace Alfred.Functions.Configuration;

// Login for the school's MySchool portal (Sacred Heart College's msm.io instance).
// Set as app settings MySchool__Email / MySchool__Password; the PortalMonitor stays
// off until both are present.
public class MySchoolOptions
{
    public const string SectionName = "MySchool";

    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://sacredheartcollege.msm.io";

    // Entries summarized per run — the first runs drain the existing backlog
    public int MaxEntriesPerRun { get; set; } = 10;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Email) && !string.IsNullOrWhiteSpace(Password);
}
