using DepRadar.Application.Projects;
using DepRadar.Infrastructure.External.NuGet;

namespace DepRadar.Cli;

/// <summary>
/// What a project or lock file says about its packages, from the most exact source there is:
/// the restore output, then the lock file, then the versions declared in the project file.
/// </summary>
/// <param name="Source">The file the versions come from, shown in the report.</param>
/// <param name="Direct">The direct dependencies.</param>
/// <param name="Installed">What is installed, or null when only declarations are known.</param>
/// <param name="Warnings">What the reader must know to judge the result.</param>
internal sealed record ProjectTarget(
    string Source,
    IReadOnlyList<DirectReference> Direct,
    InstalledPackages? Installed,
    IReadOnlyList<string> Warnings)
{
    private const string AssetsFile = "project.assets.json";
    private const string CentralVersionsFile = "Directory.Packages.props";

    /// <summary>Loads the target.</summary>
    /// <exception cref="FormatException">One of the files involved cannot be parsed.</exception>
    public static ProjectTarget Load(string path)
    {
        var content = File.ReadAllText(path);
        var project = new FileInfo(path);
        if (ProjectFileParser.IsLockfile(content))
        {
            var locked = ProjectFileParser.ParseLockFile(content);
            return new ProjectTarget(project.Name, locked.Requested, locked.Installed, []);
        }

        var declared = ProjectFileParser.ParseDirectReferences(content, FindCentralVersions(project.Directory!));
        if ((FindRestoreOutput(project) ?? FindLockFile(project)) is var (source, restored))
        {
            return new ProjectTarget(source, restored.Requested, restored.Installed, CheckRestore(project.Name, source, restored, declared));
        }

        // Assessing the latest release of a dependency whose version is unknown is better than
        // nothing, but it must not look like a verdict on the project.
        return new ProjectTarget(project.Name, declared, Installed: null,
        [
            "Found no output of 'dotnet restore': assessed the versions declared here, each dependency on its own. "
                + "Restore the project first to check exactly what gets installed.",
            .. declared
                .Where(reference => reference.VersionRange is null)
                .Select(reference => $"'{reference.Id}' declares no version that can be read here — assessed its latest release instead."),
        ]);
    }

    /// <summary>
    /// The newest restore output of the project: in <c>obj</c>, or below <c>artifacts</c> when the
    /// repository uses the artifacts output layout. Both exist after a switch between the two.
    /// </summary>
    private static (string Source, RestoredProject Restored)? FindRestoreOutput(FileInfo project)
    {
        var candidates = new List<string> { Path.Combine(project.DirectoryName!, "obj", AssetsFile) };
        for (var directory = project.Directory; directory is not null; directory = directory.Parent)
        {
            candidates.Add(Path.Combine(directory.FullName, "artifacts", "obj", Path.GetFileNameWithoutExtension(project.Name), AssetsFile));
        }

        foreach (var file in candidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (ProjectFileParser.ParseRestoredProject(File.ReadAllText(file), project.Name) is { } restored)
            {
                return (Path.GetRelativePath(project.DirectoryName!, file).Replace('\\', '/'), restored);
            }
        }

        return null;
    }

    /// <summary>The lock file next to the project; NuGet prefers the one that carries its name.</summary>
    private static (string Source, RestoredProject Restored)? FindLockFile(FileInfo project)
    {
        var name = Path.GetFileNameWithoutExtension(project.Name).Replace(' ', '_');
        foreach (var fileName in new[] { $"packages.{name}.lock.json", "packages.lock.json" })
        {
            if (ReadIfExists(project.Directory!, fileName) is { } content)
            {
                return (fileName, ProjectFileParser.ParseLockFile(content));
            }
        }

        return null;
    }

    private static List<string> CheckRestore(string project, string source, RestoredProject restored, IReadOnlyList<DirectReference> declared)
    {
        if (restored.Errors.Count > 0)
        {
            var missing = restored.Missing.Count > 0
                ? $"Not installed, so not checked: {string.Join(", ", restored.Missing)}."
                : "The packages can change once it succeeds.";
            return [$"The last 'dotnet restore' failed ({string.Join(", ", restored.Errors)}). {missing}"];
        }

        return FindOutdated(restored, declared) is { } outdated
            ? [$"{project} and {source} differ in {outdated}. Run 'dotnet restore' if the project changed since the last one."]
            : [];
    }

    /// <summary>
    /// The first package the project declares differently from what the restore ran with. File
    /// times cannot tell: a restore that finds nothing to do leaves its output untouched. Only
    /// references that certainly apply are compared; for the others MSBuild would have to decide.
    /// </summary>
    internal static string? FindOutdated(RestoredProject restored, IEnumerable<DirectReference> declared) =>
        declared
            .GroupBy(reference => reference.Id, StringComparer.OrdinalIgnoreCase)
            .Where(package => !package.Key.Contains("$(", StringComparison.Ordinal) && !package.Any(reference => reference.IsConditional))
            .FirstOrDefault(package =>
            {
                var requested = restored.Requested
                    .Where(request => string.Equals(request.Id, package.Key, StringComparison.OrdinalIgnoreCase))
                    .Select(request => NuGetRange.Normalize(request.VersionRange))
                    .ToList();
                var ranges = package.Select(reference => NuGetRange.Normalize(reference.VersionRange)).ToList();
                return requested.Count == 0 || (!ranges.Contains(null) && requested.Except(ranges).Any());
            })
            ?.Key;

    /// <summary>
    /// The versions from the nearest <c>Directory.Packages.props</c> above the project — the
    /// one MSBuild would import — or null when there is none.
    /// </summary>
    private static IReadOnlyDictionary<string, CentralVersion>? FindCentralVersions(DirectoryInfo projectDirectory)
    {
        for (var directory = projectDirectory; directory is not null; directory = directory.Parent)
        {
            if (ReadIfExists(directory, CentralVersionsFile) is { } content)
            {
                return ProjectFileParser.ParseCentralVersions(content);
            }
        }

        return null;
    }

    private static string? ReadIfExists(DirectoryInfo directory, string fileName)
    {
        var path = Path.Combine(directory.FullName, fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
