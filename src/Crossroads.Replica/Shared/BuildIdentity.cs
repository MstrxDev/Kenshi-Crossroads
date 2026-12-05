// Kenshi: Crossroads C11 assignment 2. GPL-3.0-or-later.
// Which build a host or a client was made from. A workspace build (tools/play.ps1 build) is "dev". A private kit (tools/play.ps1 kit) passes
// -p:CrossroadsBuild=<id>, which tools/Crossroads.Play.targets embeds as assembly metadata in the host and the client. The host states its build
// in the answer to a successful hello; a client joins only a host of its own build, so two PCs with different kits are told so in plain words
// instead of failing later on a frame or a checkpoint they cannot read.
// Release preparation: a kit also embeds its Crossroads commit, and a release kit (tools/play.ps1 kit --release, from a clean tree) its release
// identity from tools/release.json (version, classification, developer). A development kit or a workspace build has no release identity.
using System.Reflection;

namespace Crossroads.Play;

public static class BuildIdentity   // public: the tests send hellos of this build (C11 A6)
{
    public const string Development = "dev";
    /// <summary>How the host writes its build in a hello answer's Detail (which is otherwise empty there).</summary>
    public const string Prefix = "crossroads-build=";
    public const string Project = "Kenshi: Crossroads";

    static string? Metadata(string key) => typeof(BuildIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == key)?.Value is { Length: > 0 } value ? value : null;

    public static string Current { get; } = Metadata("CrossroadsBuild") ?? Development;

    /// <summary>The Crossroads commit a kit was built from (null in a workspace build).</summary>
    public static string? Commit { get; } = Metadata("CrossroadsCommit");

    /// <summary>The release version (v0.1.0-alpha.1) of a release kit; null for a development kit or a workspace build.</summary>
    public static string? Release { get; } = Metadata("CrossroadsRelease");

    /// <summary>The release's classification (Public Alpha I); null without a release.</summary>
    public static string? Classification { get; } = Metadata("CrossroadsClassification");

    /// <summary>The release's developer (Mstrx); null without a release.</summary>
    public static string? Developer { get; } = Metadata("CrossroadsDeveloper");

    /// <summary>The release version, or "development build" (for plain-text reports and the problem report).</summary>
    public static string ReleaseLabel => Release ?? "development build";

    /// <summary>The main menu's bottom line: the release identity, or the development build's notice.</summary>
    public static string Footer => Release is { } version
        ? $"{Project} {version} · {Classification ?? "release"}{(Developer is { } d ? " · " + d : "")} · build {Current}"
        : $"DEVELOPMENT BUILD · {Current} · {Project} is in development; this is not a release";

    /// <summary>The build a hello answer states; a host from before this field states none, which counts as a workspace build.</summary>
    public static string Stated(string? detail) =>
        detail is not null && detail.StartsWith(Prefix, StringComparison.Ordinal) && detail.Length > Prefix.Length ? detail[Prefix.Length..] : Development;
}
