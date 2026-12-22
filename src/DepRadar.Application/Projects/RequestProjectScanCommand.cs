using DepRadar.Application.Messaging;

namespace DepRadar.Application.Projects;

/// <summary>
/// Command: parse a project file (<c>.csproj</c> or <c>packages.lock.json</c>) and
/// queue a transitive scan for each direct dependency. Persisted scans track a package, not
/// a project, so they assess its latest release; the CLI checks declared versions (ADR 0030).
/// </summary>
/// <param name="Content">The raw project-file content.</param>
public sealed record RequestProjectScanCommand(string Content) : IRequest<ProjectScanDto>;
