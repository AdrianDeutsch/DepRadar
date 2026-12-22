using DepRadar.Application.Projects;
using DepRadar.Application.Risk;
using DepRadar.Domain.ValueObjects;

namespace DepRadar.Application.Abstractions;

/// <summary>
/// Scans a NuGet package's transitive graph at the version a project declares — the NuGet
/// counterpart of <see cref="INpmScanner"/> and its siblings.
/// </summary>
public interface INuGetScanner
{
    /// <summary>
    /// Resolves and assesses <paramref name="package"/> at the version NuGet would restore
    /// for <paramref name="versionRange"/> — the lowest version satisfying a version or range,
    /// the highest one matching a floating version (<c>10.*</c>) — or at the latest release
    /// when it is null. Returns <see langword="null"/> if nothing published satisfies it;
    /// that is a miss, not a silent fallback to latest.
    /// </summary>
    Task<GraphAssessment?> ScanAsync(string package, string? versionRange, CancellationToken cancellationToken);

    /// <summary>The listed versions of <paramref name="package"/> (empty if unknown) — feeds upgrade-candidate selection.</summary>
    Task<IReadOnlyList<SemVer>> ListVersionsAsync(string package, CancellationToken cancellationToken);

    /// <summary>
    /// Assesses exactly what a restore or a lock file installed — it IS the resolution, so
    /// nothing is resolved again. Entries whose version does not parse are skipped. Returns
    /// <see langword="null"/> when no entry is scannable.
    /// </summary>
    Task<GraphAssessment?> ScanInstalledAsync(InstalledPackages installed, CancellationToken cancellationToken);
}
