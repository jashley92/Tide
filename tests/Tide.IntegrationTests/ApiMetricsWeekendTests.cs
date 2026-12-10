using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Api;
using Tide.Application.Metrics;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// GET /api/v1/metrics with no <c>to</c> ends on the current brief day, as <c>to=today</c>, the Metrics history page and
/// the CSV export do: on a Saturday that's Monday, whose numbers may already be in.
/// </summary>
[Trait(Areas.Trait, Areas.Metrics)]
public class ApiMetricsWeekendTests(SaturdayApp app) : IClassFixture<SaturdayApp>
{
    private static readonly DateOnly Monday = new(2026, 11, 16);

    [Fact]
    public async Task OnAWeekend_NoTo_EndsOnTheCurrentBriefDay_AsToTodayDoes()
    {
        string token;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var metrics = scope.ServiceProvider.GetRequiredService<MetricsService>();
            var group = await metrics.AddGroupAsync("weekend api group");
            await metrics.SaveMetricAsync(new MetricForm { GroupId = group, Name = "weekend api phishing reports" });
            var id = (await metrics.ListAsync()).SelectMany(g => g.Metrics).Single(m => m.Name == "weekend api phishing reports").Id;
            await metrics.SaveValueAsync(id, Monday, 7, null);
            token = (await scope.ServiceProvider.GetRequiredService<ApiTokenService>()
                .IssueAsync("Weekend metrics", [ApiScopes.MetricsRead], TlpLevel.Green, 1)).Token;
        }
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var explicitToday = await client.GetFromJsonAsync<ApiMetrics>("/api/v1/metrics?to=today");
        var byDefault = await client.GetFromJsonAsync<ApiMetrics>("/api/v1/metrics");

        explicitToday!.To.Should().Be(Monday);
        explicitToday.Values.Should().Contain(v => v.Day == Monday && v.Value == 7);
        byDefault!.To.Should().Be(Monday, "the docs say the default end is today, which the API reads as the current brief day");
        byDefault.Values.Should().Contain(v => v.Day == Monday && v.Value == 7, "Monday's number was already entered");
    }
}
