using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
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

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            lock (Calls) Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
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
}
