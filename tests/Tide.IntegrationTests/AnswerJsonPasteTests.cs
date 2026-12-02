using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Assist;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>
/// An AI tool's answer pasted into the article editor's draft pane that isn't valid JSON: the pane says where and why
/// under the box, marks the line, offers "Show where" in the box, and, for quote marks written raw inside a text, "Fix
/// the quotes", after which the answer checks.
/// </summary>
public class AnswerJsonPasteTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object? Field(DraftAssist pane, string name) => typeof(DraftAssist).GetField(name, Private)!.GetValue(pane);

    // Does what a button would and draws the pane again, as an event would.
    private static Task Press(ComponentHarness.Rendered<DraftAssist> pane, Func<DraftAssist, Task> what) =>
        pane.Renderer.Dispatcher.InvokeAsync(async () =>
        {
            await pane.Pressed(what);
            typeof(ComponentBase).GetMethod("StateHasChanged", Private)!.Invoke(pane.Component, null);
        });

    [Fact]
    public async Task ABrokenAnswer_IsShownWhereItBreaks_AndFixTheQuotes_MakesItCheck()
    {
        Guid id;
        ArticleForm form;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync("Answer JSON paste test", "Vendor", "https://vendor.example.com/answer-json");
            form = ArticleForm.From((await articles.GetAsync(id))!);
        }
        await using var pane = await ComponentHarness.RenderAsync<DraftAssist>(app, $"/articles/{id}", new() { ["ArticleId"] = id, ["Form"] = form });
        const string answer = "{\n  \"bottomLine\": \"The vendor said \"patch now\" on Monday.\",\n  \"bullets\": []\n}";
        await Press(pane, c =>
        {
            typeof(DraftAssist).GetField("_open", Private)!.SetValue(c, true);
            typeof(DraftAssist).GetField("_pasting", Private)!.SetValue(c, true);
            typeof(DraftAssist).GetField("_sourceText", Private)!.SetValue(c, "The vendor said \"patch now\" on Monday, for the gateway flaw.");
            typeof(DraftAssist).GetField("_answer", Private)!.SetValue(c, answer);
            return c.CheckPasted();
        });

        var html = await pane.Html();
        pane.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Should().BeEmpty("the trouble is shown under the box, not in a toast");
        html.Should().Contain("The answer isn&#x27;t valid JSON. Line 2, column 34: a quote mark inside a text ends the text early")
            .And.Contain("<mark class=\"tide-answer-mark\">&quot;</mark>patch now")
            .And.Contain($"data-oi-select=\"draft-answer\" data-oi-from=\"{answer.IndexOf("\"patch", StringComparison.Ordinal)}\" data-oi-text=\"&quot;\">Show where</button>")
            .And.Contain(">Fix the quotes</button>");
        html.Should().NotContain("Suggestions</h3>", "nothing was checked");

        var fault = (AnswerJsonFault)Field(pane.Component, "_answerFault")!;
        await Press(pane, c => { c.FixAnswer((fault.Repair!.Answer, fault.Repair.Note)); return Task.CompletedTask; });
        html = await pane.Html();
        html.Should().Contain("Escaped 2 quote marks, on line 2. Check the answer again.").And.NotContain("Fix the quotes");
        Field(pane.Component, "_answer").Should().Be(fault.Repair!.Answer);

        await Press(pane, c => c.CheckPasted());
        (await pane.Html()).Should().Contain("Suggestions</h3>").And.Contain("The vendor said &quot;patch now&quot; on Monday.").And.NotContain("isn&#x27;t valid JSON");
    }
}
