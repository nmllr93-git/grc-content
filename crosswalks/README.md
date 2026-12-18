# Crosswalks

Published mappings between two sources, so one control mapped to (say) a CSF 2.0 subcategory also
shows the SP 800-53 controls it relates to. NIST CSF 2.0 is the hub. One folder per pair, named
`{from}__{to}`:

| File | What it holds |
| --- | --- |
| `crosswalk.yaml` | Who published the mapping, its license, and whether we may ship it (`distribution`). |
| `versions/{date}/links.json` | One loaded version: `{from, to, relationship}` per link, by citation id. Written only by `grc-content sync`, never by hand. |
| `versions/{date}/changes.md` | Links added and removed compared with the version before. |

Relationships follow NIST OLIR: `equal`, `subset-of`, `superset-of`, `intersects-with`, plus `related`
for concept crosswalks that list pairs without a type (NIST's CSF 2.0 to 800-53 crosswalk does this).

## Distribution (licensing)

- **bundled**: we ship the links in releases. Needs a `license` that allows it (US government works).
  Loaded by sync from the publisher (`loader.type: olir-xlsx` reads an OLIR workbook).
- **customer-import**: the publisher's terms don't let us redistribute the mapping (CIS, AICPA), or we
  haven't checked them yet (CRI). The file only says where a customer who holds the license downloads
  it; the product's crosswalk import loads it on their own server. The validator refuses a
  `versions` folder here, so the publisher's mapping can never be committed by mistake.

| Crosswalk | Distribution | Why |
| --- | --- | --- |
| CSF 2.0 to SP 800-53 Rev. 5.2.0 | bundled | NIST's own mapping, public domain |
| FedRAMP 2026 KSIs to SP 800-53 Rev. 5 | bundled | FedRAMP's own control lists (loader `fedramp-ksi`), public domain |
| CIS Controls v8.1 to CSF 2.0 | customer-import | CIS terms (non-commercial without a CIS license) |
| SOC 2 TSC to SP 800-53 | customer-import | AICPA copyright |
| CRI Profile v2 to CSF 2.0 | customer-import | CC BY-NC-ND 4.0 (checked Dec 12 2026); NonCommercial bars bundling |

The validator also checks that every bundled link points at a citation in the latest version of
both sources. Releases carry `crosswalks/{id}/links.json` for bundled crosswalks and list all of them
in `manifest.json`.

If the publisher's site is down, a maintainer can load their workbook from disk:
`grc-content sync --only {id} --file {download.xlsx}`.
