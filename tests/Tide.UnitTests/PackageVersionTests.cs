using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// A tag rebuilds the binaries CI tested: every package version is exact and set once, in Directory.Packages.props;
/// every project restores from a lock file; and CI and the release restore in locked mode, failing on a lock file that
/// doesn't match (docs/development/testing.md, "Package versions and lock files").
/// </summary>
public partial class PackageVersionTests
{
    private static string Root => DeployScriptTests.RepoRoot();

    // Every project in Tide.sln, rather than a walk of the whole tree (node_modules, worktrees).
    private static readonly IReadOnlyList<string> Projects = [.. SolutionProject()
        .Matches(File.ReadAllText(Path.Combine(Root, "Tide.sln")))
        .Select(m => Path.Combine(Root, m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar)))];

    [Fact]
    public void EveryPackageVersion_IsExact_AndSetCentrally()
    {
        var props = XDocument.Load(Path.Combine(Root, "Directory.Packages.props"));
        props.Descendants("ManagePackageVersionsCentrally").Single().Value.Should().Be("true");
        var versions = props.Descendants("PackageVersion").ToList();
        versions.Should().NotBeEmpty();
        versions.Select(v => (string)v.Attribute("Include")!).Should().OnlyHaveUniqueItems();
        versions.Where(v => !ExactVersion().IsMatch((string?)v.Attribute("Version") ?? ""))
            .Select(v => $"{v.Attribute("Include")} {v.Attribute("Version")}")
            .Should().BeEmpty("a floating version (10.*) or a range resolves whatever is newest on the day of the build");
    }

    [Fact]
    public void NoProject_CarriesAVersionOfItsOwn()
    {
        Projects.Should().NotBeEmpty();
        var own = Projects
            .SelectMany(p => XDocument.Load(p).Descendants("PackageReference")
                .Where(r => r.Attribute("Version") is not null || r.Attribute("VersionOverride") is not null
                    || r.Element("Version") is not null || r.Element("VersionOverride") is not null)
                .Select(r => $"{Path.GetRelativePath(Root, p)}: {r.Attribute("Include")}"));
        own.Should().BeEmpty("versions live in Directory.Packages.props");
    }

    [Fact]
    public void EveryProject_RestoresFromALockFile()
    {
        XDocument.Load(Path.Combine(Root, "Directory.Build.props")).Descendants("RestorePackagesWithLockFile").Single().Value
            .Should().Be("true");
        Projects.Where(p => !File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "packages.lock.json")))
            .Select(p => Path.GetRelativePath(Root, p))
            .Should().BeEmpty("each project's packages.lock.json is committed (dotnet restore writes it)");
    }

    [Fact]
    public void EveryDirectPackage_InALockFile_IsPinnedHere_NotByTheSdkThatRanTheRestore()
    {
        // A package the SDK adds by itself is locked at the version that SDK bundles, so the lock file would follow
        // whichever SDK restored it. Each must be pinned too (Directory.Build.targets).
        var props = XDocument.Load(Path.Combine(Root, "Directory.Packages.props"));
        var pinned = props.Descendants("PackageVersion").ToDictionary(v => (string)v.Attribute("Include")!, v => (string)v.Attribute("Version")!);
        pinned["Microsoft.AspNetCore.App.Internal.Assets"] = props.Descendants("TideAspNetCoreAssetsVersion").Single().Value;
        var unpinned = Projects
            .Select(p => Path.Combine(Path.GetDirectoryName(p)!, "packages.lock.json"))
            .Where(File.Exists)
            .SelectMany(f => JsonNode.Parse(File.ReadAllText(f))!["dependencies"]!.AsObject()
                .SelectMany(tfm => tfm.Value!.AsObject())
                .Where(d => (string?)d.Value!["type"] == "Direct")
                .Select(d => (d.Key, Resolved: (string?)d.Value!["resolved"]))
                .Where(d => !pinned.TryGetValue(d.Key, out var v) || v != d.Resolved)
                .Select(d => $"{Path.GetRelativePath(Root, f)}: {d.Key} {d.Resolved}"));
        unpinned.Should().BeEmpty("run dotnet restore after changing Directory.Packages.props, and commit the lock files");
    }

    [Fact]
    public void TheSdkAddedAssetsPackage_MovesWithTheAspNetCorePackages()
    {
        // TideAspNetCoreAssetsVersion is an MSBuild property, which Dependabot doesn't move: when it bumps the ASP.NET Core
        // packages, this fails until the property is moved with them.
        var props = XDocument.Load(Path.Combine(Root, "Directory.Packages.props"));
        var negotiate = props.Descendants("PackageVersion")
            .Single(v => (string?)v.Attribute("Include") == "Microsoft.AspNetCore.Authentication.Negotiate");
        props.Descendants("TideAspNetCoreAssetsVersion").Single().Value
            .Should().Be((string)negotiate.Attribute("Version")!, "Microsoft.AspNetCore.App.Internal.Assets ships with ASP.NET Core");
    }

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("release.yml")]
    public void CiAndTheRelease_RestoreInLockedMode(string workflow)
    {
        var text = DeployScriptTests.ReadText(".github", "workflows", workflow);
        var restores = DotnetRestore().Matches(text).Select(m => m.Value.Trim()).ToList();
        restores.Should().NotBeEmpty();
        restores.Where(r => !r.Contains("--locked-mode", StringComparison.Ordinal))
            .Should().BeEmpty("a lock file out of date fails the restore rather than being rewritten");
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", RegexOptions.None, 1000)]
    private static partial Regex ExactVersion();

    [GeneratedRegex(@"""([^""]+\.csproj)""", RegexOptions.None, 1000)]
    private static partial Regex SolutionProject();

    [GeneratedRegex(@"dotnet restore[^\n]*", RegexOptions.None, 1000)]
    private static partial Regex DotnetRestore();
}
