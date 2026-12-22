using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Adversaries;
using Tide.Application.Stack;
using Tide.Domain.Entities;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// A profile's or product's own one-click steps in the rail (Watch, Stop watching, Retire, Bring back) keep what's typed
/// in its About it form, as a colleague's change does: the analyst's unsaved edits aren't thrown away.
/// </summary>
[Trait(Areas.Trait, Areas.Library)]
public class LibraryOwnStepTests(TideApp app) : IClassFixture<TideApp>
{
    private static Task Step<T>(T page, string method, bool on) =>
        (Task)typeof(T).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [on])!;

    private async Task<Guid> NewProfile()
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<AdversaryService>()
            .SaveAsync(new AdversaryForm { Name = "R8 Own " + Guid.NewGuid().ToString("N")[..8], Notes = "Saved notes", Sectors = "Retail" });
    }

    private async Task<Guid> NewProduct()
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<StackService>()
            .SaveAsync(new StackForm { Name = "R8 Own " + Guid.NewGuid().ToString("N")[..8], Notes = "Saved notes" });
    }

    private async Task<Adversary> SavedProfile(Guid id)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<AdversaryService>().GetAsync(id))!.Adversary;
    }

    private async Task<StackProduct> SavedProduct(Guid id)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<StackService>().GetAsync(id))!.Product;
    }

    // A colleague's service that saves through the page's own origin, which its live feed skips: the page doesn't hear it.
    private static TService Unheard<TService, TPage>(AsyncServiceScope robin, Rendered<TPage> page) where TPage : IComponent =>
        ActivatorUtilities.CreateInstance<TService>(robin.ServiceProvider, page.Scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>());

    private static readonly SignIn Colleague = new("dev:r4-own-robin", "Robin", "Analyst");

    [Theory]
    [InlineData("Watch")]
    [InlineData("Retire")]
    public async Task AProfilesOwnStep_JustAfterAColleaguesSave_LeavesSaveRefused_AndSaysSo(string step)
    {
        var id = await NewProfile();
        await using var page = await RenderAsync<AdversariesPage>(app, $"/adversaries/{id}", new() { ["Id"] = id });
        await page.Set(p => p.Form!.Sectors = "Typed sectors");
        await using var robin = SignedIn(app, Colleague);
        var theirs = Unheard<AdversaryService, AdversariesPage>(robin, page);
        var form = AdversaryForm.From((await theirs.GetAsync(id))!.Adversary);
        form.Notes = "Robin's notes";
        await theirs.SaveAsync(form);

        await page.Click(p => Step(p, step, true));

        page.Component.Form!.Sectors.Should().Be("Typed sectors");
        page.Component.ChangedBy.Should().Be("Someone else", "the page read their save, and the form is from before it");
        await page.Click(p => p.Save());
        (await SavedProfile(id)).Notes.Should().Be("Robin's notes", "saving the older form over it is refused");
    }

    [Fact]
    public async Task RetiringAProduct_JustAfterAColleaguesSave_LeavesSaveRefused_AndSaysSo()
    {
        var id = await NewProduct();
        await using var page = await RenderAsync<StackPage>(app, $"/stack/{id}", new() { ["Id"] = id });
        await page.Set(p => p.Form!.Versions = "Typed versions");
        await using var robin = SignedIn(app, Colleague);
        var theirs = Unheard<StackService, StackPage>(robin, page);
        var form = StackForm.From((await theirs.GetAsync(id))!.Product);
        form.Notes = "Robin's notes";
        await theirs.SaveAsync(form);

        await page.Click(p => Step(p, "Retire", true));

        page.Component.Form!.Versions.Should().Be("Typed versions");
        page.Component.ChangedBy.Should().Be("Someone else", "the page read their save, and the form is from before it");
        await page.Click(p => p.Save());
        (await SavedProduct(id)).Notes.Should().Be("Robin's notes", "saving the older form over it is refused");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetiringThenSaving_WithNoOneElsesSave_Works(bool profile)
    {
        if (profile)
        {
            var id = await NewProfile();
            await using var page = await RenderAsync<AdversariesPage>(app, $"/adversaries/{id}", new() { ["Id"] = id });
            await page.Set(p => p.Form!.Notes = "Typed, not saved");
            await page.Click(p => Step(p, "Retire", true));
            page.Component.ChangedBy.Should().BeNull();
            await page.Click(p => p.Save());
            (await SavedProfile(id)).Notes.Should().Be("Typed, not saved");
        }
        else
        {
            var id = await NewProduct();
            await using var page = await RenderAsync<StackPage>(app, $"/stack/{id}", new() { ["Id"] = id });
            await page.Set(p => p.Form!.Notes = "Typed, not saved");
            await page.Click(p => Step(p, "Retire", true));
            page.Component.ChangedBy.Should().BeNull();
            await page.Click(p => p.Save());
            (await SavedProduct(id)).Notes.Should().Be("Typed, not saved");
        }
    }

    [Fact]
    public async Task WatchingAProfile_KeepsWhatsTypedInItsForm()
    {
        var id = await NewProfile();
        await using var page = await RenderAsync<AdversariesPage>(app, $"/adversaries/{id}", new() { ["Id"] = id });
        await page.Click(p => { p.Form!.Notes = "Typed, not saved"; p.Form.Sectors = "Typed sectors"; return Task.CompletedTask; });

        await page.Click(p => Step(p, "Watch", true));

        page.Component.Detail!.Adversary.Watched.Should().BeTrue();
        page.Component.Form!.Notes.Should().Be("Typed, not saved", "the page's own Watch doesn't throw away what's typed");
        page.Component.Form.Sectors.Should().Be("Typed sectors");

        // Saving it then isn't refused as stale, and doesn't turn the watch back off.
        await page.Click(p => p.Save());
        await using var scope = SignedIn(app, SignIn.Analyst);
        var saved = (await scope.ServiceProvider.GetRequiredService<AdversaryService>().GetAsync(id))!.Adversary;
        saved.Notes.Should().Be("Typed, not saved");
        saved.Watched.Should().BeTrue();
    }

    [Fact]
    public async Task RetiringAProfile_KeepsWhatsTypedInItsForm()
    {
        var id = await NewProfile();
        await using var page = await RenderAsync<AdversariesPage>(app, $"/adversaries/{id}", new() { ["Id"] = id });
        await page.Click(p => { p.Form!.Notes = "Typed, not saved"; return Task.CompletedTask; });

        await page.Click(p => Step(p, "Retire", true));

        page.Component.Detail!.Adversary.IsRetired.Should().BeTrue();
        page.Component.Form!.Notes.Should().Be("Typed, not saved", "the page's own Retire doesn't throw away what's typed");
    }

    [Fact]
    public async Task RetiringAProduct_KeepsWhatsTypedInItsForm()
    {
        var id = await NewProduct();
        await using var page = await RenderAsync<StackPage>(app, $"/stack/{id}", new() { ["Id"] = id });
        await page.Click(p => { p.Form!.Notes = "Typed, not saved"; return Task.CompletedTask; });

        await page.Click(p => Step(p, "Retire", true));

        page.Component.Detail!.Product.IsRetired.Should().BeTrue();
        page.Component.Form!.Notes.Should().Be("Typed, not saved", "the page's own Retire doesn't throw away what's typed");
    }
}
