using DepRadar.Application.Abstractions;
using DepRadar.Application.Analysis;
using DepRadar.Application.Risk;
using DepRadar.Domain.ValueObjects;
using NuGet.Versioning;

namespace DepRadar.Infrastructure.External.NuGet;

/// <summary>
/// Turns a declared NuGet version range into the concrete version a restore would install
/// and hands that to the <see cref="ProjectAnalyzer"/>. Lives in Infrastructure because the
/// range semantics come from NuGet.Versioning (ADR 0003).
/// </summary>
internal sealed class NuGetScanner(NuGetClient nuGetClient, ProjectAnalyzer analyzer) : INuGetScanner
{
    /// <inheritdoc />
    public async Task<GraphAssessment?> ScanAsync(string package, string? versionRange, CancellationToken cancellationToken)
    {
        var id = PackageId.Create(package);
        if (string.IsNullOrWhiteSpace(versionRange))
        {
            return await analyzer.AnalyzeAsync(id, pinnedVersion: null, cancellationToken);
        }

        if (!VersionRange.TryParse(versionRange, out var range))
        {
            return null;
        }

        var data = await nuGetClient.GetPackageDataAsync(id, cancellationToken);
        var version = data?.BestMatch(range);
        return version is not null && SemVer.TryParse(version.ToNormalizedString(), out var pinned)
            ? await analyzer.AnalyzeAsync(id, pinned, cancellationToken)
            : null;
    }
}
