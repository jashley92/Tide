using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Tide.Application.Articles;
using Tide.Application.Assist;
using Tide.Application.Intake;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>The app with an AI provider and outbound requests a test can hold.</summary>
public sealed class HeldDraftApp : TideApp
{
    public FakeAssistant Ai { get; } = new();
    public FakeHttp Http { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IThreatIntelAssistant>(Ai);
            s.AddSingleton<IOutboundHttp>(Http);
            s.AddScoped<IJSRuntime, RecordingRenderer.Scripts>();
        });
    }
}

/// <summary>Stepping the editor to another article while the draft pane waits for an answer about the one before: the
/// answer is dropped, not shown as the next article's.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class DraftPaneStepTests(HeldDraftApp app) : IClassFixture<HeldDraftApp>
{
    private static string Link(string of) => $"https://vendor.example.com/draft-step-{of}";

    // The editor on a first article, with that article's button pressed and its answer held; then on a second one,
    // where meanwhile happens before the first's answer comes back.
    private async Task<(RecordingRenderer Page, ToastService Toasts)> SteppedWhile(IServiceProvider sp, string button, TaskCompletionSource answer, Func<RecordingRenderer, Task>? meanwhile = null)
    {
        var articles = sp.GetRequiredService<ArticleService>();
        Guid left = await articles.CreateAsync("Step left article", "Vendor", Link("left")), next = await articles.CreateAsync("Step next article", "Vendor", Link("next"));
        ((IHostEnvironmentNavigationManager)sp.GetRequiredService<NavigationManager>()).Initialize("http://localhost/", $"http://localhost/articles/{left}");
        var page = new RecordingRenderer(sp);
        await page.Mount<ArticleEditorPanel>(new() { ["Id"] = left });

        var pressed = page.Click(button);
        await page.SetParameters(new() { ["Id"] = next });
        page.Shows("Step next article").Should().BeTrue();
        pressed.IsCompleted.Should().BeFalse("the answer is still held");
        if (meanwhile is not null) await meanwhile(page);

        answer.SetResult();
        await pressed.WaitAsync(TimeSpan.FromSeconds(30));
        return (page, sp.GetRequiredService<ToastService>());
    }

    [Theory]
    [InlineData("{ \"bottomLine\": \"The left article's bottom line.\", \"bullets\": [] }")]
    [InlineData("{ \"bullets\": [] }")]
    [InlineData(null)]
    public async Task ADraftThatComesBack_AfterSteppingToAnotherArticle_IsDropped(string? json)
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (app.Ai.Hold, app.Ai.Json) = (answer.Task, json);
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var (page, toasts) = await SteppedWhile(scope.ServiceProvider, "Draft from the sources", answer);
        await using var _ = page;

        page.Shows("The left article's bottom line.").Should().BeFalse("it was drafted from the article left, and accepting it would write it into this one");
        page.Shows("Based on: ").Should().BeFalse();
        toasts.Toasts.Should().NotContain(t => t.Message.Contains("No usable draft") || t.Message.Contains(app.Ai.Error), "this article wasn't drafted");
    }

    [Fact]
    public async Task ArticleTextThatComesBack_AfterSteppingToAnotherArticle_IsDropped()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Http.Holds[Link("left")] = answer.Task;
        app.Http.Set(Link("left"), $"<html><body><article>{string.Concat(Enumerable.Repeat("<p>The left article's page says attackers chained two flaws in the gateway.</p>", 20))}</article></body></html>");
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var (page, _) = await SteppedWhile(scope.ServiceProvider, "Fetch the article", answer);
        await using var __ = page;

        page.Shows("attackers chained two flaws").Should().BeFalse("the next draft would be made from the wrong article's report");
    }

    [Fact]
    public async Task TheNextArticlesButtons_DontWaitForTheLastOnesAnswer()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (app.Ai.Hold, app.Ai.Json) = (answer.Task, "{}");
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        // Click refuses a disabled button.
        var (page, _) = await SteppedWhile(scope.ServiceProvider, "Draft from the sources", answer, p => p.Click("Copy a prompt"));
        await page.DisposeAsync();
    }
}
