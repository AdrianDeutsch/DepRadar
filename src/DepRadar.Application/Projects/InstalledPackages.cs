using DepRadar.Application.Ecosystems;
using DepRadar.Domain.ValueObjects;

namespace DepRadar.Application.Projects;

/// <summary>What NuGet installed for a project, as recorded by a restore or a lock file.</summary>
/// <param name="Packages">Every installed package version, transitive ones included.</param>
/// <param name="Dependencies">Which installed package brought in which other one.</param>
public sealed record InstalledPackages(
    IReadOnlyList<LockedPackage> Packages,
    IReadOnlyList<InstalledDependency> Dependencies)
{
    /// <summary>
    /// Joins the entries of all target frameworks. A dependency names only a range, so it is
    /// linked to the version installed for the same framework.
    /// </summary>
    internal static InstalledPackages From(IReadOnlyList<IReadOnlyList<InstalledEntry>> frameworks)
    {
        var packages = new List<LockedPackage>();
        var dependencies = new List<InstalledDependency>();
        foreach (var framework in frameworks)
        {
            var installed = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in framework)
            {
                installed[entry.Id] = new LockedPackage(entry.Id, entry.Version);
            }

            packages.AddRange(installed.Values);
            foreach (var entry in framework)
            {
                foreach (var dependency in entry.Dependencies)
                {
                    if (installed.TryGetValue(dependency.Id, out var target))
                    {
                        dependencies.Add(new InstalledDependency(installed[entry.Id], target, dependency.VersionRange ?? string.Empty));
                    }
                }
            }
        }

        return new InstalledPackages(
            packages.DistinctBy(package => (package.Name.ToUpperInvariant(), package.Version)).ToList(),
            dependencies.Distinct().ToList());
    }
}

/// <summary>An installed package that depends on another installed package.</summary>
/// <param name="Dependent">The package that declares the dependency.</param>
/// <param name="Dependency">The version installed for it.</param>
/// <param name="VersionRange">The range the dependent asks for.</param>
public sealed record InstalledDependency(LockedPackage Dependent, LockedPackage Dependency, string VersionRange);

/// <summary>The result of a restore.</summary>
/// <param name="Installed">What the restore installed.</param>
/// <param name="Requested">The direct references the restore ran with, as normalized ranges.</param>
/// <param name="Errors">Codes of the errors that kept packages from being installed (<c>NU1102</c>).</param>
public sealed record RestoredProject(
    InstalledPackages Installed,
    IReadOnlyList<DirectReference> Requested,
    IReadOnlyList<string> Errors)
{
    /// <summary>The direct references the restore could not install.</summary>
    public IReadOnlyList<string> Missing =>
        Requested.Select(request => request.Id)
            .Except(Installed.Packages.Select(package => package.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The first package whose declared version differs from the one the restore ran with — a
    /// sign that the project changed since. File times cannot tell: a restore that finds
    /// nothing to do leaves its output untouched. Only plain versions are compared; ranges and
    /// MSBuild properties would need an evaluation.
    /// </summary>
    public string? FindOutdated(IEnumerable<DirectReference> declared) =>
        declared
            .GroupBy(reference => reference.Id, StringComparer.OrdinalIgnoreCase)
            .Where(package => !package.Key.Contains("$(", StringComparison.Ordinal)
                && package.All(reference => SemVer.TryParse(reference.VersionRange, out _)))
            .FirstOrDefault(package =>
            {
                var requested = Requested
                    .Where(request => string.Equals(request.Id, package.Key, StringComparison.OrdinalIgnoreCase))
                    .Select(request => request.VersionRange)
                    .ToList();
                var ranges = package.Select(reference => MinimumRange(SemVer.Parse(reference.VersionRange!)));
                return requested.Count == 0 || requested.Except(ranges, StringComparer.OrdinalIgnoreCase).Any();
            })
            ?.Key;

    /// <summary>How NuGet writes a plain version in its output: "1.2.3" means "1.2.3 or higher".</summary>
    private static string MinimumRange(SemVer version) => $"[{version.ToString().Split('+')[0]}, )";
}

/// <summary>One package as a restore or lock file lists it for one target framework.</summary>
internal sealed record InstalledEntry(string Id, string Version, IReadOnlyList<DirectReference> Dependencies, bool IsDirect = false);
