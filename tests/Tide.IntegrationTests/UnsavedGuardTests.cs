using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Settings;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Something typed and not saved isn't lost to a stray link: UnsavedGuard asks (Save and leave when there's one save,
/// Discard and leave, Stay), several guards on a page ask one at a time, and the pages that hold a draft say when they
/// do. The "won't be emailed" note's fixes open in a new tab, so a dialog it sits in keeps what was typed; and toasts
/// hold while they're being read, with the newest Undo on a key.
/// </summary>
public class UnsavedGuardTests(TideApp app) : IClassFixture<TideApp>
{
    private static Dictionary<string, object?> Guard(bool dirty, Func<Task<bool>>? save = null, Action? discard = null) => new()
    {
        ["Dirty"] = dirty, ["Message"] = "Your note isn't saved.", ["Save"] = save,
        ["Discard"] = EventCallback.Factory.Create(new object(), discard ?? (() => { })),
    };

    // Starts leaving, and waits for the question.
    private static async Task<(Task<bool> Leaving, string Html)> Leaving(Rendered<UnsavedGuard> r)
    {
        Task<bool>? leaving = null;
        await r.Renderer.Dispatcher.InvokeAsync(() => { leaving = r.Component.MayLeave(); });
        var html = WebUtility.HtmlDecode(await r.HtmlOnce("Leave with unsaved changes?"));
        leaving!.IsCompleted.Should().BeFalse("the move waits for an answer");
        return (leaving, html);
    }

    [Fact]
    public async Task NothingUnsaved_GoesWithoutAsking()
    {
        await using var r = await RenderAsync<UnsavedGuard>(app, "/", Guard(dirty: false));
        (await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.MayLeave())).Should().BeTrue();
        (await r.Html()).Should().NotContain("Leave with unsaved changes?");
    }

    [Fact]
    public async Task WithoutASave_OnlyDiscardOrStay_AndDiscardDropsIt()
    {
        var discarded = 0;
        await using var r = await RenderAsync<UnsavedGuard>(app, "/", Guard(dirty: true, discard: () => discarded++));
        var (leaving, html) = await Leaving(r);
        html.Should().Contain("Your note isn't saved.").And.Contain(">Stay</button>").And.Contain(">Discard and leave</button>")
            .And.NotContain("Save and leave", "there's no one save to make");

        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Close(LeaveDialog.Choice.Discard));
        (await leaving).Should().BeTrue();
        discarded.Should().Be(1);
    }

    [Fact]
    public async Task SaveAndLeave_GoesOnlyIfTheSaveWorks_AndStayStays()
    {
        var works = false;
        await using var r = await RenderAsync<UnsavedGuard>(app, "/", Guard(dirty: true, save: () => Task.FromResult(works)));
        var (refused, html) = await Leaving(r);
        html.Should().Contain(">Save and leave</button>");
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Close(LeaveDialog.Choice.Save));
        (await refused).Should().BeFalse("a refused save stays to be sorted out");

        var (stayed, _) = await Leaving(r);
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Stay());
        (await stayed).Should().BeFalse();

        works = true;
        var (saved, _) = await Leaving(r);
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Close(LeaveDialog.Choice.Save));
        (await saved).Should().BeTrue();
    }

    [Fact]
    public async Task TwoGuardsAskingAboutOneNavigation_AskOneAtATime_AndStayForOneIsStayForBoth()
    {
        await using var r = await RenderAsync<UnsavedGuard>(app, "/", Guard(dirty: true));
        var ctx = new LocationChangingContext { TargetLocation = "http://localhost/elsewhere" };
        Task? first = null, second = null;
        await r.Renderer.Dispatcher.InvokeAsync(() =>
        {
            first = r.Component.ConfirmLeave(ctx);
            second = r.Component.ConfirmLeave(ctx);   // another guard on the page, handed the same navigation
        });
        await r.HtmlOnce("Leave with unsaved changes?");
        first!.IsCompleted.Should().BeFalse("the first is asking");
        second!.IsCompleted.Should().BeFalse("the second waits for the first's answer rather than asking alongside it");
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Stay());
        await first;
        // The second didn't open a question of its own to wait on: it heard the first's Stay.
        Func<Task> heard = () => second.WaitAsync(TimeSpan.FromSeconds(10));
        await heard.Should().NotThrowAsync("Stay for one guard is Stay for the others asking about the same navigation");
    }

    [Fact]
    public async Task EmailTemplates_TypedWording_Copies_OrTheArchive_AreUnsaved()
    {
        await using var r = await RenderAsync<EmailTemplatesAdmin>(app, "/admin/email-templates");
        await r.HtmlOnce("Preview of the email");
        Task<bool> Unsaved() => r.Renderer.Dispatcher.InvokeAsync(() =>
        {
            var unsaved = false;
            r.Pressed(p => { unsaved = p.AnyUnsaved; return Task.CompletedTask; });
            return unsaved;
        });
        void Set(string field, string? value) => typeof(EmailTemplatesAdmin).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(r.Component, value);

        (await Unsaved()).Should().BeFalse("nothing typed yet");
        await r.Renderer.Dispatcher.InvokeAsync(() => Set("_subject", "A subject of my own"));
        (await Unsaved()).Should().BeTrue("the template's wording is changed");
        await r.Renderer.Dispatcher.InvokeAsync(() => Set("_subject", null));
        await r.Click(p => { typeof(EmailTemplatesAdmin).GetMethod("Revert", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, null); return Task.CompletedTask; });
        (await Unsaved()).Should().BeFalse("reverted");
        await r.Renderer.Dispatcher.InvokeAsync(() => Set("_bcc", "soc-lead@example.org"));
        (await Unsaved()).Should().BeTrue("a copy typed and not saved");
        await r.Renderer.Dispatcher.InvokeAsync(() => Set("_bcc", null));
        await r.Renderer.Dispatcher.InvokeAsync(() => Set("_archive", "archive@example.org"));
        (await Unsaved()).Should().BeTrue("the archive address typed and not saved");
    }

    [Fact]
    public async Task TheActionPage_ACommentTypedOrAnEditNotSaved_IsUnsaved()
    {
        int number;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var team = await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync("Guard test team " + Guid.NewGuid().ToString("N")[..6], null, null);
            number = await scope.ServiceProvider.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = "Guard the comment", TeamId = team });
        }
        await using var page = await RenderAsync<ActionPage>(app, "/actions/" + number, new() { ["Number"] = (int?)number });
        await page.HtmlOnce("Add a comment");
        page.Component.CommentUnsaved.Should().BeFalse();
        await page.Click(p => { p.CommentDraft = "Half a thought"; return Task.CompletedTask; });
        page.Component.CommentUnsaved.Should().BeTrue("a comment typed and not posted");
        await page.Click(p => { p.CommentDraft = "  "; return Task.CompletedTask; });
        page.Component.CommentUnsaved.Should().BeFalse("only blanks: nothing to lose");
    }

    [Fact]
    public async Task ANewActionHalfWritten_AsksBeforeLeaving_AndOneNotStartedDoesNot()
    {
        await using var page = await RenderAsync<ActionPage>(app, "/actions/new");
        (await page.HtmlOnce("From the SLA target.")).Should().Contain("From the SLA target.");
        page.Component.FormUnsaved.Should().BeFalse("nothing typed yet: the suggested date is TIDE's");

        await page.Set(p => p.NewForm.Title = "Half a new action");
        (await page.AskedAndStayed(p => p.FormGuard)).Should().Contain("Your new action isn't created.");
        page.Component.NewForm.Title.Should().Be("Half a new action", "Stay keeps it");

        await page.Set(p => p.NewForm.Title = "");
        page.Component.FormUnsaved.Should().BeFalse("emptied again: nothing to lose");
        await page.Set(p => p.NewFiles.Add(FilePicker.PendingFile.From("notes.txt", "notes"u8.ToArray(), "text/plain")));
        (await page.AskedAndDiscarded(p => p.FormGuard)).Should().BeTrue();
        page.Component.NewFiles.Should().BeEmpty();
        page.Component.FormUnsaved.Should().BeFalse();
    }

    [Fact]
    public async Task ANewActionCreated_GoesToItWithoutAsking()
    {
        await using var page = await RenderAsync<ActionPage>(app, "/actions/new");
        await page.HtmlOnce("Create action");
        var team = await GuardTeam();
        await page.Set(p => (p.NewForm.Title, p.NewForm.TeamId) = ("Guard the create", team));
        page.Component.FormUnsaved.Should().BeTrue();
        await page.Click(p => p.Create());
        page.Component.FormUnsaved.Should().BeFalse("it's created: the page moves on to it");
    }

    private async Task<Guid> GuardTeam()
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync("Guard test team " + Guid.NewGuid().ToString("N")[..6], null, null);
    }

    [Fact]
    public async Task NotEmailedNote_ItsFixOnAnotherPage_OpensInANewTab()
    {
        Guid quiet;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            quiet = await scope.ServiceProvider.GetRequiredService<TeamService>().AddExternalAsync(new ExternalTeamForm { Name = "Guard quiet provider", RemindersOn = true });
        Tide.Domain.Entities.Team team;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            team = (await scope.ServiceProvider.GetRequiredService<TeamService>().ListAsync()).Single(t => t.Id == quiet);

        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?> { [OperationalSettings.ExternalReminders] = "true" });
        try
        {
            await using var note = await RenderAsync<NotEmailedNote>(app, "/", new() { ["Team"] = team });
            (await note.Html()).Should().Contain($"href=\"teams/external?edit={quiet}\" target=\"_blank\" rel=\"noopener noreferrer\"", "no contact email: add one")
                .And.Contain("<span class=\"visually-hidden\"> (opens in a new tab)</span>").And.Contain("tide-missing small mt-2");
        }
        finally
        {
            await using var scope = SignedIn(app, SignIn.Analyst);
            await scope.ServiceProvider.GetRequiredService<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?> { [OperationalSettings.ExternalReminders] = "false" });
        }
    }

    [Fact]
    public async Task Toasts_HoldWhileThePointerOrFocusIsOnThem_AndTheNewestUndoIsAltZ()
    {
        await using var r = await RenderAsync<ToastHost>(app, "/");
        var toasts = r.Scope.ServiceProvider.GetRequiredService<ToastService>();
        toasts.Show("Took the first off.", () => Task.CompletedTask);
        toasts.Show("Took the second off.", () => Task.CompletedTask);
        var html = WebUtility.HtmlDecode(await r.HtmlOnce("Took the second off."));
        html.Split("data-toast-undo=\"newest\"").Should().HaveCount(2, "only the newest Undo is on the key");
        html.Split("Press Alt+Z to undo.").Should().HaveCount(2, "and only its toast says so");
        html.Should().Contain("aria-keyshortcuts=\"Alt+Z\"").And.Contain("class=\"tide-toast-dismiss\" aria-label=\"Dismiss\"");

        toasts.Undoable!.Message.Should().Be("Took the second off.");

        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Point(true));
        toasts.Held.Should().BeTrue("the pointer is on them");
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Focus(true));
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Point(false));
        toasts.Held.Should().BeTrue("focus is still on them");
        await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Dismiss(toasts.Toasts[0].Id));
        toasts.Held.Should().BeFalse("the button pressed went with its toast, and focus with it");
    }
}
