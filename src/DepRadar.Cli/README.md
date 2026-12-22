# DepRadar (`depradar`)

A dependency-health CLI for .NET: scan a NuGet package or project for **security,
license and maintenance** risk, fail CI on policy violations, and remediate.

It runs the whole analysis **in-process against live data** (NuGet, OSV.dev, GitHub) —
no server and no database — so it works standalone in CI.

```bash
dotnet tool install --global DepRadar

# Scan the latest release of a package; exit code 1 fails the build on a policy breach
depradar scan WindowsAzure.Storage --fail-on high --no-deprecated

# Scan a project: exactly what `dotnet restore` installed, transitive packages included
dotnet restore ./MyApp.csproj
depradar scan ./MyApp.csproj --forbid copyleft --sbom sbom.json --sarif results.sarif

# Compare two versions (added/removed deps + CVEs introduced or cleared)
depradar diff Newtonsoft.Json 12.0.3 13.0.3

# Auto-fix: bump vulnerable dependencies to the minimal safe version (incl. transitive)
depradar fix ./MyApp.csproj                  # patch in place
depradar fix ./MyApp.csproj --open-pr --repo owner/name   # open a PR (needs GITHUB_TOKEN)
```

Without a restore, the scan falls back to `packages.lock.json`, then to the versions declared in
the project file and `Directory.Packages.props`; the report says which source it used.

This package replaces `DepRadar.Tool` (up to 0.9.0), which checks the latest release of each
dependency instead. Remove it before you install this one:
`dotnet tool uninstall --global DepRadar.Tool`.

npm, PyPI, Cargo and Go work the same way: `depradar npm ./package-lock.json`,
`depradar pypi ./requirements.txt`, `depradar cargo ./Cargo.lock`, `depradar go ./go.mod`.

Exit codes: `0` policy passed · `1` policy violated · `2` usage error or nothing to scan ·
`3` a registry or advisory service was unreachable.

Part of [**DepRadar**](https://github.com/AdrianDeutsch/DepRadar) — a full dependency-health
platform (dashboard, SBOM/SARIF, drift monitoring, multi-channel alerts). MIT licensed.
