# ADR 0030: Project scans assess the declared NuGet versions

- **Status:** Accepted
- **Date:** 2026-12-22

## Context

`depradar scan ./MyApp.csproj` read only the package ids from the project file and assessed
the latest release of each one. A project on `Newtonsoft.Json` 12.0.1 (GHSA-5crp-9r3c-p9vr)
was reported as 100/100 and passed the gate. npm, PyPI, Cargo and Go already honored the
declared version ([ADR 0020]); the older NuGet path was never brought in line, and no test
ran the command with a project that should fail.

## Decision

- `ProjectFileParser.ParseDirectReferences` returns each dependency with its version: from
  the `Version`/`VersionOverride` attribute or element, from the nearest
  `Directory.Packages.props`, or — exact — from `packages.lock.json`.
- `INuGetScanner` mirrors the scanners of the other ecosystems. It resolves the range the way
  a restore does: lowest match for a version or range, highest for a floating version.
- Unlisted versions count for fixed versions and ranges, because they still restore; they
  never count as "latest".
- A range nothing satisfies goes to `unresolved`. A version that needs an MSBuild evaluation
  (`$(SomeVersion)`) or is missing is assessed at the latest release **with a warning**.

## Consequences

- Gates that passed before can fail now. That is the point of the change.
- Tests run the scan command itself against canned responses, with a vulnerable and a fixed
  version, declared in the project and centrally.
- Each direct dependency is still resolved on its own. NuGet unifies versions across the whole
  project, so a transitive package can be reported at a lower version than the one restored;
  `packages.lock.json` fixes only the direct versions.
- `POST /api/projects/scan` and the dashboard still assess the latest release: persisted scans
  and their drift history belong to a package, not to a project. The UI and the endpoint say so.

[ADR 0020]: 0020-manifest-scanning-and-ecosystem-cli.md
