using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Tide.Domain.Entities;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>An action's files, picked while others are still being read.</summary>
[Trait(Areas.Trait, Areas.Actions)]
public class FilePickerTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task FilesPickedWhileOthersAreStillRead_AreAllKept_UpToTheLimit()
    {
        List<FilePicker.PendingFile> kept = [];
        await using var r = await RenderAsync<FilePicker>(app, "/", new() { ["Files"] = kept });
        HeldFile[] first = [.. Enumerable.Range(1, 6).Select(n => new HeldFile($"first-{n}.png", Samples.Png))];
        HeldFile[] tooMany = [.. Enumerable.Range(1, 5).Select(n => new HeldFile($"second-{n}.png", Samples.Png))];
        Task one = Task.CompletedTask, two = Task.CompletedTask;
        await r.Press(p => one = p.OnPick(new InputFileChangeEventArgs(first)));
        first.Should().OnlyContain(f => f.Opened, "the browser forgets one not yet started when others are picked");
        await r.Press(p => two = p.OnPick(new InputFileChangeEventArgs(tooMany)));

        foreach (var f in first) f.Arrive();
        await one.WaitAsync(TimeSpan.FromSeconds(30));
        r.Component.Reading.Should().BeTrue("the second five are still being read");
        foreach (var f in tooMany) f.Arrive();
        await two.WaitAsync(TimeSpan.FromSeconds(30));
        r.Component.Reading.Should().BeFalse();

        kept.Select(f => f.FileName).Should().Equal(first.Select(f => f.Name), "five more would make eleven");
        r.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().ContainSingle()
            .Which.Message.Should().Contain($"at most {ActionFile.MaxPerUpload} files");
    }
}
