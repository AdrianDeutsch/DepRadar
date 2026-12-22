using DepRadar.Application.Risk;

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
}
