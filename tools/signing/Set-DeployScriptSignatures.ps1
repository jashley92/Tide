#Requires -Version 5.1

<#
.SYNOPSIS
    Authenticode-signs every deploy script for a release, or, without a certificate, signs nothing and says so.

.DESCRIPTION
    The Release workflow runs this on a Windows runner before the bundle is assembled (docs/development/releasing.md,
    "Authenticode-signed deploy scripts"), so an operator whose execution policy is AllSigned, or RemoteSigned without
    unblocking the download, can run the scripts as shipped.

      - The certificate is -CertificateBase64 (a PFX, base64; the CODE_SIGNING_CERTIFICATE secret) with
        -CertificatePassword (CODE_SIGNING_PASSWORD). Without it, nothing is signed and the release ships the scripts
        unsigned, as before: a notice says so, and signed=false is written to $env:GITHUB_OUTPUT.
      - It must hold its private key and be for code signing (extended key usage 1.3.6.1.5.5.7.3.3).
      - Every .ps1 under -Path, lib\ included, is signed with SHA-256 and timestamped by -TimestampServer
        (CODE_SIGNING_TIMESTAMP_URL, the certificate authority's RFC 3161 address), so a signature still verifies after
        the certificate expires. Other files (the .psd1 answers template an operator edits, JSON, SQL) aren't signed.
      - Each signature must read back Valid. Anything else stops the release.
    It writes signed=true to $env:GITHUB_OUTPUT once every script is signed. The certificate's key is loaded for the
    run only and never written anywhere.

.PARAMETER Path
    The folder whose scripts are signed (default: this repository's deploy folder).

.PARAMETER CertificateBase64
    The code-signing certificate and its private key, as a base64 PFX. Empty: sign nothing.

.PARAMETER CertificatePassword
    The PFX's password.

.PARAMETER TimestampServer
    The RFC 3161 timestamp address. Required unless -AllowNoTimestamp.

.PARAMETER AllowNoTimestamp
    For tests: sign without a timestamp. A signature without one stops verifying when the certificate expires.

.PARAMETER AllowUntrusted
    For tests: accept a signature whose certificate chain this machine doesn't trust (a throwaway self-signed one).

.EXAMPLE
    ./tools/signing/Set-DeployScriptSignatures.ps1 -CertificateBase64 $env:CODE_SIGNING_CERTIFICATE `
        -CertificatePassword $env:CODE_SIGNING_PASSWORD -TimestampServer $env:CODE_SIGNING_TIMESTAMP_URL
#>
[CmdletBinding()]
param(
    [string] $Path = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'deploy'),
    [string] $CertificateBase64,
    [string] $CertificatePassword,
    [string] $TimestampServer,
    [switch] $AllowNoTimestamp,
    [switch] $AllowUntrusted
)

$ErrorActionPreference = 'Stop'

function Write-StepOutput([string] $Line) {
    if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value $Line -Encoding utf8 }
}

if (-not $CertificateBase64) {
    Write-Host ("::notice::No code-signing certificate (the CODE_SIGNING_CERTIFICATE secret isn't set), so the deploy " +
        "scripts ship unsigned, as before. docs/development/releasing.md says how to add one.")
    Write-StepOutput 'signed=false'
    return
}
if (-not $TimestampServer -and -not $AllowNoTimestamp) {
    throw ("A code-signing certificate is set but no timestamp server: set the CODE_SIGNING_TIMESTAMP_URL variable to " +
           "your certificate authority's RFC 3161 address. Without a timestamp every signature stops verifying when the " +
           "certificate expires, and installs on AllSigned can no longer run their kept scripts.")
}
if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "Not a folder: $Path" }

$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList @(
    [Convert]::FromBase64String($CertificateBase64), $CertificatePassword,
    [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::DefaultKeySet)
try {
    if (-not $cert.HasPrivateKey) { throw "The code-signing certificate has no private key: export it with its key, as a PFX." }
    $eku = @($cert.Extensions | Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
    if ($eku -notcontains '1.3.6.1.5.5.7.3.3') {
        throw "The certificate ($($cert.Subject)) isn't for code signing: its extended key usage lacks 1.3.6.1.5.5.7.3.3."
    }

    $scripts = @(Get-ChildItem -LiteralPath $Path -Recurse -File -Filter '*.ps1' | Sort-Object FullName)
    if ($scripts.Count -eq 0) { throw "No .ps1 under $Path to sign." }
    foreach ($file in $scripts) {
        $sign = @{ LiteralPath = $file.FullName; Certificate = $cert; HashAlgorithm = 'SHA256' }
        if ($TimestampServer) { $sign.TimestampServer = $TimestampServer }
        $null = Set-AuthenticodeSignature @sign
        $check = Get-AuthenticodeSignature -LiteralPath $file.FullName
        $signedByUs = $check.SignerCertificate -and $check.SignerCertificate.Thumbprint -eq $cert.Thumbprint
        $trusted = "$($check.Status)" -eq 'Valid' -or ($AllowUntrusted -and "$($check.Status)" -eq 'UnknownError')
        if (-not $signedByUs -or -not $trusted) {
            throw "$($file.Name)'s signature isn't Valid ($($check.Status): $($check.StatusMessage))."
        }
    }
    Write-Host "Signed $($scripts.Count) deploy scripts with $($cert.Subject) ($($cert.Thumbprint))."
    Write-StepOutput 'signed=true'
} finally {
    $cert.Dispose()
}
