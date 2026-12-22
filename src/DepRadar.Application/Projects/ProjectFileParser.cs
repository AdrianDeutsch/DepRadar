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
        IReadOnlyDictionary<string, string>? centralVersions = null)
    {
        var trimmed = content?.TrimStart() ?? string.Empty;

        IEnumerable<DirectReference> references = trimmed switch
        {
            _ when trimmed.StartsWith('{') => ParsePackagesLock(content!),
            _ when trimmed.StartsWith('<') => ParseCsproj(content!, centralVersions),
            _ => throw new FormatException("Unrecognized project file: expected a .csproj (XML) or packages.lock.json."),
        };

        // An entry without a version adds nothing when the same package also appears with one
        // (e.g. an Include in the project and an Update that sets the version).
        return references
            .GroupBy(reference => reference.Id, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.Any(reference => reference.VersionRange is not null)
                ? group.Where(reference => reference.VersionRange is not null).DistinctBy(reference => reference.VersionRange)
                : group.Take(1))
            .ToList();
    }

    /// <summary>Returns package id → version from a <c>Directory.Packages.props</c> (Central Package Management).</summary>
    /// <exception cref="FormatException">The content is not valid XML.</exception>
    public static IReadOnlyDictionary<string, string> ParseCentralVersions(string content)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in LoadXml(content, "Invalid Directory.Packages.props XML.").Descendants()
            .Where(element => element.Name.LocalName == "PackageVersion"))
        {
            if (Read(element, "Include") is { } id && Read(element, "Version") is { } version)
            {
                versions[id] = version;
            }
        }

        return versions;
    }

    private static List<DirectReference> ParseCsproj(string content, IReadOnlyDictionary<string, string>? centralVersions)
    {
        var references = new List<DirectReference>();
        foreach (var element in LoadXml(content, "Invalid .csproj XML.").Descendants()
            .Where(element => element.Name.LocalName == "PackageReference"))
        {
            if ((Read(element, "Include") ?? Read(element, "Update")) is not { } id)
            {
                continue;
            }

            var declared = Read(element, "VersionOverride")
                ?? Read(element, "Version")
                ?? centralVersions?.GetValueOrDefault(id);

            // "$(SomeVersion)" needs an MSBuild evaluation to resolve; report it as unknown
            // rather than guess.
            references.Add(new DirectReference(id, declared?.Contains("$(", StringComparison.Ordinal) == true ? null : declared));
        }

        return references;
    }

    private static List<DirectReference> ParsePackagesLock(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var references = new List<DirectReference>();
            if (!document.RootElement.TryGetProperty("dependencies", out var dependencies))
            {
                return references;
            }

            foreach (var package in dependencies.EnumerateObject().SelectMany(framework => framework.Value.EnumerateObject()))
            {
                if (package.Value.TryGetProperty("type", out var type)
                    && string.Equals(type.GetString(), "Direct", StringComparison.OrdinalIgnoreCase))
                {
                    // The lock file records what is installed, so the range is that one version.
                    var resolved = package.Value.TryGetProperty("resolved", out var version) ? version.GetString() : null;
                    references.Add(new DirectReference(package.Name, string.IsNullOrWhiteSpace(resolved) ? null : $"[{resolved}]"));
                }
            }

            return references;
        }
        catch (JsonException exception)
        {
            throw new FormatException("Invalid packages.lock.json.", exception);
        }
    }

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
public sealed record DirectReference(string Id, string? VersionRange);

/// <summary>A versioned package reference declared in a project/props file.</summary>
/// <param name="Id">The package id (as written in <c>Include</c>).</param>
/// <param name="Version">The declared version.</param>
public sealed record ManifestReference(string Id, string Version);
