using DepRadar.Application.Projects;

namespace DepRadar.Cli;

/// <summary>
/// What a project or lock file says about its packages, from the most exact source there is:
/// the restore output, then the lock file, then the versions declared in the project file.
/// </summary>
/// <param name="Source">The file the versions come from, shown in the report.</param>
/// <param name="Direct">The direct dependencies as declared.</param>
/// <param name="Installed">What is installed, or null when only declarations are known.</param>
/// <param name="Warnings">What the reader must know to judge the result.</param>
internal sealed record ProjectTarget(
    string Source,
    IReadOnlyList<DirectReference> Direct,
    InstalledPackages? Installed,
    IReadOnlyList<string> Warnings)
{
    private const string AssetsFile = "obj/project.assets.json";
    private const string LockFile = "packages.lock.json";
    private const string CentralVersionsFile = "Directory.Packages.props";

    /// <summary>Loads the target.</summary>
    /// <exception cref="FormatException">One of the files involved cannot be parsed.</exception>
    public static ProjectTarget Load(string path)
    {
        var content = File.ReadAllText(path);
        var fileName = Path.GetFileName(path);
        if (ProjectFileParser.IsLockfile(content))
        {
            return new ProjectTarget(fileName, ProjectFileParser.ParseDirectReferences(content), ProjectFileParser.ParseLockedPackages(content), []);
        }

        var directory = new FileInfo(path).Directory!;
        var declared = ProjectFileParser.ParseDirectReferences(content, FindCentralVersions(directory));

        if (ReadIfExists(directory, AssetsFile) is { } assets
            && ProjectFileParser.ParseRestoredProject(assets, fileName) is { } restored)
        {
            var warnings = new List<string>();
            if (restored.Errors.Count > 0)
            {
                warnings.Add($"The last 'dotnet restore' failed ({string.Join(", ", restored.Errors)}), so packages are missing here: {string.Join(", ", restored.Missing)}.");
            }
            else if (restored.FindOutdated(declared) is { } outdated)
            {
                warnings.Add($"The last restore used another version of {outdated} than {fileName} declares. Run 'dotnet restore' if the project changed since.");
            }

            return new ProjectTarget(AssetsFile, declared, restored.Installed, warnings);
        }

        if (ReadIfExists(directory, LockFile) is { } lockFile)
        {
            return new ProjectTarget(LockFile, declared, ProjectFileParser.ParseLockedPackages(lockFile), []);
        }

        // Assessing the latest release of a dependency whose version is unknown is better than
        // nothing, but it must not look like a verdict on the project.
        return new ProjectTarget(fileName, declared, Installed: null,
        [
            "Not restored: assessed the versions declared here, each dependency on its own. "
                + "Run 'dotnet restore' first to check exactly what gets installed.",
            .. declared
                .Where(reference => reference.VersionRange is null)
                .Select(reference => $"'{reference.Id}' declares no version that can be read here — assessed its latest release instead."),
        ]);
    }

    /// <summary>
    /// The versions from the nearest <c>Directory.Packages.props</c> above the project — the
    /// one MSBuild would import — or null when there is none.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? FindCentralVersions(DirectoryInfo projectDirectory)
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

    private static string? ReadIfExists(DirectoryInfo directory, string relativePath)
    {
        var path = Path.Combine(directory.FullName, relativePath);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
