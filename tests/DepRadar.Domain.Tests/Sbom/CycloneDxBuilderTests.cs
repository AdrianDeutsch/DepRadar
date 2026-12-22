using System.Text.Json;
using DepRadar.Application.Abstractions;
using DepRadar.Application.Risk;
using DepRadar.Application.Sbom;
using DepRadar.Domain.Packages;
using DepRadar.Domain.Risk;
using DepRadar.Domain.ValueObjects;
using Shouldly;
using Xunit;

namespace DepRadar.Domain.Tests.Sbom;

public sealed class CycloneDxBuilderTests
{
    [Fact]
    public void Builds_a_cyclonedx_bom_with_components_vulnerabilities_and_dependencies()
    {
        var package = PackageId.Create("Test.Pkg");
        var version = SemVer.Parse("1.0.0");
        var vulnerability = PackageVulnerability.Create(package, version, "GHSA-test", RiskLevel.High, "boom", "OSV");
        var input = new PackageRiskInput(package, version, SpdxLicense.Create("MIT"), SpdxLicense.Create("MIT"), false, false, false, [vulnerability]);
        var node = new AssessedNode(package, version, input, PackageRiskScorer.Assess(input));

        var edges = new List<GraphEdgeRow>
        {
            new("test.pkg", "1.0.0", "dep.a", "2.0.0", "[2.0.0, )", IsDirect: true, Depth: 1),
        };

        var json = CycloneDxBuilder.Build(new GraphAssessment(package, [node], edges), DateTimeOffset.UnixEpoch);

        json.ShouldContain("\"bomFormat\": \"CycloneDX\"");
        json.ShouldContain("\"specVersion\": \"1.5\"");
        json.ShouldContain("pkg:nuget/test.pkg@1.0.0");
        json.ShouldContain("\"id\": \"MIT\"");
        json.ShouldContain("GHSA-test");
        json.ShouldContain("\"dependsOn\"");
        json.ShouldContain("pkg:nuget/dep.a@2.0.0");
    }

    [Theory]
    [InlineData("nuget", "Newtonsoft.Json", "pkg:nuget/newtonsoft.json@1.0.0")]
    [InlineData("npm", "@types/node", "pkg:npm/%40types/node@1.0.0")]
    [InlineData("pypi", "typing_extensions", "pkg:pypi/typing-extensions@1.0.0")]
    [InlineData("cargo", "serde", "pkg:cargo/serde@1.0.0")]
    [InlineData("golang", "golang.org/x/text", "pkg:golang/golang.org/x/text@v1.0.0")]
    public void Identifies_a_package_by_the_url_of_its_ecosystem(string type, string name, string expected)
    {
        var bom = Parse(CycloneDxBuilder.Build(Graph(name), DateTimeOffset.UnixEpoch, type));

        bom.GetProperty("components")[0].GetProperty("purl").GetString().ShouldBe(expected);
        bom.GetProperty("metadata").GetProperty("component").GetProperty("name").GetString().ShouldBe(name.ToLowerInvariant());
    }

    [Fact]
    public void Writes_a_Go_package_url_in_lower_case_and_escapes_the_version()
    {
        var input = new PackageRiskInput(
            PackageId.FromNormalized("github.com/BurntSushi/toml"), SemVer.Parse("20.10.0+incompatible"), null, null, false, false, false, []);
        var node = new AssessedNode(input.Package, input.Version, input, PackageRiskScorer.Assess(input));

        var bom = Parse(CycloneDxBuilder.Build(new GraphAssessment(input.Package, [node], []), DateTimeOffset.UnixEpoch, "golang"));

        bom.GetProperty("components")[0].GetProperty("purl").GetString().ShouldBe("pkg:golang/github.com/burntsushi/toml@v20.10.0%2Bincompatible");
    }

    [Theory]
    [InlineData("nuget", "Direct.Package", "pkg:nuget/direct.package@1.0.0")]
    [InlineData("pypi", "Direct_Package", "pkg:pypi/direct-package@1.0.0")] // one name on PyPI
    public void Describes_a_scanned_project_with_its_direct_dependencies(string type, string declared, string expected)
    {
        var graph = Graph("transitive", type == "pypi" ? "direct-package" : "direct.package");

        var bom = Parse(CycloneDxBuilder.Build(graph, DateTimeOffset.UnixEpoch, type, new SbomProject("Project", [declared])));

        bom.GetProperty("metadata").GetProperty("component").GetProperty("name").GetString().ShouldBe("Project");
        var entry = bom.GetProperty("dependencies")[0];
        entry.GetProperty("ref").GetString().ShouldBe("Project");
        entry.GetProperty("dependsOn").EnumerateArray().Select(purl => purl.GetString()).ShouldBe([expected]);
    }

    [Fact]
    public void Does_not_guess_the_direct_dependencies_of_a_lock_file()
    {
        var bom = Parse(CycloneDxBuilder.Build(
            Graph("one"), DateTimeOffset.UnixEpoch, "npm", new SbomProject("package-lock.json", DirectDependencies: null)));

        bom.GetProperty("dependencies").GetArrayLength().ShouldBe(0);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static GraphAssessment Graph(params string[] names)
    {
        var nodes = names.Select(name =>
        {
            var input = new PackageRiskInput(PackageId.FromNormalized(name.ToLowerInvariant()), SemVer.Parse("1.0.0"), null, null, false, false, false, []);
            return new AssessedNode(input.Package, input.Version, input, PackageRiskScorer.Assess(input));
        }).ToList();
        return new GraphAssessment(nodes[0].Package, nodes, []);
    }
}
