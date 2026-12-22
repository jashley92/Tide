using AwesomeAssertions;
using Tide.Application.Operations;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// A bundle that changes an existing source acts as saving it on the Sources page would: a changed filter or address
/// forgets the feed's validators so the next poll reads it whole, a corrected address or a source turned back on drops
/// the backoff, and the filters are stored as the editor stores them (and only for feeds).
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public sealed class ConfigBundleSourceImportTests : IDisposable
{
    private readonly TestDb _db = new();

    public ConfigBundleSourceImportTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private ConfigBundleService Service() => new(_db, _db.User, new CountingRoleDirectory(), TimeProvider.System, boundary: _db.Boundary);

    private static ConfigBundle Bundle(params BundleSource[] sources) =>
        new(ConfigBundle.FormatName, 1, DateTimeOffset.UtcNow, "Tester", "dev", [], [], sources, [], []);

    private static BundleSource Feed(string url = "https://vendor.example.org/feed", string? only = "Security", string kind = "Feed", bool enabled = true) =>
        new("Vendor blog", kind, url, "Green", "C", null, 60, enabled, false, only, null, null, null);

    private async Task Seed(bool enabled = true)
    {
        await using var ctx = _db.Context();
        ctx.Sources.Add(new Source
        {
            Name = "Vendor blog", Url = "https://vendor.example.org/feed", DefaultTlp = TlpLevel.Green, Reliability = SourceReliability.C,
            PollMinutes = 60, Enabled = enabled, OnlyCategories = "Security", ETag = "\"abc\"", LastModified = "Wed, 16 Dec 2026 08:00:00 GMT",
            ConsecutiveFailures = 5,
        });
        await ctx.SaveChangesAsync();
    }

    private Source Stored()
    {
        using var ctx = _db.Context();
        return ctx.Sources.Single(s => s.Name == "Vendor blog");
    }

    [Fact]
    public async Task ABundleThatLoosensASourcesFilter_ForgetsItsValidators_SoTheNextPollReadsTheFeedWhole()
    {
        await Seed();
        await Service().PreviewAndImportAsync(Bundle(Feed(only: "Security, Cloud")));
        var source = Stored();
        source.OnlyCategories.Should().Be("Security\nCloud", "stored as the Sources page stores it");
        source.ETag.Should().BeNull();
        source.LastModified.Should().BeNull();
        source.ConsecutiveFailures.Should().Be(5, "the address didn't change, so the backoff it earned stands");
    }

    [Fact]
    public async Task ABundleThatCorrectsAFailingSourcesAddress_DropsTheBackoff()
    {
        await Seed();
        await Service().PreviewAndImportAsync(Bundle(Feed(url: "https://vendor.example.org/rss")));
        var source = Stored();
        source.ConsecutiveFailures.Should().Be(0);
        source.ETag.Should().BeNull();
    }

    [Fact]
    public async Task ABundleThatTurnsAPausedSourceBackOn_DropsTheBackoff_ButKeepsItsValidators()
    {
        await Seed(enabled: false);
        await Service().PreviewAndImportAsync(Bundle(Feed()));
        var source = Stored();
        source.Enabled.Should().BeTrue();
        source.ConsecutiveFailures.Should().Be(0);
        source.ETag.Should().Be("\"abc\"");
    }

    [Fact]
    public async Task ABundleThatChangesNothing_IsUnchanged_AndKeepsTheValidatorsAndBackoff()
    {
        await Seed();
        var done = await Service().PreviewAndImportAsync(Bundle(Feed()));
        done.Changes.Single(c => c.Item == "Vendor blog").Kind.Should().Be(BundleChangeKind.Unchanged);
        var source = Stored();
        source.ETag.Should().Be("\"abc\"");
        source.ConsecutiveFailures.Should().Be(5);
    }

    [Fact]
    public async Task ABundleSourceThatIsNotAFeed_KeepsNoFilter()
    {
        await Seed();
        await Service().PreviewAndImportAsync(Bundle(Feed(kind: "CisaKev")));
        Stored().OnlyCategories.Should().BeNull("the editor keeps filters only for feeds");
    }

    private static BundleSource Api(string name = "SOAR (API)", string url = "https://api.invalid/SOAR", string tlp = "Clear") =>
        new(name, "Api", url, tlp, "F", null, 1440, false, false, null, null, null, null);

    private async Task SeedApi(params (string Name, string Url, bool Retired)[] sources)
    {
        await using var ctx = _db.Context();
        ctx.Sources.AddRange(sources.Select(s => new Source
        {
            Name = s.Name, Kind = SourceKind.Api, Url = s.Url, DefaultTlp = TlpLevel.Red, PollMinutes = 1440, Enabled = false, IsRetired = s.Retired,
        }));
        await ctx.SaveChangesAsync();
    }

    private List<Source> Sources()
    {
        using var ctx = _db.Context();
        return [.. ctx.Sources.OrderBy(s => s.Name)];
    }

    [Fact]
    public async Task ABundlesApiSource_UnderItsFirstName_IsTheRenamedOneHere_WarnedOfALowerTlp()
    {
        // Matched by name only, it came in as a second source at the caller's address, with no warning, and took its proposals.
        await SeedApi(("Playbook cases", "https://api.invalid/SOAR", false));

        var change = (await Service().PreviewAndImportAsync(Bundle(Api()))).Changes.Single();

        (change.Kind, change.Warning).Should().Be((BundleChangeKind.Update, true));
        change.Detail.Should().Contain("Lowers its default TLP").And.Contain("Playbook cases");
        var source = Sources().Should().ContainSingle().Subject;
        (source.Name, source.DefaultTlp).Should().Be(("Playbook cases", TlpLevel.Clear));
    }

    [Theory]
    [InlineData("Playbook cases")]
    [InlineData("SOAR (API)")]
    public async Task ARetiredApiSource_StaysRetired_WhateverTheBundleSays(string name)
    {
        await SeedApi((name, "https://api.invalid/SOAR", true));

        var change = (await Service().PreviewAndImportAsync(Bundle(Api()))).Changes.Single();

        change.Detail.Should().Contain("stays retired");
        Sources().Should().ContainSingle().Which.IsRetired.Should().BeTrue();
    }

    [Fact]
    public async Task ABundleWithTwoSourcesForOneCaller_ChangesTheOneHereOnce_AndAddsNoSecond()
    {
        await SeedApi(("Playbook cases", "https://api.invalid/SOAR", false));

        var done = await Service().PreviewAndImportAsync(Bundle(Api(tlp: "Green"), Api("Playbook cases", tlp: "Amber")));

        done.Changes.Select(c => c.Kind).Should().Equal(BundleChangeKind.Skipped, BundleChangeKind.Update);
        Sources().Should().ContainSingle().Which.DefaultTlp.Should().Be(TlpLevel.Amber);
    }

    [Fact]
    public async Task TwoSourcesForOneCaller_EachMatchTheirOwnInTheBundle()
    {
        await SeedApi(("Playbook cases", "https://api.invalid/SOAR", false), ("SOAR (API)", "https://api.invalid/SOAR", false));

        var done = await Service().PreviewAndImportAsync(await Service().ExportAsync());

        done.Changes.Where(c => c.Area == "Sources").Should().HaveCount(2).And.OnlyContain(c => c.Kind == BundleChangeKind.Unchanged);
    }

    [Theory]
    [InlineData("Api", "https://api.invalid/SIEM")]
    [InlineData("Feed", "https://vendor.example.org/feed")]
    public async Task ABundleSourceWithAnotherCallersName_LeavesTheApiSourceHereAsMade(string kind, string url)
    {
        // As the source's form does: the address and kind tie it to its caller.
        await SeedApi(("SOAR (API)", "https://api.invalid/SOAR", false));

        var change = (await Service().PreviewAndImportAsync(Bundle(Api(url: url) with { Kind = kind }))).Changes.Single();

        change.Kind.Should().Be(BundleChangeKind.Skipped);
        var source = Sources().Should().ContainSingle().Subject;
        (source.Kind, source.Url, source.DefaultTlp).Should().Be((SourceKind.Api, "https://api.invalid/SOAR", TlpLevel.Red));
    }
}
