using DepRadar.Application.Ecosystems;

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

/// <summary>The result of a restore, read from its output or from a lock file.</summary>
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
}

/// <summary>One package as a restore or lock file lists it for one target framework.</summary>
internal sealed record InstalledEntry(
    string Id,
    string Version,
    IReadOnlyList<DirectReference> Dependencies,
    bool IsDirect = false,
    string? Requested = null);
