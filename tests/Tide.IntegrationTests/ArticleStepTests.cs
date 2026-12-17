using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Domain.Entities;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>Stepping the editor to another article while the last step is still reading: the article it left is dropped.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ArticleStepTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private async Task<Guid> NewArticle(string title)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var a = new Article { Title = title, AuthorId = "x", AuthorName = "X", Bluf = "Exploited in the wild." };
        db.Articles.Add(a);
        await db.SaveChangesAsync();
        return a.Id;
    }

    private static Func<ArticleEditorPanel, Task> To(Guid id) => p => p.SetParametersAsync(
        ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = id }));

    [Fact]
    public async Task SteppingToAnotherArticle_WhileTheLastStepIsStillReading_ShowsTheArticleInTheAddress()
    {
        Guid start = await NewArticle("Step start article"), left = await NewArticle("Step overtaken article"),
            reached = await NewArticle("Step reached article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{start}", new()
        {
            ["Id"] = start, ["Aside"] = (RenderFragment<ArticleEditorPanel.State>)(_ => b => b.AddContent(0, "The preview")),
        });

        // A step to the next article, held while it reads that article.
        app.Held.Arm("JOIN \"ArticleCves\"");
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(To(left)); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);

        // Another step before it's done: the article after it loads in full, then the held read comes back.
        try { await r.Click(To(reached)).WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { app.Held.Release(); }
        var dropped = await Task.WhenAny(first.WaitAsync(TimeSpan.FromSeconds(30)));

        // Drawn again (a pill pressed), as the next thing on the page would draw it.
        await r.Click(p => p.FocusAsync(ArticlePart.Assessment));
        var html = await r.Html();
        html.Should().Contain("Step reached article").And.NotContain("Step overtaken article",
            "the editor shows the article in the address, not the one it stepped past");
        await FluentActions.Awaiting(() => dropped).Should().NotThrowAsync("the article the editor moved on from is dropped, not read on");
    }
}
