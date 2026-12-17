using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// The security policy a researcher or an adopting team's reviewer looks for first: <c>SECURITY.md</c> at the root says
/// which versions get fixes, how to report privately and what response to expect, and the README and the install guide
/// both point to it.
/// </summary>
public class SecurityPolicyTests
{
    private static string Read(params string[] parts) => DeployScriptTests.ReadText(parts);

    [Fact]
    public void SecurityMd_NamesTheSupportedVersions_ThePrivateRoute_AndAResponseTarget()
    {
        var policy = Read("SECURITY.md");
        policy.Should().Contain("## Supported versions").And.Contain("latest minor release");
        policy.Should().Contain("## Reporting a vulnerability")
            .And.Contain("https://github.com/jashley92/Tide/security/advisories/new", "the private reporting form")
            .And.Contain("not a public issue");
        policy.Should().Contain("## What to expect").And.Contain("best effort");
        policy.Should().Contain("security advisory").And.Contain("Security fix", "a fix is marked in the release notes");
    }

    [Fact]
    public void TheInstallGuide_SaysWhatAnUpgradePromises_EachPromiseLinkedToWhatMakesItTrue()
    {
        var install = Read("docs", "INSTALL.md");
        var from = install.IndexOf("\n## What an upgrade promises\n", StringComparison.Ordinal);
        from.Should().BeGreaterThan(0);
        var to = install.IndexOf("\n## ", from + 1, StringComparison.Ordinal);
        var bullets = install[from..to].Split("\n- ").Skip(1).ToList();
        bullets.Should().HaveCount(4, "signed bundles, a verified backup, the rollback and the restore drill");
        bullets.Should().AllSatisfy(b => b.Should().Contain("]("), "every promise links to the script or ADR that keeps it");
        install[from..to].Should().Contain("recovery point is 15 minutes").And.Contain("restoreSeconds");
        Read("deploy", "Test-TideRestore.ps1").Should().Contain("restoreSeconds = $restoreSeconds", "the drill records what the guide says it does");
    }

    [Theory]
    [InlineData("README.md", "SECURITY.md")]
    [InlineData("docs/INSTALL.md", "../SECURITY.md")]
    public void TheReadme_AndTheInstallGuide_LinkToTheSecurityPolicy(string doc, string link) =>
        Read(doc.Split('/')).Should().Contain($"]({link})");
}
