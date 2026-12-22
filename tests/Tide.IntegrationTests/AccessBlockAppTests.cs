using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Admin;
using Tide.Application.Api;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Security;

namespace Tide.IntegrationTests;

/// <summary>A block over HTTP, on the circuit's own connection and on the admin page, in the real app (ADR 0034).</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AccessBlockAppTests(TideApp app) : IClassFixture<TideApp>
{
    private const string Handshake = "{\"protocol\":\"blazorpack\",\"version\":1}\u001e";

    private readonly HttpClient _client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    private readonly OpenConnections _open = app.Services.GetRequiredService<OpenConnections>();

    private static string Someone(string name) => name + Guid.NewGuid().ToString("N")[..6];

    private async Task<T> AsAdmin<T>(Func<AccessBlockService, Task<T>> what)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        return await what(scope.ServiceProvider.GetRequiredService<AccessBlockService>());
    }

    private Task<AccessBlock> Block(string who, string reason = "why") => AsAdmin(s => s.BlockAsync("dev:" + who, reason, confirmed: true));

    private bool Connected(string who) => _open.People.Any(p => p.UserId == "dev:" + who);

    [Fact]
    public async Task ABlockedPerson_IsRefusedEverywhere_AndSeesTheOrdinaryNoAccessPage()
    {
        var who = Someone("blocked");
        (await _client.GetAsync($"/articles?as={who}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var block = await Block(who, "Under investigation");

        var page = await _client.GetAsync($"/articles?as={who}");
        page.StatusCode.Should().Be(HttpStatusCode.Redirect);
        page.Headers.Location!.OriginalString.Should().Contain("/access-denied");
        var denied = await _client.GetAsync($"/access-denied?as={who}");
        denied.StatusCode.Should().Be(HttpStatusCode.OK);
        (await denied.Content.ReadAsStringAsync()).Should().NotContain("Under investigation").And.NotContain("blocked from");
        (await _client.GetAsync($"/metrics/export.csv?as={who}")).IsSuccessStatusCode.Should().BeFalse();
        (await _client.PostAsync($"/_blazor/negotiate?negotiateVersion=1&as={who}", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.SecurityEvents.Of(SecurityEventKind.AccessDenied).Should().Contain(e => e.What.Contains("the person is blocked"));

        (await _client.GetAsync($"/articles?as={who}x")).StatusCode.Should().Be(HttpStatusCode.OK, "nobody else is blocked");
        await AsAdmin(async s => { await s.LiftAsync(block.Id); return true; });
        (await _client.GetAsync($"/articles?as={who}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // The connection Blazor's own script opens, as far as SignalR's handshake.
    private async Task<WebSocket> Connect(string who)
    {
        var socket = await app.Server.CreateWebSocketClient().ConnectAsync(new Uri(app.Server.BaseAddress, $"_blazor?as={who}"), CancellationToken.None);
        await socket.SendAsync(Encoding.UTF8.GetBytes(Handshake), WebSocketMessageType.Text, true, CancellationToken.None);
        return socket;
    }

    private static async Task<bool> Ends(WebSocket socket, TimeSpan within)
    {
        using var stop = new CancellationTokenSource(within);
        var buffer = new byte[4096];
        try
        {
            while ((await socket.ReceiveAsync(buffer, stop.Token)).MessageType != WebSocketMessageType.Close) { /* a keep-alive */ }
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is WebSocketException or IOException) { return true; }
    }

    [Fact]
    public async Task BlockingSomeone_DropsTheirOpenConnection_AndNobodyElses()
    {
        var who = Someone("cut");
        using var theirs = await Connect(who);
        using var other = await Connect(who + "x");
        (await Poll.Until(() => Connected(who) && Connected(who + "x"))).Should().BeTrue();

        await Block(who);

        (await Ends(theirs, TimeSpan.FromSeconds(20))).Should().BeTrue("the hub filter aborts it");
        (await Poll.Until(() => !Connected(who))).Should().BeTrue();
        Connected(who + "x").Should().BeTrue();
        (await Ends(other, TimeSpan.FromMilliseconds(300))).Should().BeFalse();
        await this.Invoking(t => t.Connect(who)).Should().ThrowAsync<Exception>("the reconnect is refused");
    }

    [Fact]
    public async Task BlockingSomeone_EndsTheirLongPollingConnection()
    {
        var who = Someone("poll");
        var negotiated = await _client.PostAsync($"/_blazor/negotiate?negotiateVersion=1&as={who}", null);
        using var answer = JsonDocument.Parse(await negotiated.Content.ReadAsStringAsync());
        var url = $"/_blazor?id={Uri.EscapeDataString(answer.RootElement.GetProperty("connectionToken").GetString()!)}&as={who}";
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "the first poll returns at once");
        await _client.PostAsync(url, new StringContent(Handshake));
        (await Poll.Until(() => Connected(who))).Should().BeTrue();

        await Block(who);

        (await Poll.Until(() => !Connected(who))).Should().BeTrue();
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ThePanel_BlocksSomeone_RevokesTheirToken_AndLifts()
    {
        var who = Someone("panel");
        await using (var scope = ComponentHarness.SignedIn(app, new("dev:" + who, who, "Admin")))
            await scope.ServiceProvider.GetRequiredService<ApiTokenService>().IssueAsync(who + " token", [ApiScopes.ActionsRead], TlpLevel.Green, 30);
        await using var page = await ComponentHarness.RenderAsync<BlockedPeoplePanel>(app, "/admin/access?item=blocked");

        // Someone TIDE has never seen: it asks first.
        await page.Press(p =>
        {
            p.Form = ("dev:" + who, "Left", 7);
            return p.Block();
        });
        (await page.HtmlOnce("Block anyway")).Should().Contain("A mistyped name blocks nobody");
        await page.Click(p => p.Block(confirmed: true));

        (await Drawn()).Should().Contain(who + " token").And.Contain("Left").And.Contain("still works");
        var token = await TokenOf(who);
        await Confirmed(page, p => p.Revoke(token), "Revoke the token for");
        (await TokenOf(who)).RevokedAtUtc.Should().NotBeNull();
        (await Drawn()).Should().NotContain(who + " token", "a revoked token is no longer listed");

        var block = (await AsAdmin(s => s.ListAsync())).Single(b => b.UserId == "dev:" + who);
        block.ExpiresAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7), TimeSpan.FromMinutes(5));
        await Confirmed(page, p => p.Lift(block), "They get back whatever their AD groups grant");
        (await Drawn()).Should().NotContain("dev:" + who + "</span>");
    }

    // Presses a button that asks first, answers yes, and waits for what it does.
    private static async Task Confirmed(ComponentHarness.Rendered<BlockedPeoplePanel> page, Func<BlockedPeoplePanel, Task> press, string asked)
    {
        var done = Task.CompletedTask;
        await page.Press(p => done = press(p));
        (await page.HtmlOnce(asked)).Should().Contain(asked);
        // Not through Click, which signs in again and so ends the sign-in the waiting step still has.
        await page.Renderer.Dispatcher.InvokeAsync(() => page.Component.Dialog.Confirm());
        await done;
    }

    // The panel as someone opening it now sees it: a test's own calls don't redraw a page, as a click does.
    private async Task<string> Drawn()
    {
        await using var page = await ComponentHarness.RenderAsync<BlockedPeoplePanel>(app, "/admin/access?item=blocked");
        return await page.Html();
    }

    private async Task<ApiTokenRow> TokenOf(string who)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().ListAsync()).Single(t => t.Name == who + " token");
    }

    [Fact]
    public async Task TheAccessPage_OpensOnTheBlockedPeople_ByAddress()
    {
        var html = await _client.GetStringAsync("/admin/access?item=blocked");
        html.Should().Contain("id=\"block-title\"").And.Contain("Blocked people");
    }
}
