using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DepRadar.Application.Risk;
using DepRadar.Domain.Risk;

namespace DepRadar.Application.Sbom;

/// <summary>
/// Renders an assessed graph as a <see href="https://cyclonedx.org/">CycloneDX</see>
/// 1.5 SBOM (JSON): components with licenses, the dependency graph, and known
/// vulnerabilities. Pure (apart from the generated serial number).
/// </summary>
public static class CycloneDxBuilder
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Builds the CycloneDX JSON document.</summary>
    /// <param name="graph">The assessed packages.</param>
    /// <param name="generatedAt">The timestamp of the document.</param>
    /// <param name="purlType">The package URL type of the ecosystem: nuget, npm, pypi, cargo or golang.</param>
    /// <param name="project">The scanned project; null when the root package itself is the subject.</param>
    public static string Build(GraphAssessment graph, DateTimeOffset generatedAt, string purlType = "nuget", SbomProject? project = null)
    {
        string Purl(string id, string version) => PackageUrl(purlType, id, version);

        var components = new JsonArray();
        var vulnerabilities = new JsonArray();

        foreach (var node in graph.Nodes)
        {
            var purl = Purl(node.Package.Value, node.Version.ToString());

            var component = new JsonObject
            {
                ["type"] = "library",
                ["bom-ref"] = purl,
                ["name"] = node.Package.Original,
                ["version"] = node.Version.ToString(),
                ["purl"] = purl,
            };

            if (node.Input.ResolvedLicense is { } license)
            {
                var licenseNode = new JsonObject();
                licenseNode[license.IsRecognized ? "id" : "name"] = license.Identifier;
                component["licenses"] = new JsonArray { new JsonObject { ["license"] = licenseNode } };
            }

            components.Add(component);

            foreach (var advisory in node.Input.Vulnerabilities)
            {
                vulnerabilities.Add(new JsonObject
                {
                    ["bom-ref"] = $"{advisory.AdvisoryId}@{purl}",
                    ["id"] = advisory.AdvisoryId,
                    ["source"] = new JsonObject { ["name"] = advisory.Source },
                    ["ratings"] = new JsonArray { new JsonObject { ["severity"] = Severity(advisory.Severity) } },
                    ["description"] = advisory.Summary,
                    ["affects"] = new JsonArray { new JsonObject { ["ref"] = purl } },
                });
            }
        }

        var dependencies = new JsonArray();
        foreach (var group in graph.Edges.GroupBy(edge => Purl(edge.DependentId, edge.DependentVersion)))
        {
            var dependsOn = new JsonArray();
            foreach (var edge in group)
            {
                dependsOn.Add(Purl(edge.DependencyId, edge.DependencyVersion));
            }

            dependencies.Add(new JsonObject { ["ref"] = group.Key, ["dependsOn"] = dependsOn });
        }

        var subject = new JsonObject { ["type"] = "application", ["name"] = project?.Name ?? graph.Root.Original };
        if (project is not null)
        {
            subject["bom-ref"] = project.Name;
        }

        // PyPI treats "typing_extensions" and "typing-extensions" as one name.
        string NameKey(string id) => purlType == "pypi" ? id.Replace('_', '-').Replace('.', '-') : id;

        if (project?.DirectDependencies?.Select(NameKey).ToHashSet(StringComparer.OrdinalIgnoreCase) is { } direct)
        {
            dependencies.Insert(0, new JsonObject
            {
                ["ref"] = project.Name,
                ["dependsOn"] = new JsonArray(graph.Nodes
                    .Where(node => direct.Contains(NameKey(node.Package.Value)))
                    .Select(node => (JsonNode)Purl(node.Package.Value, node.Version.ToString()))
                    .ToArray()),
            });
        }

        var bom = new JsonObject
        {
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = "1.5",
            ["serialNumber"] = $"urn:uuid:{Guid.NewGuid()}",
            ["version"] = 1,
            ["metadata"] = new JsonObject
            {
                ["timestamp"] = generatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["tools"] = new JsonArray { new JsonObject { ["vendor"] = "DepRadar", ["name"] = "DepRadar" } },
                ["component"] = subject,
            },
            ["components"] = components,
            ["dependencies"] = dependencies,
            ["vulnerabilities"] = vulnerabilities,
        };

        return bom.ToJsonString(Options);
    }

    /// <summary>The package URL (github.com/package-url/purl-spec), by which other tools look a package up.</summary>
    private static string PackageUrl(string type, string id, string version)
    {
        version = version.Replace("+", "%2B", StringComparison.Ordinal);
        return type switch
        {
            "npm" => $"pkg:npm/{id.Replace("@", "%40", StringComparison.Ordinal)}@{version}",
            "pypi" => $"pkg:pypi/{id.Replace('_', '-')}@{version}",
            "golang" => $"pkg:golang/{id.ToLowerInvariant()}@v{version.TrimStart('v')}",
            _ => $"pkg:{type}/{id}@{version}",
        };
    }

    private static string Severity(RiskLevel level) => level switch
    {
        RiskLevel.Critical => "critical",
        RiskLevel.High => "high",
        RiskLevel.Medium => "medium",
        RiskLevel.Low => "low",
        _ => "none",
    };
}

/// <summary>The project an SBOM describes.</summary>
/// <param name="Name">The project's name.</param>
/// <param name="DirectDependencies">The ids of the packages it references itself; null when the source does not tell.</param>
public sealed record SbomProject(string Name, IEnumerable<string>? DirectDependencies);
