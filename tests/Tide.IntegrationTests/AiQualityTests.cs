using System.Net;
using AwesomeAssertions;
using Tide.Application.Assist;
using Tide.Application.Security;
using Tide.Application.Trends;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>
/// AI quality (epic 18.1): the drafts of a window summed per kind, provider, model and prompt version, and by month, from
/// <c>AiDrafts</c> alone, for administrators only.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AiQualityTests : IDisposable
{
    // 15:00 UTC on Wednesday 10 December 2026: 10:00 in New York.
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new(time: new TestClock(Now));

    public AiQualityTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private static AiDraft Draft(int daysAgo, AiDraftKind kind = AiDraftKind.Article, string provider = AiOptions.AzureOpenAI, string model = "gpt-5-mini",
        int version = 2, int offered = 0, int accepted = 0, int rejected = 0, int? bullets = null, int? unsupported = null, int? dropped = null, int? numbers = null) =>
        new()
        {
            Kind = kind, Provider = provider, Model = model, PromptVersion = version, InputHash = new string('a', 64), InputTlp = TlpLevel.Clear,
            Subject = kind == AiDraftKind.Article ? null : "2026-11/headlines",
            Offered = offered, Accepted = accepted, Rejected = rejected, Bullets = bullets, UnsupportedBullets = unsupported, Dropped = dropped, UnknownNumbers = numbers,
            CreatedAtUtc = Now.AddDays(-daysAgo), CreatedBy = "dev:robin",
        };

    // Straight into the table, as the stamps would date them now.
    private async Task Seed(params AiDraft[] drafts)
    {
        await using var ctx = _db.PlainContext();
        ctx.AiDrafts.AddRange(drafts);
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task TheLast90Days_AreSummedPerKindProviderModelAndPromptVersion()
    {
        await Seed(
            Draft(1, offered: 7, accepted: 3, rejected: 1, bullets: 6, unsupported: 2, dropped: 1),
            Draft(20, offered: 5, accepted: 2, rejected: 2, bullets: 4, unsupported: 0, dropped: 0),
            Draft(3, provider: SuggestionPipeline.Pasted, model: "", offered: 4, accepted: 4),
            Draft(5, version: 1, offered: 3, rejected: 3),
            Draft(2, kind: AiDraftKind.ReportAssessment, version: 1, offered: 1, accepted: 1, numbers: 2),
            Draft(120, offered: 9, accepted: 9, bullets: 5, unsupported: 5));

        var report = await _db.AiQuality().BuildAsync();

        report.Days.Should().Be(90);
        (report.From, report.To).Should().Be((new DateOnly(2026, 9, 12), new DateOnly(2026, 12, 10)));
        report.Rows.Select(r => (r.Key.Kind, r.Key.Provider, r.Key.Model, r.Key.PromptVersion, r.Total.Drafts)).Should().Equal(
            (AiDraftKind.Article, AiOptions.AzureOpenAI, "gpt-5-mini", 2, 2),
            (AiDraftKind.Article, AiOptions.AzureOpenAI, "gpt-5-mini", 1, 1),
            (AiDraftKind.Article, SuggestionPipeline.Pasted, "", 2, 1),
            (AiDraftKind.ReportAssessment, AiOptions.AzureOpenAI, "gpt-5-mini", 1, 1));
        var azure = report.Rows[0].Total;
        (azure.Offered, azure.Accepted, azure.Rejected, azure.AcceptanceRate).Should().Be((12, 5, 3, 62.5), "the 120-day-old draft is outside the window");
        (azure.Bullets, azure.UnsupportedBullets, azure.UnsupportedShare, azure.Dropped).Should().Be((10, 2, 20.0, 1));
        report.Rows[1].Total.AcceptanceRate.Should().Be(0);
        report.Rows[3].Total.UnknownNumbers.Should().Be(2);
        report.Rows[3].Total.UnsupportedShare.Should().BeNull("a report assessment has no bullets");
        (report.Total.Drafts, report.Total.Accepted, report.Total.Rejected).Should().Be((5, 10, 6));
        (report.Total.Checked, report.Total.PartlyChecked).Should().Be((3, true), "two drafts were made before check results were kept");
        (azure.Checked, azure.PartlyChecked).Should().Be((2, false));
    }

    [Fact]
    public async Task NoBulletsChecked_IsTold_FromNoChecksKept()
    {
        await Seed(Draft(1, offered: 1, bullets: 0, unsupported: 0, dropped: 0), Draft(2, version: 1, offered: 1));

        var report = await _db.AiQuality().BuildAsync();

        var (none, unkept) = (report.Rows[0].Total, report.Rows[1].Total);
        (none.Checked, none.Bullets, none.UnsupportedShare).Should().Be((1, 0, null));
        (unkept.Checked, unkept.Bullets).Should().Be((0, null));
        AiQualityPanel.Flagged(none).Should().Be("0 bullets");
        AiQualityPanel.Flagged(unkept).Should().Be("—");
    }

    [Fact]
    public async Task TheSameFigures_ComeByMonth_AndAShorterWindowLeavesOutWhatsOlder()
    {
        await Seed(Draft(1, offered: 4, accepted: 1, rejected: 1), Draft(12, offered: 4, accepted: 2), Draft(45, offered: 2, rejected: 2));

        var report = await _db.AiQuality().BuildAsync(days: 90);
        report.Months.Select(m => m.Key).Should().Equal("2026-09", "2026-10", "2026-11", "2026-12");
        var row = report.Rows.Single();
        row.ByMonth.Select(m => (m.Month.Key, m.Figures.Drafts, m.Figures.Accepted, m.Figures.Rejected)).Should().Equal(
            ("2026-09", 0, 0, 0), ("2026-10", 1, 0, 2), ("2026-11", 1, 2, 0), ("2026-12", 1, 1, 1));
        report.ByMonth.Select(m => m.Figures.Drafts).Should().Equal(0, 1, 1, 1);

        var month = await _db.AiQuality().BuildAsync(days: 30);
        month.Rows.Single().Total.Drafts.Should().Be(2);
        month.Months.Select(m => m.Key).Should().Equal("2026-11", "2026-12");
        (await _db.AiQuality().BuildAsync(days: 17)).Days.Should().Be(90, "only the offered windows are read");
    }

    [Fact]
    public async Task TheCsv_HasARowPerMonthForEachKindProviderModelAndVersion()
    {
        await Seed(Draft(1, offered: 7, accepted: 3, rejected: 1, bullets: 6, unsupported: 2, dropped: 1),
            Draft(2, kind: AiDraftKind.TitleLine, model: "=cmd", version: 1, offered: 1, accepted: 1, numbers: 1));

        var csv = AiQualityService.ToCsv(await _db.AiQuality().BuildAsync(days: 30)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        csv[0].Should().Be("month,kind,provider,model,prompt_version,drafts,offered,accepted,rejected,acceptance_percent,checked_drafts,bullets,unsupported_bullets,"
            + "unsupported_percent,dropped,unknown_numbers");
        csv.Should().Contain("2026-12,Article,AzureOpenAI,gpt-5-mini,2,1,7,3,1,75,1,6,2,33.3,1,");
        csv.Should().Contain("2026-12,TitleLine,AzureOpenAI,'=cmd,1,1,1,1,0,100,1,,,,,1", "a model's name can't start a formula");
        csv.Should().Contain("2026-11,Article,AzureOpenAI,gpt-5-mini,2,0,0,0,0,,0,,,,,", "every month of the window has its row");
    }

    [Theory]
    [InlineData(AppRole.Analyst)]
    [InlineData(AppRole.Manager)]
    [InlineData(AppRole.Reader)]
    public async Task OnlyAnAdministrator_ReadsIt(AppRole role)
    {
        _db.User.Roles = new HashSet<AppRole> { role };
        await FluentActions.Invoking(() => _db.AiQuality().BuildAsync()).Should().ThrowAsync<ForbiddenException>();
    }
}

/// <summary>Diagnostics' AI quality section and its CSV over HTTP: an administrator's, refused to an analyst and never in their navigation.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AiQualityPageTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task ThePage_AndItsCsv_OpenForAnAdministrator_AndArePartOfAdministration()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/system?item=ai-quality");
        html.Should().Contain("id=\"ai-quality\"").And.Contain("href=\"admin/ai-quality/export.csv?days=90\"");
        var csv = await app.CreateClient().GetAsync("/admin/ai-quality/export.csv?days=30");
        csv.StatusCode.Should().Be(HttpStatusCode.OK);
        csv.Content.Headers.ContentDisposition!.FileName.Should().StartWith("tide-ai-quality-").And.EndWith("-30d.csv");
        Tide.Web.Components.Layout.AdminLayout.Moved("admin/ai-quality").Should().Be("admin/system?item=ai-quality#" + Tide.Web.Components.Pages.Admin.AiQualityPanel.Id);
    }
}

public class AiQualityAnalystTests(Audit.AnalystApp app) : IClassFixture<Audit.AnalystApp>
{
    [Fact]
    public async Task AnAnalyst_IsRefusedThePageAndTheCsv_AndIsntShownIt()
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        var page = await client.GetAsync("/admin/ai-quality");
        page.StatusCode.Should().Be(HttpStatusCode.Redirect);
        page.Headers.Location!.OriginalString.Should().StartWith("/access-denied?from=");
        (await client.GetAsync("/admin/ai-quality/export.csv")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetStringAsync("/")).Should().NotContain("ai-quality").And.NotContain("href=\"admin\"");
    }
}
