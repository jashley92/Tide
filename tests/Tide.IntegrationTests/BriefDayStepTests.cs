using System.Data.Common;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The app with a read of a brief's meeting that a test can hold, so another day's load can overtake it.</summary>
public sealed class HeldMeetingReadApp : TideApp
{
    public HeldReads Held { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(Held)));
    }

    /// <summary>Holds the next read whose SQL names <see cref="Arm"/>'s table until <see cref="Release"/>.</summary>
    public sealed class HeldReads : DbCommandInterceptor
    {
        private string? _table;
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Arm(string table)
        {
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _table = table;
        }

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_table is { } table && command.CommandText.Contains(table, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _table, null, table) == table)
            {
                _reached.TrySetResult();
                await _release.Task;
            }
            return result;
        }
    }
}

/// <summary>Stepping a brief page to another day while it's still loading: the day it was loading is dropped.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefDayStepTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private DateOnly Today => app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;

    private static DateOnly Before(DateOnly day, int n)
    {
        for (var i = 0; i < n; i++) day = WorkingDays.Weekdays.Previous(day);
        return day;
    }

    [Fact]
    public async Task SteppingToAnotherDay_WhileTheLastStepIsStillLoading_ShowsTheDayInTheAddress_WithoutAnError()
    {
        var opened = Before(Today, 183);
        var busy = Before(Today, 182);
        var empty = Before(Today, 181);
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
            var article = await scope.ServiceProvider.GetRequiredService<ArticleService>()
                .CreateAsync("Day step overtaken article", "Vendor", null, TlpLevel.Clear);
            await briefs.AddArticleAsync((await briefs.GetOrStartAsync(busy)).Id, article);
        }

        await using var r = await RenderAsync<BriefPage>(app, $"/briefs/{opened:yyyy-MM-dd}", new() { ["Day"] = $"{opened:yyyy-MM-dd}" });

        // A step to the day with a brief, held while it reads that brief's meeting.
        app.Held.Arm("FROM \"MeetingNotes\"");
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(p => p.SetParametersAsync(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Day"] = $"{busy:yyyy-MM-dd}" }))); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);

        // Another click before it's done: the next day, which has no brief, loads in full.
        try
        {
            await r.Click(p => p.SetParametersAsync(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Day"] = $"{empty:yyyy-MM-dd}" }))).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }

        await FluentActions.Awaiting(() => first.WaitAsync(TimeSpan.FromSeconds(30))).Should().NotThrowAsync("the day the page moved on from is dropped, not read on with no brief");
        var html = await r.Html();
        html.Should().Contain($"Brief for {Ui.Day(empty)}").And.NotContain("Day step overtaken article",
            "the page shows the day in the address, not the running order of the day it left");
    }
}
