using System.Text.Json;
using System.Xml.Linq;

namespace DepRadar.Application.Projects;

/// <summary>
/// Extracts the direct NuGet dependencies from a project file's content. Auto-detects
/// the format: a <c>.csproj</c> (XML <c>PackageReference</c> items) or a
/// <c>packages.lock.json</c> (entries marked <c>Direct</c>). Pure and unit-tested.
/// </summary>
public static class ProjectFileParser
{
    /// <summary>
    /// Returns the versioned package references (<c>PackageReference</c> /
    /// <c>PackageVersion</c> with both <c>Include</c> and <c>Version</c>) from a
    /// <c>.csproj</c> or <c>Directory.Packages.props</c> — what the auto-fix command bumps.
    /// </summary>
    /// <exception cref="FormatException">The content is not valid project XML.</exception>
    public static IReadOnlyList<ManifestReference> ParseReferences(string content)
    {
        return LoadXml(content, "Invalid project file XML.").Descendants()
            .Where(element => element.Name.LocalName is "PackageReference" or "PackageVersion")
            .Select(element => new ManifestReference(
                (string?)element.Attribute("Include") ?? string.Empty,
                (string?)element.Attribute("Version") ?? string.Empty))
            .Where(reference => !string.IsNullOrWhiteSpace(reference.Id) && !string.IsNullOrWhiteSpace(reference.Version))
            .Select(reference => new ManifestReference(reference.Id.Trim(), reference.Version.Trim()))
            .ToList();
    }

    /// <summary>Returns the distinct direct package ids found in the content.</summary>
    /// <exception cref="FormatException">The content is not recognizable XML/JSON.</exception>
    public static IReadOnlyList<string> ParseDirectPackages(string content) =>
        ParseDirectReferences(content)
            .Select(reference => reference.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Returns the direct dependencies together with the version each one declares: the
    /// range from a <c>.csproj</c> (or from <paramref name="centralVersions"/> when the
    /// project uses Central Package Management), or the exact installed version from a
    /// <c>packages.lock.json</c>. A package declared with several versions — one per
    /// target framework, say — is returned once per version.
    /// </summary>
    /// <param name="content">The project or lock file.</param>
    /// <param name="centralVersions">Versions from <c>Directory.Packages.props</c>, see <see cref="ParseCentralVersions"/>.</param>
    /// <exception cref="FormatException">The content is not recognizable XML/JSON.</exception>
    public static IReadOnlyList<DirectReference> ParseDirectReferences(
        string content,
        IReadOnlyDictionary<string, CentralVersion>? centralVersions = null)
    {
        var trimmed = content?.TrimStart() ?? string.Empty;

        IEnumerable<DirectReference> references = trimmed switch
        {
            _ when trimmed.StartsWith('{') => ParsePackagesLock(content!),
            _ when trimmed.StartsWith('<') => ParseCsproj(content!, centralVersions),
            _ => throw new FormatException("Unrecognized project file: expected a .csproj (XML) or packages.lock.json."),
        };

        // An entry that states no version adds nothing when the same package also appears with
        // one (an Include in the project and an Update that sets the version).
        return references
            .GroupBy(reference => reference.Id, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.Any(reference => reference.StatesVersion)
                ? group.Where(reference => reference.StatesVersion).Distinct()
                : group.Take(1))
            .ToList();
    }

    /// <summary>Returns package id → version from a <c>Directory.Packages.props</c> (Central Package Management).</summary>
    /// <exception cref="FormatException">The content is not valid XML.</exception>
    public static IReadOnlyDictionary<string, CentralVersion> ParseCentralVersions(string content)
    {
        var versions = new Dictionary<string, CentralVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in LoadXml(content, "Invalid Directory.Packages.props XML.").Descendants()
            .Where(element => element.Name.LocalName == "PackageVersion"))
        {
            if ((Read(element, "Include") ?? Read(element, "Update")) is { } id && Read(element, "Version") is { } version)
            {
                versions[id] = new CentralVersion(version, IsConditional(element));
            }
        }

        return versions;
    }

    /// <summary>
    /// Returns everything a <c>packages.lock.json</c> installs, transitive packages included.
    /// References to other projects are skipped.
    /// </summary>
    /// <exception cref="FormatException">The content is not a valid lock file.</exception>
    public static RestoredProject ParseLockFile(string content)
    {
        var frameworks = ReadLockFile(content);
        var requested = frameworks
            .SelectMany(framework => framework)
            .Where(entry => entry.IsDirect)
            .Select(entry => new DirectReference(entry.Id, entry.Requested))
            .Distinct()
            .ToList();
        return new RestoredProject(InstalledPackages.From(frameworks), requested, Errors: []);
    }

    /// <summary>
    /// Returns what <c>dotnet restore</c> installed for a project, from its
    /// <c>obj/project.assets.json</c>: the only source that reflects target frameworks,
    /// imported files, project references and transitive pins, because MSBuild and NuGet
    /// have already evaluated them. Null when the file belongs to another project.
    /// </summary>
    /// <param name="content">The content of <c>project.assets.json</c>.</param>
    /// <param name="projectPath">
    /// The path of the scanned project, relative to any parent folder. The recorded path must end
    /// with it; the start may differ, because the restore can have run on another machine.
    /// </param>
    /// <exception cref="FormatException">The content is not a valid assets file.</exception>
    public static RestoredProject? ParseRestoredProject(string content, string projectPath)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var recorded = document.RootElement.GetProperty("project").GetProperty("restore").GetProperty("projectPath").GetString();
            if (!$"/{recorded}".Replace('\\', '/').EndsWith($"/{projectPath}", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // One target per framework (and runtime), keyed "Package.Id/1.2.3".
            var installed = InstalledPackages.From(document.RootElement.GetProperty("targets").EnumerateObject()
                .Select(target => target.Value.EnumerateObject()
                    .Where(library => ReadText(library.Value, "type") == "package")
                    .Select(library => (Key: library.Name.Split('/'), library.Value))
                    .Where(library => library.Key.Length == 2)
                    .Select(library => new InstalledEntry(library.Key[0], library.Key[1], ReadDependencies(library.Value)))
                    .ToList())
                .ToList());

            var requested = document.RootElement.GetProperty("project").GetProperty("frameworks").EnumerateObject()
                .Where(framework => framework.Value.TryGetProperty("dependencies", out _))
                .SelectMany(framework => framework.Value.GetProperty("dependencies").EnumerateObject())
                .Select(dependency => new DirectReference(dependency.Name, ReadText(dependency.Value, "version")))
                .Distinct()
                .ToList();

            // NU19xx are audit findings; the packages are installed all the same.
            var errors = document.RootElement.TryGetProperty("logs", out var logs)
                ? logs.EnumerateArray()
                    .Where(log => ReadText(log, "level") == "Error")
                    .Select(log => ReadText(log, "code") ?? "unknown error")
                    .Where(code => !code.StartsWith("NU19", StringComparison.Ordinal))
                    .Distinct()
                    .ToList()
                : [];

            return new RestoredProject(installed, requested, errors);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new FormatException("Invalid project.assets.json.", exception);
        }
    }

    /// <summary>Whether the content is a <c>packages.lock.json</c> rather than a project file.</summary>
    public static bool IsLockfile(string content) => content.TrimStart().StartsWith('{');

    private static List<DirectReference> ParseCsproj(string content, IReadOnlyDictionary<string, CentralVersion>? centralVersions)
    {
        var elements = LoadXml(content, "Invalid .csproj XML.").Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .ToList();
        var removed = elements.SelectMany(element => SplitItems(Read(element, "Remove"))).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var references = new List<DirectReference>();
        foreach (var element in elements)
        {
            var included = Read(element, "Include");
            foreach (var id in SplitItems(included ?? Read(element, "Update")))
            {
                var central = centralVersions?.GetValueOrDefault(id);
                var own = Read(element, "VersionOverride") ?? Read(element, "Version");
                var declared = own ?? central?.Version;

                // "$(SomeVersion)" needs an MSBuild evaluation to resolve; report it as unknown
                // rather than guess.
                var readable = declared?.Contains("$(", StringComparison.Ordinal) != true;
                references.Add(new DirectReference(id, readable ? declared : null)
                {
                    StatesVersion = declared is not null,

                    // An Update only counts if something else includes the package.
                    IsConditional = included is null
                        || IsConditional(element)
                        || removed.Contains(id)
                        || (own is null && central is { IsConditional: true }),
                });
            }
        }

        return references;
    }

    private static IEnumerable<DirectReference> ParsePackagesLock(string content) =>
        ReadLockFile(content)
            .SelectMany(framework => framework)
            .Where(entry => entry.IsDirect)
            // The lock file records what is installed, so the range is that one version.
            .Select(entry => new DirectReference(entry.Id, $"[{entry.Version}]"));

    /// <summary>The installed packages of a lock file, one list per target framework.</summary>
    private static List<List<InstalledEntry>> ReadLockFile(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (!document.RootElement.TryGetProperty("dependencies", out var frameworks))
            {
                return [];
            }

            // Entries without a resolved version are references to other projects.
            return frameworks.EnumerateObject()
                .Select(framework => framework.Value.EnumerateObject()
                    .Where(package => ReadText(package.Value, "resolved") is not null)
                    .Select(package => new InstalledEntry(
                        package.Name,
                        ReadText(package.Value, "resolved")!,
                        ReadDependencies(package.Value),
                        string.Equals(ReadText(package.Value, "type"), "Direct", StringComparison.OrdinalIgnoreCase),
                        ReadText(package.Value, "requested")))
                    .ToList())
                .ToList();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new FormatException("Invalid packages.lock.json.", exception);
        }
    }

    private static List<DirectReference> ReadDependencies(JsonElement package) =>
        package.TryGetProperty("dependencies", out var dependencies)
            ? dependencies.EnumerateObject().Select(dependency => new DirectReference(dependency.Name, dependency.Value.GetString())).ToList()
            : [];

    private static string? ReadText(JsonElement entry, string property) =>
        entry.TryGetProperty(property, out var value) && value.GetString() is { Length: > 0 } text ? text : null;

    private static XDocument LoadXml(string? content, string errorMessage)
    {
        try
        {
            return XDocument.Parse(content ?? string.Empty);
        }
        catch (System.Xml.XmlException exception)
        {
            throw new FormatException(errorMessage, exception);
        }
    }

    private static string[] SplitItems(string? items) =>
        items?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    /// <summary>Whether only MSBuild can tell if the element applies.</summary>
    private static bool IsConditional(XElement element) =>
        element.AncestorsAndSelf().Any(ancestor =>
            ancestor.Attribute("Condition") is not null || ancestor.Name.LocalName is "When" or "Otherwise");

    /// <summary>Reads MSBuild item metadata, which may be an attribute or a child element.</summary>
    private static string? Read(XElement item, string name)
    {
        var value = (string?)item.Attribute(name)
            ?? item.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>A direct dependency and the version it declares.</summary>
/// <param name="Id">The package id.</param>
/// <param name="VersionRange">
/// The declared NuGet version or range (<c>12.0.1</c>, <c>[1.0,2.0)</c>, <c>10.*</c>), or
/// <see langword="null"/> when the file does not state one that can be read without MSBuild.
/// </param>
public sealed record DirectReference(string Id, string? VersionRange)
{
    /// <summary>Whether the file states a version at all, readable or not.</summary>
    public bool StatesVersion { get; init; } = VersionRange is not null;

    /// <summary>Whether only MSBuild can tell if the reference applies.</summary>
    public bool IsConditional { get; init; }
}

/// <summary>A version from <c>Directory.Packages.props</c>.</summary>
/// <param name="Version">The declared version or range.</param>
/// <param name="IsConditional">Whether only MSBuild can tell if it applies.</param>
public sealed record CentralVersion(string Version, bool IsConditional = false);

/// <summary>A versioned package reference declared in a project/props file.</summary>
/// <param name="Id">The package id (as written in <c>Include</c>).</param>
/// <param name="Version">The declared version.</param>
public sealed record ManifestReference(string Id, string Version);
