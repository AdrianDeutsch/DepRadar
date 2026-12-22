using DepRadar.Application.Ecosystems;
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
                <PackageVersion Update="Dapper" Version="2.1.79" />
                <PackageVersion Include="Polly" Version="8.0.0" />
                <PackageVersion Update="Polly" Version="8.1.0" />
              </ItemGroup>
            </Project>
            """;
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="serilog" />
                <PackageReference Include="Dapper" VersionOverride="2.0.0" />
                <PackageReference Include="Polly" />
              </ItemGroup>
            </Project>
            """;

        var references = ProjectFileParser.ParseDirectReferences(csproj, ProjectFileParser.ParseCentralVersions(props));

        references.ShouldBe([new("serilog", "4.0.0"), new("Dapper", "2.0.0"), new("Polly", "8.1.0")]);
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
            .ShouldBe([new DirectReference("Property", null) { StatesVersion = true }, new DirectReference("Missing", null)]);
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
    public void Reads_every_installed_package_from_a_packages_lock()
    {
        const string lockJson = """
            {
              "version": 2,
              "dependencies": {
                "net8.0": {
                  "Serilog": { "type": "Direct", "requested": "[3.0.0, )", "resolved": "3.0.0" },
                  "Shared": { "type": "Transitive", "resolved": "1.0.0" }
                },
                "net10.0": {
                  "Serilog": { "type": "Direct", "requested": "[3.0.0, )", "resolved": "3.0.0", "dependencies": { "Shared": "1.0.0" } },
                  "Shared": { "type": "CentralTransitive", "resolved": "2.0.0" },
                  "my.library": { "type": "Project" }
                }
              }
            }
            """;

        var installed = ProjectFileParser.ParseLockedPackages(lockJson);

        installed.Packages.ShouldBe([new("Serilog", "3.0.0"), new("Shared", "1.0.0"), new("Shared", "2.0.0")]);

        // Serilog asks for 1.0.0, but net10.0 pins 2.0.0: the edge leads to what is installed.
        installed.Dependencies.ShouldBe([new InstalledDependency(new("Serilog", "3.0.0"), new("Shared", "2.0.0"), "1.0.0")]);
    }

    [Fact]
    public void Keeps_an_unreadable_version_next_to_a_readable_one()
    {
        // Dropping the first entry would hide that net8.0 may run on another version.
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Serilog" Version="$(OldSerilog)" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="Serilog" Version="4.0.0" />
              </ItemGroup>
            </Project>
            """;

        ProjectFileParser.ParseDirectReferences(csproj)
            .ShouldBe([new("Serilog", null) { StatesVersion = true }, new("Serilog", "4.0.0")]);
    }

    [Fact]
    public void Splits_an_item_list_into_its_packages()
    {
        const string csproj = """
            <Project><ItemGroup><PackageReference Include="Serilog; Dapper" Version="1.0.0" /></ItemGroup></Project>
            """;

        ProjectFileParser.ParseDirectReferences(csproj).ShouldBe([new("Serilog", "1.0.0"), new("Dapper", "1.0.0")]);
    }

    /// <summary>Shape of a real <c>project.assets.json</c>, reduced to what is read.</summary>
    private const string Assets = """
        {
          "targets": {
            "net10.0": {
              "Serilog/4.0.0": { "type": "package" },
              "Serilog.Sinks.File/6.0.0": { "type": "package", "dependencies": { "Serilog": "4.0.0" } },
              "My.Library/1.0.0": { "type": "project", "dependencies": { "Serilog.Sinks.File": "6.0.0" } }
            },
            "net48": {}
          },
          "logs": [
            { "code": "NU1903", "level": "Error" },
            { "code": "NU1701", "level": "Warning" }
          ],
          "project": {
            "restore": { "projectPath": "C:\\src\\App.csproj" },
            "frameworks": {
              "net10.0": { "dependencies": { "Serilog": { "target": "Package", "version": "[4.0.0, )" } } },
              "net48": {}
            }
          }
        }
        """;

    [Fact]
    public void Reads_what_a_restore_installed()
    {
        var restored = ProjectFileParser.ParseRestoredProject(Assets, "App.csproj");

        restored.ShouldNotBeNull();
        restored.Installed.Packages.ShouldBe([new("Serilog", "4.0.0"), new("Serilog.Sinks.File", "6.0.0")]);
        restored.Installed.Dependencies.ShouldBe(
            [new InstalledDependency(new("Serilog.Sinks.File", "6.0.0"), new("Serilog", "4.0.0"), "4.0.0")]);
        restored.Errors.ShouldBeEmpty(); // an audit finding does not stop a restore
        restored.Missing.ShouldBeEmpty();
    }

    [Fact]
    public void Reports_what_a_failed_restore_left_out()
    {
        var failed = Assets.Replace("NU1903", "NU1102", StringComparison.Ordinal)
            .Replace("\"Serilog\": { \"target\"", "\"Unknown.Package\": { \"target\"", StringComparison.Ordinal);

        var restored = ProjectFileParser.ParseRestoredProject(failed, "App.csproj");

        restored.ShouldNotBeNull();
        restored.Errors.ShouldBe(["NU1102"]);
        restored.Missing.ShouldBe(["Unknown.Package"]);
    }

    [Theory]
    [InlineData("Serilog", "4.0.0", false)]
    [InlineData("serilog", "4.0.0+build", false)]    // metadata does not select a version
    [InlineData("Serilog", "[1.0,5.0)", false)]      // a range would need an evaluation
    [InlineData("Serilog", null, false)]
    [InlineData("$(Package)", "1.0.0", false)]
    [InlineData("Serilog", "4.1.0", true)]
    [InlineData("Serilog", "4.0.0.1", true)]
    [InlineData("Dapper", "2.1.79", true)]           // added after the restore
    public void Notices_that_a_project_changed_after_the_restore(string id, string? declared, bool outdated)
    {
        var restored = ProjectFileParser.ParseRestoredProject(Assets, "App.csproj");

        restored!.FindOutdated([new DirectReference(id, declared)]).ShouldBe(outdated ? id : null);
    }

    [Fact]
    public void An_update_of_the_version_is_not_a_change_after_the_restore()
    {
        // <PackageReference Include="Serilog" Version="3.0.0" /> plus Update="Serilog" Version="4.0.0"
        var restored = ProjectFileParser.ParseRestoredProject(Assets, "App.csproj");

        restored!.FindOutdated([new("Serilog", "3.0.0"), new("Serilog", "4.0.0")]).ShouldBeNull();
    }

    [Fact]
    public void Ignores_the_restore_of_another_project_in_the_same_folder()
    {
        ProjectFileParser.ParseRestoredProject(Assets, "Other.csproj").ShouldBeNull();
    }

    [Fact]
    public void Rejects_unrecognized_content()
    {
        Should.Throw<FormatException>(() => ProjectFileParser.ParseDirectPackages("just some text"));
    }
}
