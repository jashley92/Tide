using System.Text;
using AwesomeAssertions;
using Tide.TestSupport;
using Tide.Web.Security;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>
/// Which protocol a Windows sign-in used, for Diagnostics: Kerberos, or NTLM where Negotiate fell back without saying so
/// (no SPN for the host name, an IP address, a machine outside the domain, the server itself).
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public sealed class SignInProtocolTests
{
    // A Negotiate (SPNEGO) token as a browser sends it with a Kerberos ticket: the GSS-API header, SPNEGO's OID, then
    // the mechanisms offered, the Microsoft Kerberos OID first and NTLM's among them, and the ticket.
    private static readonly byte[] SpnegoKerberos =
    [
        0x60, 0x82, 0x01, 0x00, 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02, 0xA0, 0x81, 0xF0, 0x30, 0x81, 0xED, 0xA0, 0x30, 0x30, 0x2E,
        0x06, 0x09, 0x2A, 0x86, 0x48, 0x82, 0xF7, 0x12, 0x01, 0x02, 0x02,
        0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02,
        0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A,
        0xA2, 0x10, 0x04, 0x0E, 0x60, 0x0C, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02, 0x01, 0x00,
    ];

    // NTLM's first message (NEGOTIATE_MESSAGE), as a browser sends it alone when it can't get a Kerberos ticket.
    private static readonly byte[] NtlmNegotiate = [.. Encoding.ASCII.GetBytes("NTLMSSP\0"), 0x01, 0x00, 0x00, 0x00, 0x97, 0x82, 0x08, 0xE2];

    // The same NTLM message wrapped in SPNEGO, offering NTLM's OID only.
    private static readonly byte[] SpnegoNtlm =
    [
        0x60, 0x40, 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02, 0xA0, 0x36, 0x30, 0x34, 0xA0, 0x0E, 0x30, 0x0C,
        0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A, 0xA2, 0x22, 0x04, 0x20,
        .. NtlmNegotiate,
    ];

    [Fact]
    public void The_Authorization_header_says_Kerberos_or_NTLM()
    {
        SignInProtocols.FromAuthorizationHeader("Negotiate " + Convert.ToBase64String(SpnegoKerberos)).Should().Be(SignInProtocol.Kerberos);
        SignInProtocols.FromAuthorizationHeader("Negotiate " + Convert.ToBase64String(NtlmNegotiate)).Should().Be(SignInProtocol.Ntlm,
            "Windows sends a bare NTLM message under Negotiate when it can't get a ticket");
        SignInProtocols.FromAuthorizationHeader("Negotiate " + Convert.ToBase64String(SpnegoNtlm)).Should().Be(SignInProtocol.Ntlm);
        SignInProtocols.FromAuthorizationHeader("NTLM " + Convert.ToBase64String(NtlmNegotiate)).Should().Be(SignInProtocol.Ntlm);

        SignInProtocols.FromAuthorizationHeader(null).Should().BeNull();
        SignInProtocols.FromAuthorizationHeader("Bearer tide_abc123").Should().BeNull("an API token isn't a Windows sign-in");
        SignInProtocols.FromAuthorizationHeader("Negotiate !!not-base64!!").Should().Be(SignInProtocol.Unknown);
        // A token that names neither: under the NTLM scheme it can only be NTLM; under Negotiate, nothing to go on.
        var opaque = Convert.ToBase64String([0x01, 0x02, 0x03, 0x04]);
        SignInProtocols.FromAuthorizationHeader("NTLM " + opaque).Should().Be(SignInProtocol.Ntlm);
        SignInProtocols.FromAuthorizationHeader("Negotiate " + opaque).Should().Be(SignInProtocol.Unknown);
        SignInProtocols.FromAuthorizationHeader("Negotiate").Should().BeNull("a scheme with no token says nothing");
    }

    [Fact]
    public void A_request_with_a_token_says_at_once_and_without_one_the_logon_is_asked_only_when_due()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var protocols = new SignInProtocols(clock);
        var asked = 0;
        SignInProtocol Package() { asked++; return SignInProtocol.Ntlm; }

        // The first request on a connection carries the token: it decides, and the logon isn't asked.
        SignInProtocolMiddleware.Observe(protocols, "S-1-5-21-1", "Negotiate " + Convert.ToBase64String(SpnegoKerberos), "tide.contoso.com", Package);
        protocols.For("S-1-5-21-1")!.Protocol.Should().Be(SignInProtocol.Kerberos);
        asked.Should().Be(0);

        // The connection's later requests carry none: the person isn't due yet, so nothing is read.
        SignInProtocolMiddleware.Observe(protocols, "S-1-5-21-1", null, "tide.contoso.com", Package);
        asked.Should().Be(0);

        // Someone new with no token: the logon's package is read once, then not again until they're due.
        SignInProtocolMiddleware.Observe(protocols, "S-1-5-21-2", null, "10.0.0.5", Package);
        SignInProtocolMiddleware.Observe(protocols, "S-1-5-21-2", null, "10.0.0.5", Package);
        asked.Should().Be(1);
        protocols.For("S-1-5-21-2").Should().Be(new SignInSeen(SignInProtocol.Ntlm, "10.0.0.5", clock.Now));

        clock.Now += SignInProtocols.Refresh;
        SignInProtocolMiddleware.Observe(protocols, "S-1-5-21-2", null, "10.0.0.5", Package);
        asked.Should().Be(2);
    }

    [Fact]
    public void A_logon_package_names_the_protocol()
    {
        SignInProtocols.FromPackage("Kerberos").Should().Be(SignInProtocol.Kerberos);
        SignInProtocols.FromPackage("NTLM").Should().Be(SignInProtocol.Ntlm);
        SignInProtocols.FromPackage("Negotiate").Should().Be(SignInProtocol.Unknown);
        SignInProtocols.FromPackage(null).Should().Be(SignInProtocol.Unknown);
    }

    [Fact]
    public void Each_persons_latest_sign_in_counts_once_and_an_unknown_keeps_what_was_known()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var protocols = new SignInProtocols(clock);
        protocols.Due("S-1-5-21-1").Should().BeTrue();

        protocols.Record("S-1-5-21-1", SignInProtocol.Ntlm, "tide.contoso.com");
        protocols.Record("S-1-5-21-2", SignInProtocol.Kerberos, "tide.contoso.com");
        protocols.Record("S-1-5-21-3", SignInProtocol.Ntlm, "10.0.0.5");
        protocols.Due("S-1-5-21-1").Should().BeFalse("it was just read");

        protocols.Record("S-1-5-21-1", SignInProtocol.Kerberos, "tide.contoso.com");   // the SPN was added
        protocols.Record("S-1-5-21-2", SignInProtocol.Unknown, "tide.contoso.com");

        protocols.For("S-1-5-21-1")!.Protocol.Should().Be(SignInProtocol.Kerberos);
        protocols.For("S-1-5-21-2")!.Protocol.Should().Be(SignInProtocol.Kerberos, "an unknown doesn't replace a protocol already known");
        protocols.For("S-1-5-21-9").Should().BeNull();
        protocols.Snapshot().Select(c => (c.Name, c.People)).Should().Equal(("Kerberos", 2), ("NTLM", 1), ("Unknown", 0));
        protocols.NtlmHosts().Should().Equal("10.0.0.5");

        clock.Now += SignInProtocols.Refresh;
        protocols.Due("S-1-5-21-1").Should().BeTrue("a person's sign-in is read again after a while");
    }

    private static SignInInfo Info(SignInSeen? yours, int kerberos, int ntlm, params string[] ntlmHosts) => new(yours,
        [new(SignInProtocol.Kerberos, "Kerberos", kerberos), new(SignInProtocol.Ntlm, "NTLM", ntlm), new(SignInProtocol.Unknown, "Unknown", 0)],
        ntlmHosts, @"CONTOSO\WEB01$");

    [Fact]
    public void Diagnostics_flags_NTLM_with_the_SPN_that_fixes_it()
    {
        var at = DateTimeOffset.UnixEpoch;
        var kerberos = SystemDiagnostics.SignInChecks(Info(new(SignInProtocol.Kerberos, "tide.contoso.com", at), 3, 0)).ToList();
        kerberos.Select(c => (c.Label, c.Level)).Should().Equal(("Your sign-in", CheckLevel.Ok), ("Everyone's sign-ins", CheckLevel.Ok));
        kerberos[1].Detail.Should().Be("All 3 people since the app started signed in with Kerberos.");

        var ntlm = SystemDiagnostics.SignInChecks(Info(new(SignInProtocol.Ntlm, "tide.contoso.com", at), 1, 2, "tide.contoso.com")).ToList();
        ntlm.Select(c => (c.Label, c.Level)).Should().Equal(("Your sign-in", CheckLevel.Attention), ("Everyone's sign-ins", CheckLevel.Attention));
        ntlm[0].Detail.Should().StartWith("NTLM at tide.contoso.com, not Kerberos")
            .And.Contain(@"setspn -S HTTP/tide.contoso.com CONTOSO\WEB01$");
        ntlm[1].Detail.Should().StartWith("2 of 3 people since the app started signed in with NTLM (opened at tide.contoso.com).");

        // The development sign-in and API tokens aren't Windows sign-ins: nothing to judge, and no one else's to count yet.
        SystemDiagnostics.SignInChecks(Info(null, 0, 0)).Should().ContainSingle()
            .Which.Should().Be(new HealthItem("Your sign-in", CheckLevel.Info, "Not a Windows sign-in, or none seen since the app started.") { Part = HealthPart.SignIn });
    }

    [Fact]
    public void Diagnostics_names_the_computer_account_in_the_machine_s_domain_not_the_app_pool_s()
    {
        // Under ApplicationPoolIdentity the process's own domain is IIS APPPOOL (NT AUTHORITY under NetworkService), which
        // holds no computer account: setspn needs the domain the server is joined to, as the deploy scripts name it.
        SystemDiagnostics.ComputerAccount("SERVER22-APPA", "CORP").Should().Be(@"CORP\SERVER22-APPA$");
        SystemDiagnostics.ComputerAccount("SERVER22-APPA", null).Should().Be("SERVER22-APPA$", "a server in a workgroup has no domain to name");
    }
}
