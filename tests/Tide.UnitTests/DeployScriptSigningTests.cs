using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// Authenticode signing of the deploy scripts (tools/signing/Set-DeployScriptSignatures.ps1), which the Release workflow
/// runs on Windows when the CODE_SIGNING_CERTIFICATE secret is set: it signs every .ps1 under the folder, leaves other
/// files alone, and without a certificate signs nothing and says so. Every certificate is a throwaway made by the test.
/// </summary>
public partial class DeployScriptPowerShellTests
{
    // A self-signed certificate, as a base64 PFX with the password "pw": for code signing, or (codeSigning: false) for
    // server authentication only.
    private static (string Pfx, string Thumbprint) ThrowawayCertificate(bool codeSigning)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=TIDE test signing", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(codeSigning ? "1.3.6.1.5.5.7.3.3" : "1.3.6.1.5.5.7.3.1")], true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (Convert.ToBase64String(cert.Export(X509ContentType.Pfx, "pw")), cert.Thumbprint);
    }

    [WindowsFact]
    public void The_deploy_scripts_are_Authenticode_signed_when_a_certificate_is_given_and_left_alone_when_none_is()
    {
        var (pfx, thumbprint) = ThrowawayCertificate(codeSigning: true);
        var (serverPfx, _) = ThrowawayCertificate(codeSigning: false);
        foreach (var shell in Shells())
        {
            var r = Run($$"""
                $sign = Join-Path (Join-Path (Join-Path (Split-Path -Parent $deploy) 'tools') 'signing') 'Set-DeployScriptSignatures.ps1'
                $dir = Join-Path ([IO.Path]::GetTempPath()) ('tide-authenticode-' + [guid]::NewGuid().ToString('N'))
                function New-Folder {
                    $d = Join-Path $dir ([guid]::NewGuid().ToString('N'))
                    New-Item -ItemType Directory -Path (Join-Path $d 'lib') -Force | Out-Null
                    Set-Content -LiteralPath (Join-Path $d 'Install-Test.ps1') -Value 'Write-Output 1' -Encoding ascii
                    Set-Content -LiteralPath (Join-Path $d 'lib\TideTest.ps1') -Value 'function Get-TideTest { 2 }' -Encoding ascii
                    Set-Content -LiteralPath (Join-Path $d 'tide.config.template.psd1') -Value '@{ }' -Encoding ascii
                    return $d
                }
                function Go([hashtable] $A) {
                    $env:GITHUB_OUTPUT = Join-Path $dir ([guid]::NewGuid().ToString('N') + '.txt')
                    try { $r = & $sign @A 6>$null; $ok = $true; $err = '' } catch { $ok = $false; $err = $_.Exception.Message }
                    $output = if (Test-Path -LiteralPath $env:GITHUB_OUTPUT) { (Get-Content -LiteralPath $env:GITHUB_OUTPUT -Raw).Trim() } else { '' }
                    $signers = @(Get-ChildItem -LiteralPath $A.Path -Recurse -File | Sort-Object FullName | ForEach-Object {
                        $s = Get-AuthenticodeSignature -LiteralPath $_.FullName
                        "$($_.Name)=$(if ($s.SignerCertificate) { $s.SignerCertificate.Thumbprint } else { 'none' })"
                    })
                    [pscustomobject]@{ Ok = $ok; Error = $err; Output = $output; Signers = $signers }
                }
                try {
                    New-Item -ItemType Directory -Path $dir | Out-Null
                    $out = [ordered]@{}
                    $out.none = Go @{ Path = (New-Folder); CertificateBase64 = '' }
                    $out.signed = Go @{ Path = (New-Folder); CertificateBase64 = '{{pfx}}'; CertificatePassword = 'pw'; AllowNoTimestamp = $true; AllowUntrusted = $true }
                    $out.noTimestamp = Go @{ Path = (New-Folder); CertificateBase64 = '{{pfx}}'; CertificatePassword = 'pw'; AllowUntrusted = $true }
                    $out.untrusted = Go @{ Path = (New-Folder); CertificateBase64 = '{{pfx}}'; CertificatePassword = 'pw'; AllowNoTimestamp = $true }
                    $out.notForCode = Go @{ Path = (New-Folder); CertificateBase64 = '{{serverPfx}}'; CertificatePassword = 'pw'; AllowNoTimestamp = $true; AllowUntrusted = $true }
                } finally { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item Env:GITHUB_OUTPUT -ErrorAction SilentlyContinue }
                ConvertTo-Json -Depth 4 -Compress -InputObject $out
                """, shell);
            (bool Ok, string Error, string Output, string[] Signers) Go(string n)
            {
                var c = r.GetProperty(n);
                return (c.GetProperty("Ok").GetBoolean(), c.GetProperty("Error").GetString()!, c.GetProperty("Output").GetString()!,
                    [.. c.GetProperty("Signers").EnumerateArray().Select(x => x.GetString()!)]);
            }

            Go("none").Ok.Should().BeTrue(shell + ": " + Go("none").Error);
            Go("none").Output.Should().Be("signed=false");
            Go("none").Signers.Should().AllSatisfy(s => s.Should().EndWith("=none"));

            Go("signed").Ok.Should().BeTrue(shell + ": " + Go("signed").Error);
            Go("signed").Output.Should().Be("signed=true");
            Go("signed").Signers.Should().BeEquivalentTo([$"Install-Test.ps1={thumbprint}", $"TideTest.ps1={thumbprint}", "tide.config.template.psd1=none"],
                "every script is signed, and the answers template an operator edits isn't");

            Go("noTimestamp").Should().Match<(bool Ok, string Error, string Output, string[] Signers)>(g => !g.Ok && g.Error.Contains("timestamp"), shell);
            Go("untrusted").Should().Match<(bool Ok, string Error, string Output, string[] Signers)>(g => !g.Ok && g.Error.Contains("isn't Valid"), shell);
            Go("notForCode").Should().Match<(bool Ok, string Error, string Output, string[] Signers)>(g => !g.Ok && g.Error.Contains("code signing"), shell);
            foreach (var refused in new[] { "noTimestamp", "untrusted", "notForCode" })
                Go(refused).Output.Should().NotBe("signed=true", refused);
        }
    }
}
