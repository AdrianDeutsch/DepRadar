using System.Net;
using System.Text;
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
    /// <summary>"Demo.Json": 12.0.1 is the only vulnerable version, 12.0.2 is unlisted, 14.0.0-beta a prerelease.</summary>
    private const string Registration = """
        {"items":[{"items":[
          {"catalogEntry":{"version":"12.0.1","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"12.0.2","listed":false,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"12.0.3","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"13.0.4","listed":true,"licenseExpression":"MIT"}},
          {"catalogEntry":{"version":"14.0.0-beta","listed":true,"licenseExpression":"MIT"}}
        ]}]}
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("depradar-scan-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("12.0.1", "12.0.1")]          // a plain version is a minimum: NuGet restores exactly that one
    [InlineData("12.0.0", "12.0.1")]          // not published: the lowest version above it
    [InlineData("[12.0.3,14.0)", "12.0.3")]
    [InlineData("[13.0.4]", "13.0.4")]
    [InlineData("12.*", "12.0.3")]            // floating: the highest match
    [InlineData("12.0.2", "12.0.2")]          // unlisted, but it still restores where it is asked for
    [InlineData(null, "13.0.4")]              // nothing declared: latest stable release
    public async Task Assesses_the_version_a_restore_would_install(string? declared, string expected)
    {
        var assessment = await ScanAsync(declared);

        assessment.ShouldNotBeNull();
        assessment.Nodes.ShouldHaveSingleItem().Version.ToString().ShouldBe(expected);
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

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_directory.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<GraphAssessment?> ScanAsync(string? versionRange)
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INuGetScanner>()
            .ScanAsync("Demo.Json", versionRange, TestContext.Current.CancellationToken);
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
            request.Contains("/demo.json/index.json", StringComparison.Ordinal) ? Registration : null);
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
