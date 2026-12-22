# GRC content library

The authoritative sources library for the GRC platform: regulations, frameworks and guidance,
stored as versioned citations that the product imports into its Authoritative Sources and
Citations apps. Plan and research: see the "Authoritative sources library" design doc.

## What is in here

| Folder | What it holds |
| --- | --- |
| `sources/{id}/source.yaml` | One file per source: owner, content level, status, official link, and how it is loaded. |
| `sources/{id}/versions/{date}/citations.json` | One loaded version, flattened to citations (part, section, paragraph, control...). Never edited by hand. |
| `sources/{id}/versions/{date}/changes.md` | What changed compared with the version before. |
| `packs/*.yaml` | Sets of sources a customer switches on together (core, financial, defense, federal, eu-privacy...). |
| `crosswalks/{from}__{to}/` | Published mappings between sources (NIST OLIR relationship types) and whether we may ship them. See `crosswalks/README.md`. |
| `summaries/` | Reserved for our own plain-language summaries. Not used in v1 (state laws ship as links). |
| `tools/Grc.ContentSync` | The `grc-content` command-line tool: loaders, differ, validator, release builder. |

## Content levels (licensing)

Every source has a `content-level`, and the validator enforces it:

- **full**: complete official text. US federal works (NIST, CISA, FFIEC, eCFR) and state statutes.
- **summary**: our own summary plus a link. The publisher's text is never stored.
- **reference**: requirement IDs and our own short titles only (ISO, PCI DSS, SOC 2, Nacha).
  Customers who own the standard import the text themselves in the product.
- **licensed**: only what a signed license allows (CIS, CRI Profile, once signed).

Status: `planned` (not shipped yet), `active` (shipped in releases), `archived` (kept for old assessments).

## Mappable levels

Not every level of a source is something a control should map to. Each source says which levels are
mapping targets, and release files carry a `mappable: true/false` flag on every citation:

- Frameworks list their levels in `source.yaml`, e.g. CSF 2.0 `mappable: { kinds: [subcategory] }`,
  SP 800-53 `kinds: [control, enhancement]`. Withdrawn items are never mappable.
- Regulations (eCFR) use the `requirement-text` rule by default: any section or paragraph with its own
  text is mappable, except definitions (and anything under them) and lead-ins ending in ":" that only
  introduce their sub-paragraphs.
- Parents (functions, families, parts, sections) are for roll-up reporting, not mapping.
- The flag is an editorial decision, so it is added when a release is built and never stored in
  `versions/`. Customers can override it per source in the product.

## How updates work

1. **Nightly** (`.github/workflows/sync.yml`): every automated loader pulls from upstream.
   - eCFR versioner API for CFR parts (no API key needed). The version is the date of the last amendment.
   - NIST OSCAL catalogs from `usnistgov/oscal-content`. The version is the catalog's last-modified date.
   - FedRAMP Consolidated Rules from `FedRAMP/rules` (tag `2026`, newest release). The version is the file's `last_updated` date.
     The same file feeds the KSI to SP 800-53 crosswalk. (The oscal loader can also add a `fedramp-classes` detail
     to SP 800-53 via `fedramp-classes:`, but it is off until the product shows citation details.)
   - EU regulations from EUR-Lex HTML (`eurlex` loader): articles from the consolidated text, recitals from the
     Official Journal. The version is the consolidated text's date. EUR-Lex is blocked in the Claude sandbox; it
     loads on the self-hosted runner.
     EUR-Lex answers automated downloads with a bot check (HTTP 202, empty page). When that happens the loader
     reads the same document from the EU Publications Office (Cellar), the EU's own service for automated downloads,
     and only then a pinned copy saved once from a browser, `sources/{id}/pinned/{CELEX}.html.gz`. The live page is
     always tried first. An act with no consolidated text yet (DORA) is read from the Official Journal and needs
     `published:`.
   - NIST frameworks from the CPRT JSON export (`cprt` loader). The export has no date, so `published:` sets the version.
   - UK law from legislation.gov.uk XML (`uk-legislation` loader). The version is the date of the latest change in force.
   - US Code chapters from govinfo HTML (`uscode` loader). The version is the "current through" date in the file; change
     the year in `url:` when govinfo publishes the next edition.
2. If any text changed, a new version folder is written (old ones are never touched) and a pull
   request opens with the list of changed citations. **Merging that pull request is the approval.**
3. **Release** (`.github/workflows/release.yml`, run by hand): builds `grc-content-{version}.zip`
   with `manifest.json` and `SHA256SUMS`, attached to a GitHub release. The product imports that file.

## Commands

Needs the .NET 10 SDK.

```bash
dotnet run --project tools/Grc.ContentSync -- sync                 # all automated sources
dotnet run --project tools/Grc.ContentSync -- sync --only nist-csf-2
dotnet run --project tools/Grc.ContentSync -- validate
dotnet run --project tools/Grc.ContentSync -- release --version 2026.12.0
dotnet test --solution Grc.Content.slnx
```

## Adding a source

1. Create `sources/{id}/source.yaml` (copy a similar one). Use `status: planned`.
2. Add the id to a pack in `packs/`.
3. For an eCFR or OSCAL source, run `sync --only {id}`; the first successful load sets it to `active`.
4. Run `validate`, then open a pull request.

Not legal advice: summaries and mappings are aids, and every summary carries a review date.
