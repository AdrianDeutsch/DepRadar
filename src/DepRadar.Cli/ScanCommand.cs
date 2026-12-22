using DepRadar.Application.Abstractions;
using DepRadar.Application.Ecosystems;
using DepRadar.Application.Policy;
using DepRadar.Application.Projects;
using DepRadar.Application.Risk;
using DepRadar.Application.Sarif;
using DepRadar.Application.Sbom;
using DepRadar.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;

namespace DepRadar.Cli;

/// <summary>
/// The <c>scan</c> command: resolves and scores a package or whole project entirely
/// in-process (no server, no database), then gates the result against a policy and
/// returns a CI-friendly exit code.
/// </summary>
internal static class ScanCommand
{
    /// <summary>Runs <c>scan</c> with the arguments after the verb.</summary>
    /// <param name="args">The arguments after the verb.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <param name="services">Services to run on; tests pass their own, the tool builds the real ones.</param>
    /// <param name="output">Where the report goes; the console by default.</param>
    public static async Task<int> RunAsync(
        string[] args,
        CancellationToken cancellationToken,
        IServiceProvider? services = null,
        TextWriter? output = null)
    {
        output ??= Console.Out;
        if (!CliOptions.TryParse(args, out var options, out var error))
        {
            await Console.Error.WriteLineAsync(error);
            await Console.Error.WriteLineAsync();
            await Console.Error.WriteLineAsync(CliOptions.Usage);
            return ExitCodes.Usage;
        }

        if (!TryLoadTarget(options!.Target, out var target, out var targetError))
        {
            await Console.Error.WriteLineAsync(targetError);
            return ExitCodes.Usage;
        }

        // Deliberately NOT disposed: this is a short-lived process, and disposing the
        // provider (killing the HttpClients) while HybridCache still has queued
        // background fetches turns their synchronous ObjectDisposedException into an
        // unhandled ThreadPool exception — a hard SIGABRT. Process exit cleans up.
        var provider = services ?? CliHost.BuildProvider();
        var scope = provider.CreateAsyncScope();
        var scanner = scope.ServiceProvider.GetRequiredService<INuGetScanner>();

        // Typos happen where a human writes the name — the direct targets.
        var warnings = target!.Direct
            .Select(reference => (Name: reference.Id, Target: Lookalike.FindTarget(reference.Id.ToLowerInvariant(), KnownPackages.NuGet)))
            .Where(pair => pair.Target is not null)
            .Select(pair => $"'{pair.Name}' looks like a typo of '{pair.Target}' — possible typosquat.")
            .Concat(target.Warnings)
            .ToList();

        var assessments = new List<GraphAssessment>();
        var unresolved = new List<string>();
        if (target.Installed is { } installed)
        {
            var assessment = await scanner.ScanInstalledAsync(installed, cancellationToken);
            if (assessment is not null)
            {
                assessments.Add(assessment);
            }

            var assessed = assessment?.Nodes.Select(node => node.Package.Value).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            unresolved.AddRange(installed.Packages.Where(package => !assessed.Contains(package.Name)).Select(package => $"{package.Name} {package.Version}"));
        }
        else
        {
            foreach (var (id, versionRange) in target.Direct)
            {
                var assessment = await scanner.ScanAsync(id, versionRange, cancellationToken);
                if (assessment is null)
                {
                    unresolved.Add(versionRange is null ? id : $"{id} {versionRange}");
                }
                else
                {
                    assessments.Add(assessment);
                }
            }
        }

        if (assessments.Count == 0)
        {
            await Console.Error.WriteLineAsync($"Nothing could be resolved from '{options.Target}'.");
            return ExitCodes.Usage;
        }

        var graph = GraphMerge.Union(assessments);
        if (!TryResolvePolicy(options, out var policy, out var policyError))
        {
            await Console.Error.WriteLineAsync(policyError);
            return ExitCodes.Usage;
        }

        var outcome = PolicyEvaluator.Evaluate(graph, policy!);
        var isFile = File.Exists(options.Target);
        var title = isFile ? Path.GetFileName(options.Target) : graph.Root.Value;

        if (options.Json)
        {
            ConsoleReport.WriteJson(title, graph, outcome, unresolved, warnings, target.Source, output);
        }
        else
        {
            ConsoleReport.WriteText(title, graph, outcome, unresolved, warnings, target.Source, output);
        }

        if (options.SbomPath is { } sbomPath)
        {
            var sbomProject = isFile ? new SbomProject(title, target.Direct.Select(reference => reference.Id)) : null;
            await File.WriteAllTextAsync(sbomPath, CycloneDxBuilder.Build(graph, DateTimeOffset.UtcNow, project: sbomProject), cancellationToken);
            if (!options.Json)
            {
                output.WriteLine($"  SBOM written to {sbomPath}");
            }
        }

        if (options.SarifPath is { } sarifPath)
        {
            await File.WriteAllTextAsync(sarifPath, SarifBuilder.Build(graph, options.Target), cancellationToken);
            if (!options.Json)
            {
                output.WriteLine($"  SARIF written to {sarifPath}");
            }
        }

        return outcome.Passed ? ExitCodes.Ok : ExitCodes.PolicyViolation;
    }

    /// <summary>The gate resolution is shared with every ecosystem verb (see <see cref="CliPolicy"/>).</summary>
    private static bool TryResolvePolicy(CliOptions options, out RiskPolicy? policy, out string? error) =>
        CliPolicy.TryResolve(options.PolicyPath, options.ToPolicy(), out policy, out error);

    /// <summary>
    /// A package id scans the latest release of one root; an existing project or lock file
    /// scans the packages of that project.
    /// </summary>
    private static bool TryLoadTarget(string target, out ProjectTarget? loaded, out string? error)
    {
        loaded = null;
        error = null;
        try
        {
            if (File.Exists(target))
            {
                loaded = ProjectTarget.Load(target);
                error = (loaded.Installed?.Packages.Count ?? loaded.Direct.Count) == 0
                    ? string.Join(' ', [$"No packages found in '{target}'.", .. loaded.Warnings])
                    : null;
            }
            else
            {
                // Validate the id up front so a typo fails as usage, not mid-run.
                _ = PackageId.Create(target);
                loaded = new ProjectTarget("latest release", [new DirectReference(target, VersionRange: null)], Installed: null, []);
            }
        }
        catch (FormatException ex)
        {
            error = $"Could not parse '{target}': {ex.Message}";
        }
        catch (ArgumentException ex)
        {
            error = $"'{target}' is neither a file nor a valid package id: {ex.Message}";
        }

        return error is null;
    }
}
