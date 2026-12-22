using NuGet.Versioning;

namespace DepRadar.Infrastructure.External.NuGet;

/// <summary>Compares version ranges as they are written in different files.</summary>
public static class NuGetRange
{
    /// <summary>
    /// The one spelling NuGet uses in its own output: <c>1.2</c> becomes <c>[1.2.0, )</c>.
    /// Returns <see langword="null"/> for anything that is not a version range.
    /// </summary>
    public static string? Normalize(string? range) =>
        VersionRange.TryParse(range ?? string.Empty, out var parsed) ? parsed.ToNormalizedString() : null;
}
