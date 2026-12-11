# grc-content: notes for AI coding sessions

Authoritative sources library for the GRC platform (repo `nmllr93-git/grc`). Owner reviews and
merges PRs and codes little, so explain changes plainly in PR descriptions.

## Rules
- Never hand-edit `sources/*/versions/**`. Versions are written only by `grc-content sync`,
  and an existing version folder is never changed (new text = new folder).
- Respect `content-level`. Never add publisher text for `reference` or `summary` sources
  (ISO, PCI DSS, SOC 2, CIS, Nacha, state law summaries). The validator checks this.
- Never generate policies or "derived" text from SCF or CIS content (license terms).
- Upstream requests use the generic user agent `grc-content-sync/1.0`; never send user or customer details.
- Package versions live only in `Directory.Packages.props`. Tests use xunit.v3 on
  Microsoft.Testing.Platform (`dotnet test --solution Grc.Content.slnx`). Test fixtures are synthetic.
- No customer data in this repo.

## Commands
- `dotnet run --project tools/Grc.ContentSync -- sync [--only <id>] | validate | release --version <v>`
