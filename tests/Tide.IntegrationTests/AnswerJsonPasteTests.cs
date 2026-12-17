using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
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
[Trait(Areas.Trait, Areas.Articles)]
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

    // Text pasted into the answer box, as the browser sends it: the box's input event, so its binding runs as it would.
    private static Task Paste(ComponentHarness.Rendered<DraftAssist> pane, string text) => pane.Renderer.Dispatcher.InvokeAsync(() =>
    {
        var renderer = (Renderer)typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", Private)!.GetValue(pane.Renderer)!;
        var handle = typeof(ComponentBase).GetField("_renderHandle", Private)!.GetValue(pane.Component)!;
        var componentId = (int)typeof(RenderHandle).GetField("_componentId", Private)!.GetValue(handle)!;
        var frames = (ArrayRange<RenderTreeFrame>)typeof(Renderer).GetMethod("GetCurrentRenderTreeFrames", Private)!.Invoke(renderer, [componentId])!;
        for (var i = 0; i < frames.Count; i++)
        {
            if (frames.Array[i] is not { FrameType: RenderTreeFrameType.Element, ElementName: "textarea" }) continue;
            var attributes = frames.Array.Skip(i + 1).Take(frames.Count - i - 1).TakeWhile(f => f.FrameType == RenderTreeFrameType.Attribute).ToList();
            if (!attributes.Any(a => a.AttributeName == "id" && a.AttributeValue as string == "draft-answer")) continue;
            var oninput = attributes.First(a => a.AttributeName == "oninput");
            return renderer.DispatchEventAsync(oninput.AttributeEventHandlerId, new EventFieldInfo { ComponentId = componentId, FieldValue = text },
                new ChangeEventArgs { Value = text });
        }
        throw new InvalidOperationException("No answer box.");
    });

    // A pane on a new article whose pasted answer has a quote mark written raw, checked: the error shows with Fix the quotes.
    private async Task<(ComponentHarness.Rendered<DraftAssist> Pane, ArticleForm Form)> Broken(string title)
    {
        Guid id;
        ArticleForm form;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync(title, "Vendor", $"https://vendor.example.com/{Guid.NewGuid():N}");
            form = ArticleForm.From((await articles.GetAsync(id))!);
        }
        var pane = await ComponentHarness.RenderAsync<DraftAssist>(app, $"/articles/{id}", new() { ["ArticleId"] = id, ["Form"] = form });
        await Press(pane, c =>
        {
            typeof(DraftAssist).GetField("_open", Private)!.SetValue(c, true);
            typeof(DraftAssist).GetField("_pasting", Private)!.SetValue(c, true);
            typeof(DraftAssist).GetField("_sourceText", Private)!.SetValue(c, "The vendor said \"patch now\" on Monday.");
            typeof(DraftAssist).GetField("_answer", Private)!.SetValue(c, "{ \"bottomLine\": \"The vendor said \"patch now\" on Monday.\", \"bullets\": [] }");
            return c.CheckPasted();
        });
        (await pane.Html()).Should().Contain(">Fix the quotes</button>");
        return (pane, form);
    }

    [Fact]
    public async Task ABrokenAnswersError_Clears_WhenANewAnswerIsPastedOverIt()
    {
        var (pane, _) = await Broken("Answer JSON stale on paste test");
        await using var rendered = pane;
        await Paste(pane, "{ \"bottomLine\": \"A different answer.\", \"bullets\": [] }");
        await Press(pane, _ => Task.CompletedTask);

        (await pane.Html()).Should().NotContain("Fix the quotes", "the error was about the answer that was replaced").And.NotContain("isn&#x27;t valid JSON");
        Field(pane.Component, "_answerFault").Should().BeNull("its Fix would put the old answer back over the new one");
        Field(pane.Component, "_answer").Should().Be("{ \"bottomLine\": \"A different answer.\", \"bullets\": [] }");
    }

    [Fact]
    public async Task ABrokenAnswersError_Clears_WhenTheEditorMovesToAnotherArticle()
    {
        var (pane, form) = await Broken("Answer JSON stale on article A");
        await using var rendered = pane;
        Guid other;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            other = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Answer JSON stale on article B", "Vendor", $"https://vendor.example.com/{Guid.NewGuid():N}");
        await Press(pane, c => c.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["ArticleId"] = other, ["Form"] = form })));

        Field(pane.Component, "_answerFault").Should().BeNull("the error, and its fixed copy of A's answer, belong to article A");
        await Press(pane, c => { typeof(DraftAssist).GetField("_pasting", Private)!.SetValue(c, true); return Task.CompletedTask; });
        (await pane.Html()).Should().NotContain("Fix the quotes");
    }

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
