using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Distribution;
using Tide.Application.Operations;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The confidence labels as operational settings (epic 02): an administrator renames Low, Moderate and High and edits
/// what each means; the labels stay distinct; the configuration bundle carries them; and what shows a level uses them.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class ConfidenceLabelSettingsTests
{
    private const string Renamed = "Low=Unlikely; Moderate=Roughly even; High=Almost certain";

    [Fact]
    public async Task ASave_TakesEffectAtOnce_InTheLabelsAndTheRenderer()
    {
        using var rig = new SettingsRig();
        rig.Get<ConfidenceLabels>().Label(Confidence.High).Should().Be("High", "ICD 203's words until an administrator saves others");

        await rig.Get<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?>
        {
            [OperationalSettings.ConfidenceLabels] = Renamed,
            [OperationalSettings.ConfidenceHighDescription] = "Two vendors and our own telemetry agree.",
        });

        var words = rig.Get<ConfidenceLabels>();
        words.Label(Confidence.High).Should().Be("Almost certain");
        words.Description(Confidence.High).Should().Be("Two vendors and our own telemetry agree.");
        words.Description(Confidence.Low).Should().Be(ConfidenceLabels.Standard.Description(Confidence.Low));
        var a = new Article { Title = "Edge VPN", Tlp = TlpLevel.Clear, Bluf = "Patch.", Confidence = Confidence.Moderate };
        var brief = new Brief { BriefDate = new DateOnly(2026, 12, 10), AnalystName = "Analyst", Items = [new BriefItem { Article = a, ArticleId = a.Id }] };
        rig.Get<BriefRenderer>().Render(BriefEditions.Build(brief, Edition.Team, TlpLevel.Amber), new BriefRenderContext("CTI", null, null, _ => ""))
            .EmailHtml.Should().Contain("Confidence: Roughly even");
    }

    [Fact]
    public async Task LabelsThatAreTheSame_IgnoringCase_AreRefused_AndNothingIsSaved()
    {
        using var rig = new SettingsRig();
        var save = () => rig.Get<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?>
        {
            [OperationalSettings.ConfidenceLowDescription] = "Thin.",
            [OperationalSettings.ConfidenceLabels] = "Low=Likely; Moderate=Even; High=likely",
        });

        await save.Should().ThrowAsync<ArgumentException>().WithMessage("*must differ*");
        await using var ctx = rig.Db.Context();
        ctx.Settings.Should().BeEmpty();
        rig.Get<ConfidenceLabels>().Label(Confidence.Low).Should().Be("Low");
    }

    [Fact]
    public async Task OnlyAnAdministrator_RenamesThem()
    {
        using var rig = new SettingsRig();
        rig.Db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };

        await rig.Invoking(r => r.Save(OperationalSettings.ConfidenceLabels, Renamed)).Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task TheConfigurationBundle_CarriesThem_AndAnImportChecksThem()
    {
        using var source = new SettingsRig();
        await source.Save(OperationalSettings.ConfidenceLabels, Renamed);
        await source.Save(OperationalSettings.ConfidenceModerateDescription, "Credible, not yet corroborated.");
        var bundle = await source.Get<ConfigBundleService>().ExportAsync();
        bundle.Settings.Should().Contain(new BundleSetting(OperationalSettings.ConfidenceLabels, Renamed))
            .And.Contain(new BundleSetting(OperationalSettings.ConfidenceModerateDescription, "Credible, not yet corroborated."));

        using var target = new SettingsRig();
        var done = await target.Get<ConfigBundleService>().PreviewAndImportAsync(bundle);
        done.Changes.Single(c => c.Item == OperationalSettings.ConfidenceLabels).Kind.Should().Be(BundleChangeKind.Add);
        target.Get<ConfidenceLabels>().Label(Confidence.Moderate).Should().Be("Roughly even", "an import takes effect at once");
        target.Get<ConfidenceLabels>().Description(Confidence.Moderate).Should().Be("Credible, not yet corroborated.");

        using var other = new SettingsRig();
        var tampered = bundle with { Settings = [new BundleSetting(OperationalSettings.ConfidenceLabels, "Low=Same; Moderate=SAME; High=Likely")] };
        (await other.Get<ConfigBundleService>().PreviewAndImportAsync(tampered)).Changes
            .Single(c => c.Item == OperationalSettings.ConfidenceLabels).Kind.Should().Be(BundleChangeKind.Skipped);
        other.Get<ConfidenceLabels>().Label(Confidence.Low).Should().Be("Low");
    }
}

/// <summary>The confidence labels on Organization settings, and in the editor and its reader preview once saved.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class ConfidenceLabelPagesTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task OrganizationSettings_RenamesTheLevels_AndTheEditorAndPreviewUseTheNewWords()
    {
        Guid id;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync("Labelled confidence article", "Vendor", null, TlpLevel.Clear);
            var form = ArticleForm.From((await articles.GetAsync(id))!);
            form.Bluf = "Exploited in the wild.";
            form.Confidence = Confidence.High;
            await articles.SaveAsync(form);
        }
        try
        {
            await using (var page = await RenderAsync<OrganizationAdmin>(app, "/admin/organization?item=confidence"))
            {
                (await page.Html()).Should().Contain("id=\"conf-title\"").And.Contain("id=\"conf-label-high\"").And.Contain("value=\"High\"")
                    .And.Contain("What Moderate means");
                await page.Click(p =>
                {
                    p.ConfidenceLabel[Confidence.High] = "Almost certain";
                    p.ConfidenceDescription[Confidence.High] = "Corroborated, and we've seen it ourselves.";
                    return p.SaveConfidence();
                });
            }
            await using (var scope = app.Services.CreateAsyncScope())
                scope.ServiceProvider.GetRequiredService<ConfidenceLabels>().LabelsValue.Should().Be("Low=Low; Moderate=Moderate; High=Almost certain");

            await using var editor = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{id}", new() { ["Id"] = id });
            var html = await editor.HtmlOnce("conf-means");
            html.Should().Contain(">Almost certain</option>").And.Contain("Corroborated, and we&#x27;ve seen it ourselves.");
            await using var preview = await RenderAsync<EditionArticleView>(app, $"/articles/{id}", new()
            {
                ["Article"] = BriefEditions.BuildArticle(await ArticleOf(id), Edition.Public, TlpLevel.Green),
            });
            (await preview.Html()).Should().Contain("Confidence: Almost certain");
        }
        finally
        {
            await using var scope = SignedIn(app, SignIn.Analyst);
            await scope.ServiceProvider.GetRequiredService<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?>
            {
                [OperationalSettings.ConfidenceLabels] = ConfidenceLabels.Standard.LabelsValue,
                [OperationalSettings.ConfidenceHighDescription] = ConfidenceLabels.Standard.Description(Confidence.High),
            });
        }
    }

    private async Task<Article> ArticleOf(Guid id)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<ArticleService>().GetAsync(id))!;
    }
}
