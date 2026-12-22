using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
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
        // "Why it matters" at AMBER, so typing there is autosaved rather than waiting for Save.
        var a = new Article { Title = title, AuthorId = "x", AuthorName = "X", Bluf = "Exploited in the wild.", WhyItMattersTlp = TlpLevel.Amber };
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

    // What runs on after its click (autosave's timer, an upload as others are pressed) signs in from the circuit's state.
    private static void SignInTheCircuit(Rendered<ArticleEditorPanel> r)
    {
        if (r.Scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>() is IHostEnvironmentAuthenticationStateProvider circuit)
            circuit.SetAuthenticationState(Task.FromResult(new AuthenticationState(r.Signedin.User)));
    }

    private const string LeftTyped = "Typed on the article left.";

    // An autosave of the article left behind (Discard and leave, pressed while it was saving) that finishes once the next
    // article is open: its edit version stays with the article it saved, so the next one's Save isn't refused as stale.
    [Fact]
    public async Task AnAutosaveFinishing_AfterDiscardAndLeave_ToTheNextArticle_LeavesTheNextOnesSaveWorking()
    {
        Guid left = await NewArticle("Autosave left article"), next = await NewArticle("Autosave next article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        SignInTheCircuit(r);
        await r.Click(p => p.MentionAsync(LeftTyped));

        // The autosave, held while it checks the article isn't on a sent brief.
        app.Held.Arm("FROM \"Briefs\"");
        Task autosave = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { autosave = r.Component.AutosaveNowAsync(); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        try
        {
            var leaving = Task.FromResult(false);
            await r.Press(p => leaving = p.MayLeave());
            await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Leave.Close(LeaveDialog.Choice.Discard));
            (await leaving).Should().BeTrue();
            await r.Click(To(next));
        }
        finally { app.Held.Release(); }
        await autosave.WaitAsync(TimeSpan.FromSeconds(30));
        await using (var s = SignedIn(app, SignIn.Analyst))
            (await s.ServiceProvider.GetRequiredService<ArticleService>().GetAsync(left))!.WhyItMatters.Should().Be(LeftTyped, "the save already under way went through");

        await r.Click(p => p.MentionAsync("Typed on the next article."));
        var saved = false;
        await r.Click(async p => saved = await p.Save());

        saved.Should().BeTrue("the next article's form keeps its own edit version");
        (await r.Html()).Should().Contain("Autosave next article");
    }

    // A big screenshot on a slow connection: the step doesn't wait for it, so it finishes with the next article open.
    [Fact]
    public async Task AScreenshotStillUploading_WhenSteppingToTheNextArticle_IsSavedOnTheOneItWasPastedInto()
    {
        Guid left = await NewArticle("Upload left article"), next = await NewArticle("Upload next article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        SignInTheCircuit(r);
        var file = new HeldFile("shot.png", Samples.Png);
        var upload = Task.CompletedTask;
        await r.Press(p => upload = p.OnFiles(new InputFileChangeEventArgs([file])));
        r.Component.Uploading.Should().BeTrue();

        await r.Click(To(next));
        r.Component.Uploading.Should().BeFalse("nothing is uploading to the article now open");
        file.Arrive();
        await upload.WaitAsync(TimeSpan.FromSeconds(30));

        (await ScreenshotsOn(left)).Should().Be(1, "it was pasted into that article");
        (await ScreenshotsOn(next)).Should().Be(0);
        var html = await r.Html();
        html.Should().Contain("Upload next article").And.NotContain("f-caption-0");
        r.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().ContainSingle()
            .Which.Message.Should().Contain("Upload left article", "the toast says which article it went to");

        // Back on the article it was pasted into: there, once.
        await r.Click(To(left));
        (await r.Html()).Should().Contain("Upload left article").And.Contain("f-caption-0").And.NotContain("f-caption-1");
    }

    // There and back while it uploads: the form was read again meanwhile, and the screenshot joins the one now on screen.
    [Fact]
    public async Task AScreenshotStillUploading_WhenSteppingAwayAndBack_ShowsOnTheArticle()
    {
        Guid left = await NewArticle("Upload and back article"), next = await NewArticle("Upload passed article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        SignInTheCircuit(r);
        var file = new HeldFile("shot.png", Samples.Png);
        var upload = Task.CompletedTask;
        await r.Press(p => upload = p.OnFiles(new InputFileChangeEventArgs([file])));
        await r.Click(To(next));
        await r.Click(To(left));
        r.Component.Uploading.Should().BeTrue();

        file.Arrive();
        await upload.WaitAsync(TimeSpan.FromSeconds(30));

        (await ScreenshotsOn(left)).Should().Be(1);
        await r.Click(p => p.FocusAsync(ArticlePart.Assessment));   // drawn again
        (await r.Html()).Should().Contain("f-caption-0");
    }

    // The browser drops the files it was asked for before, once others are picked, unless their reading has started: each
    // file of a paste is started at once, so another paste loses none of them.
    [Fact]
    public async Task SeveralScreenshotsPastedAtOnce_AreAllStarted_SoAnotherPasteLosesNone()
    {
        var id = await NewArticle("Upload several article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{id}", new() { ["Id"] = id });
        SignInTheCircuit(r);
        HeldFile[] files = [new("one.png", Samples.Png), new("two.png", Samples.Png), new("three.png", Samples.Png)];
        var upload = Task.CompletedTask;
        await r.Press(p => upload = p.OnFiles(new InputFileChangeEventArgs(files)));
        files.Should().OnlyContain(f => f.Opened, "none has arrived yet, and each has been asked for");

        foreach (var f in files.Reverse()) f.Arrive();
        await upload.WaitAsync(TimeSpan.FromSeconds(30));
        await using var s = SignedIn(app, SignIn.Analyst);
        var saved = (await s.ServiceProvider.GetRequiredService<ArticleService>().GetAsync(id))!.Screenshots.OrderBy(x => x.SortOrder);
        saved.Select(x => x.File!.FileName).Should().Equal(["one.png", "two.png", "three.png"], "they keep the order they were pasted in");
    }

    // Two pastes on one article, both still uploading: the first to finish doesn't end the other's.
    [Fact]
    public async Task TwoUploadsToOneArticle_BothFinish_AndItSaysUploadingUntilTheLastDoes()
    {
        Guid id = await NewArticle("Upload twice article"), next = await NewArticle("Upload twice next article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{id}", new() { ["Id"] = id });
        SignInTheCircuit(r);
        HeldFile first = new("first.png", Samples.Png), second = new("second.png", Samples.Png), other = new("other.png", Samples.Png);
        Task one = Task.CompletedTask, two = Task.CompletedTask, three = Task.CompletedTask;
        await r.Press(p => one = p.OnFiles(new InputFileChangeEventArgs([first])));
        await r.Press(p => two = p.OnFiles(new InputFileChangeEventArgs([second])));

        // One more on the next article, which finishes first: the uploads left behind are still running.
        await r.Click(To(next));
        await r.Press(p => three = p.OnFiles(new InputFileChangeEventArgs([other])));
        r.Component.Uploading.Should().BeTrue();
        other.Arrive();
        await three.WaitAsync(TimeSpan.FromSeconds(30));
        r.Component.Uploading.Should().BeFalse("the next article's own upload is done");
        await r.Click(To(id));
        r.Component.Uploading.Should().BeTrue("both of this one's are still running");

        first.Arrive();
        await one.WaitAsync(TimeSpan.FromSeconds(30));
        r.Component.Uploading.Should().BeTrue("the second is still running");
        second.Arrive();
        await two.WaitAsync(TimeSpan.FromSeconds(30));
        r.Component.Uploading.Should().BeFalse();

        (await ScreenshotsOn(id)).Should().Be(2);
        (await ScreenshotsOn(next)).Should().Be(1);
        await r.Click(p => p.FocusAsync(ArticlePart.Assessment));   // drawn again
        (await r.Html()).Should().Contain("f-caption-0").And.Contain("f-caption-1").And.NotContain("f-caption-2");
    }

    private async Task<int> ScreenshotsOn(Guid id)
    {
        await using var s = SignedIn(app, SignIn.Analyst);
        return (await s.ServiceProvider.GetRequiredService<ArticleService>().GetAsync(id))!.Screenshots.Count;
    }

    private static void Type(ArticleEditorPanel p, string field, object? value) =>
        typeof(ArticleEditorPanel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, value);

    // Lines in Paste several, an open Add a report link and finds not yet added aren't edits, so nothing asks on the way
    // out: they're about the article left, and go with it.
    [Fact]
    public async Task SteppingToAnotherArticle_EmptiesTheBoxesHalfFilledOnTheOneLeft()
    {
        Guid left = await NewArticle("Half-filled article"), next = await NewArticle("Untouched article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        await r.Set(p =>
        {
            foreach (var (field, value) in new (string, object)[]
            {
                ("_showPasteBullets", true), ("_pasteBullets", "A line for the article left"),
                ("_addingLink", true), ("_linkUrl", "https://report.example/left"), ("_linkSource", "Left Vendor"),
            }) Type(p, field, value);
            p.IndicatorBox!.FindIn("Seen calling back to 203.0.113.45.");
        });
        await r.Click(p => p.FocusAsync(ArticlePart.Assessment));   // drawn again
        (await r.Html()).Should().Contain("A line for the article left").And.Contain("https://report.example/left").And.Contain("Add 1 selected");

        await r.Click(To(next));

        var html = await r.Html();
        html.Should().Contain("Untouched article").And.NotContain("Lines to turn into bullets").And.NotContain("id=\"link-url\"")
            .And.NotContain("Add 1 selected", "the finds were the other article's").And.NotContain("Seen calling back");
        await r.Set(p => Type(p, "_showPasteBullets", true));
        await r.Click(p => p.FocusAsync(ArticlePart.Assessment));
        (await r.Html()).Should().Contain("Lines to turn into bullets").And.NotContain("A line for the article left", "opened again, the box is empty");
    }

    private static T Field<T>(ArticleEditorPanel p, string field) =>
        (T)typeof(ArticleEditorPanel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p)!;

    // The browser's Back with a dialog open: what it asks was about the article left, so it doesn't stay to be answered
    // about the next one.
    [Fact]
    public async Task SteppingToAnotherArticle_ClosesTheTechniquePickerAndHandTo_LeftOpenOnTheOneLeft()
    {
        Guid left = await NewArticle("Dialogs open article"), next = await NewArticle("Dialogs next article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        await r.Set(p => Type(p, "_techniquesOpen", true));
        await r.Press(p => Field<HandToDialog>(p, "_handTo").OpenAsync());
        await r.HtmlOnce("Hand this article to a colleague");

        // Drawn again on the same article, they stay open.
        await r.Click(To(left));
        (await r.Html()).Should().Contain("Hand this article to a colleague").And.Contain("tide-atkm-panel");

        await r.Click(To(next));

        (await r.Html()).Should().Contain("Dialogs next article").And.NotContain("Hand this article to a colleague").And.NotContain("tide-atkm-panel");
        await r.Press(p => Field<HandToDialog>(p, "_handTo").OpenAsync());
        (await r.HtmlOnce("Hand this article to a colleague")).Should().Contain("Hand it to", "it opens again, for this article");
    }

    // The dialog that would say why is gone with the article it was on.
    [Fact]
    public async Task AHandOverRefusedAfterSteppingToAnotherArticle_IsToldInAToast()
    {
        Guid left = await NewArticle("Refused hand-over article"), next = await NewArticle("Stepped to article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        HandToDialog dialog = null!;
        await r.Set(p => (dialog = Field<HandToDialog>(p, "_handTo")).Fill("dev:nobody-here", null));
        await r.Click(To(next));

        await r.Click(_ => dialog.Save());

        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Should()
            .Contain(t => t.IsError && t.Message.StartsWith("“Refused hand-over article” wasn't handed over: "));
    }

    [Fact]
    public async Task SteppingToAnotherArticle_ClosesTheScreenshotOpenOnTheOneLeft()
    {
        Guid left = await NewArticle("Screenshot open article"), next = await NewArticle("No screenshot article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        await r.Set(p => Type(p, "_shot", new ScreenshotDialog.Shot(Guid.NewGuid(), "Of the article left")));

        await r.Click(To(next));

        (await r.Html()).Should().NotContain("Of the article left");
        await r.Set(p => typeof(ArticleEditorPanel).GetField("_shot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p).Should().BeNull());
    }
}
