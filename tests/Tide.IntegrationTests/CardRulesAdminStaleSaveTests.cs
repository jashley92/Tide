using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>
/// Two administrators on Administration > Card rules at once. The editor saved every field of the rule from the form, so a
/// colleague's change made since (the rule turned off) was put back, and a rule they deleted came back as a new one.
/// </summary>
[Trait(Areas.Trait, Areas.Actions)]
public class CardRulesAdminStaleSaveTests(TideApp app) : IClassFixture<TideApp>
{
    // Admin B, in a request of their own.
    private async Task<T> AsColleague<T>(Func<CardRuleService, Task<T>> change)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        return await change(scope.ServiceProvider.GetRequiredService<CardRuleService>());
    }

    private Task<IReadOnlyList<ActionCardRule>> Saved() => AsColleague(s => s.ListAsync(includeInactive: true));

    private static List<string> Toasts(ComponentHarness.Rendered<CardRulesAdmin> page) =>
        page.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Select(t => t.Message).ToList();

    [Fact]
    public async Task SavingARule_OnAnEditorOpenedBefore_DoesNotTurnBackOnARuleAColleagueTurnedOff()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var id = await AsColleague(s => s.SaveAsync(new ActionCardRule { Name = "Late " + tag, Colour = CardColour.Red, Sla = CardRuleSla.Overdue }));
        await using var page = await ComponentHarness.RenderAsync<CardRulesAdmin>(app, "/admin/card-rules");
        await page.Click(p => { p.Edit(p.Rules.Single(r => r.Id == id)); return Task.CompletedTask; });

        await AsColleague(async s =>
        {
            var was = (await s.ListAsync(includeInactive: true)).Single(r => r.Id == id);
            var off = new ActionCardRule { Id = id, Name = was.Name, Colour = was.Colour, Sla = was.Sla, IsActive = false };
            return await s.SaveAsync(off, loaded: was);   // B turns it off
        });
        await page.Click(p =>
        {
            p.Editing!.Colour = CardColour.Amber;   // A changes only its colour
            return p.Save();
        });

        var rule = (await Saved()).Single(r => r.Id == id);
        rule.Colour.Should().Be(CardColour.Amber);
        rule.IsActive.Should().BeFalse("A didn't change whether it's on, so the colleague's turning it off stands");
    }

    [Fact]
    public async Task SavingARuleAColleagueDeletedSince_IsRefused_AndDoesNotBringItBack()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var id = await AsColleague(s => s.SaveAsync(new ActionCardRule { Name = "Gone " + tag, Unassigned = true }));
        await using var page = await ComponentHarness.RenderAsync<CardRulesAdmin>(app, "/admin/card-rules");
        await page.Click(p => { p.Edit(p.Rules.Single(r => r.Id == id)); return Task.CompletedTask; });

        await AsColleague(async s => { await s.DeleteAsync(id); return true; });
        await page.Click(p =>
        {
            p.Editing!.Colour = CardColour.Purple;
            return p.Save();
        });

        (await Saved()).Should().NotContain(r => r.Name == "Gone " + tag, "a rule deleted since the editor opened isn't added back");
        Toasts(page).Should().Contain(m => m.Contains("deleted", StringComparison.Ordinal));
        page.Component.Editing.Should().NotBeNull("the editor stays open, so nothing typed is lost without a word");
    }
}
