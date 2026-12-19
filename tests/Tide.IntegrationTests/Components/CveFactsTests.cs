using AwesomeAssertions;
using Bunit;
using Tide.Application.Intake;
using Tide.Domain.Entities;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>The CVE lookup's facts: everything TIDE's record keeps, in words, and "Not known" where a source hasn't answered.</summary>
public sealed class CveFactsTests : ComponentTest
{
    private Dictionary<string, string> Facts(CveRecord record) =>
        Render<CveFacts>(p => p.Add(x => x.Record, record)).FindAll(".tide-fact")
            .ToDictionary(f => f.QuerySelector("dt")!.TextContent, f => string.Join(" | ", f.QuerySelectorAll("dd").Select(d => d.TextContent.Trim())));

    [Fact]
    public void AFullRecord_SaysEveryFact()
    {
        var facts = Facts(new CveRecord
        {
            CveId = "CVE-2026-1", Vendor = "Ivanti", Product = "Connect Secure", CvssScore = 9.1m, CvssSeverity = "CRITICAL",
            CvssVector = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", EpssScore = 0.941m, EpssPercentile = 0.992m,
            IsKev = true, KevAddedDate = new DateOnly(2026, 10, 28), KevDueDate = new DateOnly(2026, 11, 18), KevRansomware = true,
            SsvcExploitation = CveParsers.SsvcActive, NvdPublishedAtUtc = new DateTimeOffset(2026, 10, 20, 23, 0, 0, TimeSpan.Zero),
        });

        facts.Should().Equal(new Dictionary<string, string>
        {
            ["Affects"] = "Ivanti Connect Secure",
            ["CVSS"] = "9.1 CRITICAL | CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H",
            ["EPSS"] = "94.1% | 99th percentile",
            ["CISA KEV"] = "Known exploited | Since 2026-10-28, due 2026-11-18, ransomware use",
            ["CISA exploitation"] = "Active",
            ["NVD published"] = "2026-10-20",
        });
    }

    [Fact]
    public void AnEmptyRecord_SaysWhatIsntKnown()
    {
        var facts = Facts(new CveRecord { CveId = "CVE-2026-2", SsvcExploitation = CveParsers.SsvcPoc });

        facts.Values.Should().Equal("Not known", "Not known", "Not known", "Not listed", "Proof of concept", "Not known");
        CveFacts.Exploitation(null).Should().Be("Not assessed");
        CveFacts.Exploitation(CveParsers.SsvcNone).Should().Be("None known");
    }
}
