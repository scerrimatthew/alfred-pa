using Alfred.Functions.Configuration;
using Xunit;

namespace Alfred.Functions.Tests;

// Two schools feed the school pipeline: Valentina's (SchoolEmailSender) and Aurora's
// (AuroraSchoolEmailSender). These pin the derived sender list, the Gmail query terms
// built from it, and which child an incoming sender maps to — including the degenerate
// configurations (Aurora's sender blank, or the same as Valentina's).
public class AlfredOptionsSchoolSendersTests
{
    private const string Valentina = "noreply@myschoolmanagement.com";
    private const string Aurora = "mis.noreply@gov.mt";

    [Fact]
    public void AuroraSender_DefaultsToTheMinistryMis()
    {
        Assert.Equal(Aurora, new AlfredOptions().AuroraSchoolEmailSender);
    }

    // ---- Sender list ----

    [Fact]
    public void SchoolEmailSenders_ByDefault_ListsValentinasSchoolFirstThenAuroras()
    {
        Assert.Equal(new[] { Valentina, Aurora }, new AlfredOptions().SchoolEmailSenders);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SchoolEmailSenders_BlankAuroraSender_IsLeftOut(string auroraSender)
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = auroraSender };

        Assert.Equal(new[] { Valentina }, options.SchoolEmailSenders);
    }

    [Theory]
    [InlineData(Valentina)]
    [InlineData("NoReply@MySchoolManagement.com")]
    [InlineData("  noreply@myschoolmanagement.com ")]
    public void SchoolEmailSenders_AuroraSenderSameAsValentinas_IsListedOnce(string auroraSender)
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = auroraSender };

        Assert.Equal(new[] { Valentina }, options.SchoolEmailSenders);
    }

    [Fact]
    public void SchoolEmailSenders_TrimsWhitespace()
    {
        var options = new AlfredOptions
        {
            SchoolEmailSender = "  school@example.com ",
            AuroraSchoolEmailSender = "\tkinder@example.com  "
        };

        Assert.Equal(new[] { "school@example.com", "kinder@example.com" }, options.SchoolEmailSenders);
    }

    [Fact]
    public void SchoolEmailSenders_BlankValentinaSender_LeavesOnlyAuroras()
    {
        var options = new AlfredOptions { SchoolEmailSender = "" };

        Assert.Equal(new[] { Aurora }, options.SchoolEmailSenders);
    }

    // ---- Gmail query terms ----

    [Fact]
    public void SchoolSenderQuery_TwoSenders_IsAGmailOrGroup()
    {
        Assert.Equal($"{{from:{Valentina} from:{Aurora}}}", new AlfredOptions().SchoolSenderQuery);
    }

    [Fact]
    public void SchoolSenderQuery_OneSender_IsAPlainFromTerm()
    {
        // Exactly the pre-Aurora query shape — no braces
        var options = new AlfredOptions { AuroraSchoolEmailSender = "" };

        Assert.Equal($"from:{Valentina}", options.SchoolSenderQuery);
    }

    [Fact]
    public void SchoolSenderQuery_AuroraSenderSameAsValentinas_IsAPlainFromTerm()
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = Valentina.ToUpperInvariant() };

        Assert.Equal($"from:{Valentina}", options.SchoolSenderQuery);
    }

    [Fact]
    public void SchoolSenderQuery_UsesTrimmedSenders()
    {
        var options = new AlfredOptions { SchoolEmailSender = " a@x.com ", AuroraSchoolEmailSender = " b@y.com " };

        Assert.Equal("{from:a@x.com from:b@y.com}", options.SchoolSenderQuery);
    }

    [Fact]
    public void SchoolSenderExclusion_ExcludesEverySchoolSender()
    {
        Assert.Equal($"-from:{Valentina} -from:{Aurora}", new AlfredOptions().SchoolSenderExclusion);
    }

    [Fact]
    public void SchoolSenderExclusion_BlankAuroraSender_ExcludesOnlyValentinas()
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = " " };

        Assert.Equal($"-from:{Valentina}", options.SchoolSenderExclusion);
    }

    // ---- Which child a sender maps to ----

    [Theory]
    [InlineData(Aurora)]
    [InlineData("MIS.NoReply@GOV.MT")]
    [InlineData("  mis.noreply@gov.mt  ")]
    public void ChildForSender_AurorasSchool_IsAurora(string sender)
    {
        Assert.Equal("Aurora", new AlfredOptions().ChildForSender(sender));
    }

    [Theory]
    [InlineData(Valentina)]
    [InlineData("someone@example.com")]
    [InlineData("noreply@gov.mt")]        // a different gov.mt sender is not her school
    [InlineData("mis.noreply@gov.mt.evil.com")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ChildForSender_AnyOtherSender_IsNull(string? sender)
    {
        Assert.Null(new AlfredOptions().ChildForSender(sender));
    }

    [Fact]
    public void ChildForSender_ConfiguredSenderWithStrayCaseAndWhitespace_StillMatches()
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = "  MIS.noreply@Gov.mt " };

        Assert.Equal("Aurora", options.ChildForSender(Aurora));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ChildForSender_AuroraSenderBlank_NeverAurora(string auroraSender)
    {
        var options = new AlfredOptions { AuroraSchoolEmailSender = auroraSender };

        Assert.Null(options.ChildForSender(Aurora));
        Assert.Null(options.ChildForSender(""));
        Assert.Null(options.ChildForSender(Valentina));
    }

    [Fact]
    public void ChildForSender_AuroraSenderSameAsValentinas_TreatsEverythingAsValentinas()
    {
        // A misconfiguration must not reclassify all of Valentina's mail as Aurora's
        var options = new AlfredOptions { AuroraSchoolEmailSender = " NOREPLY@myschoolmanagement.com" };

        Assert.Null(options.ChildForSender(Valentina));
    }
}
