# ADR 0031 — Package `DepRadar` and trusted publishing

- Status: Accepted
- Date: 2026-12-22
- Deciders: Architecture

## Context

The CLI was published as `DepRadar.Tool` with a long-lived NuGet API key. When 0.10.0 was
due, the key had expired and the NuGet account that owns the package was not accessible.
Without its owner, a package on NuGet.org cannot get a new version.

## Decision

- **The CLI is published as `DepRadar`**, starting with 0.10.1. The command stays `depradar`.
- **NuGet.org trusts the workflow instead of a key.** `publish.yml` exchanges its GitHub OIDC
  token for a key that is valid for one hour. The policy on NuGet.org names the repository and
  the workflow file.
- **NuGet.org is pushed first**, and only when a version tag is pushed. If it refuses the
  package, neither GitHub Packages nor the release gets it.
- **The action chooses the package by version.** `tool-version` 0.1 to 0.9 still installs
  `DepRadar.Tool`, so workflows that pin an old version keep working with `@v1`. It removes
  the other package first, because both install the same command.

## Consequences

- No secret to store, renew or leak.
- Renaming `publish.yml` or moving the repository needs a new policy on NuGet.org.
- Both packages install the command `depradar`. The old one has to be uninstalled first; the
  READMEs say so.
- `DepRadar.Tool` stays on NuGet.org at 0.9.0, which checks the latest release of each
  dependency (ADR 0030). It should be marked as deprecated in favor of `DepRadar` as soon as
  its owner account is accessible.
- 0.10.0 has a tag, but was never released on NuGet.org.
