using System.Text.RegularExpressions;
using AwesomeAssertions;
using Tide.Application.Settings;

namespace Tide.UnitTests;

/// <summary>
/// docs/architecture/security.md says what a reviewer most needs to trust: which endpoints answer without a sign-in, and
/// which secrets an administrator can save in the app. Each is a table between marker comments whose first column must
/// be the code's list, so the page can't drift from <c>Program.cs</c> or <see cref="StoredSecretDefinition.All"/>
/// (as <c>CapabilitiesTests.TheInstallGuidesTable_IsTheCodesTable</c> holds the role table).
/// </summary>
public partial class SecurityDocTests
{
    private static readonly string Doc = DeployScriptTests.ReadText("docs", "architecture", "security.md");

    // The rows of the table between <!-- name:start ... --> and <!-- name:end -->, each as its cells' text.
    private static List<string[]> Table(string name)
    {
        var from = Doc.IndexOf($"<!-- {name}:start", StringComparison.Ordinal);
        from.Should().BeGreaterThan(0, $"security.md marks the table with <!-- {name}:start --> and <!-- {name}:end -->");
        var to = Doc.IndexOf($"<!-- {name}:end -->", from, StringComparison.Ordinal);
        to.Should().BeGreaterThan(from);
        return [.. Doc[from..to].Split('\n')
            .Where(l => l.StartsWith('|') && !l.StartsWith("|---", StringComparison.Ordinal))
            .Skip(1)   // the header
            .Select(l => l.Trim('|').Split('|').Select(c => c.Trim()).ToArray())];
    }

    private static string Code(string cell) => FirstCode().Match(cell) is { Success: true } m ? m.Groups[1].Value : cell;

    [Fact]
    public void TheAnonymousEndpointsTable_IsTheEndpointsProgramMapsAnonymous() =>
        Table("anonymous-endpoints").Select(r => Code(r[0])).Should().BeEquivalentTo(DeployScriptTests.AnonymousRoutes(),
            "security.md lists each route Program.cs maps with AllowAnonymous(), and no other");

    [Fact]
    public void TheStoredSecretsTable_IsStoredSecretDefinitionAll()
    {
        var rows = Table("stored-secrets");
        rows.Select(r => Code(r[0])).Should().BeEquivalentTo(StoredSecretDefinition.All.Select(d => d.Key),
            "security.md lists each secret an administrator can save in the app, and no other");
        foreach (var row in rows)
            row.Should().Contain($"`{StoredSecretDefinition.Find(Code(row[0]))!.Purpose}`", "each row names its Data Protection purpose");
    }

    [Fact]
    public void EveryNeedsVerificationNote_InSecurityMd_CarriesAnOwnerAndADate() =>
        NeedsVerification().Matches(Doc).Where(m => !m.Groups["owner"].Success).Select(m => m.Value)
            .Should().BeEmpty("an open question names who checks it and since when: **Needs verification** (owner, yyyy-MM-dd):");

    [GeneratedRegex(@"`([^`]+)`", RegexOptions.None, 1000)]
    private static partial Regex FirstCode();

    [GeneratedRegex(@"\*\*Needs verification(?<owner> \([^,)]+, \d{4}-\d{2}-\d{2}\))?:?\*\*", RegexOptions.None, 1000)]
    private static partial Regex NeedsVerification();
}
