# ADR 0030: Project scans assess the installed NuGet versions

- **Status:** Accepted
- **Date:** 2026-12-22

## Context

`depradar scan ./MyApp.csproj` read only the package ids from the project file and assessed
the latest release of each one. A project on `Newtonsoft.Json` 12.0.1 (GHSA-5crp-9r3c-p9vr)
was reported as 100/100 and passed the gate. npm, PyPI, Cargo and Go already honored the
declared version ([ADR 0020]); the older NuGet path was never brought in line, and no test
ran the command with a project that should fail.

Reading the declared versions is not enough either. The version that ends up in a build also
depends on the target framework, imported `.props` files, MSBuild properties and conditions,
project references and transitive pinning. Rebuilding that evaluation would mean rebuilding
MSBuild and NuGet, and every gap would be a silent all-clear.

## Decision

A project scan takes the versions from the most exact source it finds, and the report names it:

1. **`project.assets.json`**, the output of `dotnet restore`, in `obj` or in the artifacts layout
   (`artifacts/obj/<project>`), whichever is newer; a second one with other packages is a warning.
   MSBuild and NuGet have done the evaluation; the file lists each installed package and which
   one brought it in.
2. **`packages.lock.json`** next to the project, with the same content for the packages.
3. **The declared versions**: `Version`/`VersionOverride` in the project file, or the nearest
   `Directory.Packages.props`. `INuGetScanner` resolves a range the way a restore does: lowest
   match for a version or range, highest for a floating version, unlisted versions included.

What the reader must know to judge the result is a warning in the report:

- no restore: the scan covers the declared dependencies only, each resolved on its own;
- a version that needs MSBuild (`$(SomeVersion)`) or is missing: the latest release was assessed;
- the last restore failed;
- the project file or `Directory.Packages.props` declares a package differently from the last
  restore or the lock file. Conditional references are left out of this comparison, because only
  MSBuild knows whether they apply.

A range nothing satisfies goes to `unresolved`. "Latest" and the versions `depradar fix`
proposes are always listed ones.

## Consequences

- Gates that passed before can fail now. That is the point of the change.
- For an exact result, run `dotnet restore` right before the scan. What only MSBuild can evaluate
  does not show up as a difference: a new target framework, the value of a property, conditional
  references, global packages and transitive pins, imported files, and referenced projects. The tool does not restore by
  itself: that executes the project's MSBuild code, and a scanner should not run what it inspects.
- A custom `BaseIntermediateOutputPath` or `ArtifactsPath` is not looked at. The scan then uses
  the next source, which the report names.
- Without a restore the third source has known gaps: `Directory.Build.props` and other imports,
  `GlobalPackageReference` and project references are not read, and conditions are ignored.
  Dependencies are followed for a current .NET version, whatever the project targets, and a
  transitive package can be reported at a lower version than NuGet would unify it to.
- Tests run the scan command against canned responses for all three sources, with a vulnerable
  and a fixed version.
- `POST /api/projects/scan` and the dashboard still assess the latest release: persisted scans
  and their drift history belong to a package, not to a project. The UI and the endpoint say so.

[ADR 0020]: 0020-manifest-scanning-and-ecosystem-cli.md
