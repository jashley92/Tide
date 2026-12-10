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

    [Theory]
    [InlineData("README.md", "SECURITY.md")]
    [InlineData("docs/INSTALL.md", "../SECURITY.md")]
    public void TheReadme_AndTheInstallGuide_LinkToTheSecurityPolicy(string doc, string link) =>
        Read(doc.Split('/')).Should().Contain($"]({link})");
}
