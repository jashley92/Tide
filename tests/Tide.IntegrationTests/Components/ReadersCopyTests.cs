using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The one preview of a brief or a flash (ReadersCopy): the renderer's web copy of the edition, drawn again only when the
/// copy changes (a flash's reason as it's typed), and no copy at all for an edition with nothing in it.
/// </summary>
public sealed class ReadersCopyTests : ComponentTest
{
    private readonly BriefRenderer _renderer = new(new MarkdownService());

    public ReadersCopyTests() => Services.AddSingleton(_renderer);

    private static readonly BriefRenderContext Context = new("CTI", null, null, img => "files/" + img.Shot.FileId);

    private static EditionCopy Flash(string? reason = null)
    {
        var article = new Article { Title = "Gateway flaw exploited", Tlp = TlpLevel.Clear, Bluf = "Patch the gateway today." };
        var cut = BriefEditions.WithFlashReason(BriefEditions.Flash(article, new DateOnly(2026, 12, 16), "Robin Analyst", Edition.Team, TlpLevel.AmberStrict), reason);
        return new EditionCopy(cut, Context, []);
    }

    [Fact]
    public void ItDrawsTheRenderersWebCopy_InARegionNamedForIt_AndAgainWhenTheReasonChanges()
    {
        var copy = Flash();
        var cut = Render<ReadersCopy>(p => p.Add(x => x.Copy, copy).Add(x => x.Label, "The flash as readers get it"));

        var region = cut.Find("[role=region]");
        region.GetAttribute("aria-label").Should().Be("The flash as readers get it");
        region.ClassList.Should().Contain("tide-published");
        region.InnerHtml.MarkupMatches(_renderer.WebCopy(copy));

        var reasoned = copy with { Edition = BriefEditions.WithFlashReason(copy.Edition, "Exploited at a partner.") };
        cut.Render(p => p.Add(x => x.Copy, reasoned));
        cut.Find("[role=region]").InnerHtml.MarkupMatches(_renderer.WebCopy(reasoned));
        cut.Find("[role=region]").TextContent.Should().Contain("Exploited at a partner.");
    }

    [Fact]
    public void AnEditionWithNothingInIt_IsThePagesEmptyState_NotACopy()
    {
        var brief = new Brief { BriefDate = new DateOnly(2026, 12, 16), AnalystName = "Robin" };
        var amber = new Article { Title = "Partner-only", Tlp = TlpLevel.Amber, Bluf = "x" };
        brief.Items.Add(new BriefItem { Article = amber, ArticleId = amber.Id });
        var cut = Render<ReadersCopy>(p => p.Add(x => x.Copy, new EditionCopy(BriefEditions.Build(brief, Edition.Public, TlpLevel.Green), Context, [])));

        cut.FindAll("[role=region]").Should().BeEmpty("an empty edition is never sent");
        cut.Markup.Should().Contain("Nothing in this edition: every article is above TLP:GREEN");
    }
}
