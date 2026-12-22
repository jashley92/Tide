using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Operations;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The escalation ladder's settings: each checked as it's saved, laid over the server's at once, audited, and
/// carried in the configuration bundle.</summary>
[Trait(Areas.Trait, Areas.Actions)]
public class EscalationSettingsTests
{
    [Fact]
    public async Task TheLadder_IsSavedChecked_WinsAtOnce_AndIsAudited()
    {
        using var rig = new SettingsRig(new() { ["Notifications:Escalation:Steps"] = "after 5: flag" });
        rig.Now<ReminderOptions>().Escalation.Steps.Should().Be("after 5: flag", "the server's value holds until one is saved");

        await rig.Get<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?>
        {
            [OperationalSettings.Escalation] = "true",
            [OperationalSettings.EscalationScope] = "externalonly",
            [OperationalSettings.EscalationSteps] = "BEFORE 1: remind;after 4: contact, flag",
        });

        var o = rig.Now<ReminderOptions>().Escalation;
        (o.Enabled, o.Scope, o.Steps).Should().Be((true, EscalationScope.ExternalOnly, "before 1: remind; after 4: contact, flag"));
        rig.Now<ReminderOptions>().IsEnabled(ReminderKind.Escalation).Should().BeTrue();
        await using var ctx = rig.Db.Context();
        (await ctx.Settings.SingleAsync(s => s.Key == OperationalSettings.EscalationSteps)).Value.Should().Be("before 1: remind; after 4: contact, flag");
        (await ctx.AuditLog.AnyAsync(a => a.EntityType == nameof(AppSetting) && a.EntityKey == OperationalSettings.EscalationSteps)).Should().BeTrue();
    }

    [Theory]
    [InlineData(OperationalSettings.EscalationScope, "Everything")]
    [InlineData(OperationalSettings.EscalationScope, "1")]
    [InlineData(OperationalSettings.EscalationSteps, "after 61: flag")]
    [InlineData(OperationalSettings.EscalationSteps, "after 3: flag; after 3: flag")]
    [InlineData(OperationalSettings.Escalation, "maybe")]
    public async Task ABadValue_IsRefused_AndNothingIsSaved(string key, string value)
    {
        using var rig = new SettingsRig();
        var save = () => rig.Save(key, value);
        await save.Should().ThrowAsync<ArgumentException>();
        await using var ctx = rig.Db.Context();
        (await ctx.Settings.AnyAsync(s => s.Key == key)).Should().BeFalse();
    }

    [Fact]
    public async Task TheConfigurationBundle_CarriesTheLadder_AndAnImportTakesEffect_SkippingABadOne()
    {
        using var source = new SettingsRig();
        await source.Save(OperationalSettings.EscalationSteps, "due: remind; after 2: raise");
        await source.Save(OperationalSettings.EscalationScope, "PartsOnly");
        var bundle = await source.Get<ConfigBundleService>().ExportAsync();
        bundle.Settings.Should().Contain(new BundleSetting(OperationalSettings.EscalationSteps, "due: remind; after 2: raise"))
            .And.Contain(new BundleSetting(OperationalSettings.EscalationScope, "PartsOnly"));
        SettingsCatalog.Find(OperationalSettings.EscalationSteps)!.EditedIn.Should().Be("admin/teams");

        using var target = new SettingsRig();
        var done = await target.Get<ConfigBundleService>().PreviewAndImportAsync(bundle with
        {
            Settings = [.. bundle.Settings, new BundleSetting(OperationalSettings.Escalation, "sometimes")],
        });
        done.Changes.Single(c => c.Item == OperationalSettings.Escalation).Kind.Should().Be(BundleChangeKind.Skipped);
        done.Changes.Single(c => c.Item == OperationalSettings.EscalationSteps).Kind.Should().Be(BundleChangeKind.Add);
        target.Now<ReminderOptions>().Escalation.Should().Match<EscalationOptions>(o =>
            o.Steps == "due: remind; after 2: raise" && o.Scope == EscalationScope.PartsOnly && !o.Enabled);
    }
}

/// <summary>An app whose server value for the ladder's steps doesn't read (one hand-edited past the most days).</summary>
public sealed class UnreadableLadderApp : TideApp
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting(OperationalSettings.EscalationSteps, "after 99: flag");
    }
}

/// <summary>Teams &amp; SLA over steps that don't read: it warns, and saving the switch or scope doesn't write an empty
/// ladder over them.</summary>
[Trait(Areas.Trait, Areas.Actions)]
public class UnreadableLadderPageTests(UnreadableLadderApp app) : IClassFixture<UnreadableLadderApp>
{
    private async Task<string?> Saved(string key)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        return db.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
    }

    // The page as drawn now: a method called straight, not from a click, doesn't render it again on its own.
    private static async Task<string> Drawn(Rendered<TeamsAdmin> r)
    {
        await r.Renderer.Dispatcher.InvokeAsync(() => typeof(Microsoft.AspNetCore.Components.ComponentBase)
            .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(r.Component, null));
        return await r.Html();
    }

    [Fact]
    public async Task StepsThatDontRead_AreWarnedOf_AndKeptWhenTheRestIsSaved_UntilReplaced()
    {
        await using var r = await RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain("id=\"esc-unreadable\"").And.Contain("The saved steps can't be read, so the ladder climbs nothing.")
            .And.Contain("Step 1").And.NotContain("No steps: the ladder does nothing.");

        r.Component.Escalation.Scope = EscalationScope.PartsOnly;
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.EscalationScope)).Should().Be("PartsOnly");
        (await Saved(OperationalSettings.EscalationSteps)).Should().BeNull("the server's steps aren't overwritten with none");
        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ReminderOptions>>().CurrentValue.Escalation.Steps.Should().Be("after 99: flag");
        (await Drawn(r)).Should().Contain("id=\"esc-unreadable\"", "still unread after the save");

        await r.Click(c => { c.Escalation.UseDefaults(); return c.SaveAll(); });
        (await Saved(OperationalSettings.EscalationSteps)).Should().Be(EscalationLadder.DefaultText, "replaced on purpose, they're saved");
        (await Drawn(r)).Should().NotContain("id=\"esc-unreadable\"");
    }
}

/// <summary>The ladder in the real app: its section on Teams &amp; SLA, the escalation contact on both team forms, and the
/// flag on Today, an action's page and the lists.</summary>
[Trait(Areas.Trait, Areas.Actions)]
public class EscalationPagesTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Owner = new("dev:esc-owner", "Escalation Owner", "ActionOwner");

    private async Task<string?> Saved(string key)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        return db.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
    }

    private async Task<Team> TeamNamed(string name)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<TeamService>().ListAsync()).Single(t => t.Name == name);
    }

    [Fact]
    public async Task TeamsAndSla_EditsTheLadder_AndRefusesABadOne()
    {
        await using var r = await RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var html = await r.Html();
        html.Should().Contain("id=\"esc-title\"").And.Contain("id=\"esc-on\"").And.Contain("id=\"esc-scope-PartsOnly\"")
            .And.Contain("id=\"esc-days-1\"").And.Contain("id=\"esc-when-1\"").And.Contain("id=\"esc-1-remind\"").And.Contain("id=\"esc-4-flag\"")
            .And.Contain("Add step").And.Contain("Use the defaults").And.Contain($"id=\"{Tide.Web.Components.Shared.SettingField.Anchor(OperationalSettings.EscalationSteps)}\"").And.Contain("aria-label=\"Run now: the escalation ladder\"");
        html.Should().NotContain("id=\"rem-on-Escalation\"", "the ladder has its own section, not a reminder switch");

        // Saved off (the shared app's sweep mustn't climb other tests' actions), with its scope and steps.
        var form = r.Component.Escalation;
        form.On.Should().BeFalse("off until it's turned on");
        form.Scope = EscalationScope.ExternalOnly;
        form.Remove(form.Steps[3]);
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.EscalationScope)).Should().Be("ExternalOnly");
        (await Saved(OperationalSettings.EscalationSteps)).Should().Be("before 2: remind; after 3: contact; after 7: raise, flag");
        (await Saved(OperationalSettings.Escalation)).Should().BeNull("left off, as the server has it, it isn't written");
        r.Component.Escalation.On.Should().BeFalse();

        r.Component.Escalation.Steps.Add(new StepRow { When = StepWhen.After, Days = 3, Does = EscalationDoes.CopyContact });
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.EscalationSteps)).Should().Be("before 2: remind; after 3: contact; after 7: raise, flag", "a duplicate is refused whole");
        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts
            .Should().Contain(t => t.IsError && t.Message.Contains("Steps 2 and 4 are the same"));
    }

    // The save bar reads the steps on every render, so a step that can't be saved mustn't throw there: the error card
    // would replace the page, and every change on it not saved would be gone.
    [Fact]
    public async Task ANegativeNumberOfDays_CountsAsAChange_AndIsRefusedOnSave_WithThePageStillThere()
    {
        await using var r = await RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var before = await Saved(OperationalSettings.EscalationSteps);
        await r.Set(c =>
        {
            c.Escalation.On = !c.Escalation.On;
            c.Escalation.Steps[0].Days = -2;
            typeof(Microsoft.AspNetCore.Components.ComponentBase).GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, null);
        });
        (await r.Html()).Should().Contain("2 changes not saved").And.Contain("id=\"esc-days-1\"");

        var saved = true;
        await r.Click(async c => saved = await c.SaveAll());
        saved.Should().BeFalse();
        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts
            .Should().Contain(t => t.IsError && t.Message.Contains("Step 1: a step is 0 to 60 business days"));
        (await Saved(OperationalSettings.EscalationSteps)).Should().Be(before);
        r.Component.ChangedCount.Should().Be(2, "what was changed is still there to correct");
    }

    [Fact]
    public async Task TeamsAndSla_SetsAnInternalTeamsEscalationContact()
    {
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync("Escalation Page Team", null, null);
        var team = await TeamNamed("Escalation Page Team");

        await using var r = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={team.Id}");
        (r.Component.EditForm.EscalationName, r.Component.EditForm.EscalationEmail) = ("Pat Lee", "pat.lee@example.org");
        await r.Click(c => c.Save(team.Id));

        (await TeamNamed("Escalation Page Team")).Should().Match<Team>(t => t.EscalationName == "Pat Lee" && t.EscalationEmail == "pat.lee@example.org");
        await using var again = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={team.Id}");
        (await again.Html()).Should().Contain($"id=\"esc-contact-{team.Id}-name\"").And.Contain("value=\"Pat Lee\"").And.Contain("value=\"pat.lee@example.org\"");
    }

    [Fact]
    public async Task ExternalTeams_KeepTheirEscalationContact_ForWhoeverWorksActions()
    {
        await using var r = await RenderAsync<ExternalTeams>(app, "/teams/external", null, new SignIn("dev:esc-ext", "Ext Owner", "ActionOwner"));
        (await r.Html()).Should().Contain("id=\"new-esc-name\"").And.Contain("id=\"new-esc-email\"");
        await r.Click(c =>
        {
            (c.NewForm.Name, c.NewForm.ContactEmail) = ("Escalation Hosting", "noc@hosting.example");
            (c.NewForm.EscalationName, c.NewForm.EscalationEmail) = ("Morgan", "duty@hosting.example");
            return Task.CompletedTask;
        });
        await r.Click(c => c.Add(confirmOutside: true));   // as Save anyway does, once asked

        var team = await TeamNamed("Escalation Hosting");
        (team.IsExternal, team.EscalationName, team.EscalationEmail).Should().Be((true, "Morgan", "duty@hosting.example"));
        await using var again = await RenderAsync<ExternalTeams>(app, "/teams/external");
        (await again.Html()).Should().Contain("<dt>Escalation contact</dt>").And.Contain("duty@hosting.example");
        await using var editing = await RenderAsync<ExternalTeams>(app, $"/teams/external?edit={team.Id}");
        (await editing.Html()).Should().Contain("data-outside", "its form says the addresses are outside the organization");
    }

    [Fact]
    public async Task AFlaggedAction_IsOnToday_ItsPage_AndTheLists_MarkedEscalated()
    {
        int number;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var teams = scope.ServiceProvider.GetRequiredService<TeamService>();
            var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
            today = actions.Today;
            var team = await teams.AddAsync("Escalation Today Team", null, null);
            await teams.AddMemberAsync(team, Owner.UserId, Owner.Name);
            number = await actions.CreateAsync(new ActionForm { Title = "Escalated: patch the VPN", TeamId = team, DueDate = today.AddDays(-8) });
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            var flagged = await db.Actions.SingleAsync(a => a.Number == number);
            (flagged.EscalatedForDue, flagged.EscalatedAtUtc) = (flagged.DueDate, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        await using (var home = await RenderAsync<Home>(app, "/", null, Owner))
        {
            var html = System.Net.WebUtility.HtmlDecode(await home.Html());
            var at = html.IndexOf("id=\"escalated-h\"", StringComparison.Ordinal);
            at.Should().BePositive("Today lists it for its team");
            at.Should().BeLessThan(html.IndexOf("id=\"team-queue-h\"", StringComparison.Ordinal), "before the queue");
            html[at..].Should().Contain("Escalated: patch the VPN").And.Contain("Escalation Today Team");
        }

        await using (var page = await RenderAsync<ActionPage>(app, "/actions/" + number, new() { ["Number"] = (int?)number }))
            (await page.Html()).Should().Contain("bi-arrow-up-circle-fill").And.Contain(">Escalated</span>");

        ActionRow row;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            row = (await scope.ServiceProvider.GetRequiredService<ActionService>().ListAsync(new ActionFilter(ActionView.Overdue)))
                .Single(x => x.Number == number);
        row.Escalated.Should().BeTrue();
        await using (var table = await RenderAsync<ActionTable>(app, "/actions", new() { ["Rows"] = (IReadOnlyList<ActionRow>)[row], ["Today"] = today }))
            (await table.Html()).Should().Contain(">Escalated</span>");
        await using (var board = await RenderAsync<ActionKanban>(app, "/actions?layout=board", new()
               {
                   ["Board"] = new ActionBoard([row], true, new HashSet<Guid>()), ["Today"] = today,
               }))
            (await board.Html()).Should().Contain(">Escalated</span>");
        await using (var closed = await RenderAsync<ActionTable>(app, "/actions", new()
               {
                   ["Rows"] = (IReadOnlyList<ActionRow>)[row with { Status = ActionStatus.Done }], ["Today"] = today,
               }))
            (await closed.Html()).Should().NotContain(">Escalated</span>", "a closed action isn't escalated, whatever its flag");
    }
}
