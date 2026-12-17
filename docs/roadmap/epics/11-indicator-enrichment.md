# 11. Indicator enrichment

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Later** (WSJF 1.6) · adoption **Later** (1.0)
- **Size:** M (job size 8)
- **Findings:** [P-11](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0009](../../decisions/0009-intake-reaches-out-only-when-asked.md) (kept: only a person's click
  calls out), [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md) (the same idea: an admin-set ceiling on what is
  sent to an outside service)

## Problem

CVE chips carry NVD, EPSS and KEV data. An IP, domain, URL or hash gets only TIDE's own history: lookup and "Seen
with" ([screens.md](../../product/screens.md)). A grep finds no VirusTotal, urlscan, GreyNoise, Shodan or WHOIS code.
Analysts check each indicator in browser tabs, outside TIDE, on every article with IOCs.

## Who it's for

Writing analysts and hunters.

## Outcome and how we'll measure it

- Fewer browser-tab lookups. Measure: enrichment clicks per article with indicators.

## Add-ons

None installed. API keys for the chosen services and outbound proxy rules. Without them, lookup works as today.

## Dependencies

[09 Indicator lifecycle](09-indicator-lifecycle.md) (warning-listed values are never sent out).

## Risks

- Sending an indicator to an outside service can tip off an adversary or leak an AMBER finding. Mitigation: values
  from articles above an admin-set ceiling are never sent; only a click sends; results cached a day.

## Features

| Id | Feature | Size |
|---|---|---|
| 11.1 | Click-to-enrich under a TLP ceiling (`IIndicatorEnricher`, cached per value) | M |
| 11.2 | Providers: VirusTotal, urlscan, GreyNoise, AbuseIPDB, an internal MISP | M |

## Open questions

- Which enrichment services does the organization license, and what may be sent to them?
