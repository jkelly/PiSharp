// PiSharp-only (no upstream Pi source): the current release is the exact catalog data shipped in
// @earendil-works/pi-ai@1.12.0, source 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT), byte-verified by ReleasedModelCatalog.
// Historical release catalogs retain their original package bytes.
using System.Collections.Immutable;

namespace PiSharp.AI.Catalogs;

/// <summary>The current released provider snapshot, verified against its byte-pinned package manifest.
/// Host, maintained-catalog and explicit user overrides are applied by callers after this snapshot.</summary>
public static class CurrentModelCatalog
{
    public const string PackageVersion = "1.12.0";
    public const string SourceCommit = "145f6b3a1f9239e82e587ad60a17290227ae1b55";
    public const string PackageSha256 = "dea811d675a96b72d70f757edd5ce9fdd57c314b7faa202ac570d26453289c03";
    public const string PackageIntegrity = "sha512-JaQvaX24cTrreTFmMI9MvU2ISXCHlUe+S5NYRLhdjXkwpUEwUF8JWhNig3bqcZmQqWVj5Mvx+hMqkeWL28zSMw==";
    public const string ManifestSha256 = "2ac370ac3dfcdf1c7207e67865d3d2ab33627806230f81adefbbe6bdf07ed075";
    public const long GeneratedAtUnixMilliseconds = 1_798_223_509_425;

    internal static ReleasedModelCatalog Release { get; } = new(PackageVersion, SourceCommit, PackageSha256, PackageIntegrity,
        ManifestSha256, GeneratedAtUnixMilliseconds);

    /// <summary>Every released provider, including providers absent from historical snapshots.</summary>
    public static ImmutableArray<string> Providers => Release.Providers;

    /// <summary>The exact released provider snapshot, or null for an unknown provider.</summary>
    public static FrozenModelCatalog? Get(string provider) => Release.Get(provider);
}
