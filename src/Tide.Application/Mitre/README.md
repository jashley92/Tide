# Embedded MITRE ATT&CK catalogue

`attack-techniques.json` is the compact ATT&CK **Enterprise v20.1** technique catalogue that powers
the ATT&CK matrix picker (`AttackMatrixPicker`) via `AttackCatalog`. It is generated reference data —
edit the generator, not the JSON by hand. It's an embedded resource (see the `.csproj`), so the app
carries it with no network or DB dependency (the deployment is on-prem / air-gapped).

`attack-retired.json`, generated alongside it, lists the revoked and deprecated ids (`{ id, name, by }`, where `by` is
the live technique that replaced it, following revoked-by chains, or null). `AttackCatalog.Retired` uses it so an old id
still cited in reporting (T1574.002, merged into T1574.001) gets a hint instead of "not found".

Each entry: `{ id, name, tactics[], sub }` — `tactics` are `MitreTactic` enum member names in ATT&CK
matrix order (so `tactics[0]` is the primary), `sub` marks a sub-technique. Revoked and deprecated
techniques are dropped.

## Refreshing to a newer ATT&CK version

1. Download the official STIX bundle `enterprise-attack.json` (not committed; ~50 MB) from
   <https://github.com/mitre-attack/attack-stix-data> or attack.mitre.org.
2. Regenerate:

   ```bash
   node generate-catalog.mjs /path/to/enterprise-attack.json
   ```

3. Bump `AttackCatalog.Version`.
4. **If the new version renamed or added tactics**, the script fails with the unmapped shortname(s).
   Reconcile before regenerating: update the `TACTIC`/`RANK` maps in `generate-catalog.mjs`,
   `Domain/Enums/MitreEnums.cs` (append new members — never renumber; values are stored and hashed),
   and `Web/Components/Shared/Ui.cs` (`Label`/`TacticId`/`TacticGlyph`/`TacticColor`/
   `TacticDescription`/`TacticRank`).

> v19.1 note: ATT&CK renamed **TA0005 "Defense Evasion" → "Stealth"** (the enum keeps value `7`, so
> existing tagged data and tamper hashes are unaffected) and added **TA0112 "Defense Impairment"**.

> v20.1 note: no tactic changes. Nine techniques were added (T1608.007 AI Result Poisoning, T1685.007 Impair
> Autonomous Defenses, T1696 Anti-Automation Evasion with .001/.002, T1697 Steal Application Specific Passwords, T1698
> Indirect Prompt Injection, T1699 Direct Prompt Injection, T1700 AI-Enabled Exfiltration); none were revoked or
> deprecated.
