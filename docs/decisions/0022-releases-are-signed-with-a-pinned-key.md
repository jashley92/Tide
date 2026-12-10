# 0022. Releases are signed with a pinned key

- **Status:** Accepted
- **Recorded:** 2026-11-07
- **Accepted:** 2026-11-07. The owner chose signed releases with a pinned public key, and an offline hash check for
  servers that can't reach github.com.

## Context

An upgrade runs the new release's scripts as an administrator on the web server. Until v1.8.0 the only check on a
bundle was its SHA-256 against the release's `.sha256`, fetched from github.com. That has two gaps. Many servers can't
reach github.com, so the check was skipped with a warning, and there was no way to give the hash by hand. And a hash
fetched from the same place as the zip proves only that the two match: whoever can change one can change the other.

## Decision

- **Every release is signed.** The Release workflow signs `tide-<v>.zip` with the private key in the repository
  secret `RELEASE_SIGNING_KEY`: RSA-3072, RSA-PSS with SHA-256 and a 32-byte salt, by `openssl dgst` on the runner. It
  publishes `tide-<v>.zip.sig` beside the zip and its `.sha256`. Without the secret the release fails, so no release is
  published unsigned. It also fails when the secret's public key isn't one the repository pins, and it runs
  `Test-TideBundle.ps1` on the signed bundle before publishing, so a wrong secret or mismatched parameters never ship.
- **The trusted keys are pinned in the scripts**, in `deploy/lib/TideReleaseKeys.ps1`: an array of public keys as RSA
  XML (which loads with `FromXmlString` on Windows PowerShell 5.1 and PowerShell 7), each with an id, the first 16 hex
  characters of the SHA-256 of its SubjectPublicKeyInfo. Not a certificate authority, nor Authenticode: TIDE has one
  publisher, and a pinned key needs no infrastructure, no expiry and no network.
- **The installed script checks the new bundle**, before it expands it or hands over to the bundle's own script,
  because a bundle can't vouch for itself. A signature that doesn't verify is refused. While any key is pinned, a
  bundle with no signature is refused unless `-AllowUnsigned` (bundles from before signing, and downgrades to them),
  which falls back to the hash with a warning. With no key pinned, the hash checks are all there is, as before.
- **The hash can be checked offline.** `-ExpectedSha256 <hex>`, or the release's `.sha256` beside the zip, is used
  before github.com is asked. github.com is asked only for an unsigned bundle with neither.
- **The key is made once by the owner**, with `tools/signing/New-ReleaseSigningKey.ps1`: it sets the secret through
  `gh` (the key is never shown), writes the only other copy to a backup the owner keeps offline, and pins the public
  key. Nothing in CI or the tests uses the real key; the tests make throwaway keys.
- **A new key is rotated in through a release signed by the old one**: pin the new key, release (signed by the old),
  then switch the secret. Installs learn the new key from a release they already trust.
- `Test-TideBundle.ps1` runs the same checks without upgrading, for a workstation before the zip goes to the server
  and for a first install.

## Consequences

- v1.8.0's scripts pin no key, so the first signed release (v1.9.0) is checked by its hash only when installed or
  upgraded to; signatures protect the upgrades after it.
- `Install-Tide.ps1` comes inside the bundle and can't check it. A first install is checked by hand: with
  `Test-TideBundle.ps1` from an earlier release's deploy folder, or against the hash on the release page.
- Losing the private key means no further release can be signed with it. A new key then can't be introduced through a
  signed release, so each install takes the next bundle with `-AllowUnsigned` and its hash checked, or has its
  `TideReleaseKeys.ps1` replaced by hand. A leaked key is handled the same way, after removing it from the pinned list.
- An install that skips the release that introduced a new key refuses bundles signed by it, and upgrades through that
  release first.
- Anyone who can write to an install's `<site folder>-deploy` can change the pinned keys; that folder is writable only
  by Administrators and SYSTEM.

## Amended 2026-12-10: the SBOM is signed with the same key, and the build is attested

A signature proves who built a bundle, not what's in it. An adopting team's review asks for both.

- **Each release publishes a CycloneDX SBOM**, `tide-<v>.sbom.cdx.json`: every NuGet package the app carries, with its
  version, licence and hash, written by the CycloneDX .NET tool (pinned in `.config/dotnet-tools.json`) from the locked
  restore, so it lists exactly the versions CI tested.
- **The SBOM is signed with the release key**, by the same `openssl dgst` command and parameters as the zip, as
  `tide-<v>.sbom.cdx.json.sig`. No second key: an SBOM is worth trusting only as far as the bundle is, and one key keeps
  one rotation story. `Test-TideBundle.ps1` checks it when it's beside the zip (`Invoke-TideSbomCheck`) and refuses one
  that doesn't verify, or an unsigned one while keys are pinned unless `-AllowUnsigned`. `Upgrade-Tide.ps1` doesn't
  fetch it: the SBOM informs a review; it isn't what's installed.
- **The zip and the SBOM get a GitHub build-provenance attestation** (`actions/attest`, Sigstore-signed with the
  workflow run's identity), which says which commit and workflow built them. It complements the pinned key rather than
  replacing it: verifying it needs `gh` and github.com, which many servers lack, while the pinned-key check works
  offline.
- **Authenticode on the deploy scripts serves execution policy, not this check.** When the owner configures a
  code-signing certificate, the Release workflow also Authenticode-signs every deploy script, so servers on `AllSigned`
  can run them. The decision above stands: the installed script trusts a bundle by its pinned release key alone, and a
  release without a certificate ships its scripts unsigned.
