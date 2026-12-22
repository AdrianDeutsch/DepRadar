using DepRadar.Application.Projects;
using Shouldly;
using Xunit;

namespace DepRadar.Domain.Tests.Projects;

public sealed class ProjectFileParserTests
{
    [Fact]
    public void Parses_package_references_from_a_csproj()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" Version="4.0.0" />
                <PackageReference Include="Newtonsoft.Json" />
                <PackageReference Include="Serilog" />
              </ItemGroup>
            </Project>
            """;

        var packages = ProjectFileParser.ParseDirectPackages(csproj);

        packages.ShouldBe(["Serilog", "Newtonsoft.Json"], ignoreOrder: true);
    }

    [Fact]
    public void Parses_versioned_references_for_the_fix_command()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" Version="4.0.0" />
                <PackageReference Include="Newtonsoft.Json" />
              </ItemGroup>
            </Project>
            """;

        var references = ProjectFileParser.ParseReferences(csproj);

        references.ShouldHaveSingleItem(); // only Serilog declares a version
        references[0].Id.ShouldBe("Serilog");
        references[0].Version.ShouldBe("4.0.0");
    }

    [Fact]
    public void Parses_only_direct_dependencies_from_a_packages_lock()
    {
        const string lockJson = """
            {
              "version": 1,
              "dependencies": {
                "net10.0": {
                  "Serilog": { "type": "Direct", "resolved": "4.0.0" },
                  "Serilog.Sinks.Console": { "type": "Transitive", "resolved": "6.0.0" }
                }
              }
            }
            """;

        var packages = ProjectFileParser.ParseDirectPackages(lockJson);

        packages.ShouldBe(["Serilog"]);
    }

    [Fact]
    public void Reads_the_declared_version_as_attribute_child_element_and_override()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Attribute" Version="12.0.1" />
                <PackageReference Include="Element"><Version>[1.0,2.0)</Version></PackageReference>
                <PackageReference Include="Override" Version="1.0.0" VersionOverride="2.0.0" />
                <PackageReference Include="Floating" Version="10.*" />
              </ItemGroup>
            </Project>
            """;

        ProjectFileParser.ParseDirectReferences(csproj).ShouldBe(
        [
            new DirectReference("Attribute", "12.0.1"),
            new DirectReference("Element", "[1.0,2.0)"),
            new DirectReference("Override", "2.0.0"),
            new DirectReference("Floating", "10.*"),
        ]);
    }

    [Fact]
    public void Takes_missing_versions_from_central_package_management()
    {
        const string props = """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="4.0.0" />
                <PackageVersion Include="Dapper" Version="2.1.79" />
              </ItemGroup>
            </Project>
            """;
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="serilog" />
                <PackageReference Include="Dapper" VersionOverride="2.0.0" />
              </ItemGroup>
            </Project>
            """;

        var references = ProjectFileParser.ParseDirectReferences(csproj, ProjectFileParser.ParseCentralVersions(props));

        references.ShouldBe([new DirectReference("serilog", "4.0.0"), new DirectReference("Dapper", "2.0.0")]);
    }

    [Fact]
    public void Reports_a_version_that_needs_msbuild_as_unknown_instead_of_guessing()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Property" Version="$(SomeVersion)" />
                <PackageReference Include="Missing" />
              </ItemGroup>
            </Project>
            """;

        ProjectFileParser.ParseDirectReferences(csproj)
            .ShouldBe([new DirectReference("Property", null), new DirectReference("Missing", null)]);
    }

    [Fact]
    public void Keeps_every_version_of_a_package_declared_per_target_framework()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Serilog" Version="3.0.0" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="Serilog" Version="4.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageReference Update="Serilog" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """;

        ProjectFileParser.ParseDirectReferences(csproj)
            .ShouldBe([new DirectReference("Serilog", "3.0.0"), new DirectReference("Serilog", "4.0.0")]);
        ProjectFileParser.ParseDirectPackages(csproj).ShouldBe(["Serilog"]);
    }

    [Fact]
    public void Reads_the_installed_version_from_a_packages_lock()
    {
        const string lockJson = """
            {
              "version": 1,
              "dependencies": {
                "net10.0": {
                  "Serilog": { "type": "Direct", "requested": "[3.0.0, )", "resolved": "3.0.0" },
                  "Serilog.Sinks.Console": { "type": "Transitive", "resolved": "6.0.0" }
                }
              }
            }
            """;

        ProjectFileParser.ParseDirectReferences(lockJson).ShouldBe([new DirectReference("Serilog", "[3.0.0]")]);
    }

    [Fact]
    public void Rejects_unrecognized_content()
    {
        Should.Throw<FormatException>(() => ProjectFileParser.ParseDirectPackages("just some text"));
    }
}
