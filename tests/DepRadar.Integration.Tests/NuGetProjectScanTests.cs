using System.Net;
using System.Text;
using System.Text.Json;
using DepRadar.Application;
using DepRadar.Application.Abstractions;
using DepRadar.Application.Projects;
using DepRadar.Application.Risk;
using DepRadar.Cli;
using DepRadar.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace DepRadar.Integration.Tests;

/// <summary>
/// A project scan must judge the versions the project declares. Up to 0.9.0 it assessed the
/// latest release of every dependency, so a project on a vulnerable version passed the gate.
/// Runs against canned NuGet and OSV responses: no network, no database.
/// </summary>
public sealed class NuGetProjectScanTests : IDisposable
{
    /// <summary>"Demo.Json": only 12.0.1 is vulnerable; 12.0.2, 12.0.4 and 15.0.0 are unlisted; 14.0.0-beta is a prerelease.</summary>
    private const string Registration = """
        {"items":[{"items":[
          {"catalogEntry":{"version":"12.0.1","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"12.0.2","listed":false,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"12.0.3","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"12.0.4","listed":false,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"13.0.4","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"14.0.0-beta","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"15.0.0","listed":false,"licenseExpression":"MIT"}}
        ]}]}
        """;

    /// <summary>"Demo.Native": a modern project gets Demo.Json; Android and old frameworks get other packages.</summary>
    private const string NativeRegistration = """
        {"items":[{"items":[
          {"catalogEntry":{"version":"1.0.0","listed":true,"licenseExpression":"MIT","dependencyGroups":[
            {"targetFramework":"net8.0-android31.0","dependencies":[{"id":"Demo.Json.Android","range":"[12.0.1, )"}]},
            {"targetFramework":".NETFramework4.6.2","dependencies":[{"id":"Demo.Json.Legacy","range":"[12.0.1, )"}]},
            {"targetFramework":".NETStandard1.3","dependencies":[{"id":"Demo.Json.Legacy","range":"[12.0.1, )"}]},
            {"targetFramework":".NETStandard2.0","dependencies":[{"id":"Demo.Json","range":"[13.0.4, )"}]}
          ]}},
          {"catalogEntry":{"version":"2.0.0","listed":true,"licenseExpression":"MIT","dependencyGroups":[
            {"targetFramework":".NETFramework4.6.2","dependencies":[{"id":"Demo.Json.Legacy","range":"[12.0.1, )"}]},
            {"dependencies":[{"id":"Demo.Json","range":"[13.0.4, )"}]}
          ]}}
        ]}]}
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("depradar-scan-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("12.0.1", "12.0.1")]          // a plain version is a minimum: NuGet restores exactly that one
    [InlineData("12.0.0", "12.0.1")]          // not published: the lowest version above it
    [InlineData("[12.0.3,14.0)", "12.0.3")]
    [InlineData("[13.0.4]", "13.0.4")]
    [InlineData("12.*", "12.0.4")]            // floating: the highest match, unlisted or not
    [InlineData("12.0.2", "12.0.2")]          // unlisted, but it still restores where it is asked for
    [InlineData(null, "13.0.4")]              // nothing declared: latest stable listed release
    public async Task Assesses_the_version_a_restore_would_install(string? declared, string expected)
    {
        var assessment = await ScanAsync(declared);

        assessment.ShouldNotBeNull();
        assessment.Nodes.ShouldHaveSingleItem().Version.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("1.0.0")]                     // .NET Standard over .NET Framework and Android
    [InlineData("2.0.0")]                     // "any framework" over .NET Framework
    public async Task Follows_the_dependencies_a_modern_project_would_restore(string version)
    {
        var assessment = await ScanAsync(version, "Demo.Native");

        assessment.ShouldNotBeNull();
        assessment.Nodes.Select(node => node.Package.Value).ShouldBe(["demo.native", "demo.json"], ignoreOrder: true);
    }

    [Fact]
    public async Task Offers_only_listed_versions_as_upgrades()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var versions = await scope.ServiceProvider.GetRequiredService<INuGetScanner>()
            .ListVersionsAsync("Demo.Json", TestContext.Current.CancellationToken);

        versions.Select(version => version.ToString()).ShouldBe(["12.0.1", "12.0.3", "13.0.4", "14.0.0-beta"]);
    }

    [Theory]
    [InlineData("99.0.0")]
    [InlineData("not-a-version")]
    public async Task Does_not_fall_back_to_latest_when_nothing_satisfies_the_range(string declared) =>
        (await ScanAsync(declared)).ShouldBeNull();

    [Theory]
    [InlineData("12.0.1", ExitCodes.PolicyViolation)]
    [InlineData("13.0.4", ExitCodes.Ok)]
    public async Task Scan_command_gates_on_the_version_in_the_project_file(string version, int expectedExitCode)
    {
        var project = Write("App.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="Demo.Json" Version="{version}" /></ItemGroup>
            </Project>
            """);

        (await RunScanAsync(project)).ShouldBe(expectedExitCode);
    }

    [Theory]
    [InlineData("12.0.1", ExitCodes.PolicyViolation)]
    [InlineData("13.0.4", ExitCodes.Ok)]
    public async Task Scan_command_gates_on_the_centrally_managed_version(string version, int expectedExitCode)
    {
        Write("Directory.Packages.props", $"""
            <Project>
              <ItemGroup><PackageVersion Include="Demo.Json" Version="{version}" /></ItemGroup>
            </Project>
            """);
        var project = Write(Path.Combine("src", "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="Demo.Json" /></ItemGroup>
            </Project>
            """);

        (await RunScanAsync(project)).ShouldBe(expectedExitCode);
    }

    [Theory]
    [InlineData("12.0.1", ExitCodes.PolicyViolation)]
    [InlineData("13.0.4", ExitCodes.Ok)]
    public async Task Scan_command_gates_on_a_transitive_package_of_the_lock_file(string version, int expectedExitCode)
    {
        // "Private.Parent" is not on nuget.org and says nothing about Demo.Json; only the lock file does.
        var lockFile = Write("packages.lock.json", $$"""
            {
              "version": 1,
              "dependencies": {
                "net10.0": {
                  "Private.Parent": { "type": "Direct", "requested": "[1.0.0, )", "resolved": "1.0.0" },
                  "Demo.Json": { "type": "Transitive", "resolved": "{{version}}" }
                }
              }
            }
            """);

        (await RunScanAsync(lockFile)).ShouldBe(expectedExitCode);
    }

    [Theory]
    [InlineData("12.0.1", ExitCodes.PolicyViolation)]
    [InlineData("13.0.4", ExitCodes.Ok)]
    public async Task Scan_command_trusts_the_restore_over_the_project_file(string installed, int expectedExitCode)
    {
        // The project does not mention Demo.Json at all: it came in through an import or a reference.
        var project = Write("App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("obj/project.assets.json", $$"""
            {
              "targets": { "net10.0": { "Demo.Json/{{installed}}": { "type": "package" } } },
              "project": { "restore": { "projectPath": "/src/App.csproj" }, "frameworks": { "net10.0": {} } }
            }
            """);

        (await RunScanAsync(project)).ShouldBe(expectedExitCode);
    }

    [Fact]
    public async Task Scan_command_uses_the_lock_file_next_to_the_project()
    {
        var project = Write("App.csproj", """
            <Project><ItemGroup><PackageReference Include="Demo.Json" Version="*" /></ItemGroup></Project>
            """);
        Write("packages.lock.json", """
            { "version": 1, "dependencies": { "net10.0": { "Demo.Json": { "type": "Direct", "resolved": "12.0.1" } } } }
            """);

        (await RunScanAsync(project)).ShouldBe(ExitCodes.PolicyViolation);
    }

    [Fact]
    public async Task Report_says_what_it_could_not_check()
    {
        var project = Write("App.csproj", """
            <Project>
              <ItemGroup>
                <PackageReference Include="Demo.Json" Version="$(DemoVersion)" />
                <PackageReference Include="Demo.Native" Version="99.0.0" />
                <PackageReference Include="$(ExtraPackage)" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        var report = await RunJsonScanAsync(project);

        report.GetProperty("versionSource").GetString().ShouldBe("App.csproj");
        report.GetProperty("unresolved").EnumerateArray().Select(entry => entry.GetString())
            .ShouldBe(["Demo.Native 99.0.0", "$(ExtraPackage) 1.0.0"]);
        var warnings = report.GetProperty("warnings").EnumerateArray().Select(entry => entry.GetString()!).ToList();
        warnings.ShouldContain(warning => warning.StartsWith("Found no output of 'dotnet restore'", StringComparison.Ordinal));
        warnings.ShouldContain(warning => warning.StartsWith("'Demo.Json' declares no version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Report_warns_when_the_project_changed_after_the_restore()
    {
        var project = Write("App.csproj", """
            <Project><ItemGroup><PackageReference Include="Demo.Json" Version="12.0.1" /></ItemGroup></Project>
            """);
        Write("obj/project.assets.json", """
            {
              "targets": { "net10.0": { "Demo.Json/13.0.4": { "type": "package" } } },
              "project": {
                "restore": { "projectPath": "/src/App.csproj" },
                "frameworks": { "net10.0": { "dependencies": { "Demo.Json": { "version": "[13.0.4, )" } } } }
              }
            }
            """);

        var report = await RunJsonScanAsync(project);

        report.GetProperty("versionSource").GetString().ShouldBe("obj/project.assets.json");
        report.GetProperty("warnings")[0].GetString()!.ShouldStartWith("App.csproj and obj/project.assets.json differ in Demo.Json.");
    }

    [Fact]
    public async Task Report_warns_when_the_project_changed_after_the_lock_file()
    {
        var project = Write("App.csproj", """
            <Project><ItemGroup><PackageReference Include="Demo.Json" Version="12.0.1" /></ItemGroup></Project>
            """);
        Write("packages.lock.json", """
            {
              "version": 1,
              "dependencies": { "net10.0": { "Demo.Json": { "type": "Direct", "requested": "[13.0.4, )", "resolved": "13.0.4" } } }
            }
            """);

        var report = await RunJsonScanAsync(project);

        report.GetProperty("versionSource").GetString().ShouldBe("packages.lock.json");
        report.GetProperty("warnings")[0].GetString()!.ShouldStartWith("App.csproj and packages.lock.json differ in Demo.Json.");
    }

    [Theory]
    [InlineData("""{ "Demo.Json/13.0.4": { "type": "package" } }""", "(NU1102). Not installed, so not checked: Demo.Missing.")]
    [InlineData("""{ "Demo.Json/13.0.4": { "type": "package" }, "Demo.Missing/1.0.0": { "type": "package" } }""", "(NU1102). The packages can change")]
    public async Task Report_warns_when_the_restore_failed(string installed, string expected)
    {
        var project = Write("App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("obj/project.assets.json", $$"""
            {
              "targets": { "net10.0": {{installed}} },
              "logs": [ { "code": "NU1102", "level": "Error" } ],
              "project": {
                "restore": { "projectPath": "/src/App.csproj" },
                "frameworks": { "net10.0": { "dependencies": {
                  "Demo.Json": { "version": "[13.0.4, )" }, "Demo.Missing": { "version": "[1.0.0, )" } } } }
              }
            }
            """);

        var report = await RunJsonScanAsync(project);

        report.GetProperty("warnings").EnumerateArray().ShouldHaveSingleItem().GetString()!.ShouldContain(expected);
    }

    [Fact]
    public async Task Report_lists_installed_packages_it_cannot_assess()
    {
        var lockFile = Write("packages.lock.json", """
            {
              "version": 1,
              "dependencies": { "net10.0": {
                "Demo.Json": { "type": "Direct", "requested": "[13.0.4, )", "resolved": "13.0.4" },
                "Demo.Odd": { "type": "Transitive", "resolved": "not-a-version" } } }
            }
            """);

        var report = await RunJsonScanAsync(lockFile);

        report.GetProperty("unresolved").EnumerateArray().Select(entry => entry.GetString()).ShouldBe(["Demo.Odd not-a-version"]);
    }

    [Fact]
    public async Task Scan_command_prefers_the_newest_restore_output_and_mentions_the_other()
    {
        // Left over in obj from before the repository switched to the artifacts output layout.
        var project = Write("src/App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        var old = Write("src/App/obj/project.assets.json", AssetsWith("13.0.4", "/repo/src/App/App.csproj"));
        Write("artifacts/obj/App/project.assets.json", AssetsWith("12.0.1", "/repo/src/App/App.csproj"));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));

        var report = await RunJsonScanAsync(project);

        report.GetProperty("versionSource").GetString().ShouldBe("../../artifacts/obj/App/project.assets.json");
        report.GetProperty("passed").GetBoolean().ShouldBeFalse();
        report.GetProperty("warnings")[0].GetString()!.ShouldStartWith("obj/project.assets.json is a second restore output with other packages.");
    }

    [Fact]
    public async Task Scan_command_ignores_the_artifacts_of_another_project_with_the_same_name()
    {
        var sample = Write("samples/App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        var own = Write("samples/App/obj/project.assets.json", AssetsWith("12.0.1", "/repo/samples/App/App.csproj"));
        Write("artifacts/obj/App/project.assets.json", AssetsWith("13.0.4", "/repo/src/App/App.csproj"));
        File.SetLastWriteTimeUtc(own, DateTime.UtcNow.AddDays(-1));

        var report = await RunJsonScanAsync(sample);

        report.GetProperty("versionSource").GetString().ShouldBe("obj/project.assets.json");
        report.GetProperty("passed").GetBoolean().ShouldBeFalse();
        report.GetProperty("warnings").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Sbom_describes_the_project_and_its_own_lock_file_wins()
    {
        var project = Write("My App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("packages.lock.json", LockWith("12.0.1"));
        Write("packages.My_App.lock.json", LockWith("13.0.4"));
        var sbomPath = Path.Combine(_directory.FullName, "sbom.json");

        await using var provider = BuildProvider();
        (await ScanCommand.RunAsync([project, "--sbom", sbomPath], TestContext.Current.CancellationToken, provider, TextWriter.Null))
            .ShouldBe(ExitCodes.Ok);

        var sbom = JsonDocument.Parse(await File.ReadAllTextAsync(sbomPath, TestContext.Current.CancellationToken)).RootElement;
        sbom.GetProperty("metadata").GetProperty("component").GetProperty("name").GetString().ShouldBe("My App.csproj");
        sbom.GetProperty("dependencies")[0].GetProperty("dependsOn")[0].GetString().ShouldBe("pkg:nuget/demo.json@13.0.4");

        static string LockWith(string version) => $$"""
            {
              "version": 1,
              "dependencies": { "net10.0": { "Demo.Json": { "type": "Direct", "requested": "[{{version}}, )", "resolved": "{{version}}" } } }
            }
            """;
    }

    private static string AssetsWith(string version, string projectPath) => $$"""
        {
          "targets": { "net10.0": { "Demo.Json/{{version}}": { "type": "package" } } },
          "project": { "restore": { "projectPath": "{{projectPath}}" }, "frameworks": { "net10.0": {} } }
        }
        """;

    [Theory]
    [InlineData("demo.json", "13.0.4", false)]
    [InlineData("Demo.Json", "13.0.4+build", false)]  // metadata does not select a version
    [InlineData("Demo.Json", "$(DemoVersion)", false)] // cannot be compared without MSBuild
    [InlineData("$(Package)", "1.0.0", false)]
    [InlineData("Demo.Json", "13.0.5", true)]
    [InlineData("Demo.Json", "[13.0.4]", true)]
    [InlineData("Demo.Json", "13.0.*", true)]
    [InlineData("Demo.New", "$(DemoVersion)", true)]  // not part of the restore at all
    public void Notices_that_a_project_changed_after_the_restore(string id, string version, bool outdated)
    {
        var restored = new RestoredProject(new InstalledPackages([], []), [new DirectReference("Demo.Json", "[13.0.4, )")], Errors: []);
        var declared = new DirectReference(id, version.Contains("$(", StringComparison.Ordinal) ? null : version);

        ProjectTarget.FindOutdated(restored, [declared]).ShouldBe(outdated ? id : null);
        ProjectTarget.FindOutdated(restored, [declared with { IsConditional = true }]).ShouldBeNull();
    }

    [Fact]
    public void A_rejected_network_call_is_an_outage_not_a_crash()
    {
        ExitCodes.IsUnavailable(new Polly.Timeout.TimeoutRejectedException()).ShouldBeTrue();
        ExitCodes.IsUnavailable(new HttpRequestException()).ShouldBeTrue();
        ExitCodes.IsUnavailable(new InvalidOperationException()).ShouldBeFalse();
    }

    private static async Task<JsonElement> RunJsonScanAsync(string project)
    {
        await using var provider = BuildProvider();
        await using var output = new StringWriter();
        await ScanCommand.RunAsync([project, "--json"], TestContext.Current.CancellationToken, provider, output);
        return JsonDocument.Parse(output.ToString()).RootElement;
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_directory.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<GraphAssessment?> ScanAsync(string? versionRange, string package = "Demo.Json")
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INuGetScanner>()
            .ScanAsync(package, versionRange, TestContext.Current.CancellationToken);
    }

    private static async Task<int> RunScanAsync(string project)
    {
        await using var provider = BuildProvider();
        return await ScanCommand.RunAsync([project], TestContext.Current.CancellationToken, provider, TextWriter.Null);
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplication();
        services.AddInfrastructure();
        Stub(services, "NuGetClient", request =>
            request.Contains("/demo.json", StringComparison.Ordinal) ? Registration
            : request.Contains("/demo.native/", StringComparison.Ordinal) ? NativeRegistration
            : null);
        Stub(services, "OsvVulnerabilitySource", request => request.Contains("\"12.0.1\"", StringComparison.Ordinal)
            ? """{"vulns":[{"id":"GHSA-test-0001","summary":"Test advisory","database_specific":{"severity":"HIGH"}}]}"""
            : """{"vulns":[]}""");
        Stub(services, "FirstEpssClient", _ => """{"data":[]}""");
        Stub(services, "CisaKevClient", _ => """{"vulnerabilities":[]}""");
        Stub(services, "IPackageMetadataSource", _ => null); // no repository, so no health lookup
        return services.BuildServiceProvider();
    }

    private static void Stub(ServiceCollection services, string client, Func<string, string?> respond) =>
        services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new StubHandler(respond));

    /// <summary>Answers with the JSON returned for "URL + body", or 404 when that is null.</summary>
    private sealed class StubHandler(Func<string, string?> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var json = respond($"{request.RequestUri} {body}");
            return new HttpResponseMessage(json is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(json ?? string.Empty, Encoding.UTF8, "application/json"),
            };
        }
    }
}
