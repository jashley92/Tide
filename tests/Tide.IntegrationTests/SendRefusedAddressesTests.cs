using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Distribution;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>An app whose relay takes every email but refuses one of its addresses.</summary>
public sealed class PartlyRefusingRelayApp : TideApp
{
    public FakeEmailSender Relay { get; } = new() { Result = new EmailSendResult(EmailSendStatus.Sent, Refused: 1) };

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder, s => s.AddSingleton<IEmailSender>(Relay));
    }
}

internal static class RefusedAddresses
{
    public const string Said = "1 address was refused by the relay.";

    public static IReadOnlyList<ToastService.Toast> Toasts<T>(ComponentHarness.Rendered<T> r)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        r.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts;
}

/// <summary>A send the relay took with an address refused says so beside the edition and in its toast.</summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class SendNowRefusedAddressesTests(PartlyRefusingRelayApp app) : IClassFixture<PartlyRefusingRelayApp>
{
    [Fact]
    public async Task ASend_WithAnAddressRefused_SaysHowManyWereRefused_InTheNoteAndAnErrorToast()
    {
        var day = await SendBoth.DayAsync(app);
        await using var r = await ComponentHarness.RenderAsync<DistributePanel>(app, "/", new() { ["Date"] = day });
        var plan = await SendFromTodayTests.SignedIn(r).PlanAsync(day, Edition.Team);

        await r.Click(d => { d.Tick(Edition.Team, true); return Task.CompletedTask; });
        Task<bool>? sent = null;
        await r.Renderer.Dispatcher.InvokeAsync(() => { sent = r.Pressed(d => d.SendNow(plan)) as Task<bool>; });
        (await sent!).Should().BeTrue();

        (await SendBoth.RealSendsAsync(r, day)).Should().ContainSingle().Which.Status.Should().Be(SendStatus.Sent);
        var said = $"Sent to 2 recipients. {RefusedAddresses.Said}";
        System.Net.WebUtility.HtmlDecode(await r.Html()).Should().Contain(said);
        RefusedAddresses.Toasts(r).Should().Contain(t => t.IsError && t.Message == said);

        // A correction of it, whose email the relay takes with the same address refused, says so too.
        var send = (await SendBoth.RealSendsAsync(r, day)).Single();
        var corrections = r.Scope.ServiceProvider.GetRequiredService<CorrectionService>();
        await r.Click(async d =>
        {
            var first = (await corrections.StartAsync(send.Id)).Sections[0];
            var fix = await corrections.PlanAsync(new CorrectionRequest(send.Id, false, [new CorrectedSection(first.Number, first.ArticleId!.Value)], "A vendor name was misspelled."));
            var c = await corrections.SendAsync(fix);
            c.Status.Should().Be(SendStatus.Sent);
            await d.Corrected(c);
        });
        RefusedAddresses.Toasts(r).Should().Contain(t => t.IsError && t.Message == $"Correction sent to 2 recipients. {RefusedAddresses.Said}");
    }
}

/// <summary>Send both when the relay refuses an address of each: both went, and the card says what was refused.</summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class SendBothRefusedAddressesTests(PartlyRefusingRelayApp app) : IClassFixture<PartlyRefusingRelayApp>
{
    [Fact]
    public async Task SendBoth_WithAnAddressRefused_SaysHowManyWereRefused_ForEachEdition()
    {
        var day = await SendBoth.DayAsync(app);
        await using var r = await ComponentHarness.RenderAsync<DistributePanel>(app, "/", new() { ["Date"] = day });

        await r.Click(d => { d.TickBoth(Edition.Team, true); d.TickBoth(Edition.Public, true); return Task.CompletedTask; });
        Task<bool>? sent = null;
        await r.Renderer.Dispatcher.InvokeAsync(() => { sent = r.Pressed(d => d.SendBoth()) as Task<bool>; });
        (await sent!).Should().BeTrue("both editions went");

        var said = $"The security team edition went to 2 recipients. {RefusedAddresses.Said} The company-wide edition went to 1 recipient. {RefusedAddresses.Said}";
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain(said).And.Contain($"Sent to 2 recipients. {RefusedAddresses.Said}");
        RefusedAddresses.Toasts(r).Should().Contain(t => t.IsError && t.Message == said);
    }
}
