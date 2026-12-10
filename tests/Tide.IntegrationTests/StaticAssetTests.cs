using System.Net;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;

namespace Tide.IntegrationTests;

/// <summary>Static assets are fingerprinted by the build (app.MapStaticAssets and @Assets in App.razor): a changed file
/// gets a new address, so no one bumps a ?v= by hand, and the address a page links is cached for good.</summary>
[Trait(Areas.Trait, Areas.Platform)]
public partial class StaticAssetTests(StaticAssetTests.CachingApp app) : IClassFixture<StaticAssetTests.CachingApp>
{
    /// <summary>The app with the caching it has in production: Development serves every asset uncached, for hot reload.</summary>
    public sealed class CachingApp : TideApp
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("EnableStaticAssetsDevelopmentCaching", "true");
        }
    }

    private async Task<List<string>> LinkedAssets()
    {
        var html = await app.CreateClient().GetStringAsync("/");
        return [.. Linked().Matches(html).Select(m => m.Groups[1].Value)];
    }

    [Fact]
    public async Task ThePage_LinksEveryScriptAndStylesheet_ByAFingerprintedAddress()
    {
        var assets = await LinkedAssets();
        assets.Should().Contain(u => u.StartsWith("css/", StringComparison.Ordinal)).And.Contain(u => u.StartsWith("js/", StringComparison.Ordinal));
        assets.Should().OnlyContain(u => Fingerprinted().IsMatch(u), "the build versions each address by its content; nobody stamps a ?v=");
    }

    [Fact]
    public async Task AFingerprintedAddress_IsServed_WithItsContentType_AndCachedForGood()
    {
        var client = app.CreateClient();
        foreach (var asset in await LinkedAssets())
        {
            var res = await client.GetAsync("/" + asset);
            res.StatusCode.Should().Be(HttpStatusCode.OK, asset);
            res.Content.Headers.ContentType!.MediaType.Should().Be(asset.EndsWith(".css", StringComparison.Ordinal) ? "text/css" : "text/javascript", asset);
            res.Headers.CacheControl!.ToString().Should().Contain("max-age=31536000").And.Contain("immutable", asset);
        }
    }

    [Fact]
    public async Task ThePlainAddress_StillAnswers_ButIsRevalidated()
    {
        // A page or a test that names the file itself still gets it, but not cached for good: its content changes under
        // the same address.
        var res = await app.CreateClient().GetAsync(Stylesheet.First);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Headers.CacheControl?.ToString().Should().NotContain("immutable");
    }

    // Every script and stylesheet the page links (the framework's own blazor.web.js among them).
    [GeneratedRegex("(?:src|href)=\"([^\"]+\\.(?:js|css))\"")]
    private static partial Regex Linked();

    [GeneratedRegex(@"\.[a-z0-9]{6,}\.(?:js|css)$")]
    private static partial Regex Fingerprinted();
}
