using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Tide.Application.Intake;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>The app with the page's scripts recorded rather than run, so a test can read the addresses a page writes.</summary>
public sealed class ScriptedTideApp : TideApp
{
    /// <summary>The script calls a page makes, kept with what they were sent.</summary>
    public sealed class Scripts : IJSRuntime
    {
        public List<(string Call, object?[] Args)> Calls { get; } = [];

        /// <summary>What a call answers, by its name and arguments ("tideTriage.pref sort"); any other answers the default.</summary>
        public Dictionary<string, object> Answers { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            lock (Calls) Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult(Answers.TryGetValue(string.Join(' ', [identifier, .. args ?? []]), out var answer) ? (TValue)answer : default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public IReadOnlyList<string?> Sent(string call)
        {
            lock (Calls) return Calls.Where(c => c.Call == call).Select(c => c.Args.LastOrDefault()?.ToString()).ToList();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddScoped<IJSRuntime, Scripts>());
    }
}

/// <summary>Triage's address after a promote form the address opened (?at=&amp;promote=true) is closed.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public class TriagePromoteAddressTests(ScriptedTideApp app) : IClassFixture<ScriptedTideApp>
{
    [Fact]
    public async Task CancellingAPromoteFormTheAddressOpened_LeavesAnAddressThatDoesNotOpenItAgain()
    {
        const string title = "promote-address: vendor fixes an exploited VPN bug";
        Guid id;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var source = new Source { Name = "Promote address source", Url = "https://promote-address.example/feed", DefaultTlp = TlpLevel.Amber };
            var at = DateTimeOffset.UtcNow.AddMinutes(30);
            var item = new FeedItem
            {
                Source = source, Title = title, Url = "https://promote-address.example/1", UrlHash = "promote-address-1", Cves = "CVE-2026-7790",
                PublishedAtUtc = at, FetchedAtUtc = at, Status = FeedItemStatus.New,
            };
            var below = new FeedItem
            {
                Source = source, Title = "promote-address: a second, older report", Url = "https://promote-address.example/2", UrlHash = "promote-address-2",
                PublishedAtUtc = at.AddMinutes(-1), FetchedAtUtc = at.AddMinutes(-1), Status = FeedItemStatus.New,
            };
            db.Add(source);
            db.AddRange(item, below);
            await db.SaveChangesAsync();
            id = item.Id;
        }

        var opened = $"triage?tab=new&at={id}&promote=true";
        await using var r = await ComponentHarness.RenderAsync<Triage>(app, "/" + opened);
        (await r.HtmlOnce(title)).Should().Contain("tide-promote-form", "the address asked for the item's promote form");

        await r.Click(t => t.OnTriageKey("cancel"));
        (await r.Html()).Should().NotContain("tide-promote-form", "Cancel closed the form");

        // The address now: the last one the page wrote, or the one it was opened at if it wrote none.
        var scripts = (ScriptedTideApp.Scripts)r.Scope.ServiceProvider.GetRequiredService<IJSRuntime>();
        string Address() => scripts.Sent("tideRows.remember") is [.., { } last] ? last : opened;
        Address().Should().NotContain("promote=true", "a reload or a copied link would open the cancelled promote form again")
            .And.Contain($"at={id}", "the item stays selected");

        // J: the address follows the selection, so a reload doesn't take it back to the item the link named.
        await r.Click(t => t.OnTriageKey("next"));
        Address().Should().NotContain($"at={id}").And.NotContain("promote=true");
    }

    [Fact]
    public async Task ALinkToAnItem_ShowsItsPageInThisBrowsersLikelyUsedOrder_WithThePromoteFormStillOpen()
    {
        const string title = "likely-arrival: the newest report";
        const string cve = "CVE-2026-7791";
        Guid id, sourceId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var source = new Source { Name = "Likely arrival source", Url = "https://likely-arrival.example/feed" };
            var at = DateTimeOffset.UtcNow;
            FeedItem Item(int n, string name, string? cves) => new()
            {
                Source = source, Title = name, Url = $"https://likely-arrival.example/{n}", UrlHash = $"likely-arrival-{n}", Cves = cves,
                PublishedAtUtc = at.AddMinutes(-n), FetchedAtUtc = at.AddMinutes(-n), Status = FeedItemStatus.Shortlisted,
            };
            // The newest item, then a whole page of older ones naming a KEV-listed CVE: Likely used puts those first.
            var item = Item(0, title, null);
            db.Add(source);
            db.Add(item);
            db.AddRange(Enumerable.Range(1, InboxFilter.PageSize).Select(n => Item(n, $"likely-arrival: older {n}", cve)));
            db.CveRecords.Add(new CveRecord { CveId = cve, IsKev = true });
            await db.SaveChangesAsync();
            (id, sourceId) = (item.Id, source.Id);
        }

        await using var r = await ComponentHarness.RenderAsync<Triage>(app, $"/triage?tab=shortlisted&source={sourceId}&at={id}&promote=true");
        (await r.HtmlOnce(title)).Should().Contain("tide-promote-form", "the first read, newest first, has the item on page 1");

        // The first draw in the browser, which remembers Likely used (the harness doesn't run it).
        ((ScriptedTideApp.Scripts)r.Scope.ServiceProvider.GetRequiredService<IJSRuntime>()).Answers["tideTriage.pref sort"] = nameof(InboxSort.Likely);
        var drawn = typeof(Triage).GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await r.Click(t => (Task)drawn.Invoke(t, [true])!);

        (await r.Html()).Should().MatchRegex($"<li class=\"tide-triage-row[^>]*aria-current=\"true\"[^>]*aria-label=\"{title}\"", "the page that holds the item in the new order is shown, with it selected")
            .And.Contain("tide-promote-form", "the form the link opened stays open");
    }
}
