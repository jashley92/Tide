using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Reflection;
using Tide.Application.Abstractions;
using Tide.Application.Intake;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>Polling on, but without the scheduled poller: it could take a just-saved source's item before the page's own
/// poll does (and publish for it), so the page's publish is the only one these tests can hear.</summary>
public sealed class FeedsAppNoPoller : FeedsApp
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            foreach (var job in s.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(IntakeHostedService)).ToList())
                s.Remove(job);
        });
    }
}

/// <summary>Administration › Sources bringing items in by hand: open Triage inboxes and the sidebar's count must hear it,
/// as they do for Triage's Pull now and Pull all.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public class SourcesAdminPollHeardTests(FeedsAppNoPoller app) : IClassFixture<FeedsAppNoPoller>
{
    private static string Feed(string key) => $"https://{key}.example.com/feed";

    private static string Rss(string key) =>
        $"<rss version=\"2.0\"><channel><title>N</title><item><title>{key} breaking story about a breach</title><link>https://{key}.example.com/1</link></item></channel></rss>";

    private List<Change> Listen()
    {
        var heard = new List<Change>();
        app.Services.GetRequiredService<ChangeFeed>().Changed += c => { lock (heard) heard.Add(c); };
        return heard;
    }

    [Fact]
    public async Task SavingANewSource_WhichPollsIt_IsHeardOnTheTriageFeed()
    {
        var key = "adminsave" + Guid.NewGuid().ToString("N")[..6];
        app.Http.Set(Feed(key), Rss(key));
        await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources");
        var heard = Listen();

        await page.Click(p =>
        {
            p.Form = new SourceForm { Name = key, Url = Feed(key), PollMinutes = 7 * 24 * 60, Enabled = true };
            return p.Save();
        });

        Toasts(page).Should().Contain(t => t.Message.StartsWith("Source saved and polled: 1 new of 1"), "the poll brought one item in");
        lock (heard) heard.Should().Contain(c => c.Topic == ChangeFeed.Triage,
            "the new item is in New, so open inboxes and the sidebar's count must reload to show it");
    }

    // The first poll refused (an API source has no feed to poll; the poller or the lease can refuse one too): the source
    // is saved all the same, so the form moves on from it and the list shows it, and the refusal is said on its own.
    [Fact]
    public async Task SavingANewSource_WhoseFirstPollIsRefused_StillSavesIt_AndClearsTheForm()
    {
        var key = "adminrefused" + Guid.NewGuid().ToString("N")[..6];
        await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources?item=new");

        var saved = false;
        await page.Click(async p =>
        {
            p.Form = new SourceForm { Name = key, Kind = SourceKind.Api, Url = Feed(key), PollMinutes = 60, Enabled = true };
            saved = await p.Save();
        });

        saved.Should().BeTrue("the source was saved; only its poll was refused");
        Toasts(page).Should().Contain(t => t.IsError && t.Message.StartsWith("Source saved, but it wasn't polled"));
        page.Component.Form!.Name.Should().BeEmpty("the new-source form is ready for another");
        page.Component.List.Listed.Should().Contain(s => s.Name == key, "the list is read again");
    }

    // The first poll can take as long as the feed does. The source is stored by then, so the form is emptied at once
    // (leaving it has nothing to ask), and the save, once its poll ends, leaves another source's form and address alone.
    [Fact]
    public async Task ANewSource_LeftWhileItsFirstPollRuns_IsAlreadyAdded_AndItsSaveLeavesTheNextSourcesFormAlone()
    {
        var key = "adminslow" + Guid.NewGuid().ToString("N")[..6];
        app.Http.Set(Feed(key), Rss(key));
        var answer = new TaskCompletionSource();
        app.Http.Holds[Feed(key)] = answer.Task;
        await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources?item=new");
        var nav = page.Scope.ServiceProvider.GetRequiredService<NavigationManager>();
        Task<bool>? saving = null;
        await page.Press(p =>
        {
            p.Form = new SourceForm { Name = key, Url = Feed(key), PollMinutes = 7 * 24 * 60, Enabled = true };
            return saving = p.Save(go: true);
        });
        try
        {
            (await page.Until(_ => { lock (app.Http.Requests) return app.Http.Requests.Any(r => r.Url == Feed(key)); })).Should().BeTrue("its first poll is under way");
            (await page.Until(p => !p.SourceDirty, seconds: 2)).Should().BeTrue("the source is stored, so there's nothing left to add");
            (await page.Html()).Should().NotContain(key + "\"", "the form is drawn emptied");

            // Another source chosen meanwhile, and its form typed in (the address is set by hand: with no browser,
            // NavigateTo throws, which is also how the save going to the new source would show).
            var other = new SourceForm { Id = Guid.NewGuid(), Name = "Source B, edited", Url = "https://b.example.com/feed" };
            await page.Set(p =>
            {
                typeof(NavigationManager).GetProperty(nameof(NavigationManager.Uri))!.SetValue(nav, "http://localhost/admin/sources?item=" + other.Id);
                p.Form = other;
            });
            answer.SetResult();
            (await saving!).Should().BeTrue("it was saved, and the page isn't taken to it from where it is now");

            page.Component.Form.Should().BeSameAs(other, "what's typed on the next source stays");
        }
        finally
        {
            answer.TrySetResult();
            app.Http.Holds.Remove(Feed(key));
        }
    }

    [Fact]
    public async Task PollNow_BringingItemsIn_IsHeardOnTheTriageFeed()
    {
        var key = "adminpoll" + Guid.NewGuid().ToString("N")[..6];
        Guid id;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            id = await scope.ServiceProvider.GetRequiredService<IntakeService>().SaveSourceAsync(
                new SourceForm { Name = key, Url = Feed(key), PollMinutes = 7 * 24 * 60, Enabled = false });
        app.Http.Set(Feed(key), Rss(key));
        await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources");
        Source source;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            source = (await scope.ServiceProvider.GetRequiredService<IntakeService>().SourcesAsync()).Single(s => s.Id == id);
        var poll = typeof(SourcesAdmin).GetMethod("Poll", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var heard = Listen();

        await page.Click(p => (Task)poll.Invoke(p, [source])!);

        Toasts(page).Should().Contain(t => t.Message.StartsWith($"{key}: 1 new of 1"), "Poll now brought one item in");
        lock (heard) heard.Should().Contain(c => c.Topic == ChangeFeed.Triage,
            "the new item is in New, so open inboxes and the sidebar's count must reload to show it");
    }

    private static IReadOnlyList<ToastService.Toast> Toasts<T>(Rendered<T> page) where T : Microsoft.AspNetCore.Components.IComponent =>
        page.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts;
}
