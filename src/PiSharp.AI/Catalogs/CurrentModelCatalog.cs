// PiSharp-only (no upstream Pi source): the current release is the exact catalog data shipped in
// @earendil-works/pi-ai@1.9.1, source 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT), byte-verified by ReleasedModelCatalog.
// Historical release catalogs retain their original package bytes.
using System.Collections.Immutable;

namespace PiSharp.AI.Catalogs;

/// <summary>The current released provider snapshot, verified against its byte-pinned package manifest.
/// Host, maintained-catalog and explicit user overrides are applied by callers after this snapshot.</summary>
public static class CurrentModelCatalog
{
    public const string PackageVersion = "1.9.1";
    public const string SourceCommit = "85d8aa1104042064da11f68c1f77cbd931dbb769";
    public const string PackageSha256 = "83a9c4503dc4f46e427513bc80be7b63d00f4c1f7f465fbd9d307c6253745d75";
    public const string PackageIntegrity = "sha512-FggSmghKAXQ6eV+Miyh92BND/T8/4ovgffeQfdylMNHtu9Rfw06ziRUtPhByNKPGKnOphytIyrHzFZZl6pkLdQ==";
    public const string ManifestSha256 = "df1839016573039a13b4d2500cbeab5bd4ae5771c85fa301407e892df6476840";
    public const long GeneratedAtUnixMilliseconds = 1_796_938_134_448;

    internal static ReleasedModelCatalog Release { get; } = new(PackageVersion, SourceCommit, PackageSha256, PackageIntegrity,
        ManifestSha256, GeneratedAtUnixMilliseconds);

    /// <summary>Every released provider, including providers absent from historical snapshots.</summary>
    public static ImmutableArray<string> Providers => Release.Providers;

    /// <summary>The exact released provider snapshot, or null for an unknown provider.</summary>
    public static FrozenModelCatalog? Get(string provider) => Release.Get(provider);
}
