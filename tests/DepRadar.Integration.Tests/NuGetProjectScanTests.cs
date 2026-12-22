using System.Net;
using System.Text;
using System.Text.Json;
using DepRadar.Application;
using DepRadar.Application.Abstractions;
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
        warnings.ShouldContain(warning => warning.StartsWith("Not restored", StringComparison.Ordinal));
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
        report.GetProperty("warnings")[0].GetString()!.ShouldStartWith("The last restore used another version of Demo.Json than App.csproj");
    }

    private static async Task<JsonElement> RunJsonScanAsync(string project)
    {
        var original = Console.Out;
        await using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            await using var provider = BuildProvider();
            await ScanCommand.RunAsync([project, "--json"], TestContext.Current.CancellationToken, provider);
        }
        finally
        {
            Console.SetOut(original);
        }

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
        return await ScanCommand.RunAsync([project], TestContext.Current.CancellationToken, provider);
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
