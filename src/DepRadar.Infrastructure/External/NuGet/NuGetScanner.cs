using DepRadar.Application.Abstractions;
using DepRadar.Application.Analysis;
using DepRadar.Application.Ecosystems;
using DepRadar.Application.Projects;
using DepRadar.Application.Risk;
using DepRadar.Domain.ValueObjects;
using DepRadar.Infrastructure.External.Npm;
using NuGet.Versioning;

namespace DepRadar.Infrastructure.External.NuGet;

/// <summary>
/// Turns a declared NuGet version range into the concrete version a restore would install
/// and hands that to the <see cref="ProjectAnalyzer"/>. Lives in Infrastructure because the
/// range semantics come from NuGet.Versioning (ADR 0003).
/// </summary>
internal sealed class NuGetScanner(
    NuGetClient nuGetClient,
    ProjectAnalyzer analyzer,
    IVulnerabilitySource vulnerabilities,
    TimeProvider timeProvider) : INuGetScanner
{
    /// <summary>A restore easily installs a hundred packages; this many are looked up at a time.</summary>
    private const int LookupBatchSize = 8;

    /// <inheritdoc />
    public async Task<GraphAssessment?> ScanAsync(string package, string? versionRange, CancellationToken cancellationToken)
    {
        if (!TryCreateId(package, out var id))
        {
            return null; // e.g. Include="$(PackageName)", which needs MSBuild
        }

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

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemVer>> ListVersionsAsync(string package, CancellationToken cancellationToken)
    {
        var data = await nuGetClient.GetPackageDataAsync(PackageId.Create(package), cancellationToken);
        return data is null
            ? []
            : data.Listed
                .Select(version => SemVer.TryParse(version.Version.ToNormalizedString(), out var semVer) ? semVer : null)
                .OfType<SemVer>()
                .ToList();
    }

    /// <inheritdoc />
    public async Task<GraphAssessment?> ScanInstalledAsync(InstalledPackages installed, CancellationToken cancellationToken)
    {
        var nodes = new Dictionary<LockedPackage, ResolvedNode>();
        foreach (var batch in installed.Packages.Chunk(LookupBatchSize))
        {
            var resolved = await Task.WhenAll(batch.Select(async package => (package, node: await ResolveInstalledAsync(package, cancellationToken))));
            foreach (var (package, node) in resolved)
            {
                if (node is not null)
                {
                    nodes[package] = node;
                }
            }
        }

        if (nodes.Count == 0)
        {
            return null;
        }

        var dependencies = installed.Dependencies.Select(dependency => dependency.Dependency).ToHashSet();
        var edges = installed.Dependencies
            .Where(dependency => nodes.ContainsKey(dependency.Dependent) && nodes.ContainsKey(dependency.Dependency))
            .Select(dependency =>
            {
                var (from, to) = (nodes[dependency.Dependent], nodes[dependency.Dependency]);
                return new ResolvedEdge(
                    from.Id, from.Version, to.Id, to.Version, dependency.VersionRange, IsDirect: !dependencies.Contains(dependency.Dependent));
            })
            .ToList();

        var root = nodes.FirstOrDefault(node => !dependencies.Contains(node.Key), nodes.First()).Value;
        var graph = new ResolvedGraph(root.Id, root.Version, nodes.Values.ToList(), edges, Truncated: false);
        var installedAnalyzer = new ProjectAnalyzer(
            new FixedGraphResolver(graph), vulnerabilities, NullMetadataSource.Instance, NullRepositoryHealthSource.Instance, timeProvider);
        return await installedAnalyzer.AnalyzeAsync(graph.Root, pinnedVersion: null, cancellationToken);
    }

    private async Task<ResolvedNode?> ResolveInstalledAsync(LockedPackage package, CancellationToken cancellationToken)
    {
        if (!TryCreateId(package.Name, out var id)
            || !NuGetVersion.TryParse(package.Version, out var version)
            || !SemVer.TryParse(version.ToNormalizedString(), out var semVer))
        {
            return null;
        }

        // The registration only adds license, deprecation and "latest" facts. A package that is
        // not on nuget.org (a private feed) is still assessed on its advisories.
        var data = await nuGetClient.GetPackageDataAsync(id, cancellationToken) ?? new NuGetPackageData([]);
        return DependencyGraphResolver.BuildNode(id, version, semVer, data, isRoot: false);
    }

    private static bool TryCreateId(string raw, out PackageId id)
    {
        try
        {
            id = PackageId.Create(raw);
            return true;
        }
        catch (ArgumentException)
        {
            id = default;
            return false;
        }
    }
}
