# Releasing and the signing key

How a release is signed, the key and its secret, and how to set it up, rotate it or recover from losing it. It's for
the owner, who tags releases. What a release contains and how it's built is in
[testing.md](testing.md#releaseyml); how installs check a bundle is in
[deploy/README.md](../../deploy/README.md#checking-a-bundle); why, in
[ADR 0022](../decisions/0022-releases-are-signed-with-a-pinned-key.md).

**Contents**

- [How a release is signed](#how-a-release-is-signed)
- [Setting up the key](#setting-up-the-key)
- [Rotating the key](#rotating-the-key)
- [A lost or leaked key](#a-lost-or-leaked-key)
- [Authenticode-signed deploy scripts](#authenticode-signed-deploy-scripts)
- [Shipping a security fix](#shipping-a-security-fix)

## How a release is signed

The `release` job of `.github/workflows/release.yml`, after it zips the bundle and its `.sha256`:

1. **List what's in it.** `dotnet CycloneDX` (a local tool in `.config/dotnet-tools.json`) writes
   `tide-<v>.sbom.cdx.json`, a CycloneDX SBOM of every NuGet package `src/Tide.Web` carries, from the locked restore.
2. **Sign the bundle and the SBOM.** Fails unless the repository secret `RELEASE_SIGNING_KEY` holds a PEM private key. Writes it to
   a `mktemp` file (mode 0600, deleted when the step ends), derives its key id
   (`openssl pkey -pubout -outform DER | sha256sum`, the first 16 hex characters), and fails unless
   `deploy/lib/TideReleaseKeys.ps1` pins that id. Then signs:
   `openssl dgst -sha256 -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:32 -sign <key> -out <file>.sig <file>`,
   for the zip and for the SBOM.
3. **Verify it as an install would.** Runs `deploy/Test-TideBundle.ps1 -Offline` under PowerShell 7 on the runner:
   both signatures against the pinned keys and the `.sha256` beside the zip.
4. **Attest the build.** `actions/attest` records a SLSA build-provenance attestation for the zip and the SBOM, signed
   through Sigstore with the workflow run's identity (the job's `id-token: write` and `attestations: write`).
   `gh attestation verify tide-<v>.zip -R jashley92/Tide` checks it.
5. **Publish** the zip, its `.sha256` and `.sig`, the SBOM and its `.sig` as the release's five assets.

No release is published unsigned: without the secret, or with a secret whose key isn't pinned, the job fails before
anything is published. Fix the secret or merge the pinning, delete the tag and push it again.

## Setting up the key

Once, before the first signed release (v1.9.0). On your workstation, from a clone of the repository, with the GitHub
CLI signed in (`gh auth status`) as an account that can set the repository's secrets:

```powershell
git switch -c release-signing-key origin/main
pwsh tools/signing/New-ReleaseSigningKey.ps1 -BackupPath E:\tide-release-key.pem
```

`tools/signing/New-ReleaseSigningKey.ps1` runs on PowerShell 7 or Windows PowerShell 5.1. It:

- generates an RSA-3072 key pair;
- writes the private key (PEM, PKCS#8) to `-BackupPath`, which must be a new file. It's the only copy outside
  GitHub's secret store, which can't be read back. Move it offline or into a password manager straight away, and
  delete any other copy;
- pipes the PEM to `gh secret set RELEASE_SIGNING_KEY --repo jashley92/Tide`, so it's never on screen or in shell
  history;
- adds the public key to `deploy/lib/TideReleaseKeys.ps1` above the marker line;
- prints the key id and the next steps, and nothing of the key.

Then commit `deploy/lib/TideReleaseKeys.ps1`, open a pull request, merge it, and tag the release as usual. The order
matters: a tag on a commit whose `TideReleaseKeys.ps1` doesn't pin the secret's key fails to release.

`-DryRun -KeysPath <copy of TideReleaseKeys.ps1>` does everything but `gh`, and writes the public key to the copy; the
tests use it with throwaway keys. `-Repository` names another repository's secret.

## Rotating the key

Installs trust only the keys their installed `TideReleaseKeys.ps1` pins, and learn a new one only from a release they
already trust. So a new key goes in through a release signed by the old one:

1. On a branch, run `pwsh tools/signing/New-ReleaseSigningKey.ps1 -BackupPath <new file> -Rotate`. It pins the new key
   beside the old one and leaves the secret alone. Merge the pull request.
2. Tag a release. It's signed by the old key and carries both keys to every install that upgrades to it.
3. Switch the secret to the new key (the script prints this command):
   `Get-Content -Raw <new file> | gh secret set RELEASE_SIGNING_KEY --repo jashley92/Tide`
4. Releases from now on are signed by the new key. Once every install has upgraded past step 2, a later release may
   remove the old key from `TideReleaseKeys.ps1`; keep its backup until then.

An install still on a release from before step 2 refuses bundles signed by the new key (the signature is there but
isn't one it trusts). It upgrades to the step 2 release first, then on.

## A lost or leaked key

- **Lost** (no backup, and the secret deleted or overwritten): no release can be signed by a key installs trust.
  Make a new key with the script (without `-Rotate`), merge, and release. Each install takes that release by hand,
  checked by its hash and passed `-AllowUnsigned` after deleting the `.sig` beside the zip, or with its
  `<site folder>-deploy\lib\TideReleaseKeys.ps1` replaced by the new one. Say so in the release notes.
- **Leaked**: anyone with it can sign a bundle installs trust. Replace it as for a lost key, and remove the leaked key
  from `TideReleaseKeys.ps1` in the same pull request. Tell administrators to check bundles against the release page
  until they've upgraded.

## Authenticode-signed deploy scripts

The release key proves a bundle is TIDE's to the installed upgrade script. Windows' execution policy asks a different
question of each script: is it Authenticode-signed by a publisher this machine trusts? A server on `AllSigned`, or on
`RemoteSigned` running scripts from a downloaded zip, runs them only then. So the Release workflow can sign every
`deploy/**/*.ps1` with a code-signing certificate, in its `sign-scripts` job on a Windows runner
(`tools/signing/Set-DeployScriptSignatures.ps1`, SHA-256 and an RFC 3161 timestamp, each signature read back as
`Valid`), and the bundle carries the signed copies. The job runs only once the workflow's `version` job has found the
tag on a commit on main, so a tag on an unreviewed commit never gets its scripts signed. The `.psd1` answers template isn't signed: operators edit it, and
it's read as data, never run.

**It's off until a certificate is set up.** Without the `CODE_SIGNING_CERTIFICATE` secret the job signs nothing, says
so in a notice, and the release ships the scripts unsigned as before; operators then unblock the zip
([UPGRADE.md](../UPGRADE.md#upgrading-with-upgrade-tideps1)). No certificate is configured today. To turn it on, the
owner:

1. Gets a code-signing certificate (extended key usage Code Signing) from a certificate authority Windows trusts, in
   the name operators should see as the publisher. A self-signed one would make every operator trust it by hand.
2. Exports it with its private key as a PFX with a strong password, and sets the secrets from a workstation, so
   neither is on screen or in shell history:

   ```powershell
   [Convert]::ToBase64String([IO.File]::ReadAllBytes('E:\tide-code-signing.pfx')) | gh secret set CODE_SIGNING_CERTIFICATE --repo jashley92/Tide
   gh secret set CODE_SIGNING_PASSWORD --repo jashley92/Tide   # prompts for it
   gh variable set CODE_SIGNING_TIMESTAMP_URL --repo jashley92/Tide --body <the authority's RFC 3161 address>
   ```

   Keep the PFX offline, as the release key's backup is kept. A certificate without the timestamp variable fails the
   release rather than shipping signatures that stop verifying when the certificate expires.
3. Says so in the next release's notes, so operators know they no longer need `Unblock-File`, and how to trust the
   publisher ([UPGRADE.md](../UPGRADE.md#upgrading-with-upgrade-tideps1)).

A renewed certificate is a new secret; scripts already shipped stay valid through their timestamp. A leaked one is
revoked with the authority, and the secret replaced.

## Shipping a security fix

The promise is in [SECURITY.md](../../SECURITY.md): the latest minor release gets security fixes, best effort. A report
arrives as a draft security advisory, from GitHub's private vulnerability reporting (the owner turns that on once, in
the repository's **Settings › Code security › Private vulnerability reporting**).

1. Work the fix in the advisory's temporary private fork (**Start a temporary private fork** on the advisory), not in
   a public branch, so the change isn't public before the release is.
2. Add the release's `### vX.Y.Z` section under [Notes](../UPGRADE.md#notes) with its first line
   `**Security fix:** <what an administrator needs to know: who could do what, and since which version>`. What's new
   in the app shows those notes, so administrators see the line before they upgrade.
3. Merge the fork into `main` from the advisory, wait for CI, and tag the release as usual. It's signed like any
   other: a fix never ships as an unsigned bundle or a patch to copy by hand.
4. Publish the advisory, naming the versions affected, the release that fixes it, and the reporter unless they'd rather
   not be named. GitHub then tells everyone watching the repository's security alerts.
